using Microsoft.Extensions.Logging.Abstractions;
using Serilog;
using VibeRails.Services.Git;

namespace VibeRails.Services.VCA.Hooks;

/// <summary>
/// What <c>vb --vca-hook prepare-commit-msg</c> does: refuses a plain commit or amend whose pre-commit
/// check did not run.
/// </summary>
/// <remarks>
/// <para>
/// Git's skip-hooks flag (<c>git commit --no-verify</c>, <c>-n</c>, a Git client's "skip hooks" box)
/// skips pre-commit and commit-msg, which is where Git Guard checks a commit and removes co-author
/// trailers. Git still runs prepare-commit-msg, and a failure there stops the commit. A commit that
/// reaches this hook without the note a passing pre-commit check leaves (<see cref="PreCommitPassFile"/>)
/// had its checks skipped.
/// </para>
/// <para>
/// It only ever blocks on that one finding. Git runs this hook without pre-commit while it replays or
/// merges commits (rebase, cherry-pick, revert, merge, a squash), so those are left alone, as they were
/// before this hook existed. An error, an unreadable repository, or a pre-commit hook that is missing,
/// disabled or starts another VibeRails lets the commit through: when the note cannot be expected, its
/// absence proves nothing, and a false block here would leave a person no flag to get past it.
/// </para>
/// <para>
/// It is not a security boundary. A process that edits the hooks, sets <c>core.hooksPath</c> or builds
/// a commit from plumbing commands skips this hook as well. It stops the flag an agent reaches for.
/// </para>
/// </remarks>
public sealed class SkippedChecksGate
{
    /// <summary>Runs git in a repository and returns its trimmed output, or null when it failed.</summary>
    internal delegate Task<string?> GitQuery(string repository, IReadOnlyList<string> arguments, CancellationToken cancellationToken);

    private readonly GitQuery _git;
    private readonly Func<string, CancellationToken, Task<bool>> _preCommitLeavesNotes;
    private readonly Func<DateTimeOffset> _clock;

    public SkippedChecksGate()
        : this(RunGitAsync, PreCommitLeavesNotesAsync, () => DateTimeOffset.UtcNow)
    {
    }

    internal SkippedChecksGate(
        GitQuery git,
        Func<string, CancellationToken, Task<bool>> preCommitLeavesNotes,
        Func<DateTimeOffset> clock)
    {
        _git = git;
        _preCommitLeavesNotes = preCommitLeavesNotes;
        _clock = clock;
    }

    /// <summary>
    /// The exit code that refuses the commit. The hook script stops a commit on this code and no other,
    /// so a vb that crashes, or an older one that does not know this hook, never blocks a commit here.
    /// </summary>
    internal const int RefusedExitCode = 3;

    /// <summary>Returns the hook's exit code: <see cref="RefusedExitCode"/> or 0, which lets Git continue.</summary>
    public async Task<int> RunAsync(VcaHookInvocation invocation, TextWriter error, CancellationToken cancellationToken)
    {
        try
        {
            return await DecideAsync(invocation, error, cancellationToken) ? 0 : RefusedExitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[GitGuard] The skipped-checks gate could not decide; the commit continues");
            return 0;
        }
    }

    private async Task<bool> DecideAsync(VcaHookInvocation invocation, TextWriter error, CancellationToken cancellationToken)
    {
        if (IsMergeSource(invocation.CommitSource) || !IsCommitMessageFile(invocation.CommitMessagePath))
            return true;

        var repository = invocation.WorkingDirectory ?? Directory.GetCurrentDirectory();
        var gitDirectory = await _git(repository, ["rev-parse", "--absolute-git-dir"], cancellationToken);
        if (string.IsNullOrWhiteSpace(gitDirectory))
            return true;
        gitDirectory = Path.GetFullPath(gitDirectory);
        if (IsReplayOrMerge(gitDirectory))
            return true;

        if (PreCommitPassFile.TryRead(gitDirectory) is { } pass
            && await CoversThisCommitAsync(pass, repository, cancellationToken))
        {
            PreCommitPassFile.Clear(gitDirectory);
            return true;
        }

        if (!await _preCommitLeavesNotes(repository, cancellationToken))
        {
            await error.WriteLineAsync(
                "VibeRails Git Guard did not check this commit: this repository's pre-commit hook is missing "
                + "or out of date. Open VibeRails and repair Git Guard on the Rules page.");
            return true;
        }

        PreCommitPassFile.Clear(gitDirectory);
        foreach (var line in BlockedGuidance)
            await error.WriteLineAsync(line);
        return false;
    }

    /// <summary>
    /// What the person or agent who skipped the checks reads. It names the flag as the thing that is not
    /// allowed and never as a way out (<c>HookScriptGuidanceTests</c>).
    /// </summary>
    internal static readonly IReadOnlyList<string> BlockedGuidance =
    [
        "VibeRails Git Guard stopped this commit: its pre-commit and commit-message checks did not run.",
        "Git was told to skip them (--no-verify, -n, a Git client's \"skip hooks\" option). The owner of this repository does not allow that.",
        "Commit again without that option. When a rule blocks a deliberate change, a person can sign an exception; an agent asks with request_stop_bypass.",
        "Git Guard removes Co-authored-by and Claude-Session trailers on purpose. Leave them off."
    ];

    private async Task<bool> CoversThisCommitAsync(PreCommitPass pass, string repository, CancellationToken cancellationToken)
    {
        if (!PreCommitPassFile.IsFresh(pass.WrittenUtc, _clock()))
            return false;

        // A repository without commits has no HEAD to resolve; the note says "none" for it.
        var head = await _git(repository, ["rev-parse", "--quiet", "--verify", "HEAD^{commit}"], cancellationToken);
        if (!string.Equals(pass.HeadCommit ?? string.Empty, head ?? string.Empty, StringComparison.Ordinal))
            return false;

        if (pass.Kind == PreCommitPassKind.Staged)
            return true;

        // Nothing was staged when pre-commit passed. Git runs pre-commit and then stops for a commit
        // with nothing to commit, so that note must not cover changes staged afterwards. The tree is
        // not compared for staged changes: a chained pre-commit hook may restage what it reformats.
        var tree = await _git(repository, ["write-tree"], cancellationToken);
        return string.Equals(pass.StagedTree, tree, StringComparison.Ordinal);
    }

    private static bool IsMergeSource(string? source) =>
        string.Equals(source, "merge", StringComparison.OrdinalIgnoreCase)
        || string.Equals(source, "squash", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the message file is the one Git prepares for a commit. Git hands this hook
    /// <c>COMMIT_EDITMSG</c> when it commits. Another file is a tool preparing a message outside a
    /// commit, with no pre-commit check before it: Git GUI runs the hook on <c>PREPARE_COMMIT_MSG</c>
    /// when it opens and quits if the hook fails. A run that names no file is judged as a commit. The
    /// hook script tests the name first, so such a run does not start vb.
    /// </summary>
    internal static bool IsCommitMessageFile(string? path) =>
        string.IsNullOrWhiteSpace(path)
        || string.Equals(Path.GetFileName(path.Trim()), "COMMIT_EDITMSG", StringComparison.Ordinal);

    /// <summary>
    /// Whether Git is replaying or merging commits here. A rebase, cherry-pick, revert or merge writes
    /// <c>MERGE_MSG</c> before it commits; the rest are the states those commands leave while stopped.
    /// The hook script tests the same names first, so a rebase does not start vb once for every pick.
    /// </summary>
    internal static bool IsReplayOrMerge(string gitDirectory) =>
        File.Exists(Path.Combine(gitDirectory, "MERGE_MSG"))
        || File.Exists(Path.Combine(gitDirectory, "MERGE_HEAD"))
        || File.Exists(Path.Combine(gitDirectory, "CHERRY_PICK_HEAD"))
        || File.Exists(Path.Combine(gitDirectory, "REVERT_HEAD"))
        || Directory.Exists(Path.Combine(gitDirectory, "rebase-merge"))
        || Directory.Exists(Path.Combine(gitDirectory, "rebase-apply"))
        || Directory.Exists(Path.Combine(gitDirectory, "sequencer"));

    private static async Task<string?> RunGitAsync(string repository, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await GitCli.RunAsync(repository, arguments, cancellationToken, maxOutputChars: 4096);
        var output = result.StdOut.Trim();
        return result.Succeeded && output.Length > 0 ? output : null;
    }

    /// <summary>
    /// Whether this repository's pre-commit hook starts the same VibeRails as the hook running now. Only
    /// then would a pre-commit check have left a note.
    /// </summary>
    private static Task<bool> PreCommitLeavesNotesAsync(string repository, CancellationToken cancellationToken) =>
        new HookInstallationService(NullLogger<HookInstallationService>.Instance)
            .PreCommitStartsTheSameVibeRailsAsync(repository, cancellationToken);
}
