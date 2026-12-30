namespace VibeRails.DTOs;

public record SessionResponse(
    string Id,
    string Cli,
    string? EnvironmentName,
    string WorkingDirectory,
    DateTime StartedUTC,
    DateTime? EndedUTC,
    int? ExitCode
);

public record OpenSessionCleanupCandidate(
    string SessionId,
    int? OwnerPid,
    DateTime StartedUTC
);

public record SessionLogResponse(
    long Id,
    string SessionId,
    DateTime Timestamp,
    string Content,
    bool IsError
);

public record SessionWithLogsResponse(
    SessionResponse Session,
    List<SessionLogResponse> Logs
);

public record UserInputRecord(
    long Id,
    string SessionId,
    int Sequence,
    string InputText,
    string? GitCommitHash,
    DateTime TimestampUTC
);

public record UnembeddedUserInputRow(
    long Id,
    string SessionId,
    string InputText
);

public record FileChangeInfo(
    string FilePath,
    string ChangeType,
    int? LinesAdded,
    int? LinesDeleted,
    string? DiffContent
);

public record SandboxDiffFileResponse(
    string FileName,
    string Language,
    string OriginalContent,
    string ModifiedContent
);

public record SandboxDiffResponse(
    List<SandboxDiffFileResponse> Files,
    int TotalChanges
);

public record BertFileChangeResponse(
    string FilePath,
    string ChangeType,
    int? LinesAdded,
    int? LinesDeleted
);

public record ChatHistoryItem(
    string Id,
    string Cli,
    string? EnvironmentName,
    string WorkingDirectory,
    string? ProjectDisplayName,
    DateTime StartedUTC,
    DateTime? EndedUTC,
    int? ExitCode,
    string? ParentSessionId,
    string? ParentCli,
    string? SessionDisplayName,
    int? Sequence,
    string? InputText,
    int UserInputCount,
    long? DurationSeconds
)
{
    /// <summary>Current card labels, with the session's default attachment first.</summary>
    public IReadOnlyList<ChatHistoryCard> BoardCards { get; init; } = [];
    /// <summary>A generated title yields to a Board label even when the card was attached later.</summary>
    public bool SessionTitleGenerated { get; init; }
    /// <summary>An Automation recording is available by ID for replay but excluded from the chat history sidebar.</summary>
    public bool IsAutomation { get; init; }
    /// <summary>A VibeRails check or script recorded as a shell. Null for sessions without a recorded start source.</summary>
    public bool? IsAction { get; init; }
}

/// <summary>Current Board identity, display label and title shown in local chat history. Show <see cref="DisplayId"/>; <see cref="Key"/> is the identity.</summary>
public record ChatHistoryCard(string Id, string Key, string Title, string? DisplayId = null);

public record BoardAuthorDto(string Kind, string Label, string? Cli, string? SessionId = null);

public record BoardAttachmentDto(string Id, string Name, string Url, string MimeType, long Bytes, DateTime CreatedAt);
