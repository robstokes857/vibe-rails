using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VibeRails.Launches;
using VibeRails.Services;
using VibeRails.Services.Board;
using VibeRails.Services.Git;
using VibeRails.Services.GitPreflight;
using VibeRails.Services.Jobs;
using VibeRails.Services.Launches;
using VibeRails.Services.VCA.Hooks;
using Xunit;

namespace Tests.Services.VCA;

/// <summary>
/// A commit made with Git's skip-hooks flag never reaches pre-commit or commit-msg, where Git Guard
/// checks it and removes co-author trailers. Git still runs prepare-commit-msg, so that is where such a
/// commit is refused: a passing pre-commit check leaves a note, and a plain commit or amend without one
/// had its checks skipped. These tests run the gate and the real hook host against a throwaway
/// repository. Nothing here may refuse a commit whose checks ran, or one Git replays or merges.
/// </summary>
public sealed class SkippedChecksGateTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skipped-checks-" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string GitDirectory => Path.Combine(_root, ".git");

    private string PassPath => PreCommitPassFile.PathFor(GitDirectory);

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        await GitAsync("init", "-q");
        await GitAsync("config", "user.email", "test@example.invalid");
        await GitAsync("config", "user.name", "Test");
        await GitAsync("config", "commit.gpgsign", "false");
        await GitAsync("config", "core.hooksPath", ".git/hooks");
        await File.WriteAllTextAsync(Path.Combine(_root, "vc.rules.md"),
            "# Agent Instructions\n## Vibe Rails Rules\n- Log all file changes (STOP)\n\n## Files\n- vc.rules.md\n- app.cs\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(_root, "app.cs"), "class App { }\n", Ct);
        await GitAsync("add", ".");
        await GitAsync("commit", "-q", "-m", "initial");
        await File.WriteAllTextAsync(Path.Combine(_root, "app.cs"), "class App { int Version = 2; }\n", Ct);
        await GitAsync("add", "app.cs");
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ACommitWhoseChecksWereSkippedIsRefusedAndToldWhy()
    {
        var (code, error) = await GateAsync();

        Assert.Equal(SkippedChecksGate.RefusedExitCode, code);
        Assert.Contains("pre-commit and commit-message checks did not run", error);
        Assert.Contains("--no-verify", error);
        Assert.Contains("request_stop_bypass", error);
        Assert.Contains("Co-authored-by", error);
    }

    [Theory]
    [InlineData(".git/COMMIT_EDITMSG", true)]
    [InlineData(".git/worktrees/feature/COMMIT_EDITMSG", true)]
    [InlineData(".git/PREPARE_COMMIT_MSG", false)] // Git GUI when it opens: no commit, no pre-commit check
    public async Task OnlyTheMessageFileGitPreparesForACommitIsJudged(string messageFile, bool refused)
    {
        var (code, error) = await GateAsync(source: null, messageFile: messageFile);

        Assert.Equal(refused ? SkippedChecksGate.RefusedExitCode : 0, code);
        if (!refused) Assert.Empty(error);
    }

    [Fact]
    public async Task APassingPreCommitCheckLetsItsCommitThroughOnce()
    {
        Assert.Equal(0, await PreCommitHookAsync());
        Assert.Equal(PreCommitPassKind.Staged, PreCommitPassFile.TryRead(GitDirectory)?.Kind);

        Assert.Equal(0, (await GateAsync()).Code);

        // The note is used up, so the same staged changes cannot be committed again with the checks skipped.
        Assert.False(File.Exists(PassPath));
        Assert.Equal(SkippedChecksGate.RefusedExitCode, (await GateAsync()).Code);
    }

    [Fact]
    public async Task APreCommitCheckThatBlocksTakesAnOlderNoteAway()
    {
        Assert.Equal(0, await PreCommitHookAsync());
        await File.WriteAllTextAsync(Path.Combine(_root, "undocumented.cs"), "class Undocumented { }\n", Ct);
        await GitAsync("add", "undocumented.cs");

        Assert.Equal(1, await PreCommitHookAsync());

        Assert.False(File.Exists(PassPath));
        Assert.Equal(SkippedChecksGate.RefusedExitCode, (await GateAsync()).Code);
    }

    [Fact]
    public async Task OnlyTheInstalledPreCommitHookLeavesANote()
    {
        // The Rules page's check and a hook run by hand pass no --enqueue-automations.
        Assert.Equal(0, await HostAsync("--vca-hook", "pre-commit", "--workdir", _root));

        Assert.False(File.Exists(PassPath));
    }

    [Fact]
    public async Task APassForNothingStagedCoversAMessageOnlyAmendButNotChangesStagedLater()
    {
        await GitAsync("commit", "-q", "-m", "second");
        Assert.Equal(0, await PreCommitHookAsync());
        Assert.Equal(PreCommitPassKind.Empty, PreCommitPassFile.TryRead(GitDirectory)?.Kind);
        Assert.Equal(0, (await GateAsync()).Code);

        // Git runs pre-commit and then stops for a commit with nothing to commit. That pass must not
        // let the next commit through with its checks skipped.
        Assert.Equal(0, await PreCommitHookAsync());
        await File.WriteAllTextAsync(Path.Combine(_root, "app.cs"), "class App { int Version = 3; }\n", Ct);
        await GitAsync("add", "app.cs");

        Assert.Equal(SkippedChecksGate.RefusedExitCode, (await GateAsync()).Code);
    }

    [Fact]
    public async Task ANoteFromAnotherCommitIsNotAccepted()
    {
        var identity = await IdentityAsync();
        PreCommitPassFile.Write(GitDirectory, identity with { BaseCommit = new string('a', 40) }, _now);

        Assert.Equal(SkippedChecksGate.RefusedExitCode, (await GateAsync()).Code);
    }

    [Fact]
    public async Task AnOldNoteIsNotAccepted()
    {
        PreCommitPassFile.Write(GitDirectory, await IdentityAsync(), _now);
        _now += PreCommitPassFile.MaximumAge + TimeSpan.FromSeconds(1);

        Assert.Equal(SkippedChecksGate.RefusedExitCode, (await GateAsync()).Code);
    }

    [Fact]
    public async Task ACommitInARepositoryWithoutCommitsIsCoveredByItsNote()
    {
        var fresh = Path.Combine(_root, "fresh");
        Directory.CreateDirectory(fresh);
        Assert.True((await GitCli.RunAsync(fresh, ["init", "-q"], Ct)).Succeeded);
        var freshGitDirectory = Path.Combine(fresh, ".git");
        PreCommitPassFile.Write(freshGitDirectory, new GitStagedSnapshotIdentity(null, new string('1', 40), new string('2', 40)), _now);

        Assert.Equal(0, (await GateAsync(repository: fresh)).Code);
        Assert.Equal(SkippedChecksGate.RefusedExitCode, (await GateAsync(repository: fresh)).Code);
    }

    [Theory]
    [InlineData("merge", null)]
    [InlineData("squash", null)]
    [InlineData("message", "MERGE_MSG")]
    [InlineData("message", "MERGE_HEAD")]
    [InlineData("message", "CHERRY_PICK_HEAD")]
    [InlineData("message", "REVERT_HEAD")]
    [InlineData("message", "rebase-merge/")]
    [InlineData("message", "rebase-apply/")]
    [InlineData("message", "sequencer/")]
    public async Task ACommitGitReplaysOrMergesIsLeftAlone(string source, string? state)
    {
        // Git runs prepare-commit-msg without pre-commit for these, so there is never a note.
        if (state is not null && state.EndsWith('/'))
            Directory.CreateDirectory(Path.Combine(GitDirectory, state.TrimEnd('/')));
        else if (state is not null)
            await File.WriteAllTextAsync(Path.Combine(GitDirectory, state), "state\n", Ct);

        var (code, error) = await GateAsync(source: source);

        Assert.Equal(0, code);
        Assert.Empty(error);
    }

    [Fact]
    public async Task GitShowsOneOfThoseStatesWheneverItCommitsWithoutPreCommit()
    {
        // What the exemption above rests on, checked against Git itself: a stand-in hook records what
        // each commit shows it. A rebase, cherry-pick, revert and merge each show a state the gate
        // leaves alone; a plain commit made with the checks skipped shows none.
        await GitAsync("commit", "-q", "-m", "second");
        await GitAsync("branch", "main-line");
        await GitAsync("checkout", "-q", "-b", "side", "HEAD~1");
        await File.WriteAllTextAsync(Path.Combine(_root, "side.cs"), "class Side { }\n", Ct);
        await GitAsync("add", "side.cs");
        await GitAsync("commit", "-q", "-m", "side work");
        var states = Path.Combine(_root, ".git", "seen-states");
        var hook = Path.Combine(GitDirectory, "hooks", "prepare-commit-msg");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        await File.WriteAllTextAsync(hook,
            "#!/bin/sh\n"
            + "for state in MERGE_MSG MERGE_HEAD CHERRY_PICK_HEAD REVERT_HEAD rebase-merge rebase-apply sequencer; do\n"
            + "  [ -e \".git/$state\" ] && printf '%s ' \"$state\" >> .git/seen-states\n"
            + "done\n"
            + "echo \"source=${2:-none}\" >> .git/seen-states\n", Ct);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        await GitAsync("rebase", "-q", "main-line");
        await GitAsync("checkout", "-q", "main-line");
        await GitAsync("cherry-pick", "side");
        await GitAsync("revert", "--no-edit", "HEAD");
        await GitAsync("checkout", "-q", "-b", "other", "HEAD~2");
        await File.WriteAllTextAsync(Path.Combine(_root, "other.cs"), "class Other { }\n", Ct);
        await GitAsync("add", "other.cs");
        await GitAsync("commit", "-q", "--no-verify", "-m", "other work");
        await GitAsync("merge", "-q", "--no-ff", "-m", "merge side", "side");

        var seen = await File.ReadAllLinesAsync(states, Ct);
        // Every commit Git made by itself showed a state the gate leaves alone, or the merge source.
        // The one plain commit, made with the checks skipped, showed neither.
        Assert.Equal(5, seen.Length);
        Assert.Equal("source=message", seen[3]);
        foreach (var line in seen.Where((_, index) => index != 3))
            Assert.True(line.Contains("MERGE_MSG", StringComparison.Ordinal) || line.EndsWith("source=merge", StringComparison.Ordinal), line);
    }

    [Fact]
    public async Task WithoutAPreCommitHookThatLeavesNotesNothingIsRefused()
    {
        var (code, error) = await GateAsync(preCommitLeavesNotes: false);

        Assert.Equal(0, code);
        Assert.Contains("repair Git Guard", error);
    }

    [Fact]
    public async Task OutsideARepositoryNothingIsRefused()
    {
        var elsewhere = Path.Combine(Path.GetTempPath(), "skipped-checks-none-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(elsewhere);
        try
        {
            var (code, error) = await GateAsync(repository: elsewhere);

            Assert.Equal(0, code);
            Assert.Empty(error);
        }
        finally
        {
            Directory.Delete(elsewhere, recursive: true);
        }
    }

    [Fact]
    public async Task AGateThatCannotDecideLetsTheCommitThrough()
    {
        var gate = new SkippedChecksGate(
            (_, _, _) => throw new InvalidOperationException("git is unavailable"),
            (_, _) => Task.FromResult(true),
            () => _now);
        using var error = new StringWriter();

        Assert.Equal(0, await gate.RunAsync(Invocation("message", _root), error, Ct));
    }

    [Fact]
    public async Task TheHookHostRefusesOnlyWhileThePreCommitHookStartsTheSameVibeRails()
    {
        // The real installer, the real scripts and the real host: with all four hooks installed, a
        // commit that arrives without a note is refused with the code the script stops on.
        var scripts = Path.Combine(RepositoryRoot(), "VibeRails", "scripts");
        var hooks = new HookInstallationService(NullLogger<HookInstallationService>.Instance, scripts);
        var installed = await hooks.InstallHooksAsync(_root, Ct);
        Assert.True(installed.Success, installed.ErrorMessage + " " + installed.Details);
        Assert.True((await hooks.GetStatusAsync(_root, Ct)).PrepareCommitMessage.IsCurrent);
        Assert.True(await hooks.PreCommitStartsTheSameVibeRailsAsync(_root, Ct));
        using var error = new StringWriter();
        string[] args = ["--vca-hook", "prepare-commit-msg", "--workdir", _root, "--commit-source", "message"];

        Assert.Equal(SkippedChecksGate.RefusedExitCode,
            await VcaHookProcessHost.RunCoreAsync(args, null, TextWriter.Null, error, TextReader.Null, Ct));
        Assert.Contains("did not run", error.ToString());

        // Without the pre-commit hook nothing could have left a note, so its absence proves nothing.
        File.Delete(Path.Combine(GitDirectory, "hooks", "pre-commit"));
        Assert.False(await hooks.PreCommitStartsTheSameVibeRailsAsync(_root, Ct));
        Assert.Equal(0, await VcaHookProcessHost.RunCoreAsync(args, null, TextWriter.Null, error, TextReader.Null, Ct));
    }

    [Fact]
    public void TheParserReadsTheHookAndItsSource()
    {
        var withSource = Invocation("message", _root);
        var withoutSource = new VcaHookCommandParser().Parse(["--vca-hook", "prepare-commit-msg", "--commit-message", "m"]);

        Assert.Equal(VcaHookKind.PrepareCommitMessage, withSource.Kind);
        Assert.Equal("message", withSource.CommitSource);
        Assert.Equal(VcaHookKind.PrepareCommitMessage, withoutSource.Kind);
        Assert.Null(withoutSource.CommitSource);
    }

    [Theory]
    [InlineData("")]
    [InlineData("v1 staged")]
    [InlineData("v2 staged none 2222 0")]
    [InlineData("v1 later none 2222 0")]
    [InlineData("v1 staged none 2222 soon")]
    public void ANoteThatIsNotInTheKnownFormatIsNoNote(string text) =>
        Assert.Null(PreCommitPassFile.Parse(text));

    private static VcaHookInvocation Invocation(string? source, string repository, string? messageFile = null)
    {
        List<string> args = ["--vca-hook", "prepare-commit-msg", "--workdir", repository];
        if (messageFile is not null) args.AddRange(["--commit-message", messageFile]);
        if (source is not null) args.AddRange(["--commit-source", source]);
        return new VcaHookCommandParser().Parse([.. args]);
    }

    private async Task<(int Code, string Error)> GateAsync(
        string? source = "message", string? repository = null, bool preCommitLeavesNotes = true,
        string? messageFile = null)
    {
        var gate = new SkippedChecksGate(
            async (directory, arguments, cancellationToken) =>
            {
                var result = await GitCli.RunAsync(directory, arguments, cancellationToken);
                var output = result.StdOut.Trim();
                return result.Succeeded && output.Length > 0 ? output : null;
            },
            (_, _) => Task.FromResult(preCommitLeavesNotes),
            () => _now);
        using var error = new StringWriter();
        var code = await gate.RunAsync(Invocation(source, repository ?? _root, messageFile), error, Ct);
        return (code, error.ToString());
    }

    /// <summary>The pre-commit check as the installed hook runs it.</summary>
    private Task<int> PreCommitHookAsync() =>
        HostAsync("--vca-hook", "pre-commit", "--enqueue-automations", "--workdir", _root);

    private async Task<int> HostAsync(params string[] args)
    {
        var launches = new Mock<ILaunchStore>();
        launches.Setup(x => x.ListBindingsAsync(It.IsAny<string?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<LaunchTriggerBinding>());
        using var output = new StringWriter();
        return await VcaHookProcessHost.RunCoreAsync(
            args,
            services =>
            {
                services.AddSingleton(new LaunchEventService(launches.Object, new(launches.Object, Mock.Of<IAutomationScriptService>())));
                services.AddSingleton(Mock.Of<IBoardStore>());
                services.AddSingleton(Mock.Of<VibeRails.DB.IJobStore>(MockBehavior.Strict));
                services.AddSingleton(Mock.Of<VibeRails.DB.IReviewRequestStore>(MockBehavior.Strict));
            },
            output,
            output,
            TextReader.Null,
            Ct);
    }

    private async Task<GitStagedSnapshotIdentity> IdentityAsync() => new(
        await GitOutputAsync("rev-parse", "HEAD"),
        await GitOutputAsync("rev-parse", "HEAD^{tree}"),
        await GitOutputAsync("write-tree"));

    private async Task GitAsync(params string[] args)
    {
        var result = await GitCli.RunAsync(_root, args, Ct);
        Assert.True(result.Succeeded, $"git {string.Join(' ', args)}: {result.StdOut}{result.StdErr}");
    }

    private async Task<string> GitOutputAsync(params string[] args)
    {
        var result = await GitCli.RunAsync(_root, args, Ct);
        Assert.True(result.Succeeded, $"git {string.Join(' ', args)}: {result.StdErr}");
        return result.StdOut.Trim();
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "VibeRails.slnx"))) return directory.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }
}
