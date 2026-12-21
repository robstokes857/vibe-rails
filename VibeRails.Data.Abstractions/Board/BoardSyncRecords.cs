namespace VibeRails.Services.Board;

/// <summary>
/// One explicit History row for the settings view. <see cref="AuthorKind"/> and
/// <see cref="AuthorSessionId"/> are the log row's recorded author identity (null for board/lane
/// layout rows), so the service can resolve a generic agent label through its session the same
/// way it does for comments.
/// </summary>
public sealed record BoardHistoryRecord(string Id, string? CardKey, string Kind, string Author, string Body, DateTime CreatedUtc, string? Changes,
    string? AuthorKind = null, string? AuthorSessionId = null);

/// <summary>Independent, restartable scan positions for layout groups and confirmed edits.</summary>
public readonly record struct BoardHistoryCursor(string? BoardId = null, string? CardId = null, long Sequence = 0);

/// <summary>Amounts removed in one pass and where to resume. The default cursor starts a new sweep.</summary>
public readonly record struct BoardHistoryPruneResult(BoardHistoryCursor Next, int Layouts, int Changes);

/// <summary>
/// One board's link to its copy on viberails.ai (VB-51, <c>BoardSyncLinks</c>). <see cref="Cursor"/>
/// is the last server sequence number applied locally; <see cref="LayoutHash"/> is the hash of the
/// lane layout last pushed, so the layout travels only when it changes. <see cref="ProjectPath"/>
/// and <see cref="BoardName"/> come from the board row and let the root scheduler sync every
/// published board without knowing the open project.
/// </summary>
public sealed record BoardSyncLinkRecord(
    string BoardId,
    string RemoteBoardId,
    long Cursor,
    bool Enabled,
    string? LayoutHash,
    DateTime? LastSyncUtc,
    string? LastError,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    string ProjectPath = "",
    string BoardName = "",
    string? DestinationKey = null,
    int ActivitySchema = 0,
    string? ActivityAfter = null,
    bool Imported = false,
    string? RemoteKeyPrefix = null);

/// <summary>An unsent Card Log entry together with the card identity the wire needs.</summary>
public sealed record BoardSyncOutboundEntry(BoardCommentRecord Entry, string CardKey);

/// <summary>Validated hosted history identity used to rebuild an owned board's sync receipts.</summary>
public sealed record BoardSyncHistoryEntry(string EntryId, string CardId, string Kind, long Seq);

/// <summary>A durable, owner-authorized replacement of a conflicting hosted copy.</summary>
public sealed record BoardSyncRebuildRecord(string Id, string BoardId, string RemoteBoardId,
    string DestinationKey, string Phase, string? ReplacementRemoteBoardId);

/// <summary>A server sequence disagrees with a previously recorded sync receipt.</summary>
public sealed class BoardSyncHistoryConflictException(string? entryId, long sequence) : BoardValidationException(
    "The server returned an invalid sync acknowledgement; entries remain queued. " +
    $"Server sequence {sequence} conflicts with this device's recorded sync history. The hosted history may have been restored or reset.")
{
    /// <summary>The newly acknowledged entry, or null when the server's high-water mark regressed.</summary>
    public string? EntryId { get; } = entryId;
    /// <summary>The conflicting sequence or regressed high-water mark.</summary>
    public long Sequence { get; } = sequence;
}

/// <summary>A rejected entry remains in the local log; status identifies it without copying remote error text.</summary>
public sealed record BoardSyncRejectedEntry(string EntryId, string CardKey, string Kind);

/// <summary>
/// A pulled entry this version can never apply (an unknown kind, a conflicting identity, a card of
/// another board). The pull moves past it, the status view lists it, and the first sync of a newer
/// version tries it again. <see cref="Reason"/> is the desktop's own wording, never remote text.
/// </summary>
public sealed record BoardSyncSkippedEntry(string EntryId, long Seq, string CardKey, string Kind, string Reason);

/// <summary>
/// The remote identity of a pulled Card Log entry. A stamped write stores its log row under this
/// id, at this time, with <c>RemoteSeq</c> already set, so the entry is never pushed back to the
/// server it came from and a second pull of the same entry is recognised by id.
/// </summary>
public sealed record BoardSyncStamp(string EntryId, long RemoteSeq, DateTime CreatedUtc,
    string? Body = null, string? Changes = null, string? BoardId = null);
