using VibeRails.DTOs;
namespace VibeRails.Services.Board;
/// <summary>
/// The persistence boundary for all Board state, including lane-entry events. Keep callers on
/// this contract: a future shared, API-backed Board should not require local SQLite access.
/// Session outcomes and Automation definitions remain host-local references, not Board-owned data.
/// </summary>
public partial interface IBoardStore
{
    /// <summary>Reads one card and its evidence for an explicit ghost check; never queues work.</summary>
    Task<BoardGhostCheck?> GetGhostCheckAsync(string projectPath, string cardId, CancellationToken cancellationToken = default);
    /// <summary>Links a commit and returns its exact transactional targets for follow-up checks.</summary>
    Task<BoardCommitLinkResult?> AddCommitWithTargetsAsync(string projectPath, string cardId, string sha, string author, string message, DateTime committedUtc, SandboxDiffResponse snapshot, CancellationToken cancellationToken = default, string? sessionId = null);
    /// <summary>Applies a targeted result only while its card/evidence snapshot remains current.</summary>
    Task<bool> ApplyGhostCheckAsync(BoardGhostCheck check, string? ghostReason, CancellationToken cancellationToken = default);
    /// <summary>Pin or unpin a project-scoped card without promoting it.</summary>
    Task<bool> SetCardPinnedAsync(string projectPath, string cardId, bool pinned, CancellationToken cancellationToken = default);
    /// <summary>Reads saved GitHub PR and commit references for a live card.</summary>
    Task<IReadOnlyList<BoardCodeLink>> GetCodeLinksAsync(string projectPath, string cardId, CancellationToken cancellationToken = default);
    /// <summary>Validates and idempotently adds a GitHub reference to a live card.</summary>
    Task<BoardCodeLink?> AddCodeLinkAsync(string projectPath, string cardId, string url, CancellationToken cancellationToken = default);
    /// <summary>Removes only the reference on the specified live card.</summary>
    Task<bool> RemoveCodeLinkAsync(string projectPath, string cardId, string linkId, CancellationToken cancellationToken = default);

    // Boards. A project always has at least one; every column belongs to exactly one. Methods
    // that take an optional boardId (after the token, house style) treat null as the project's
    // default board — the first by position — so single-board callers and tests read unchanged.
    Task<IReadOnlyList<BoardRecord>> GetBoardsAsync(string projectPath, CancellationToken cancellationToken = default);
    /// <summary>Existing local boards across projects, including their stored project identity. Does not seed boards.</summary>
    Task<IReadOnlyList<BoardRecord>> GetLocalBoardsAsync(CancellationToken cancellationToken = default);
    /// <summary>Finds a live local card by exact row ID or full stored permanent key across projects. No short-key or display-ID aliases.</summary>
    Task<BoardCardRecord?> FindLocalCardAsync(string idOrKey, CancellationToken cancellationToken = default);
    Task<BoardRecord?> GetBoardAsync(string projectPath, string boardId, CancellationToken cancellationToken = default);
    /// <summary>Creates a board with the default lanes. Position is appended.</summary>
    Task<BoardRecord> CreateBoardAsync(string projectPath, string name, CancellationToken cancellationToken = default);
    /// <summary>Creates a board with the default lanes and, when not null, its display prefix, in one transaction.</summary>
    Task<BoardRecord> CreateBoardAsync(string projectPath, string name, string? displayPrefix, CancellationToken cancellationToken = default);
    /// <summary>
    /// Renames the board and sets its display prefix in one transaction. A null name or prefix leaves that
    /// value as it is; an empty prefix clears it, so future cards use the repository default again.
    /// Null when the board is not in the project.
    /// </summary>
    Task<BoardRecord?> RenameBoardAsync(string projectPath, string boardId, string? name, string? displayPrefix, CancellationToken cancellationToken = default);
    /// <summary>Deletes the board with its lanes and cards. Refuses the project's last board.</summary>
    Task<BoardDeleteResult?> DeleteBoardAsync(string projectPath, string boardId, CancellationToken cancellationToken = default);
    /// <summary>Atomically orders every board in the project. The first becomes the default board.</summary>
    Task<IReadOnlyList<BoardRecord>> ReorderBoardsAsync(string projectPath, IReadOnlyList<string> orderedIds, CancellationToken cancellationToken = default);

    /// <summary>Seeds the default board and its lanes when the project has none. True when it did.</summary>
    Task<bool> EnsureDefaultColumnsAsync(string projectPath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BoardColumnRecord>> GetColumnsAsync(string projectPath, CancellationToken cancellationToken = default, string? boardId = null);
    /// <summary>Every lane of every board in the project, ordered by board then lane position.</summary>
    Task<IReadOnlyList<BoardColumnRecord>> GetAllColumnsAsync(string projectPath, CancellationToken cancellationToken = default);
    /// <summary>Card count per board id; boards without cards are absent.</summary>
    Task<IReadOnlyDictionary<string, int>> CountCardsByBoardAsync(string projectPath, CancellationToken cancellationToken = default);
    /// <summary>Live card count per lane id of one board; lanes without cards are absent.</summary>
    Task<IReadOnlyDictionary<string, int>> CountCardsByColumnAsync(string projectPath, CancellationToken cancellationToken = default, string? boardId = null);
    Task<BoardColumnRecord?> GetColumnAsync(string projectPath, string columnId, CancellationToken cancellationToken = default);
    /// <summary>Adds a lane at the end of the board, or with <paramref name="first"/> before every other lane.</summary>
    Task<BoardColumnRecord> CreateColumnAsync(string projectPath, string name, string color, CancellationToken cancellationToken = default, string? boardId = null, bool first = false, bool isDefaultForNewCards = false);
    /// <summary>Updates a lane. A true default replaces the board's previous choice; null preserves it.</summary>
    Task<BoardColumnRecord?> UpdateColumnAsync(string projectPath, string columnId, string? name, string? color, CancellationToken cancellationToken = default, bool? isDefaultForNewCards = null);
    Task<BoardColumnDeleteResult?> DeleteColumnAsync(string projectPath, string columnId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BoardColumnRecord>> ReorderColumnsAsync(string projectPath, IReadOnlyList<string> orderedIds, CancellationToken cancellationToken = default, string? boardId = null);

    /// <param name="descriptions">False leaves every Description empty, for title lists (VIBE-322).</param>
    Task<IReadOnlyList<BoardCardRecord>> GetCardsAsync(string projectPath, CancellationToken cancellationToken = default, string? boardId = null,
        bool descriptions = true);
    Task<BoardCardRecord?> FindCardAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default);
    Task<BoardCardDetailRecord?> GetCardDetailAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default);
    // Creation and updates append a Card Log entry in the same transaction. A null author means the local user.
    Task<BoardCardRecord> CreateCardAsync(string projectPath, NewBoardCard card, CancellationToken cancellationToken = default, BoardAuthor? author = null);
    Task<BoardCardRecord?> UpdateCardAsync(string projectPath, string cardId, BoardCardPatch patch, CancellationToken cancellationToken = default, BoardAuthor? author = null);
    /// <summary>Permanently deletes one live card and its owned data. Preserves reserved identities, shared records, recordings and backups.</summary>
    Task<bool> DeleteCardAsync(string projectPath, string cardId, CancellationToken cancellationToken = default, BoardAuthor? author = null);
    Task<BoardCardRecord?> MoveCardAsync(string projectPath, string cardId, string columnId, int? position, CancellationToken cancellationToken = default, BoardAuthor? author = null);

    /// <summary>Deletes a discussion entry from the human UI; agent authors are rejected.</summary>
    Task<bool> DeleteCommentAsync(string projectPath, string cardId, string commentId, BoardAuthor author, CancellationToken cancellationToken = default);
    /// <summary>Merges source content and activity into the target, then soft deletes the source atomically.</summary>
    Task<BoardCardRecord?> MergeCardsAsync(string projectPath, string sourceId, string targetId, CancellationToken cancellationToken = default);
    Task<BoardCommentRecord?> AddCommentAsync(string projectPath, string cardId, BoardAuthor author, string body, CancellationToken cancellationToken = default, bool syncToJira = true);
    /// <summary>Compatibility alias: appends to the shared comment stream.</summary>
    Task<BoardCommentRecord?> AddNoteAsync(string projectPath, string cardId, BoardAuthor author, string body, CancellationToken cancellationToken = default, bool syncToJira = true);
    Task<IReadOnlyList<BoardCommentRecord>> GetNotesAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default);
    /// <summary>Ended time, exit code and chat summary for a session, when the Sessions / ChatSummary tables exist in this host; null otherwise.</summary>
    Task<BoardSessionOutcomeRecord?> FindSessionOutcomeAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>Whether a recorded local session's working directory belongs to this project. Missing sessions are not visible.</summary>
    Task<bool> IsSessionVisibleInProjectAsync(string projectPath, string sessionId, CancellationToken cancellationToken = default);

    /// <summary>Link a session. Only the implicit first link from card creation is attribution alone.</summary>
    Task<BoardSessionRecord?> LinkSessionAsync(string projectPath, string cardId, string sessionId, string? tabId, string selection, string cli, string displayName, string origin, CancellationToken cancellationToken = default, bool creationOnly = false);
    /// <summary>Count a subsequent write or explicit attachment as work on the creator's existing link.</summary>
    Task MarkCreatorSessionWorkingAsync(string projectPath, string cardId, string sessionId, CancellationToken cancellationToken = default);
    /// <summary>Confirm an in-flight launch's origin when an early attachment already linked that exact session/card.</summary>
    Task<bool> ConfirmSessionLaunchOriginAsync(string projectPath, string cardId, string sessionId, string origin, CancellationToken cancellationToken = default);
    /// <summary>Declare authorized work on one discussion link without changing its identity or other attachments.</summary>
    Task<bool> AuthorizeDiscussionWorkAsync(string projectPath, string cardId, string sessionId, CancellationToken cancellationToken = default);
    Task<BoardSessionRecord?> RenameSessionAsync(string projectPath, string cardId, string sessionId, string displayName, CancellationToken cancellationToken = default);
    Task<bool> UnlinkSessionAsync(string projectPath, string cardId, string sessionId, CancellationToken cancellationToken = default);
    /// <summary>The original link, or the oldest remaining attachment if it was removed. Additional links never change the default.</summary>
    Task<BoardSessionLink?> FindSessionLinkAsync(string sessionId, CancellationToken cancellationToken = default);
    /// <summary>
    /// The session's first link to a live card of <paramref name="projectPath"/>, in the same order as
    /// <see cref="FindSessionLinkAsync"/>, or null. A session can be attached to cards of several local
    /// projects (VIBE-352); this is its card for work in one of them.
    /// </summary>
    Task<BoardSessionLink?> FindSessionLinkInProjectAsync(string sessionId, string projectPath, CancellationToken cancellationToken = default);
    /// <summary>Card labels for local history session IDs, across projects, default attachment first. Excludes deleted cards.</summary>
    Task<IReadOnlyList<BoardSessionCard>> GetSessionCardsAsync(IReadOnlyList<string> sessionIds, CancellationToken cancellationToken = default);
    /// <summary>Every card link of one session, primary first, for its backup (VIBE-51). Deleted cards are left out.</summary>
    Task<IReadOnlyList<BoardSessionCardLink>> GetSessionCardLinksAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>Returns the supplied sessions with unresolved attention requests, including an Automation's worker.</summary>
    Task<IReadOnlySet<string>> GetAttentionSessionIdsAsync(IReadOnlyList<string> sessionIds, CancellationToken cancellationToken = default);
    Task<BoardAuthor?> FindSessionAuthorAsync(string sessionId, CancellationToken cancellationToken = default);
    /// <summary>
    /// Whether a recorded local session launched a saved environment (true) or a base CLI (false),
    /// from its state.db row: the launch's own record of which Nudge switch applied. Null when this
    /// host has no Sessions table or no row for the session.
    /// </summary>
    Task<bool?> FindSessionLaunchedEnvironmentAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BoardSessionRecord>> GetSessionsForProjectAsync(string projectPath, CancellationToken cancellationToken = default);
    /// <summary>Identifies linked recordings owned by Automation runs, including older native runs.</summary>
    Task<IReadOnlySet<string>> GetAutomationSessionIdsAsync(string projectPath, IReadOnlyList<string> sessionIds, CancellationToken cancellationToken = default);

    Task<bool> DeleteAttachmentAsync(string projectPath, string cardId, string attachmentId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BoardCommitRecord>> GetCommitsAsync(string projectPath, string cardId, CancellationToken cancellationToken = default);
    /// <summary>With a session, atomically link to the target and every attached card in this project; existing links are preserved.</summary>
    Task<BoardCommitRecord?> AddCommitAsync(string projectPath, string cardId, string sha, string author, string message, DateTime committedUtc, SandboxDiffResponse snapshot, CancellationToken cancellationToken = default, string? sessionId = null);
    Task<SandboxDiffResponse?> GetCommitSnapshotAsync(string projectPath, string cardId, string sha, CancellationToken cancellationToken = default);
    Task<bool> RemoveCommitAsync(string projectPath, string cardId, string sha, CancellationToken cancellationToken = default);
}
