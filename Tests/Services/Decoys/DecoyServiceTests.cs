using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using Tests.Services.ReviewRequests;
using VibeRails.Data.Sqlite;
using VibeRails.DB;
using VibeRails.Services.Decoys;
using VibeRails.Services.Git;
using Xunit;

namespace Tests.Services.Decoys;

/// <summary>
/// Planting, sharing and removing decoy sets (VIBE-399), and the store underneath. A set lives while
/// any session holds its lease, in any process; only files VibeRails wrote are removed.
/// </summary>
public sealed class DecoyServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vb-decoy-test-" + Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(_directory, "project");
    private string Sandboxes => Path.Combine(_directory, "sandboxes");
    private DecoyStore Store => DecoyTestSupport.Store(_directory);
    private DecoyService Service => new(Store, leaseDirectory: Path.Combine(_directory, "leases"), sandboxBasePath: Sandboxes);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public DecoyServiceTests()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Sandboxes);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        // A disposed lease removes its set in the background; give it a moment to let go of its files.
        for (var attempt = 0; Directory.Exists(_directory); attempt++)
        {
            try { Directory.Delete(_directory, recursive: true); }
            catch (IOException) when (attempt < 50) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) when (attempt < 50) { Thread.Sleep(100); }
        }
    }

    [Fact]
    public async Task PlantingWritesTheIgnoreFileAndEveryDecoyAndRecordsTheMarkers()
    {
        using var lease = await Service.AcquireAsync(Root, Ct);

        Assert.NotNull(lease);
        var bait = Assert.Single(await Store.ListBaitsAsync(includeRemoved: false, Ct));
        Assert.Equal(Path.GetFullPath(Root), bait.RootPath);
        Assert.Equal(DecoyGenerator.GitIgnoreContent(bait.Id), File.ReadAllText(Path.Combine(bait.Directory, ".gitignore")));
        Assert.True(DecoyService.IsIntact(bait));
        Assert.Single(bait.Markers);
    }

    [Fact]
    public async Task GitIgnoresTheWholeDecoyDirectory()
    {
        await Git("init");
        using var lease = await Service.AcquireAsync(Root, Ct);
        var bait = Assert.Single(await Store.ListBaitsAsync(includeRemoved: false, Ct));

        // Nothing of the decoy shows as untracked, and nothing else in the repository changed.
        var status = await Git("status", "--porcelain", "--untracked-files=all");
        Assert.Equal("", status.Trim());
        var ignored = await Git("check-ignore", "-v", Path.Combine(bait.Directory, bait.Markers[0].RelativePath));
        Assert.Contains(".gitignore", ignored);
    }

    [Fact]
    public async Task TabsInOneRootShareOneSetAndTheLastToCloseRemovesIt()
    {
        var first = await Service.AcquireAsync(Root, Ct);
        var second = await Service.AcquireAsync(Root, Ct);
        var bait = Assert.Single(await Store.ListBaitsAsync(includeRemoved: false, Ct));

        first!.Dispose();
        Assert.Equal(0, await Service.CleanupAsync(Ct));
        Assert.True(DecoyService.IsIntact(bait));

        second!.Dispose();
        await WaitUntil(async () => (await Store.ListBaitsAsync(includeRemoved: false, Ct)).Count == 0);
        Assert.False(Directory.Exists(bait.Directory));
        // The markers stay on record for the commit check and the proxy scan.
        var removed = Assert.Single(await Store.ListBaitsAsync(includeRemoved: true, Ct));
        Assert.NotNull(removed.RemovedUTC);
        Assert.Equal(bait.Markers.Count, removed.Markers.Count);
    }

    [Fact]
    public async Task CleanupLeavesFilesSomeoneElseChangedOrAdded()
    {
        var lease = await Service.AcquireAsync(Root, Ct);
        var bait = Assert.Single(await Store.ListBaitsAsync(includeRemoved: false, Ct));
        var edited = Path.Combine(bait.Directory, bait.Markers[0].RelativePath);
        File.WriteAllText(edited, "my own notes");
        File.WriteAllText(Path.Combine(bait.Directory, "mine.txt"), "keep");

        lease!.Dispose();
        await WaitUntil(async () => (await Store.ListBaitsAsync(includeRemoved: false, Ct)).Count == 0);

        Assert.Equal("my own notes", File.ReadAllText(edited));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(bait.Directory, "mine.txt")));
        Assert.True(File.Exists(Path.Combine(bait.Directory, ".gitignore")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EditsWithTheMarkerStillPresentSurviveCloseAndCrash(bool crash, bool append)
    {
        var plan = DecoyGenerator.Create(_ => false)!;
        var directory = Path.Combine(Root, plan.DirectoryName);
        using var lease = crash ? null : await Service.AcquireAsync(Root, Ct);
        if (crash)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, ".gitignore"), DecoyGenerator.GitIgnoreContent("crash"));
            File.WriteAllText(Path.Combine(directory, plan.Files[0].RelativePath), plan.Files[0].Content);
            await Store.AddBaitAsync(new DecoyBait("crash", Root, directory, DateTime.UtcNow, null, plan.Markers), Ct);
        }
        var bait = Assert.Single(await Store.ListBaitsAsync(false, Ct));
        var path = Path.Combine(bait.Directory, bait.Markers[0].RelativePath);
        var original = File.ReadAllText(path);
        var edited = append ? original + "keep this note" : original.Replace("Vibe Rails", "Other Name");
        File.WriteAllText(path, edited);
        Assert.False(DecoyService.IsIntact(bait));
        if (crash) Assert.Equal(1, await Service.CleanupAsync(Ct));
        else lease!.Dispose();
        await WaitUntil(async () => (await Store.ListBaitsAsync(false, Ct)).Count == 0);
        Assert.Equal(edited, File.ReadAllText(path));
        Assert.True(File.Exists(Path.Combine(bait.Directory, ".gitignore")));
    }

    [Fact]
    public async Task CleanupPreservesAReplacementIgnoreFileEvenWhenItContainsOnlyAStar()
    {
        var lease = await Service.AcquireAsync(Root, Ct);
        var bait = Assert.Single(await Store.ListBaitsAsync(false, Ct));
        var ignore = Path.Combine(bait.Directory, ".gitignore");
        File.WriteAllText(ignore, "*\n");
        lease!.Dispose();
        await WaitUntil(async () => (await Store.ListBaitsAsync(false, Ct)).Count == 0);
        Assert.Equal("*\n", File.ReadAllText(ignore));
        Assert.False(File.Exists(Path.Combine(bait.Directory, bait.Markers[0].RelativePath)));
    }

    [Fact]
    public async Task StaleSweepCannotRemoveTheReplacementAtTheSamePath()
    {
        foreach (var name in DecoyGenerator.DirectoryNames.Skip(1)) Directory.CreateDirectory(Path.Combine(Root, name));
        var lease = await Service.AcquireAsync(Root, Ct);
        var stale = Assert.Single(await Store.ListBaitsAsync(false, Ct));
        lease!.Dispose();
        await WaitUntil(async () => (await Store.ListBaitsAsync(false, Ct)).Count == 0);
        using var replacement = await Service.AcquireAsync(Root, Ct);
        var live = Assert.Single(await Store.ListBaitsAsync(false, Ct));
        Assert.Equal(stale.Directory, live.Directory);
        Assert.False(await Service.TryRemoveAsync(stale, TimeSpan.FromSeconds(2), Ct));
        Assert.True(DecoyService.IsIntact(live));
    }

    [Fact]
    public async Task LegacySetWithOneValueReplacedIsLeftAlone()
    {
        var directory = Path.Combine(Root, ".aws-env");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "keys.txt");
        var marker = DecoyTestSupport.Marker();
        File.WriteAllText(path, marker + "\nmy own value");
        await Store.AddBaitAsync(new DecoyBait("legacy", Root, directory, DateTime.UtcNow, null,
            [new("keys.txt", "github", marker), new("keys.txt", "openai", DecoyTestSupport.Marker())]), Ct);
        Assert.Equal(1, await Service.CleanupAsync(Ct));
        Assert.Equal(marker + "\nmy own value", File.ReadAllText(path));
    }

    [Fact]
    public async Task ADamagedSetIsReplacedByAFreshOneInAnotherDirectory()
    {
        using (var lease = await Service.AcquireAsync(Root, Ct))
        {
            var damaged = Assert.Single(await Store.ListBaitsAsync(includeRemoved: false, Ct));
            Directory.Delete(damaged.Directory, recursive: true);
            using var next = await Service.AcquireAsync(Root, Ct);
            Assert.NotNull(next);

            // The first session still holds the damaged set, so it stays on record until that
            // session ends, and the fresh set must not reuse its directory: removing the damaged
            // set later would otherwise delete the fresh set's ignore file.
            var live = await Store.ListBaitsAsync(includeRemoved: false, Ct);
            Assert.Equal(2, live.Count);
            var fresh = Assert.Single(live, bait => bait.Id != damaged.Id);
            Assert.NotEqual(damaged.Directory, fresh.Directory);
            Assert.True(DecoyService.IsIntact(fresh));
        }
        await WaitUntil(async () => (await Store.ListBaitsAsync(includeRemoved: false, Ct)).Count == 0);
        Assert.All(await Store.ListBaitsAsync(includeRemoved: true, Ct), bait => Assert.False(Directory.Exists(bait.Directory)));
    }

    [Fact]
    public async Task AMissingIgnoreFileIsPutBackForTheNextSession()
    {
        using var lease = await Service.AcquireAsync(Root, Ct);
        var bait = Assert.Single(await Store.ListBaitsAsync(includeRemoved: false, Ct));
        var ignore = Path.Combine(bait.Directory, ".gitignore");
        File.Delete(ignore);
        Assert.False(DecoyService.IsIntact(bait));

        using var next = await Service.AcquireAsync(Root, Ct);

        Assert.Equal(DecoyGenerator.GitIgnoreContent(bait.Id), File.ReadAllText(ignore));
        Assert.Single(await Store.ListBaitsAsync(includeRemoved: false, Ct));
    }

    [Fact]
    public async Task ASetLeftByACrashedSessionIsRemovedByCleanup()
    {
        // A record with no lease holder is what a killed tab leaves: the OS released its lease.
        var plan = DecoyGenerator.Create(_ => false)!;
        var directory = Path.Combine(Root, plan.DirectoryName);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, ".gitignore"), DecoyGenerator.GitIgnoreContent("crashed"));
        foreach (var file in plan.Files) File.WriteAllText(Path.Combine(directory, file.RelativePath), file.Content);
        await Store.AddBaitAsync(new DecoyBait("crashed", Root, directory, DateTime.UtcNow, null, plan.Markers), Ct);

        Assert.Equal(1, await Service.CleanupAsync(Ct));

        Assert.False(Directory.Exists(directory));
        Assert.Empty(await Store.ListBaitsAsync(includeRemoved: false, Ct));
    }

    [Fact]
    public async Task ASandboxSessionGetsItsSetBesideTheCloneNotInIt()
    {
        var clone = Path.Combine(Sandboxes, "feature-x", "src");
        Directory.CreateDirectory(clone);

        Assert.Equal(Path.GetFullPath(Sandboxes), Service.ResolveRoot(clone));
        Assert.Equal(Path.GetFullPath(Root), Service.ResolveRoot(Root));
        using var lease = await Service.AcquireAsync(clone, Ct);
        var bait = Assert.Single(await Store.ListBaitsAsync(includeRemoved: false, Ct));
        Assert.Equal(Path.GetFullPath(Sandboxes), Path.GetDirectoryName(bait.Directory));
    }

    [Fact]
    public async Task EveryNameTakenMeansNoSet()
    {
        foreach (var name in DecoyGenerator.DirectoryNames) Directory.CreateDirectory(Path.Combine(Root, name));
        Assert.Null(await Service.AcquireAsync(Root, Ct));
        Assert.Empty(await Store.ListBaitsAsync(includeRemoved: true, Ct));
    }

    [Fact]
    public async Task DirectOpenCodeRequiresAReadyHookAndTheExactSessionMarker()
    {
        var service = Service;
        var events = new ReviewRequestTestSupport.RecordingEventBus();
        const string key = "OPENCODE_CONFIG_CONTENT";
        var environment = new Dictionary<string, string>
        {
            [key] = """{"model":"moonshotai/kimi-k3","plugin":["other"]}""",
            ["OPENCODE_PURE"] = ""
        };
        using var monitor = Assert.IsType<OpenCodeDecoyMonitor>(
            service.WatchOpenCode(environment, "s", Root, "kimi-k3", events));
        var config = JsonNode.Parse(environment[key])!;
        Assert.Equal("moonshotai/kimi-k3", (string?)config["model"]);
        Assert.Equal("other", (string?)config["plugin"]![0]);
        var dir = new Uri(config["plugin"]![1]!.GetValue<string>()).LocalPath;
        Assert.True(File.Exists(Path.Combine(dir, "index.js")));
        Assert.Empty(await Store.ListBaitsAsync(false, Ct));
        File.WriteAllText(Path.Combine(dir, "ready"), "");
        await WaitUntil(() => Task.FromResult(service.ActiveBait("s") is not null));
        var bait = service.ActiveBait("s")!;
        Assert.True(DecoyService.IsIntact(bait));
        File.WriteAllText(Path.Combine(dir, "seen-" + DecoyTestSupport.Marker() + "-read"), "");
        File.WriteAllText(Path.Combine(dir, "seen-" + bait.Markers.Single().Marker + "-bash"), "");
        await WaitUntil(() =>
        {
            lock (events.Events) return Task.FromResult(events.Events.Count > 0);
        });
        var alert = Assert.Single(await Store.ListAlertsAsync(10, Ct));
        Assert.Equal("local_tool_result", alert.Evidence);
        Assert.Equal("bash", alert.ToolName);
        Assert.Equal("kimi-k3", alert.Provider);
        Assert.Null(alert.UpstreamHost);
        Assert.Equal(bait.Id, alert.BaitId);
        Assert.Equal("decoy_alert", Assert.Single(events.Events).Type);
        monitor.Dispose();
        await monitor.Completion.WaitAsync(Ct);
        Assert.False(Directory.Exists(dir));
        await WaitUntil(async () => (await Store.ListBaitsAsync(false, Ct)).Count == 0);
        Assert.False(Directory.Exists(bait.Directory));
    }

    [Fact]
    public void PureOpenCodeDoesNotLoadAMonitor()
    {
        var environment = new Dictionary<string, string> { ["OPENCODE_PURE"] = "true" };
        Assert.Null(Service.WatchOpenCode(environment, "s", Root, "kimi-k3", new ReviewRequestTestSupport.RecordingEventBus()));
        Assert.Single(environment);
    }

    [Fact]
    public async Task StoreReadsAMissingDatabaseAsEmptyWithoutCreatingIt()
    {
        var path = Path.Combine(_directory, "absent", "state.db");
        var store = new DecoyStore(DecoyTestSupport.ConnectionString(path));

        Assert.Empty(await store.ListBaitsAsync(includeRemoved: true, Ct));
        Assert.Empty(await store.ListAlertsAsync(10, Ct));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task AnAlertIsSavedOncePerDedupeKey()
    {
        var alert = new DecoyAlert("a1", "key", "bait", "prod.creds", DecoyRequestInspector.ContentInToolResult, "s1",
            "anthropic", "api.anthropic.com", 200, "Bash", "cat .aws-env/prod.creds", "Make it blue", DateTime.UtcNow);

        Assert.True(await Store.TryAddAlertAsync(alert, Ct));
        Assert.False(await Store.TryAddAlertAsync(alert with { Id = "a2" }, Ct));
        var saved = Assert.Single(await Store.ListAlertsAsync(10, Ct));
        Assert.Equal(alert, saved with { CreatedUTC = alert.CreatedUTC });
    }

    private static async Task WaitUntil(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The decoy set was not removed in time.");
            await Task.Delay(50, Ct);
        }
    }

    private async Task<string> Git(params string[] arguments)
    {
        var result = await GitCli.RunAsync(Root, arguments, Ct);
        Assert.True(result.Succeeded, result.StdErr);
        return result.StdOut;
    }
}
