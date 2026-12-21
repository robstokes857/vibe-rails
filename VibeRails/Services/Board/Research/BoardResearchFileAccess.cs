using System.Text;
using VibeRails.Services.Git;

namespace VibeRails.Services.Board.Research;

/// <summary>Exclude configured cloud stores and Git-ignored paths before listing or reading.</summary>
internal static class BoardResearchFileAccess
{
    private static readonly string[] CloudLocations =
    [
        "AWS_CONFIG_FILE", "AWS_SHARED_CREDENTIALS_FILE", "AWS_WEB_IDENTITY_TOKEN_FILE",
        "GOOGLE_APPLICATION_CREDENTIALS", "CLOUDSDK_CONFIG", "AZURE_CONFIG_DIR",
        "AZURE_AUTH_LOCATION", "AZURE_FEDERATED_TOKEN_FILE"
    ];

    private static IEnumerable<string> CloudStores()
    {
        foreach (var variable in CloudLocations)
        {
            var location = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(location) || !Path.IsPathFullyQualified(location)) continue;
            yield return Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
        }
    }

    // Inputs are absolute, validated names. A trailing separator identifies a directory.
    // Group each batch by repository, including enclosing projects for a nested checkout.
    // Never cache an approval across calls: ignore files can change while research runs.
    internal static async Task<HashSet<string>> VisibleAsync(IEnumerable<string> paths, CancellationToken ct)
    {
        var visible = new HashSet<string>(StringComparer.Ordinal);
        var batches = new Dictionary<(string Root, bool Standalone), List<string>>();
        var stores = CloudStores().ToArray();
        var candidates = paths.Where(path =>
        {
            if (stores.Length == 0) return true;
            var full = Path.GetFullPath(path);
            return !stores.Any(store => full.Equals(store, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(store + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        });
        foreach (var group in candidates.GroupBy(path => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path))))
        {
            ct.ThrowIfCancellationRequested();
            if (group.Key is null) continue;
            var roots = new List<string>();
            string? standalone = null;
            try
            {
                for (var dir = group.Key; dir is not null; dir = Path.GetDirectoryName(dir))
                {
                    if (Exists(Path.Combine(dir, ".git")))
                    {
                        roots.Add(dir);
                        standalone = null; // This repository covers all rules below it.
                    }
                    else if (Exists(Path.Combine(dir, ".gitignore"))) standalone = dir;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            visible.UnionWith(group);
            foreach (var root in roots) Add(root, false);
            // Rules above the outermost checkout still apply on a direct absolute read.
            if (standalone is not null) Add(standalone, true);

            void Add(string root, bool standaloneRules)
            {
                var key = (root, standaloneRules);
                if (!batches.TryGetValue(key, out var batch)) batches[key] = batch = [];
                batch.AddRange(group);
            }
        }
        foreach (var ((root, standalone), batch) in batches)
        {
            ct.ThrowIfCancellationRequested();
            var ignored = await IgnoredAsync(root, standalone, batch, ct);
            if (ignored is null) visible.ExceptWith(batch);
            else visible.ExceptWith(ignored);
        }
        return visible;
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static async Task<List<string>?> IgnoredAsync(string root, bool standalone, List<string> batch, CancellationToken ct)
    {
        DirectoryInfo? metadata = null;
        try
        {
            var args = new List<string>();
            if (standalone)
            {
                // A copied folder can have .gitignore but no repository. Give Git empty,
                // temporary metadata so it can evaluate those rules without touching that folder.
                metadata = Directory.CreateTempSubdirectory("vb-ignore-");
                var init = await GitCli.RunAsync(metadata.FullName,
                    ["--git-dir=" + metadata.FullName, "init", "--quiet", "--bare", "--template="], ct);
                if (!init.Succeeded) return null;
                args.Add("--git-dir=" + metadata.FullName);
                args.Add("--work-tree=" + root);
            }
            // --no-index also excludes force-added files and files tracked before a rule changed.
            args.AddRange(["check-ignore", "--no-index", "-z", "--stdin"]);
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var path in batch)
            {
                // Ask about the directory itself. With a trailing slash Git also applies
                // its own inner '*' rule and can hide explicitly re-included children.
                var relative = Path.GetRelativePath(root, Path.TrimEndingDirectorySeparator(path))
                    .Replace(Path.DirectorySeparatorChar, '/');
                if (relative.StartsWith(':') || relative.StartsWith("../", StringComparison.Ordinal)) return null;
                if (!names.TryAdd(relative, path) && names[relative] != path) return null;
            }
            var input = Encoding.UTF8.GetBytes(string.Join('\0', names.Keys) + '\0');
            var result = await GitCommandRunner.RunBinaryAsync(root, args, ct, TimeSpan.FromSeconds(10),
                maximumOutputBytes: input.Length, standardInput: input);
            if (result.TimedOut || result.OutputLimitExceeded || result.ExitCode is not (0 or 1)
                || result.StdErr.Length != 0) return null;
            if (result.ExitCode == 1) return result.Bytes.Length == 0 ? [] : null;
            if (result.Bytes.Length == 0 || result.Bytes[^1] != 0) return null;
            var ignored = new List<string>();
            foreach (var name in Encoding.UTF8.GetString(result.Bytes).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!names.TryGetValue(name, out var path)) return null;
                ignored.Add(path);
            }
            return ignored;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
        finally
        {
            try { metadata?.Delete(recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
