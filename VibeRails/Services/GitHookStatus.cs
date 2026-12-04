namespace VibeRails.Services;

public enum GitHookFileState
{
    Missing,
    Current,
    Stale,
    Disabled
}

public sealed record GitHookFileStatus(
    string Name,
    string Path,
    GitHookFileState State,
    bool HasVibeRailsSection,
    string Message)
{
    public bool IsCurrent => State == GitHookFileState.Current;
}

/// <summary>The four hooks Git Guard manages, in the order Git runs them for one commit.</summary>
public sealed record GitHooksStatus(
    string RepositoryPath,
    string HooksPath,
    GitHookFileStatus PreCommit,
    GitHookFileStatus PrepareCommitMessage,
    GitHookFileStatus CommitMessage,
    GitHookFileStatus PostCommit,
    bool HooksPathOutsideGitDirectory = false)
{
    public bool IsInstalled =>
        PreCommit.IsCurrent && PrepareCommitMessage.IsCurrent && CommitMessage.IsCurrent && PostCommit.IsCurrent;

    public bool NeedsRepair =>
        !IsInstalled &&
        (PreCommit.HasVibeRailsSection || PrepareCommitMessage.HasVibeRailsSection
            || CommitMessage.HasVibeRailsSection || PostCommit.HasVibeRailsSection);

    public string State => IsInstalled
        ? "active"
        : NeedsRepair
            ? "repair"
            : "missing";
}
