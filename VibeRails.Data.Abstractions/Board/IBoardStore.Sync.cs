namespace VibeRails.Services.Board;

/// <summary>
/// Board sync with viberails.ai (VB-51). The store owns the ledger: which Card Log entries have
/// been sent (<c>BoardComments.RemoteSeq</c>), how far the server's sequence has been applied
/// (<c>BoardSyncLinks.Cursor</c>), and the stamped writes that apply a pulled entry under its
/// remote id so nothing echoes. The HTTP side lives in the host.
/// </summary>
public partial interface IBoardStore
{
    /// <summary>New local boards and unpaused publications for automatic sync. No card content.</summary>
    Task<IReadOnlyList<BoardRecord>> GetBoardsForSyncAsync(CancellationToken cancellationToken = default);

    /// <summary>Changes this project's board publication choice without deleting its hosted copy or sync history.</summary>
    Task<BoardRecord?> SetBoardSyncEnabledAsync(string projectPath, string boardId, bool enabled, CancellationToken cancellationToken = default);
    /// <summary>Bounded live-card identities for the activity refresh, ordered after an opaque cursor.</summary>
    Task<IReadOnlyList<string>> GetSyncActivityCardIdsAsync(string projectPath, string boardId, string? after, int limit, CancellationToken cancellationToken = default);
    /// <summary>Activity metadata only: no discussions, attachment data URLs or file content.</summary>
    Task<BoardSyncActivityRecord?> GetSyncActivityAsync(string projectPath, string boardId, string cardId, CancellationToken cancellationToken = default);
    /// <summary>Outcomes for at most 200 already-linked session IDs, with bounded summaries. One state-database batch; missing/legacy tables return no outcomes.</summary>
    Task<IReadOnlyDictionary<string, BoardSessionOutcomeRecord>> GetSyncSessionOutcomesAsync(IReadOnlyList<string> sessionIds, CancellationToken cancellationToken = default);
    /// <summary>Returns stored content only if its actual size fits the bound, before materializing it.</summary>
    Task<byte[]?> GetSyncAttachmentContentAsync(string projectPath, string cardId, string attachmentId, int maxBytes, CancellationToken cancellationToken = default);
    /// <summary>Returns a durable snapshot only if its stored JSON fits the read bound.</summary>
    Task<VibeRails.DTOs.SandboxDiffResponse?> GetSyncCommitSnapshotAsync(string projectPath, string cardId, string sha, int maxChars, CancellationToken cancellationToken = default);
    /// <summary>Explicit history reads for the settings UI and verification, never normal card context.</summary>
    Task<IReadOnlyList<BoardCommentRecord>> GetCardHistoryAsync(string projectPath, string cardId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BoardHistoryRecord>?> GetHistoryAsync(string projectPath, string boardId, string? cardId, int offset, CancellationToken cancellationToken = default);

    /// <summary>One bounded pass over local layout history and superseded, settled card edits.</summary>
    Task<BoardHistoryPruneResult> PruneHistoryAsync(BoardHistoryCursor cursor, CancellationToken cancellationToken = default);

    /// <summary>The board's link, or null when it was never published.</summary>
    Task<BoardSyncLinkRecord?> GetSyncLinkAsync(string projectPath, string boardId, CancellationToken cancellationToken = default);

    /// <summary>Every link whose board still exists, enabled or not, for the root scheduler and the status view.</summary>
    Task<IReadOnlyList<BoardSyncLinkRecord>> GetSyncLinksAsync(CancellationToken cancellationToken = default);

    /// <summary>Inserts or replaces the link. Returns null, writing nothing, when the board does not exist.</summary>
    Task<BoardSyncLinkRecord?> SaveSyncLinkAsync(BoardSyncLinkRecord link, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fixes the project's card key prefix now, if no card has yet, and returns it. A published board
    /// commits to its prefix before the web mints its first key with it.
    /// </summary>
    Task<string> EnsureProjectKeyPrefixAsync(string projectPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes one <c>created</c> baseline entry, carrying the card's current state at the card's
    /// creation time, for every live card on the board that has no <c>created</c> entry (cards from
    /// before board/14, or cards an older binary created). Returns how many were written. Their
    /// comments and notes are already log rows. Every push calls it; with nothing to write it only reads.
    /// </summary>
    Task<int> WriteSyncBaselineAsync(string projectPath, string boardId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Unsent entries (<c>RemoteSeq</c> NULL) of this board's cards, oldest first, at most
    /// <paramref name="limit"/>. Only cards with a <c>created</c> entry take part, so the server
    /// always sees a card before anything about it.
    /// </summary>
    Task<IReadOnlyList<BoardSyncOutboundEntry>> GetUnsentLogEntriesAsync(string boardId, int limit, CancellationToken cancellationToken = default);

    Task<int> CountUnsentLogEntriesAsync(string boardId, CancellationToken cancellationToken = default);

    /// <summary>The greatest acknowledged or pulled sequence already recorded for this board.</summary>
    Task<long> GetMaxAcknowledgedSequenceAsync(string boardId, CancellationToken cancellationToken = default);

    /// <summary>Sets aside one still-unsent entry of this board, retaining its data and protecting its fields until a later local correction is acknowledged.</summary>
    Task<bool> RejectLogEntryAsync(string boardId, string entryId, CancellationToken cancellationToken = default);

    /// <summary>Counts retained rejected rows, including rows whose fields were later corrected.</summary>
    Task<int> CountRejectedLogEntriesAsync(string boardId, CancellationToken cancellationToken = default);

    /// <summary>The latest rejected identities for this board's status view, capped at 50.</summary>
    Task<IReadOnlyList<BoardSyncRejectedEntry>> GetRejectedLogEntriesAsync(string boardId, int limit, CancellationToken cancellationToken = default);

    /// <summary>Every retained rejected entry id of this board, oldest first, capped at 1,000.</summary>
    Task<IReadOnlyList<string>> GetRejectedLogEntryIdsAsync(string boardId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records as sent each retained rejection the hosted board says it stores under the same card and kind,
    /// at a sequence no other entry of the board holds, and releases the fields it protected. Returns how
    /// many were confirmed. A rejected creation confirmed here lets the card's later entries leave the queue.
    /// </summary>
    Task<int> ConfirmRejectedLogEntriesAsync(string boardId, IReadOnlyList<BoardSyncHistoryEntry> stored, CancellationToken cancellationToken = default);

    /// <summary>
    /// VIBE-88: records as sent each queued entry the hosted board already stores under the same card and kind,
    /// at a sequence no other entry of the board holds. Used when a board is published again to a hosted copy
    /// that holds its history (linking an account it used before), so only entries that copy lacks are pushed.
    /// Returns how many were recorded.
    /// </summary>
    Task<int> AdoptHostedLogEntriesAsync(string boardId, IReadOnlyList<BoardSyncHistoryEntry> stored, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a pulled entry the pull moved past because <paramref name="version"/>, the desktop
    /// version that tried it, cannot apply it. A later attempt at the same entry records its own
    /// version and reason. False when the board is gone. A stamped write that applies the entry later
    /// removes the record in the same transaction.
    /// </summary>
    Task<bool> RecordSkippedSyncEntryAsync(string boardId, BoardSyncSkippedEntry entry, string version, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the entries an earlier desktop version skipped one attempt by <paramref name="version"/>:
    /// moves the board's pull cursor back to just before the earliest of them and records this version
    /// as having tried them, in one transaction. Returns the new cursor, or null when no entry was last
    /// tried by an earlier version (the usual answer, which only reads).
    /// </summary>
    Task<long?> RetrySkippedSyncEntriesAsync(string boardId, string version, CancellationToken cancellationToken = default);

    Task<int> CountSkippedSyncEntriesAsync(string boardId, CancellationToken cancellationToken = default);

    /// <summary>The latest skipped entries by server sequence for the status view, capped at 50.</summary>
    Task<IReadOnlyList<BoardSyncSkippedEntry>> GetSkippedSyncEntriesAsync(string boardId, int limit, CancellationToken cancellationToken = default);

    /// <summary>Records the sequence the server gave each entry; 0 sets an entry aside as local-only.</summary>
    Task MarkLogEntriesSentAsync(IReadOnlyList<KeyValuePair<string, long>> sent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets what was sent: every entry of the board's cards becomes unsent again, and remote
    /// entries skipped on the old board are forgotten. Used when a re-publish lands on a different
    /// remote board (another account's key), which has none of it.
    /// </summary>
    Task<int> ResetSentMarksAsync(string boardId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Repairs a proven history fork on an owned board. Atomically remaps ordinary receipts by
    /// immutable entry identity, requeues missing entries, and appends current local card snapshots.
    /// Local-only and rejected rows retain their delivery policy. No card content is rewritten.
    /// Returns null when the link changed, is imported, or its recorded history already agrees.
    /// </summary>
    Task<BoardSyncLinkRecord?> ReconcileOwnedSyncHistoryAsync(BoardSyncLinkRecord expected,
        IReadOnlyList<BoardSyncHistoryEntry> history, long lastSeq, CancellationToken cancellationToken = default);

    /// <summary>True while durable local recovery snapshots are still queued, across ticks and restarts.</summary>
    Task<bool> HasPendingSyncRecoveryAsync(string boardId, CancellationToken cancellationToken = default);

    /// <summary>Reads the unfinished hosted-copy replacement, if any; completed receipts remain stored.</summary>
    Task<BoardSyncRebuildRecord?> GetPendingSyncRebuildAsync(string boardId, CancellationToken cancellationToken = default);

    /// <summary>Records replacement intent only for the unchanged, enabled, locally owned sync link.</summary>
    Task<BoardSyncRebuildRecord?> BeginSyncRebuildAsync(BoardSyncLinkRecord expected, CancellationToken cancellationToken = default);

    /// <summary>Records a confirmed remote deletion before publishing its replacement.</summary>
    Task ConfirmSyncRebuildDeletedAsync(string rebuildId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends a replacement that has not deleted anything yet, keeping its receipt as 'abandoned'. Used when
    /// the host no longer confirms this account's ownership, so re-enabling sync publishes afresh.
    /// </summary>
    Task AbandonSyncRebuildAsync(string rebuildId, CancellationToken cancellationToken = default);

    /// <summary>
    /// VIBE-88: moves an unfinished replacement and its sync link to <paramref name="destinationKey"/> in one
    /// transaction, after the caller has shown that the new key belongs to the account that started it
    /// (every account link mints a new key). Compare-and-swap on the rebuild's id, phase and destination and
    /// on the link's remote board and destination; null when either changed meanwhile. Cursor, sent marks and
    /// the rejected and skipped ledgers are untouched.
    /// </summary>
    Task<BoardSyncLinkRecord?> RebindSyncRebuildAsync(BoardSyncRebuildRecord expected, string destinationKey,
        CancellationToken cancellationToken = default);

    /// <summary>Atomically binds the replacement and queues retained history plus final local snapshots.</summary>
    Task<BoardSyncLinkRecord?> PrepareSyncRebuildUploadAsync(BoardSyncRebuildRecord expected,
        string replacementRemoteBoardId, CancellationToken cancellationToken = default);

    /// <summary>Retains a completion receipt after the rebuilt copy's outbox has drained.</summary>
    Task CompleteSyncRebuildAsync(string rebuildId, CancellationToken cancellationToken = default);

    /// <summary>True when a Card Log row with this id exists, whatever its kind or card.</summary>
    Task<bool> HasLogEntryAsync(string entryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The fields named by the card's <c>created</c> / <c>change</c> entries that are later than
    /// server sequence <paramref name="remoteSeq"/>: unsent ones and ones the server numbered
    /// higher, plus fields of rejected entries that have not received a later local correction.
    /// A pulled web change skips these fields so pending edits and rejected local values survive.
    /// </summary>
    Task<IReadOnlySet<string>> GetFieldsChangedAfterAsync(string cardId, long remoteSeq, CancellationToken cancellationToken = default);

    /// <summary>
    /// True only for a live card in the specified project and board with no unapplied remote
    /// entries through the given sequence and no pending or still-protected rejected fields.
    /// Checks the complete card ledger, not the bounded status preview or historical rejection count.
    /// </summary>
    Task<bool> IsCardSyncAppliedAsync(string projectPath, string boardId, string cardId, long throughSeq, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts a card minted elsewhere under its own id and key. The local number is the web
    /// card's when it is just above the project's high-water mark (a bounded gap, so a corrupt key
    /// cannot jump or exhaust local numbering), else the next local number; the key is stored
    /// exactly as minted. Returns null when a card with that id already exists.
    /// </summary>
    Task<BoardCardRecord?> CreateSyncedCardAsync(string projectPath, string cardId, string cardKey, NewBoardCard card, BoardAuthor author, BoardSyncStamp stamp, CancellationToken cancellationToken = default);

    /// <summary>Applies a pulled change, including a lane move through <see cref="BoardCardPatch.ColumnId"/>; the log row carries the stamp.</summary>
    Task<BoardCardRecord?> UpdateSyncedCardAsync(string projectPath, string cardId, BoardCardPatch patch, BoardAuthor author, BoardSyncStamp stamp, CancellationToken cancellationToken = default);

    /// <summary>Soft-deletes the card for a pulled <c>deleted</c> entry; the log row carries the stamp.</summary>
    Task<bool> DeleteSyncedCardAsync(string projectPath, string cardId, BoardAuthor author, BoardSyncStamp stamp, CancellationToken cancellationToken = default);

    /// <summary>Stores a pulled comment or note under its remote id.</summary>
    Task<BoardCommentRecord?> AddSyncedCommentAsync(string projectPath, string cardId, BoardAuthor author, string body, string kind, BoardSyncStamp stamp, CancellationToken cancellationToken = default);
}
