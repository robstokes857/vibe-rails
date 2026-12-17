namespace VibeRails.Services.Board;

public partial interface IBoardStore
{
    /// <summary>The connection for this board, or null when the board has none. Never includes a token.</summary>
    Task<BoardJiraConnectionRecord?> GetJiraConnectionAsync(string projectPath, string boardId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every connection whose board still exists, for the root scheduler and token pruning.
    /// Never includes a token.
    /// </summary>
    Task<IReadOnlyList<BoardJiraConnectionRecord>> GetJiraConnectionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts or replaces the non-secret connection for one board, including its id. A null record
    /// field is stored as given; the caller has already validated it. Returns null, and writes
    /// nothing, when the board does not exist in that project.
    /// </summary>
    Task<BoardJiraConnectionRecord?> SaveJiraConnectionAsync(BoardJiraConnectionRecord connection, CancellationToken cancellationToken = default);

    /// <summary>Removes only the matching connection. Keeps the board, cards and historical issue links.</summary>
    Task<bool> DeleteJiraConnectionAsync(string projectPath, string boardId, string connectionId, CancellationToken cancellationToken = default);

    /// <summary>Atomically gives a connection its own board, cloning lanes and moving only its
    /// imported cards from the source board. Preserves identities and skips lane Automations.
    /// A source board that would be left empty and unused (no other cards, lane Automations,
    /// tracker or viberails.ai sync, and another local board remains) becomes that board itself,
    /// unless <paramref name="newBoard"/> asks for a new one. Repeated calls for the same
    /// connection return the same destination.</summary>
    Task<BoardJiraConnectionRecord> EnsureDedicatedJiraBoardAsync(string projectPath, string connectionId, CancellationToken cancellationToken = default, bool newBoard = false);

    Task<BoardJiraLinkRecord?> FindJiraLinkAsync(string siteId, string issueId, CancellationToken cancellationToken = default);

    /// <summary>Linked issue IDs in a bounded search page, with true for live cards and false for deleted cards.</summary>
    Task<IReadOnlyDictionary<string, bool>> GetJiraImportStatesAsync(string projectPath, string siteId,
        IReadOnlyList<string> issueIds, CancellationToken cancellationToken = default);

    /// <summary>Retained issue identities for a live card in this project, including after a lane/board move.</summary>
    Task<IReadOnlyList<BoardJiraLinkRecord>> GetJiraLinksForCardAsync(string projectPath, string cardId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates the card and its issue link in one transaction (the link's CardId is ignored), so a
    /// crash or a concurrent pull can never leave an unlinked card to be duplicated next time.
    /// An existing link returns null unless a reconnect explicitly requests replacement and the
    /// store verifies the previous import is still untouched. Replacement is atomic with creation.
    /// </summary>
    Task<BoardCardRecord?> CreateJiraCardAsync(string projectPath, NewBoardCard card, BoardJiraLinkRecord link,
        CancellationToken cancellationToken = default, bool replaceUntouched = false);

    /// <summary>Inserts the link. The card must exist; a second row for the same site and issue is refused.</summary>
    Task AddJiraLinkAsync(BoardJiraLinkRecord link, CancellationToken cancellationToken = default);
}
