using System.Text.RegularExpressions;
using Serilog;
using VibeRails.DTOs;
using VibeRails.Services.FileSystem;
using VibeRails.Services.Git;

namespace VibeRails.Routes;

/// <summary>Build a new project beside its final destination. Never populate an existing folder.</summary>
internal static partial class ProjectCreation
{
    // Accept a repository URL, not arbitrary transports, host names, user info, query strings
    // or Git arguments. Rebuild the URL rather than passing the submitted text to Git.
    [GeneratedRegex(@"\Ahttps://github\.com/([A-Za-z0-9][A-Za-z0-9-]{0,38})/([A-Za-z0-9_.-]{1,104})/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryUrl();

    internal static string? GitHubRemote(string url)
    {
        var match = RepositoryUrl().Match(url);
        if (!match.Success) return null;
        var name = match.Groups[2].Value;
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name is "" or "." or ".." || name.Length > 100) return null;
        return $"https://github.com/{match.Groups[1].Value}/{name}.git";
    }

    [GeneratedRegex(@"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();

    // Git detection can still be in flight when the picker opens. Walk past all enclosing
    // checkouts, including a submodule's .git file and its outer project's .git directory.
    internal static string DefaultParent(string launchDirectory)
    {
        string? parent;
        try { parent = FileSystemBrowserService.NormalizeLocalDirectory(launchDirectory); }
        catch (FileSystemBrowseException) { return string.Empty; }
        while (parent is not null && GitCli.FindRoot(parent) is { } root)
            parent = Directory.GetParent(root)?.FullName;
        return parent ?? string.Empty;
    }

    internal static async Task<IResult> CreateAsync(CreateProjectRequest request, CancellationToken cancellationToken,
        Func<string, string, CancellationToken, Task<GitCommandRunner.Result>>? cloneAsync = null)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100 || !char.IsLetterOrDigit(name[0])
            || name.EndsWith('.') || DeviceName().IsMatch(name)
            || name.Any(c => !char.IsLetterOrDigit(c) && !" _.-".Contains(c)))
            return Results.BadRequest(new ErrorResponse(
                "Start the folder name with a letter or number. Use letters, numbers, spaces, dots, hyphens or underscores."));

        var remote = request.GitHubUrl is null ? null : GitHubRemote(request.GitHubUrl);
        if (request.GitHubUrl is not null && remote is null)
            return Results.BadRequest(new ErrorResponse("Use a repository URL like https://github.com/owner/project."));

        try
        {
            var parent = FileSystemBrowserService.NormalizeLocalDirectory(request.Parent);
            var destination = Path.Combine(parent, name);
            if (Path.Exists(destination)) return AlreadyExists();
            if (!ProjectRoutes.CanBeProject(destination))
                return Results.BadRequest(new ErrorResponse(OpenProjectRoutes.NotAProjectMessage(destination)));
            if (GitCli.FindRoot(parent) is not null) return InsideRepository();

            var staging = Path.Combine(parent, $".viberails-{Guid.NewGuid():N}");
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(staging);
            var moved = false;
            try
            {
                if (remote is not null)
                {
                    var clone = await (cloneAsync ?? CloneAsync)(staging, remote, cancellationToken);
                    if (clone.TimedOut || clone.ExitCode != 0)
                        return Results.BadRequest(new ErrorResponse(clone.TimedOut
                            ? "The clone timed out. Check your connection and try again."
                            : "Could not clone the repository. Check Git in Setup, the URL and your GitHub access."));
                }

                // The parent may have changed during a long clone.
                if (GitCli.FindRoot(parent) is not null) return InsideRepository();
                cancellationToken.ThrowIfCancellationRequested();
                try { Directory.Move(staging, destination); }
                catch (IOException) when (Path.Exists(destination)) { return AlreadyExists(); }
                moved = true;
                return Results.Ok(new ProjectDirectoryResponse(destination));
            }
            finally
            {
                // Never delete the requested destination, even when a concurrent create won.
                if (!moved) await CleanupStagingAsync(staging);
            }
        }
        catch (FileSystemBrowseException ex) { return FileSystemRoutes.ToResult(ex); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Results.BadRequest(new ErrorResponse("Could not create the project folder. Choose a writable location and try again."));
        }
    }

    private static Task<GitCommandRunner.Result> CloneAsync(string staging, string remote, CancellationToken token) =>
        GitCommandRunner.RunTextAsync(staging,
            ["-c", "http.followRedirects=false", "clone", "--quiet", "--no-recurse-submodules", "--", remote, "."],
            token, timeout: TimeSpan.FromMinutes(10), maxOutputChars: 4096,
            environment: new Dictionary<string, string>
            {
                ["GIT_ALLOW_PROTOCOL"] = "https",
                ["GIT_TERMINAL_PROMPT"] = "0",
                ["GCM_INTERACTIVE"] = "never"
            });

    private static async Task CleanupStagingAsync(string staging)
    {
        // Git writes read-only packs under hidden .git directories. Never follow a link
        // out of the clone when changing attributes, even if the staging folder changed.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (!Directory.Exists(staging)) return;
                var directory = new DirectoryInfo(FileSystemBrowserService.NormalizeLocalDirectory(staging));
                if (OperatingSystem.IsWindows())
                {
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                        IgnoreInaccessible = false
                    };
                    foreach (var file in directory.EnumerateFiles("*", options))
                        if (file.IsReadOnly) file.IsReadOnly = false;
                }
                directory.Delete(recursive: true);
                return;
            }
            catch (Exception ex) when (attempt < 2 && ex is IOException or UnauthorizedAccessException)
            {
                // A killed Git helper may still be releasing its handles.
                await Task.Delay(100, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Cleanup must never replace a clone error, destination conflict or cancellation.
                Log.Warning("[OpenProject] Could not remove staging folder {Folder} ({ExceptionType})",
                    Path.GetFileName(staging), ex.GetType().Name);
                return;
            }
        }
    }

    private static IResult InsideRepository() =>
        Results.BadRequest(new ErrorResponse("Choose a parent folder outside an existing Git repository."));

    private static IResult AlreadyExists() =>
        Results.Conflict(new ErrorResponse("That name is already in use. Choose another name or open the existing folder."));
}
