using Moq;
using VibeRails.DB;
using VibeRails.Services;
using Xunit;

namespace Tests.Services;

/// <summary>
/// VB-0JWK0-467: the Open a project dialog lists where this user last worked. A row is listed
/// only when choosing it would open: the folder exists, a dashboard may start there, and it is
/// not one of the clones Vibe Rails keeps for itself.
/// </summary>
public sealed class RecentProjectsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"viberails-recent-{Guid.NewGuid():N}");
    private static readonly DateTime Newest = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    public RecentProjectsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private string Folder(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static IRepository Repository(params (string Path, DateTime LastUsedUtc)[] uses)
    {
        var repository = new Mock<IRepository>();
        repository.Setup(x => x.GetRecentProjectUsesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(uses);
        repository.Setup(x => x.GetProjectDisplayNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, CancellationToken _) => "name:" + Path.GetFileName(path));
        return repository.Object;
    }

    private static Task<IReadOnlyList<VibeRails.DTOs.RecentProjectResponse>> ListAsync(
        IRepository repository, string? current = null, Func<string, bool>? canBeProject = null) =>
        RecentProjects.ListAsync(repository, [current], canBeProject ?? (_ => true), TestContext.Current.CancellationToken);

    [Fact]
    public async Task ListsExistingFoldersNewestFirstWithTheirNamesAndTimes()
    {
        var first = Folder("first");
        var second = Folder("second");

        var projects = await ListAsync(Repository((first, Newest), (second, Newest.AddDays(-3))));

        Assert.Equal([first, second], projects.Select(project => project.Path));
        Assert.Equal(["name:first", "name:second"], projects.Select(project => project.Name));
        Assert.Equal(Newest, projects[0].LastUsedUtc);
    }

    [Fact]
    public async Task AFolderStoredUnderSeveralSpellingsIsListedOnceAtItsNewestUse()
    {
        var project = Folder("project");
        var spelledAgain = project + Path.DirectorySeparatorChar;

        var projects = await ListAsync(Repository((spelledAgain, Newest), (project, Newest.AddDays(-1))));

        var listed = Assert.Single(projects);
        Assert.Equal(project, listed.Path);
        Assert.Equal(Newest, listed.LastUsedUtc);
    }

    [Fact]
    public async Task LeavesOutFoldersThatWouldNotOpen()
    {
        var kept = Folder("kept");
        var current = Folder("current");
        var personal = Folder("personal");
        var missing = Path.Combine(_root, "deleted");
        var file = Path.Combine(_root, "notes.txt");
        await File.WriteAllTextAsync(file, "x", TestContext.Current.CancellationToken);

        var projects = await ListAsync(
            Repository((missing, Newest), (file, Newest), ("relative/path", Newest), ("", Newest),
                (current, Newest), (personal, Newest), (kept, Newest.AddDays(-9))),
            current,
            path => !path.EndsWith("personal", StringComparison.Ordinal));

        Assert.Equal([kept], projects.Select(project => project.Path));
    }

    [Fact]
    public async Task AnUnknownTimeIsReportedAsNone()
    {
        var project = Folder("project");

        var listed = Assert.Single(await ListAsync(Repository((project, DateTime.MinValue))));

        Assert.Null(listed.LastUsedUtc);
    }

    [Fact]
    public async Task StopsAtTheLimit()
    {
        var uses = Enumerable.Range(0, RecentProjects.Limit + 4)
            .Select(index => (Folder($"p{index:00}"), Newest.AddMinutes(-index)))
            .ToArray();

        var projects = await ListAsync(Repository(uses));

        Assert.Equal(RecentProjects.Limit, projects.Count);
        Assert.Equal(uses[0].Item1, projects[0].Path);
    }

    [Fact]
    public void VibeRailsOwnClonesAndWorktreesAreNotProjectsToOpen()
    {
        var install = Path.Combine(_root, ".vibe_rails");
        Assert.True(RecentProjects.IsInside(Path.Combine(install, "sandboxes", "copy"), install));
        Assert.True(RecentProjects.IsInside(install + Path.DirectorySeparatorChar, install));
        Assert.False(RecentProjects.IsInside(Path.Combine(_root, ".vibe_rails_notes"), install));
        Assert.False(RecentProjects.IsInside(_root, install));
    }
}
