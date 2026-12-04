namespace VibeRails.Services.VCA.Hooks;

public enum VcaHookKind
{
    PreCommit,
    CommitMessage,
    AcknowledgeCommitMessage,
    Preview,

    // Commit-message cleanup on its own, with no validation and no UI. Runs ahead of any chained
    // commit-msg hook so that hook sees the message Git will actually record.
    CleanCommitMessage,

    // The Git Guard signing popup: a person picks a signing key, types its password, and the
    // signature for the staged tree is appended to the commit message. Runs only in a popup console
    // window (--console-window-attached), never inline in a terminal an agent may be driving.
    SignCommitMessage,

    // The review-request approval popup (VB-50 slice D): a reviewer approves a request addressed
    // to them on viberails.ai by signing its tree, after this machine has rebuilt that tree from
    // the bundle. Same window family and the same rules as SignCommitMessage; the decision is
    // posted to viberails.ai instead of a commit message.
    SignReview,
    // Human approval of a captured STOP exception; no password is accepted in argv or MCP.
    SignStopBypass,

    // The hook Git still runs when it is told to skip hooks: refuses a plain commit or amend whose
    // pre-commit check did not run (SkippedChecksGate). No validation, no UI and no service graph.
    PrepareCommitMessage
}

public sealed record VcaHookInvocation(
    VcaHookKind Kind,
    string? CommitMessagePath,
    string? WorkingDirectory,
    bool DemoUi,
    TimeSpan DemoDuration,
    bool PromptForAcknowledgment,
    bool ShowConsoleWindow = false,
    bool ConsoleWindowAttached = false,
    // True when the snapshot being validated is the whole working tree (the Rules page
    // preview) rather than the staged index (the real commit hooks). Only affects how
    // results are worded — the validation logic is identical.
    bool WorkingTreeScope = false,
    // Set by the hook script once it has run the CleanCommitMessage pass itself, which it does only
    // when a chained hook has to see the cleaned message. Otherwise, and for hook scripts installed
    // before that pass existed, the commit-msg invocation cleans the message inline first (VIBE-327).
    bool CoAuthorsAlreadyCleaned = false,
    // Only the installed pre-commit/commit-msg hooks pass this. Manual validation and the Git Guard
    // console reuse the pre-commit pipeline, but must remain previews that do not start agents.
    bool EnqueueAutomatedJobs = false,
    // SignCommitMessage only: what to sign and what to show the person signing it.
    HumanSignaturePopupArguments? Signing = null,
    // SignReview only: the viberails.ai reference (rvw_…) of the request to approve. The popup
    // fetches the bundle itself; nothing about its content travels in argv.
    string? ReviewReference = null,
    string? BypassRequest = null,
    // PrepareCommitMessage only: where Git says the message came from (message, template, merge,
    // squash, commit), or null for a plain commit that opens the editor.
    string? CommitSource = null);

/// <summary>
/// Arguments of the signing popup. The tree is computed by the commit-msg hook that opens the popup;
/// the popup signs it as given, and the hook re-validates the message afterwards, so a wrong value
/// here produces a failed check rather than a wrong approval.
/// </summary>
public sealed record HumanSignaturePopupArguments(
    string? TreeId,
    string? BaseTree,
    IReadOnlyList<string> Approvers,
    IReadOnlyList<string> Requirements);

/// <summary>
/// What a person must sign to resolve a signature-rule violation: the staged tree, and for
/// <c>Signed Approval</c> the accepted signer emails (empty means any registered key).
/// </summary>
public sealed record HumanSignatureRequest(
    string TreeId,
    string? BaseTree,
    IReadOnlyList<string> Approvers,
    string? Subject = null);

public sealed record VcaHookDisplayInfo(
    string Title,
    string Subtitle,
    string Reason,
    IReadOnlyList<string> Files,
    string? RepositoryPath = null,
    TimeSpan? Timeout = null);

public enum VcaRuleFindingKind
{
    Warning,
    Deferred,
    AcknowledgmentRequired,
    Blocked
}

public sealed record VcaRuleFinding(
    VcaRuleFindingKind Kind,
    string Enforcement,
    string Rule,
    string Reason,
    string SourcePath,
    string Guidance,
    string? Acknowledgment = null,
    // Present when a person can resolve this finding by signing in the Git Guard popup.
    HumanSignatureRequest? SignatureRequest = null);

public sealed record VcaHookValidationSummary(
    bool HasError,
    bool HasStopViolation,
    bool HasCommitViolations,
    IReadOnlyList<string> RequiredAcknowledgments,
    int StagedFileCount = 0,
    int ApplicableRuleCount = 0,
    IReadOnlyList<VcaRuleFinding>? Findings = null,
    IReadOnlyList<VcaRuleViolation>? Violations = null);

/// <summary>An evaluated violation, separate from deferred checks and unrecognized-rule warnings.</summary>
public sealed record VcaRuleViolation(string Rule, string SourcePath, string Enforcement,
    string Reason, string[] ChangedFiles);

public sealed record VcaHookValidationResult(
    string Output,
    VcaHookValidationSummary Summary);
