using Microsoft.Data.Sqlite;
using VibeRails.DB;
using VibeRails.Services.GitPreflight;
using VibeRails.Services.VCA.Hooks;
using Xunit;

namespace Tests.Services.Decoys;

/// <summary>
/// Git Guard refuses a commit whose staged content holds a decoy value (VIBE-399), including the
/// value of a decoy already removed, and says nothing at all when no decoy was ever recorded.
/// </summary>
public sealed class DecoyPreflightStepTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vb-decoy-guard-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public DecoyPreflightStepTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task AStagedDecoyValueBlocksTheCommitAndNamesWhereItCameFrom()
    {
        var store = DecoyTestSupport.Store(_directory);
        var marker = DecoyTestSupport.Marker();
        var bait = DecoyTestSupport.Bait(_directory, "prod.creds", marker);
        await store.AddBaitAsync(bait, Ct);
        // Removed decoys still count: the copied value outlived the file.
        await store.MarkRemovedAsync(bait.Id, DateTime.UtcNow, Ct);
        var output = new List<string>();

        var result = await new DecoyPreflightStep(store).ExecuteAsync(
            Context(output, File("config/settings.json", $"{{ \"key\": \"{marker}\" }}"), File("README.md", "nothing")), Ct);

        Assert.Equal(GitPreflightStepStatus.Blocked, result.Status);
        Assert.True(result.Blocking);
        var line = Assert.Single(output, item => item.StartsWith("BLOCKED:", StringComparison.Ordinal));
        Assert.Contains("config/settings.json", line);
        Assert.Contains(Path.Combine(bait.Directory, "prod.creds"), line);
    }

    [Fact]
    public async Task ACleanChangePasses()
    {
        var store = DecoyTestSupport.Store(_directory);
        await store.AddBaitAsync(DecoyTestSupport.Bait(_directory, "prod.creds", DecoyTestSupport.Marker()), Ct);
        var output = new List<string>();

        var result = await new DecoyPreflightStep(store).ExecuteAsync(Context(output, File("src/app.cs", "class App { }")), Ct);

        Assert.Equal(GitPreflightStepStatus.Passed, result.Status);
        Assert.Empty(output);
    }

    [Fact]
    public async Task AnUnavailableBlobIsReportedInsteadOfPassingSilently()
    {
        var store = DecoyTestSupport.Store(_directory);
        await store.AddBaitAsync(DecoyTestSupport.Bait(_directory, "prod.key", DecoyTestSupport.Marker()), Ct);
        var output = new List<string>();
        var result = await new DecoyPreflightStep(store).ExecuteAsync(Context(output, File("image.bin", null)), Ct);
        Assert.Equal(GitPreflightStepStatus.Warning, result.Status);
        Assert.Contains("image.bin", Assert.Single(output));
    }

    [Fact]
    public async Task WithNoDecoyRecordedTheStepIsSkippedQuietly()
    {
        var output = new List<string>();
        var absent = new VibeRails.Data.Sqlite.DecoyStore(DecoyTestSupport.ConnectionString(Path.Combine(_directory, "none", "state.db")));

        Assert.Equal(GitPreflightStepStatus.Skipped, (await new DecoyPreflightStep(absent).ExecuteAsync(Context(output, File("a.txt", "x")), Ct)).Status);
        Assert.Equal(GitPreflightStepStatus.Skipped, (await new DecoyPreflightStep(null).ExecuteAsync(Context(output, File("a.txt", "x")), Ct)).Status);
        Assert.Empty(output);
    }

    [Fact]
    public async Task ADeletedFileDoesNotCountButAForcedAddOfTheDecoyDoes()
    {
        var store = DecoyTestSupport.Store(_directory);
        var marker = DecoyTestSupport.Marker();
        await store.AddBaitAsync(DecoyTestSupport.Bait(_directory, "prod.creds", marker), Ct);
        var deleted = File("old.txt", null) with { ExistsInIndex = false, ChangeKind = GitStagedChangeKind.Deleted };

        Assert.Equal(GitPreflightStepStatus.Passed,
            (await new DecoyPreflightStep(store).ExecuteAsync(Context([], deleted), Ct)).Status);
        // git add -f .aws-env/prod.creds stages the decoy itself.
        Assert.Equal(GitPreflightStepStatus.Blocked,
            (await new DecoyPreflightStep(store).ExecuteAsync(Context([], File(".aws-env/prod.creds", "secret = " + marker)), Ct)).Status);
    }

    [Fact]
    public void ThePipelineChecksDecoysBeforeBeforeCommitAutomationsAndWithoutItKeepsThreeSteps()
    {
        IGitPreflightStep[] steps = [Step(VcaPreflightStep.Id), Step(MintLintPreflightStep.Id), Step(AutomatedWorkflowsPreflightStep.Id)];
        var withDecoys = new GitPreflightPipeline(new Snapshots(), new Snapshots(), [.. steps, new DecoyPreflightStep(null)]);
        var without = new GitPreflightPipeline(new Snapshots(), new Snapshots(), steps);

        Assert.Equal([VcaPreflightStep.Id, MintLintPreflightStep.Id, DecoyPreflightStep.Id, AutomatedWorkflowsPreflightStep.Id], StepIds(withDecoys));
        Assert.Equal([VcaPreflightStep.Id, MintLintPreflightStep.Id, AutomatedWorkflowsPreflightStep.Id], StepIds(without));
    }

    [Fact]
    public async Task BeforeCommitAutomationsDoNotStartWhenADecoyBlocks()
    {
        var output = new List<string>();
        var decoyBlocked = new GitPreflightStepResult(DecoyPreflightStep.Id, "Decoy credentials", GitPreflightStepStatus.Blocked,
            "blocked", [], 0, true);
        var context = Context(output, File("a.txt", "x")) with { CompletedSteps = [decoyBlocked] };

        var result = await new AutomatedWorkflowsPreflightStep().ExecuteAsync(context, Ct);

        Assert.Equal(GitPreflightStepStatus.Skipped, result.Status);
        Assert.Contains("decoy credential", result.Summary);
    }

    private static string[] StepIds(GitPreflightPipeline pipeline)
    {
        var field = typeof(GitPreflightPipeline).GetField("_steps", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return ((IReadOnlyList<IGitPreflightStep>)field.GetValue(pipeline)!).Select(step => step.StepId).ToArray();
    }

    private static IGitPreflightStep Step(string id)
    {
        var step = new Moq.Mock<IGitPreflightStep>();
        step.SetupGet(item => item.StepId).Returns(id);
        return step.Object;
    }

    private static GitStagedFileSnapshot File(string path, string? content) => new(
        path, Path.Combine(Directory.GetCurrentDirectory(), path), GitStagedChangeKind.Modified, true, false, 1, content);

    private static GitPreflightStepContext Context(List<string> output, params GitStagedFileSnapshot[] files) => new(
        "run",
        new GitPreflightRequest(Directory.GetCurrentDirectory(), new VcaHookInvocation(
            VcaHookKind.PreCommit, null, Directory.GetCurrentDirectory(), DemoUi: false, DemoDuration: TimeSpan.Zero,
            PromptForAcknowledgment: false)),
        new GitStagedSnapshot(Directory.GetCurrentDirectory(), files, []),
        (message, _, _) =>
        {
            output.Add(message);
            return ValueTask.CompletedTask;
        });

    private sealed class Snapshots : IGitStagedSnapshotProvider, IGitWorkingTreeSnapshotProvider
    {
        public Task<GitStagedSnapshot> CaptureAsync(string workingDirectory, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<GitStagedSnapshot> CaptureWorkingTreeAsync(string workingDirectory, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<GitStagedSnapshot> CaptureUnpushedAsync(string workingDirectory, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
