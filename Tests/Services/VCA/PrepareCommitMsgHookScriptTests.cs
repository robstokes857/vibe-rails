using VibeRails.Services.Git;
using VibeRails.Services.GitPreflight;
using VibeRails.Services.VCA.Hooks;
using Xunit;

namespace Tests.Services.VCA;

/// <summary>
/// The real prepare-commit-msg script. Git runs it for every commit, including one made with its
/// skip-hooks flag, so it is where a commit whose checks were skipped is refused. An ordinary commit
/// must cost nothing here: the note pre-commit left is read and used up without starting a program.
/// The note is written by <see cref="PreCommitPassFile"/>, so the script and the writer are tested
/// against each other.
/// </summary>
public sealed class PrepareCommitMsgHookScriptTests : IDisposable
{
    private const string Script = "prepare-commit-msg-hook.sh";
    private const string Head = "0123456789abcdef0123456789abcdef01234567";
    private const string BaseTree = "1111111111111111111111111111111111111111";
    private const string StagedTree = "2222222222222222222222222222222222222222";

    private readonly HookScriptHarness _harness = new();

    public PrepareCommitMsgHookScriptTests() => Directory.CreateDirectory(GitDirectory);

    public void Dispose() => _harness.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string GitDirectory => Path.Combine(_harness.Directory, ".git");

    private string MessagePath => HookScriptHarness.ToShellPath(Path.Combine(GitDirectory, "COMMIT_EDITMSG"));

    [Fact]
    public async Task APassForStagedChangesIsUsedUpWithoutStartingAnything()
    {
        WritePass(GitDirectory, staged: true);

        await _harness.RunAsync(Script, [MessagePath, "message"], _harness.RecordingVb());

        Assert.Empty(await _harness.LaunchesAsync());
        Assert.Null(PreCommitPassFile.TryRead(GitDirectory));
    }

    [Fact]
    public async Task WithoutAPassVbDecidesAndIsToldWhereTheMessageCameFrom()
    {
        await _harness.RunAsync(Script, [MessagePath, "message"], _harness.RecordingVb());

        Assert.Equal(
            [$"vb --vca-hook prepare-commit-msg --commit-message {MessagePath} --commit-source message"],
            await _harness.LaunchesAsync());
    }

    [Fact]
    public async Task ACommitThatOpensTheEditorPassesNoSource()
    {
        await _harness.RunAsync(Script, [MessagePath], _harness.RecordingVb());

        Assert.Equal(
            [$"vb --vca-hook prepare-commit-msg --commit-message {MessagePath}"],
            await _harness.LaunchesAsync());
    }

    [Fact]
    public async Task APassForNothingStagedIsLeftForVbToJudge()
    {
        // Git runs pre-commit and then stops for a commit with nothing to commit, so this kind of
        // pass must not cover changes staged afterwards. Only vb can compare the trees.
        WritePass(GitDirectory, staged: false);

        await _harness.RunAsync(Script, [MessagePath, "message"], _harness.RecordingVb());

        Assert.Single(await _harness.LaunchesAsync());
        Assert.Equal(PreCommitPassKind.Empty, PreCommitPassFile.TryRead(GitDirectory)?.Kind);
    }

    [Theory]
    [InlineData(3, 1)]   // vb refused the commit
    [InlineData(0, 0)]
    [InlineData(1, 0)]   // an older vb that ran this as a pre-commit check
    [InlineData(82, 0)]  // a vb that crashed
    [InlineData(127, 0)] // a vb that could not be started
    public async Task OnlyVbsRefusalStopsTheCommit(int vbExitCode, int hookExitCode)
    {
        var vb = $"#!/bin/sh\necho \"vb $*\" >> '{HookScriptHarness.ToShellPath(_harness.LogPath)}'\nexit {vbExitCode}\n";

        await _harness.RunAsync(Script, [MessagePath, "message"], vb, expectedExitCode: hookExitCode);

        Assert.Single(await _harness.LaunchesAsync());
    }

    [Theory]
    [InlineData("merge", null)]
    [InlineData("squash", null)]
    [InlineData("message", "MERGE_MSG")]     // a rebase, cherry-pick or revert writes it before committing
    [InlineData("message", "rebase-merge/")]
    [InlineData("message", "rebase-apply/")]
    public async Task ReplayingOrMergingCommitsStartsNothing(string source, string? state)
    {
        if (state is not null && state.EndsWith('/'))
            Directory.CreateDirectory(Path.Combine(GitDirectory, state.TrimEnd('/')));
        else if (state is not null)
            await File.WriteAllTextAsync(Path.Combine(GitDirectory, state), "Picked commit\n", Ct);

        await _harness.RunAsync(Script, [MessagePath, source], _harness.RecordingVb());

        Assert.Empty(await _harness.LaunchesAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AToolPreparingAMessageOutsideACommitStartsNothingAndKeepsTheNote(bool commitUnderWay)
    {
        // Git GUI runs this hook on PREPARE_COMMIT_MSG when it opens, with no pre-commit check before
        // it, and quits if the hook fails. That run is not a commit: the vb that would refuse is never
        // asked, and the note of a commit that is under way stays for that commit.
        if (commitUnderWay) WritePass(GitDirectory, staged: true);
        var prepared = HookScriptHarness.ToShellPath(Path.Combine(GitDirectory, "PREPARE_COMMIT_MSG"));
        var vb = $"#!/bin/sh\necho \"vb $*\" >> '{HookScriptHarness.ToShellPath(_harness.LogPath)}'\nexit 3\n";

        await _harness.RunAsync(Script, [prepared], vb);

        PreCommitPassKind? expectedNote = commitUnderWay ? PreCommitPassKind.Staged : null;
        Assert.Empty(await _harness.LaunchesAsync());
        Assert.Equal(expectedNote, PreCommitPassFile.TryRead(GitDirectory)?.Kind);
    }

    [Fact]
    public async Task TheNoteIsReadFromTheGitDirectoryGitExports()
    {
        // A linked worktree's git directory is not ./.git, and Git exports it to the hook.
        var worktreeGitDirectory = Path.Combine(_harness.Directory, "worktrees", "feature");
        Directory.CreateDirectory(worktreeGitDirectory);
        WritePass(worktreeGitDirectory, staged: true);

        await _harness.RunAsync(Script, [MessagePath, "message"], _harness.RecordingVb(), gitDirectory: worktreeGitDirectory);

        Assert.Empty(await _harness.LaunchesAsync());
        Assert.Null(PreCommitPassFile.TryRead(worktreeGitDirectory));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChainedHookRunsOnlyForACommitThatIsNotRefused(bool refused)
    {
        var log = HookScriptHarness.ToShellPath(_harness.LogPath);
        var chained = await _harness.WriteScriptAsync(Path.Combine(_harness.Directory, "chained-hook"),
            $"#!/bin/sh\necho \"chained $*\" >> '{log}'\nexit 0\n");
        var vb = $"#!/bin/sh\necho \"vb\" >> '{log}'\nexit {(refused ? 3 : 0)}\n";

        await _harness.RunAsync(Script, [MessagePath, "message"], vb, chained, expectedExitCode: refused ? 1 : 0);

        string[] expected = refused ? ["vb"] : ["vb", $"chained {MessagePath} message"];
        Assert.Equal(expected, await _harness.LaunchesAsync());
    }

    [Fact]
    public async Task AChainedPreCommitHookThatFailsTakesTheNoteAway()
    {
        // vb passed and left its note, then another tool's pre-commit hook stopped the commit. The
        // note must not survive to let the next commit through with its checks skipped.
        var log = HookScriptHarness.ToShellPath(_harness.LogPath);
        var chained = await _harness.WriteScriptAsync(Path.Combine(_harness.Directory, "chained-hook"),
            $"#!/bin/sh\necho chained >> '{log}'\nexit 5\n");
        var passAsWindowsPath = PreCommitPassFile.PathFor(GitDirectory);
        var vb = $"#!/bin/sh\nprintf 'v1 staged {Head} {StagedTree} 0\\n' > '{HookScriptHarness.ToShellPath(passAsWindowsPath)}'\nexit 0\n";

        await _harness.RunAsync("pre-commit-hook.sh", [], vb, chained, expectedExitCode: 5);

        Assert.Contains("chained", await _harness.LaunchesAsync());
        Assert.True(File.Exists(passAsWindowsPath));
        Assert.Null(PreCommitPassFile.TryRead(GitDirectory));
    }

    [Fact]
    public async Task GitStillRunsTheHookForACommitMadeWithItsSkipHooksFlag()
    {
        // The whole feature rests on this: the flag skips pre-commit and commit-msg, and nothing else.
        // A real repository and the real script; pre-commit and vb are stubs. The stub pre-commit
        // leaves the note a passing check leaves, and the stub vb refuses, as vb does without one.
        var repository = Path.Combine(_harness.Directory, "repo");
        Directory.CreateDirectory(repository);
        await GitAsync(repository, "init", "-q");
        await GitAsync(repository, "config", "user.email", "test@example.invalid");
        await GitAsync(repository, "config", "user.name", "Test");
        await GitAsync(repository, "config", "commit.gpgsign", "false");
        await GitAsync(repository, "config", "core.hooksPath", ".git/hooks");
        var hooks = Path.Combine(repository, ".git", "hooks");
        Directory.CreateDirectory(hooks);
        foreach (var sample in Directory.EnumerateFiles(hooks)) File.Delete(sample);
        var log = HookScriptHarness.ToShellPath(_harness.LogPath);
        var prepared = await _harness.MaterializeAsync(Script,
            $"#!/bin/sh\necho \"vb $1 $2\" >> '{log}'\necho 'refused by the stub' >&2\nexit 3\n");
        await _harness.WriteScriptAsync(Path.Combine(hooks, "prepare-commit-msg"), await File.ReadAllTextAsync(prepared, Ct));
        await _harness.WriteScriptAsync(Path.Combine(hooks, "pre-commit"),
            $"#!/bin/sh\necho pre-commit >> '{log}'\nprintf 'v1 staged {Head} {StagedTree} 0\\n' > .git/{PreCommitPassFile.FileName}\n");
        await File.WriteAllTextAsync(Path.Combine(repository, "app.txt"), "one\n", Ct);
        await GitAsync(repository, "add", "app.txt");

        // An ordinary commit: pre-commit ran, so its note lets the commit through and vb never starts.
        await GitAsync(repository, "commit", "-q", "-m", "Checked commit");
        Assert.Equal(["pre-commit"], await _harness.LaunchesAsync());
        var checkedCommit = await GitOutputAsync(repository, "rev-parse", "HEAD");

        // The amend from the incident: the trailer the hook removed, put back with the checks skipped.
        var amend = await GitCli.RunAsync(repository,
            ["commit", "--amend", "--no-verify", "-q", "-m", "Checked commit\n\nCo-Authored-By: Agent <agent@example.invalid>"], Ct);

        Assert.False(amend.Succeeded, amend.StdOut + amend.StdErr);
        Assert.Contains("refused by the stub", amend.StdErr);
        Assert.Equal(checkedCommit, await GitOutputAsync(repository, "rev-parse", "HEAD"));
        Assert.Equal("Checked commit", await GitOutputAsync(repository, "log", "-1", "--format=%B"));
        Assert.Equal(["pre-commit", "vb --vca-hook prepare-commit-msg"], await _harness.LaunchesAsync());
    }

    private static void WritePass(string gitDirectory, bool staged) =>
        PreCommitPassFile.Write(
            gitDirectory,
            new GitStagedSnapshotIdentity(Head, BaseTree, staged ? StagedTree : BaseTree),
            DateTimeOffset.UtcNow);

    private static async Task GitAsync(string repository, params string[] args)
    {
        var result = await GitCli.RunAsync(repository, args, Ct);
        Assert.True(result.Succeeded, $"git {string.Join(' ', args)}: {result.StdOut}{result.StdErr}");
    }

    private static async Task<string> GitOutputAsync(string repository, params string[] args)
    {
        var result = await GitCli.RunAsync(repository, args, Ct);
        Assert.True(result.Succeeded, $"git {string.Join(' ', args)}: {result.StdErr}");
        return result.StdOut.Trim();
    }
}
