using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Launches;
using VibeRails.Services.FileSystem;
using VibeRails.Utils;

namespace VibeRails.Services;

/// <summary>
/// The folders the Open a project dialog offers (VB-0JWK0-467): where this user last worked,
/// newest first. A folder is listed only while it exists and a dashboard may be started in it, so
/// every row opens. Names are presentation, never identity.
/// </summary>
public static class RecentProjects
{
    public const int Limit = 12;

    /// <summary>Stored paths examined per request, so a history full of deleted folders stays cheap.</summary>
    internal const int MaxCandidates = 400;

    /// <param name="exclude">Folders to leave out: the one this dashboard already runs in.</param>
    /// <param name="canBeProject">False for a folder that must not be opened as a project.</param>
    public static async Task<IReadOnlyList<RecentProjectResponse>> ListAsync(
        IRepository repository,
        IEnumerable<string?> exclude,
        Func<string, bool> canBeProject,
        CancellationToken cancellationToken = default)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in exclude)
        {
            if (TryKey(path, out var key)) seen.Add(key);
        }

        var uses = await repository.GetRecentProjectUsesAsync(cancellationToken) ?? [];
        List<RecentProjectResponse> projects = [];
        foreach (var (path, lastUsedUtc) in uses.Take(MaxCandidates))
        {
            if (projects.Count == Limit) break;
            // The same folder is stored under several spellings; the newest one decides.
            if (!TryKey(path, out var key) || !seen.Add(key)) continue;
            if (ResolveOpenable(path, canBeProject) is not { } directory) continue;
            projects.Add(new RecentProjectResponse(
                await repository.GetProjectDisplayNameAsync(directory, cancellationToken),
                directory,
                lastUsedUtc == DateTime.MinValue ? null : lastUsedUtc));
        }

        return projects;
    }

    /// <summary>
    /// The full path when <paramref name="path"/> is a folder the user would open as a project:
    /// local, present, reached through no link, allowed as a project, and not one of the clones
    /// and worktrees Vibe Rails keeps for itself under its own data folder.
    /// </summary>
    internal static string? ResolveOpenable(string path, Func<string, bool> canBeProject)
    {
        try
        {
            var directory = FileSystemBrowserService.NormalizeLocalDirectory(path);
            return !IsInside(directory, PathConstants.GetInstallDirPath()) && canBeProject(directory)
                ? directory
                : null;
        }
        catch (FileSystemBrowseException)
        {
            return null;
        }
    }

    internal static bool IsInside(string directory, string parent)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return full.Equals(root, comparison)
            || full.StartsWith(root + Path.DirectorySeparatorChar, comparison);
    }

    private static bool TryKey(string? path, out string key)
    {
        key = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
            key = LaunchProjectScope.Key(path);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }
}
