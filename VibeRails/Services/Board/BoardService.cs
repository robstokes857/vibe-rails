using System.Text.RegularExpressions;
using VibeRails.DTOs;
using VibeRails.Services.Board.Sync;
using VibeRails.Services.Board.Tracker;
using VibeRails.Services.LlmClis;
using VibeRails.Utils;

namespace VibeRails.Services.Board;

/// <summary>
/// Board rules and wire mapping shared by the HTTP routes (dashboard) and the MCP tools. Has no
/// dependency on the dashboard's service graph so the stdio MCP host can construct it.
/// </summary>
public partial interface IBoardService
{
    // Boards. boardId null = the project's default (first) board everywhere it is optional.
    Task<BoardListResponse> GetBoardsAsync(string projectPath, CancellationToken cancellationToken = default);
    Task<BoardListResponse> GetExistingBoardsAsync(string projectPath, CancellationToken cancellationToken = default);
    Task<BoardSummaryResponse> CreateBoardAsync(string projectPath, CreateBoardRequest request, CancellationToken cancellationToken = default);
    Task<BoardSummaryResponse?> UpdateBoardAsync(string projectPath, string boardId, UpdateBoardRequest request, CancellationToken cancellationToken = default);
    Task<DeleteBoardResponse?> DeleteBoardAsync(string projectPath, string boardId, CancellationToken cancellationToken = default);
    /// <summary>Saves the project's complete board order, with the default first.</summary>
    Task<BoardListResponse> ReorderBoardsAsync(string projectPath, IReadOnlyList<string> orderedIds, CancellationToken cancellationToken = default);
    /// <summary>
    /// Explicit History for the settings view, newest first: up to 101 rows from <paramref name="offset"/>
    /// so the caller can page by 100 and tell whether more exist. Null when the board, or the card on that
    /// board, does not exist. Never part of card responses, MCP tools or launch prompts.
    /// </summary>
    Task<IReadOnlyList<BoardHistoryRecord>?> GetHistoryAsync(string projectPath, string boardId, string? cardId, int offset, CancellationToken cancellationToken = default);
    /// <summary>Resolves an id or case-insensitive name within the project; ambiguous names require an id.</summary>
    Task<BoardRecord?> FindBoardAsync(string projectPath, string idOrName, CancellationToken cancellationToken = default);

    Task<BoardColumnListResponse> GetColumnsAsync(string projectPath, CancellationToken cancellationToken = default, string? boardId = null);
    Task<BoardColumnResponse> CreateColumnAsync(string projectPath, CreateBoardColumnRequest request, CancellationToken cancellationToken = default);
    Task<BoardColumnResponse?> UpdateColumnAsync(string projectPath, string columnId, UpdateBoardColumnRequest request, CancellationToken cancellationToken = default);
    Task<DeleteBoardColumnResponse?> DeleteColumnAsync(string projectPath, string columnId, CancellationToken cancellationToken = default);
    Task<BoardColumnListResponse> ReorderColumnsAsync(string projectPath, IReadOnlyList<string> orderedIds, CancellationToken cancellationToken = default, string? boardId = null);

    /// <param name="descriptions">False returns every card with an empty Description, for title lists (VIBE-322).</param>
    Task<BoardCardListResponse> GetCardsAsync(string projectPath, CancellationToken cancellationToken = default, string? boardId = null,
        bool descriptions = true);
    Task<BoardCardResponse?> GetCardAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default);
    /// <summary>Updates only the local pin marker, preserving the card's current position.</summary>
    Task<BoardCardResponse?> SetCardPinnedAsync(string projectPath, string idOrKey, bool pinned, CancellationToken cancellationToken = default);
    // The author signs the Card Log entry the write appends; null means the local user.
    Task<BoardCardResponse> CreateCardAsync(string projectPath, CreateBoardCardRequest request, CancellationToken cancellationToken = default, BoardAuthor? author = null, string? desktopAppName = null);
    Task<BoardCardResponse?> UpdateCardAsync(string projectPath, string idOrKey, UpdateBoardCardRequest request, CancellationToken cancellationToken = default, BoardAuthor? author = null);
    Task<bool> DeleteCardAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default, BoardAuthor? author = null);
    Task<BoardCardResponse?> MoveCardAsync(string projectPath, string idOrKey, string columnIdOrName, int? position, CancellationToken cancellationToken = default, BoardAuthor? author = null);

    /// <summary>Hides a discussion entry from the user UI; rejects agent authors.</summary>
    Task<bool> DeleteCommentAsync(string projectPath, string idOrKey, string commentId, BoardAuthor author, CancellationToken cancellationToken = default);
    /// <summary>Atomically combines source content and activity into a destination card.</summary>
    Task<BoardCardResponse?> MergeCardsAsync(string projectPath, string sourceId, string targetId, CancellationToken cancellationToken = default);
    Task<BoardCommentDto?> AddCommentAsync(string projectPath, string idOrKey, BoardAuthor author, string body, CancellationToken cancellationToken = default, bool syncToJira = true);
    /// <summary>Compatibility alias for the shared Comments stream.</summary>
    Task<BoardCommentDto?> AddNoteAsync(string projectPath, string idOrKey, BoardAuthor author, string body, CancellationToken cancellationToken = default, bool syncToJira = true);
    Task<List<BoardCommentDto>?> GetNotesAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default);
    Task<BoardAttachmentDto?> AddAttachmentAsync(string projectPath, string idOrKey, AddBoardAttachmentRequest request, CancellationToken cancellationToken = default);
    /// <summary>Agent-written Markdown/TXT attachment. Only these two types; the text is stored as UTF-8 bytes.</summary>
    Task<BoardAttachmentDto?> AddTextAttachmentAsync(string projectPath, string idOrKey, string name, string text, CancellationToken cancellationToken = default);
    Task<BoardSessionOutcomeRecord?> FindSessionOutcomeAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<bool> DeleteAttachmentAsync(string projectPath, string idOrKey, string attachmentId, CancellationToken cancellationToken = default);

    /// <summary>Saves a GitHub reference, then checks landing evidence if the card carries a ghost.</summary>
    Task<BoardCodeLink?> LinkCodeAsync(string projectPath, string idOrKey, string url, CancellationToken cancellationToken = default);
    /// <summary>Unlinks a saved GitHub reference from this card.</summary>
    Task<bool> UnlinkCodeAsync(string projectPath, string idOrKey, string linkId, CancellationToken cancellationToken = default);
    Task<List<BoardCommitDto>?> GetCommitsAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default);
    Task<BoardCommitDto?> LinkCommitAsync(string projectPath, string idOrKey, string sha, CancellationToken cancellationToken = default, string? gitWorkingDirectory = null, string? sessionId = null);
    Task<bool> UnlinkCommitAsync(string projectPath, string idOrKey, string sha, CancellationToken cancellationToken = default);
    Task<SandboxDiffResponse?> GetCommitDiffAsync(string projectPath, string idOrKey, string sha, CancellationToken cancellationToken = default);

    Task<List<BoardSessionDto>?> GetSessionsAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default);
    Task<BoardSessionDto?> LinkSessionAsync(string projectPath, string idOrKey, string sessionId, string? tabId, string selection, string cli, string displayName, string origin, CancellationToken cancellationToken = default);
    /// <summary>Attach the caller's session; work explicitly declares a discussion's authorized implementation on this card.</summary>
    Task<BoardSessionDto?> AttachSessionAsync(string projectPath, string idOrKey, string sessionId, string? tabId, CancellationToken cancellationToken = default, bool work = false);
    Task<BoardSessionDto?> RenameSessionAsync(string projectPath, string idOrKey, string sessionId, string displayName, CancellationToken cancellationToken = default);
    Task<bool> UnlinkSessionAsync(string projectPath, string idOrKey, string sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves a lane: by id anywhere in the project (lane ids are project-unique), else by
    /// case-insensitive name on the given board (null = the default board).
    /// </summary>
    Task<BoardColumnRecord?> FindColumnAsync(string projectPath, string idOrName, CancellationToken cancellationToken = default, string? boardId = null);
    Task<BoardCardRecord?> FindCardAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default);
}

public sealed partial class BoardService(
    IBoardStore store,
    IBoardCommitService commits,
    IBoardLiveSessionProbe liveSessions,
    BoardSearchService? searchService = null,
    PostProcessing.BoardGhostService? ghosts = null, VibeRails.Launches.ILaunchStore? launchRuns = null) : IBoardService
{
    // Raised 2026-09-17 (description 20k→100k, comment 10k→50k, attachments 12→40 per card): the
    // first agents to work cards split multi-part reports across comments and hit the old caps.
    public const int MaxTitleLength = 300;
    public const int MaxDescriptionLength = BoardCardLimits.MaxDescriptionLength;
    public const int MaxCommentLength = 50_000;
    public const int MaxTags = 20;
    public const int MaxTagLength = 40;
    public const int MaxAttachmentsPerCard = BoardAttachmentData.MaxAttachmentsPerCard;
    public const int MaxColumnNameLength = 60;
    public const int MaxBoardNameLength = 60;
    public const int MaxSessionIdLength = 36;
    public static readonly IReadOnlyList<int> AllowedPoints = [1, 2, 3, 5, 8, 13];

    // ------------------------------------------------------------------ boards

    private async Task EnsureDefaultBoardAsync(string projectPath, CancellationToken cancellationToken)
    {
        await store.EnsureDefaultColumnsAsync(projectPath, cancellationToken);
    }

    public async Task<BoardListResponse> GetBoardsAsync(string projectPath, CancellationToken cancellationToken = default)
    {
        await EnsureDefaultBoardAsync(projectPath, cancellationToken);
        return await GetExistingBoardsAsync(projectPath, cancellationToken);
    }

    public async Task<BoardListResponse> GetExistingBoardsAsync(string projectPath, CancellationToken cancellationToken = default)
    {
        var boards = await store.GetBoardsAsync(projectPath, cancellationToken);
        return await BoardListAsync(projectPath, boards, cancellationToken);
    }

    private async Task<BoardListResponse> BoardListAsync(string projectPath, IReadOnlyList<BoardRecord> boards, CancellationToken cancellationToken)
    {
        var columns = await store.GetAllColumnsAsync(projectPath, cancellationToken);
        var counts = await store.CountCardsByBoardAsync(projectPath, cancellationToken);
        var providers = await store.DedicatedProvidersAsync(cancellationToken);
        var shared = await store.GetSharedBoardOriginsAsync(projectPath, cancellationToken);
        return new BoardListResponse(boards.Select(board => WithShared(WithProvider(ToDto(board, columns, counts), providers.GetValueOrDefault(board.Id)),
            shared.GetValueOrDefault(board.Id))).ToList());
    }

    /// <summary>A copy imported from another account's shared board (VB-52): read-only, no sync (VIBE-235).</summary>
    private static BoardSummaryResponse WithShared(BoardSummaryResponse board, string? remoteBoardId) => remoteBoardId is null ? board
        : board with { Shared = true, SharedUrl = BoardSyncEndpoint.BoardPage(ParserConfigs.GetFrontendUrl(), remoteBoardId) };

    /// <summary>A dedicated tracker board names its provider; IsJiraBoard stays for older clients.</summary>
    private static BoardSummaryResponse WithProvider(BoardSummaryResponse board, string? provider) =>
        board with { IsJiraBoard = provider == TrackerProviders.Jira, RemoteProvider = provider };

    public async Task<BoardSummaryResponse> CreateBoardAsync(string projectPath, CreateBoardRequest request, CancellationToken cancellationToken = default)
    {
        var name = NormalizeBoardName(request.Name) ?? throw new BoardValidationException("A board needs a name.");
        // Board and prefix are one write: a failure cannot leave the board without the prefix it was created with.
        var prefix = string.IsNullOrWhiteSpace(request.DisplayPrefix) ? null : BoardDisplayIds.NormalizePrefix(request.DisplayPrefix);
        var board = await store.CreateBoardAsync(projectPath, name, prefix, cancellationToken);
        var columns = await store.GetColumnsAsync(projectPath, cancellationToken, board.Id);
        return ToDto(board, columns, new Dictionary<string, int>());
    }

    public async Task<BoardListResponse> ReorderBoardsAsync(string projectPath, IReadOnlyList<string> orderedIds, CancellationToken cancellationToken = default)
    {
        var boards = await store.ReorderBoardsAsync(projectPath, orderedIds, cancellationToken);
        return await BoardListAsync(projectPath, boards, cancellationToken);
    }

    public async Task<BoardSummaryResponse?> UpdateBoardAsync(string projectPath, string boardId, UpdateBoardRequest request, CancellationToken cancellationToken = default)
    {
        // Omitted fields stay null so the store keeps them inside its transaction; a concurrent rename
        // is not undone by a prefix-only save. An empty prefix resets the board to the repository default.
        var name = request.Name is null ? null : NormalizeBoardName(request.Name) ?? throw new BoardValidationException("A board needs a name.");
        var prefix = request.DisplayPrefix is null ? null
            : request.DisplayPrefix.Trim().Length == 0 ? string.Empty
            : BoardDisplayIds.NormalizePrefix(request.DisplayPrefix);
        var board = await store.RenameBoardAsync(projectPath, boardId, name, prefix, cancellationToken);
        if (board is null)
            return null;
        var columns = await store.GetColumnsAsync(projectPath, cancellationToken, board.Id);
        var counts = await store.CountCardsByBoardAsync(projectPath, cancellationToken);
        return WithProvider(ToDto(board, columns, counts), await store.DedicatedProviderAsync(projectPath, board.Id, cancellationToken));
    }

    public async Task<DeleteBoardResponse?> DeleteBoardAsync(string projectPath, string boardId, CancellationToken cancellationToken = default)
    {
        var result = await store.DeleteBoardAsync(projectPath, boardId, cancellationToken);
        return result is null ? null : new DeleteBoardResponse(true, result.DeletedColumns, result.DeletedCards);
    }

    public async Task<IReadOnlyList<BoardHistoryRecord>?> GetHistoryAsync(string projectPath, string boardId, string? cardId, int offset, CancellationToken cancellationToken = default)
    {
        var rows = await store.GetHistoryAsync(projectPath, boardId, cardId, offset, cancellationToken);
        if (rows is null)
            return null;
        // An agent entry recorded under a generic label resolves through its session, exactly as
        // comments do, so History names the CLI that made the change rather than "Agent".
        var authors = new Dictionary<string, BoardAuthor?>();
        var result = new List<BoardHistoryRecord>(rows.Count);
        foreach (var row in rows)
        {
            if (row.AuthorKind is null || string.IsNullOrWhiteSpace(row.AuthorSessionId))
            {
                result.Add(row);
                continue;
            }
            var resolved = await ResolveAuthorAsync(new BoardAuthor(row.AuthorKind, row.Author, null, row.AuthorSessionId), authors, cancellationToken);
            result.Add(row with { Author = resolved.Label });
        }
        return result;
    }

    public async Task<BoardRecord?> FindBoardAsync(string projectPath, string idOrName, CancellationToken cancellationToken = default)
    {
        var wanted = idOrName?.Trim() ?? string.Empty;
        if (wanted.Length == 0)
            return null;
        await EnsureDefaultBoardAsync(projectPath, cancellationToken);
        var boards = await store.GetBoardsAsync(projectPath, cancellationToken);
        var byId = boards.FirstOrDefault(b => string.Equals(b.Id, wanted, StringComparison.Ordinal));
        if (byId is not null)
            return byId;
        var matches = boards.Where(b => string.Equals(b.Name, wanted, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length > 1)
            throw new BoardValidationException($"Board name '{wanted}' is ambiguous. Use a board ID from list_boards.");
        return matches.FirstOrDefault();
    }

    // ------------------------------------------------------------------ columns

    public async Task<BoardColumnListResponse> GetColumnsAsync(string projectPath, CancellationToken cancellationToken = default, string? boardId = null)
    {
        await EnsureDefaultBoardAsync(projectPath, cancellationToken);
        var columns = await store.GetColumnsAsync(projectPath, cancellationToken, boardId);
        return new BoardColumnListResponse(columns.Select(ToDto).ToList());
    }

    public async Task<BoardColumnResponse> CreateColumnAsync(string projectPath, CreateBoardColumnRequest request, CancellationToken cancellationToken = default)
    {
        var name = NormalizeColumnName(request.Name) ?? "New lane";
        var color = NormalizeColor(request.Color) ?? "#64748b";
        await EnsureDefaultBoardAsync(projectPath, cancellationToken);
        var column = await store.CreateColumnAsync(projectPath, name, color, cancellationToken, NormalizeBoardId(request.BoardId),
            isDefaultForNewCards: request.IsDefaultForNewCards);
        return ToDto(column);
    }

    public async Task<BoardColumnResponse?> UpdateColumnAsync(string projectPath, string columnId, UpdateBoardColumnRequest request, CancellationToken cancellationToken = default)
    {
        var name = request.Name is null ? null : NormalizeColumnName(request.Name);
        if (request.Name is not null && name is null)
            throw new BoardValidationException("Lane name cannot be empty.");
        var color = request.Color is null ? null : NormalizeColor(request.Color);
        if (request.Color is not null && color is null)
            throw new BoardValidationException("Lane color must be a hex color like #3b82f6.");
        var column = await store.UpdateColumnAsync(projectPath, columnId, name, color, cancellationToken, request.IsDefaultForNewCards);
        return column is null ? null : ToDto(column);
    }

    public async Task<DeleteBoardColumnResponse?> DeleteColumnAsync(string projectPath, string columnId, CancellationToken cancellationToken = default)
    {
        var result = await store.DeleteColumnAsync(projectPath, columnId, cancellationToken);
        return result is null ? null : new DeleteBoardColumnResponse(true, result.MovedToColumnId, result.MovedCards);
    }

    public async Task<BoardColumnListResponse> ReorderColumnsAsync(string projectPath, IReadOnlyList<string> orderedIds, CancellationToken cancellationToken = default, string? boardId = null)
    {
        var columns = await store.ReorderColumnsAsync(projectPath, orderedIds, cancellationToken, NormalizeBoardId(boardId));
        return new BoardColumnListResponse(columns.Select(ToDto).ToList());
    }

    public async Task<BoardColumnRecord?> FindColumnAsync(string projectPath, string idOrName, CancellationToken cancellationToken = default, string? boardId = null)
    {
        var wanted = idOrName?.Trim() ?? string.Empty;
        if (wanted.Length == 0)
            return null;
        await EnsureDefaultBoardAsync(projectPath, cancellationToken);
        var everywhere = await store.GetAllColumnsAsync(projectPath, cancellationToken);
        var byId = everywhere.FirstOrDefault(c => string.Equals(c.Id, wanted, StringComparison.Ordinal));
        if (byId is not null)
            return byId;
        var columns = await store.GetColumnsAsync(projectPath, cancellationToken, NormalizeBoardId(boardId));
        return columns.FirstOrDefault(c => string.Equals(c.Name, wanted, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ cards

    public async Task<BoardCardListResponse> GetCardsAsync(string projectPath, CancellationToken cancellationToken = default, string? boardId = null,
        bool descriptions = true)
    {
        var cards = await store.GetCardsAsync(projectPath, cancellationToken, NormalizeBoardId(boardId), descriptions);
        return await GetCardListResponseAsync(projectPath, cards, cancellationToken);
    }

    private async Task<BoardCardListResponse> GetCardListResponseAsync(string projectPath, IReadOnlyList<BoardCardRecord> cards, CancellationToken cancellationToken)
    {
        var live = await liveSessions.GetLiveSessionsAsync(cancellationToken);
        var activeByCard = new Dictionary<string, (string SessionId, string TabId)>(StringComparer.Ordinal);
        var waiting = (await GetWaitingLaunchCardsAsync(projectPath, cards.Select(c => c.Id).ToList(), cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var automationCards = (await GetRunningLaunchesAsync(projectPath, cancellationToken))
            .Select(run => run.CardId).ToHashSet(StringComparer.Ordinal);
        var agentCards = cards.Where(card => card.WorkflowMode == BoardWorkflowModes.Agent)
            .Select(card => card.Id).ToHashSet(StringComparer.Ordinal);
        if (live.Count > 0)
        {
            var sessions = await store.GetSessionsForProjectAsync(projectPath, cancellationToken);
            var automationIds = await store.GetAutomationSessionIdsAsync(projectPath,
                sessions.Where(s => live.ContainsKey(s.SessionId)).Select(s => s.SessionId).ToList(), cancellationToken);
            foreach (var session in sessions)
            {
                if (!live.TryGetValue(session.SessionId, out var tabId)) continue;
                // A lane Automation (and the CLI it spawned) is linked to the card it came from but
                // is never the card's working agent: once the launched agent's tab is gone the card
                // is back to Start work, not "Go to agent" into the review terminal (VB-6Q8ZS-68).
                if (IsAutomation(session, automationIds))
                    automationCards.Add(session.CardId);
                else if (IsWorkflowAgent(session.Origin, agentCards.Contains(session.CardId)) && !activeByCard.ContainsKey(session.CardId))
                    activeByCard[session.CardId] = (session.SessionId, tabId);
            }
        }

        var tiles = await GetCardTileSummariesAsync(projectPath, cards, cancellationToken);
        return new BoardCardListResponse(tiles.Select(card =>
        {
            activeByCard.TryGetValue(card.Id, out var active);
            return card with { ActiveSessionId = active.SessionId, ActiveTabId = active.TabId,
                HasActiveAutomation = automationCards.Contains(card.Id), HasWaitingAutomation = waiting.Contains(card.Id) };
        }).ToList());
    }

    private async Task<List<BoardCardSummaryResponse>> GetCardTileSummariesAsync(string projectPath,
        IReadOnlyList<BoardCardRecord> cards, CancellationToken cancellationToken)
    {
        var ids = cards.Select(card => card.Id).ToList();
        var desktopCards = await store.GetDesktopActivityAsync(projectPath, ids, DateTime.UtcNow, cancellationToken);
        var issueUrls = await GetRemoteIssueUrlsAsync(projectPath, cards, cancellationToken);
        var skips = await GetAgentSkipsAsync(projectPath, ids, cancellationToken);
        return cards.Select(card =>
        {
            var desktop = desktopCards?.GetValueOrDefault(card.Id);
            return ToSummary(card, null, null) with
            {
                HasActiveDesktopAgent = desktop?.IsActive == true, DesktopAppName = desktop?.AppName,
                RemoteIssueUrl = issueUrls.GetValueOrDefault(card.Id), AgentSkip = skips.GetValueOrDefault(card.Id)
            };
        }).ToList();
    }

    /// <summary>The newest open agent skip per card, with how many are open (VIBE-338).</summary>
    private async Task<Dictionary<string, BoardAgentSkipDto>> GetAgentSkipsAsync(string projectPath, IReadOnlyList<string> cardIds, CancellationToken cancellationToken) =>
        (await store.GetOpenAgentSkipsAsync(projectPath, cardIds, cancellationToken))
            .GroupBy(skip => skip.CardId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group =>
            {
                var newest = group.First();
                return new BoardAgentSkipDto(newest.StepName, newest.Reason, newest.Author.Label, newest.CreatedUtc, group.Count());
            }, StringComparer.Ordinal);

    /// <summary>
    /// Lane tile links for one list or page, keyed by card id. Each tracker's connections are read
    /// once per response, and only when a card links to it, never per card.
    /// </summary>
    private async Task<Dictionary<string, string>> GetRemoteIssueUrlsAsync(string projectPath, IReadOnlyList<BoardCardRecord> cards, CancellationToken cancellationToken)
    {
        var urls = new Dictionary<string, string>(StringComparer.Ordinal);
        // Jira first, matching ToSummary's RemoteProvider.
        var jiraCards = cards.Where(card => card.JiraIssueKey is not null && card.JiraConnectionId is not null).ToList();
        var adoCards = cards.Where(card => card.JiraIssueKey is null && card.AdoWorkItemId is not null && card.AdoConnectionId is not null).ToList();
        if (jiraCards.Count > 0)
        {
            var connections = ProjectConnections(await store.GetJiraConnectionsAsync(cancellationToken), projectPath, c => c.Id, c => c.ProjectPath);
            foreach (var card in jiraCards)
                if (connections.TryGetValue(card.JiraConnectionId!, out var connection) && JiraIssueUrl(connection, card.JiraIssueKey!) is { } url)
                    urls[card.Id] = url;
        }
        if (adoCards.Count > 0)
        {
            var connections = ProjectConnections(await store.GetAdoConnectionsAsync(cancellationToken), projectPath, c => c.Id, c => c.ProjectPath);
            foreach (var card in adoCards)
                if (connections.TryGetValue(card.AdoConnectionId!, out var connection) && AdoWorkItemUrl(connection, card.AdoWorkItemId!.Value) is { } url)
                    urls[card.Id] = url;
        }
        return urls;
    }

    private static Dictionary<string, T> ProjectConnections<T>(IReadOnlyList<T> connections, string projectPath, Func<T, string> id, Func<T, string> project)
    {
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var connection in connections)
            if (IsProject(project(connection), projectPath))
                result.TryAdd(id(connection), connection);
        return result;
    }

    /// <inheritdoc />
    public async Task<BoardCardResponse?> SetCardPinnedAsync(string projectPath, string idOrKey, bool pinned, CancellationToken cancellationToken = default) =>
        await store.SetCardPinnedAsync(projectPath, idOrKey, pinned, cancellationToken)
            ? await GetCardAsync(projectPath, idOrKey, cancellationToken) : null;

    public async Task<BoardCardResponse?> GetCardAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default)
    {
        var detail = await store.GetCardDetailAsync(projectPath, idOrKey, cancellationToken);
        return detail is null ? null : await ToDetailAsync(detail, cancellationToken);
    }

    public Task<BoardCardRecord?> FindCardAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default) =>
        store.FindCardAsync(projectPath, idOrKey, cancellationToken);

    public async Task<BoardCardResponse> CreateCardAsync(string projectPath, CreateBoardCardRequest request, CancellationToken cancellationToken = default, BoardAuthor? author = null, string? desktopAppName = null)
    {
        var title = NormalizeTitle(request.Title) ?? throw new BoardValidationException("Title is required.");
        var workflowMode = NormalizeWorkflowMode(request.WorkflowMode);
        var managerSelection = NormalizeAssignee(request.ManagerSelection);
        ValidateManager(workflowMode, managerSelection);
        var managerOptions = NormalizeManagerOptions(managerSelection,
            await WithLaunchDefaultsAsync(managerSelection, request.ManagerBaseLlmOptions, cancellationToken));
        var assignee = NormalizeAssignee(request.Assignee);
        var options = NormalizeBaseOptions(assignee,
            await WithLaunchDefaultsAsync(assignee, request.BaseLlmOptions, cancellationToken));
        // A brand-new project's first card may arrive over MCP before anything listed the lanes.
        await EnsureDefaultBoardAsync(projectPath, cancellationToken);
        var card = await store.CreateCardAsync(projectPath, new NewBoardCard(
            request.ColumnId,
            title,
            NormalizeDescription(request.Description),
            assignee,
            NormalizePriority(request.Priority) ?? BoardPriorities.Default,
            NormalizePoints(request.Points),
            NormalizeTags(request.Tags) ?? [],
            request.Blocked ?? false,
            options,
            Type: NormalizeCardType(request.Type) ?? BoardCardTypes.Default,
            BoardId: NormalizeBoardId(request.BoardId), Flagged: request.Flagged ?? false,
            DisplayId: request.DisplayId is null ? null : BoardDisplayIds.Normalize(request.DisplayId), LinkedCardIds: request.LinkedCardIds,
            // The board UI and a synced pull omit this. Only the MCP create path sets it, and only
            // when that call's author is an agent, so a later edit cannot relabel a human card.
            // The agent's name and session go with the mark; the store drops them without it.
            AgentMade: request.AgentMade == true && author?.Kind == BoardAuthor.AgentKind,
            AgentMadeBy: request.AgentMadeBy, AgentMadeSessionId: request.AgentMadeSessionId,
            WorkflowMode: workflowMode, ManagerSelection: managerSelection, ManagerBaseLlmOptions: managerOptions,
            DesktopAppName: desktopAppName) { EpicCards = ToEpicItems(request.EpicCards) }, cancellationToken, author);
        return (await GetCardAsync(projectPath, card.Id, cancellationToken))!;
    }

    public async Task<BoardCardResponse?> UpdateCardAsync(string projectPath, string idOrKey, UpdateBoardCardRequest request, CancellationToken cancellationToken = default, BoardAuthor? author = null)
    {
        var flagReason = BoardAttention.NormalizeReason(request.Flagged, request.FlagReason, author);
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (existing is null)
            return null;

        var description = request.Description;
        string? addition = null;
        if (request.DescriptionAppend is not null)
        {
            if (description is not null)
                throw new BoardValidationException("Pass either description (replace) or descriptionAppend (append), not both.");
            addition = NormalizeDescription(request.DescriptionAppend);
            if (addition.Length == 0)
                throw new BoardValidationException("Nothing to append.");
        }

        string? title = null;
        if (request.Title is not null)
            title = NormalizeTitle(request.Title) ?? throw new BoardValidationException("Title cannot be empty.");
        string? priority = null;
        if (request.Priority is not null)
            priority = NormalizePriority(request.Priority) ?? throw new BoardValidationException($"Priority must be one of: {string.Join(", ", BoardPriorities.All)}.");
        string? type = null;
        if (request.Type is not null)
            type = NormalizeCardType(request.Type) ?? throw new BoardValidationException($"Type must be one of: {string.Join(", ", BoardCardTypes.All)}.");

        // Points: "" or null clears; omitted stays Undefined and leaves the value alone.
        // Assignee: "" clears; null or omitted leaves it alone. The patch carries clear flags.
        var clearPoints = IsClearValue(request.Points);
        var points = clearPoints ? null : NormalizePoints(request.Points);
        var clearAssignee = request.Assignee is not null && string.IsNullOrWhiteSpace(request.Assignee);
        var assignee = clearAssignee ? null : NormalizeAssignee(request.Assignee);
        var finalAssignee = clearAssignee ? null : assignee ?? existing.Assignee;
        var assigneeChanged = !string.Equals(finalAssignee, existing.Assignee, StringComparison.Ordinal);
        var requestedOptions = assigneeChanged && !request.ClearBaseLlmOptions
            ? await WithLaunchDefaultsAsync(finalAssignee, request.BaseLlmOptions, cancellationToken)
            : request.BaseLlmOptions;
        var options = request.ClearBaseLlmOptions ? null : NormalizeBaseOptions(finalAssignee, requestedOptions);
        var clearOptions = request.ClearBaseLlmOptions || assigneeChanged
            || (request.BaseLlmOptions is not null && options is null);
        if (options is not null) clearOptions = false;
        if (request.ClearManagerBaseLlmOptions && request.ManagerBaseLlmOptions is not null)
            throw new BoardValidationException("Supply managerBaseLlmOptions or clearManagerBaseLlmOptions, not both.");
        var workflowMode = request.WorkflowMode is null ? existing.WorkflowMode : NormalizeWorkflowMode(request.WorkflowMode);
        var clearManager = request.ManagerSelection is not null && string.IsNullOrWhiteSpace(request.ManagerSelection);
        var managerSelection = clearManager ? null : NormalizeAssignee(request.ManagerSelection);
        var finalManager = clearManager ? null : managerSelection ?? existing.ManagerSelection;
        ValidateManager(workflowMode, finalManager);
        var managerChanged = !string.Equals(finalManager, existing.ManagerSelection, StringComparison.Ordinal);
        var requestedManagerOptions = managerChanged && !request.ClearManagerBaseLlmOptions
            ? await WithLaunchDefaultsAsync(finalManager, request.ManagerBaseLlmOptions, cancellationToken)
            : request.ManagerBaseLlmOptions;
        var managerOptions = NormalizeManagerOptions(finalManager, requestedManagerOptions);
        var clearManagerOptions = request.ClearManagerBaseLlmOptions || managerChanged
            || (request.ManagerBaseLlmOptions is not null && managerOptions is null);
        if (managerOptions is not null) clearManagerOptions = false;
        var patch = new BoardCardPatch(
            Title: title,
            Description: description is null ? null : NormalizeDescription(description),
            DescriptionAppend: addition,
            Assignee: assignee,
            ClearAssignee: clearAssignee,
            Priority: priority,
            Points: points,
            ClearPoints: clearPoints,
            Tags: NormalizeTags(request.Tags),
            Blocked: request.Blocked,
            ColumnId: request.ColumnId,
            BaseLlmOptions: options,
            ClearBaseLlmOptions: clearOptions,
            Type: type, Flagged: request.Flagged, DisplayId: request.DisplayId is null ? null : BoardDisplayIds.Normalize(request.DisplayId), FlagReason: flagReason,
            WorkflowMode: request.WorkflowMode is null ? null : workflowMode,
            ManagerSelection: managerSelection, ClearManagerSelection: clearManager,
            ManagerBaseLlmOptions: managerOptions, ClearManagerBaseLlmOptions: clearManagerOptions,
            ClearGhost: request.ClearGhost) { EpicText = request.EpicText is null ? null : NormalizeDescription(request.EpicText) };
        var updated = await store.UpdateCardAsync(projectPath, existing.Id, patch, cancellationToken, author);
        if (updated is null) return null;
        var detail = await store.GetCardDetailAsync(projectPath, updated.Id, cancellationToken);
        return detail is null ? null : await ToDetailAsync(detail with { Card = updated }, cancellationToken);
    }

    public async Task<bool> DeleteCardAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default, BoardAuthor? author = null)
    {
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        return existing is not null && await store.DeleteCardAsync(projectPath, existing.Id, cancellationToken, author);
    }

    public async Task<BoardCardResponse?> MoveCardAsync(string projectPath, string idOrKey, string columnIdOrName, int? position, CancellationToken cancellationToken = default, BoardAuthor? author = null) =>
        (await MoveCardAsync(projectPath, idOrKey, new BoardCardMoveRequest(columnIdOrName, position, Author: author), cancellationToken))?.Card;

    // ------------------------------------------------------------------ rails

    public async Task<BoardCommentDto?> AddCommentAsync(string projectPath, string idOrKey, BoardAuthor author, string body, CancellationToken cancellationToken = default, bool syncToJira = true)
    {
        var text = NormalizeCommentBody(body, "Comment");
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (existing is null)
            return null;
        author = author with { Purpose = author.Kind == BoardAuthor.AgentKind && author.SessionId is { } session
            ? await FindAgentPurposeAsync(projectPath, existing.Id, session, cancellationToken) : null };
        var comment = await store.AddCommentAsync(projectPath, existing.Id, author, text, cancellationToken, syncToJira);
        return comment is null ? null : ToDto(comment);
    }

    /// <summary>
    /// A saved review or review origin first; otherwise the purpose snapshotted on the preset of the
    /// launch run that started this session for this card (VIBE-296). Retired Job and Environment
    /// purposes are no longer consulted.
    /// </summary>
    private async Task<string?> FindAgentPurposeAsync(string projectPath, string cardId, string sessionId, CancellationToken cancellationToken)
    {
        if (await store.FindSessionPurposeAsync(projectPath, cardId, sessionId, cancellationToken) is { } purpose) return purpose;
        if (launchRuns is null) return null;
        var run = (await launchRuns.GetBoardRunsAsync(Launches.LaunchService.ProjectKey(projectPath), cardId,
            sessionId: sessionId, ct: cancellationToken)).FirstOrDefault();
        return run?.Snapshot.Preset?.Purpose is { } snapshotted && VibeRails.DTOs.AgentPurpose.IsValid(snapshotted) ? snapshotted : null;
    }

    public async Task<BoardCommentDto?> AddNoteAsync(string projectPath, string idOrKey, BoardAuthor author, string body, CancellationToken cancellationToken = default, bool syncToJira = true)
    {
        return await AddCommentAsync(projectPath, idOrKey, author, NormalizeCommentBody(body, "Note"), cancellationToken, syncToJira);
    }

    public async Task<List<BoardCommentDto>?> GetNotesAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default)
    {
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (existing is null)
            return null;
        var notes = await store.GetNotesAsync(projectPath, existing.Id, cancellationToken);
        // The whole discussion, which a Research comment is not (VIBE-410): it is a version of the card's
        // research, and listing it here would hand an agent the first findings after they were corrected.
        return notes.Where(note => !BoardResearchText.IsAutomatic(note.Author)).Select(ToDto).ToList();
    }

    public async Task<BoardAttachmentDto?> AddAttachmentAsync(string projectPath, string idOrKey, AddBoardAttachmentRequest request, CancellationToken cancellationToken = default)
    {
        var content = DecodeAttachmentDataUrl(request.DataUrl);
        var card = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (card is null)
            return null;
        var name = NormalizeAttachmentName(request.Name);
        var mimeType = DetectAttachmentMimeType(name, content);
        // The browser's declared byte count and MIME type are never authoritative.
        var attachment = await store.AddAttachmentContentAsync(projectPath, card.Id, name, mimeType, content, cancellationToken);
        return attachment is null ? null : ToDto(attachment);
    }

    public async Task<BoardAttachmentDto?> AddTextAttachmentAsync(string projectPath, string idOrKey, string name, string text, CancellationToken cancellationToken = default)
    {
        var label = NormalizeAttachmentName(name);
        var extension = Path.GetExtension(label).ToLowerInvariant();
        if (extension is not (".md" or ".markdown" or ".txt"))
            throw new BoardValidationException("Agent attachments must be Markdown or TXT: name the file *.md or *.txt.");
        var body = (text ?? string.Empty).Replace("\r\n", "\n");
        if (body.Trim().Length == 0)
            throw new BoardValidationException("The attachment text cannot be empty.");
        if (body.Length > MaxAgentAttachmentTextCharacters)
            throw new BoardValidationException($"The attachment text is too long (max {MaxAgentAttachmentTextCharacters} characters).");
        var card = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (card is null)
            return null;
        var content = new System.Text.UTF8Encoding(false).GetBytes(body);
        var mimeType = DetectAttachmentMimeType(label, content);
        var attachment = await store.AddAttachmentContentAsync(projectPath, card.Id, label, mimeType, content, cancellationToken);
        return attachment is null ? null : ToDto(attachment);
    }

    public Task<BoardSessionOutcomeRecord?> FindSessionOutcomeAsync(string sessionId, CancellationToken cancellationToken = default) =>
        store.FindSessionOutcomeAsync(sessionId, cancellationToken);

    private static string NormalizeCommentBody(string? body, string what)
    {
        var text = body?.Trim() ?? string.Empty;
        if (text.Length == 0)
            throw new BoardValidationException($"{what} cannot be empty.");
        if (text.Length > MaxCommentLength)
            throw new BoardValidationException($"{what} is too long (max {MaxCommentLength} characters).");
        return text;
    }

    public async Task<bool> DeleteAttachmentAsync(string projectPath, string idOrKey, string attachmentId, CancellationToken cancellationToken = default)
    {
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        return existing is not null && await store.DeleteAttachmentAsync(projectPath, existing.Id, attachmentId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<BoardCodeLink?> LinkCodeAsync(string projectPath, string idOrKey, string url, CancellationToken cancellationToken = default)
    {
        var card = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (card is null) return null;
        var link = await store.AddCodeLinkAsync(projectPath, card.Id, url, cancellationToken);
        if (link is not null && ghosts is not null) await ghosts.RecheckAfterLinkAsync(projectPath, card.Id, cancellationToken);
        return link;
    }

    /// <inheritdoc />
    public async Task<bool> UnlinkCodeAsync(string projectPath, string idOrKey, string linkId, CancellationToken cancellationToken = default)
    {
        var card = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        return card is not null && await store.RemoveCodeLinkAsync(projectPath, card.Id, linkId, cancellationToken);
    }

    public async Task<List<BoardCommitDto>?> GetCommitsAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default)
    {
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (existing is null)
            return null;
        var list = await store.GetCommitsAsync(projectPath, existing.Id, cancellationToken);
        return list.Select(ToDto).ToList();
    }

    public async Task<BoardCommitDto?> LinkCommitAsync(string projectPath, string idOrKey, string sha, CancellationToken cancellationToken = default, string? gitWorkingDirectory = null, string? sessionId = null)
    {
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (existing is null)
            return null;
        // The MCP host supplies its own checkout, never a path supplied by the tool caller.
        // Capture everything before inserting the link, pinning reads to the resolved full sha.
        var (checkout, info) = await DescribeCommitAsync(gitWorkingDirectory ?? projectPath, projectPath, sha, cancellationToken);
        var diff = await commits.GetDiffAsync(checkout, info.Sha, cancellationToken);
        var snapshot = new SandboxDiffResponse(
            diff.Files.Select(f => new SandboxDiffFileResponse(f.FileName, f.Language, f.OriginalContent, f.ModifiedContent)).ToList(),
            diff.TotalChanges);
        var result = await store.AddCommitWithTargetsAsync(projectPath, existing.Id, info.Sha, info.Author, info.Message, info.CommittedUtc, snapshot, cancellationToken, sessionId);
        var record = result?.Commit;
        if (record is not null && ghosts is not null)
            foreach (var cardId in result!.CardIds)
                await ghosts.RecheckAfterLinkAsync(projectPath, cardId, cancellationToken);
        return record is null ? null : ToDto(record);
    }

    /// <summary>
    /// The caller's checkout first, then the card's own project repository when the checkout does
    /// not have the commit (VIBE-352): an agent working in several repositories links each one's
    /// commits to that project's cards. Both paths are server-derived, and the sha pins the content,
    /// so the snapshot is the same from either. Only a missing commit falls through; a git timeout
    /// or an invalid sha is reported as it is.
    /// </summary>
    private async Task<(string Checkout, BoardCommitInfo Info)> DescribeCommitAsync(string checkout, string projectPath,
        string sha, CancellationToken cancellationToken)
    {
        try
        {
            return (checkout, await commits.DescribeAsync(checkout, sha, cancellationToken));
        }
        catch (BoardCommitNotFoundException) when (!VibeRails.Utils.ProjectPathComparer.Matches(checkout, projectPath))
        {
            try
            {
                return (projectPath, await commits.DescribeAsync(projectPath, sha, cancellationToken));
            }
            catch (BoardCommitNotFoundException)
            {
                throw new BoardCommitNotFoundException(
                    $"Commit {sha.Trim()} was not found in this terminal's checkout ({checkout}) or in the card's project repository ({projectPath}).");
            }
        }
    }

    public async Task<bool> UnlinkCommitAsync(string projectPath, string idOrKey, string sha, CancellationToken cancellationToken = default)
    {
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (existing is null)
            return false;
        var fullSha = await ResolveUniqueLinkedShaAsync(projectPath, existing.Id, sha, cancellationToken);
        return fullSha is not null && await store.RemoveCommitAsync(projectPath, existing.Id, fullSha, cancellationToken);
    }

    public async Task<SandboxDiffResponse?> GetCommitDiffAsync(string projectPath, string idOrKey, string sha, CancellationToken cancellationToken = default)
    {
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (existing is null)
            return null;
        var fullSha = await ResolveUniqueLinkedShaAsync(projectPath, existing.Id, sha, cancellationToken)
            ?? throw new BoardValidationException("That commit is not linked to this card.");
        return await store.GetCommitSnapshotAsync(projectPath, existing.Id, fullSha, cancellationToken)
            ?? throw new BoardValidationException("This commit has no saved code snapshot. Unlink it and link it again while its checkout is available.");
    }

    public async Task<List<BoardSessionDto>?> GetSessionsAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default)
    {
        var detail = await store.GetCardDetailAsync(projectPath, idOrKey, cancellationToken);
        if (detail is null)
            return null;
        var live = await liveSessions.GetLiveSessionsAsync(cancellationToken);
        return await SessionDtosAsync(projectPath, detail.Sessions, live, cancellationToken);
    }

    public Task<BoardSessionDto?> LinkSessionAsync(string projectPath, string idOrKey, string sessionId, string? tabId, string selection, string cli, string displayName, string origin, CancellationToken cancellationToken = default) =>
        LinkSessionAsync(projectPath, idOrKey, sessionId, tabId, selection, cli, displayName, origin, cancellationToken, creationOnly: false);

    private async Task<BoardSessionDto?> LinkSessionAsync(string projectPath, string idOrKey, string sessionId, string? tabId,
        string selection, string cli, string displayName, string origin, CancellationToken cancellationToken, bool creationOnly)
    {
        var id = NormalizeSessionId(sessionId);
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (existing is null)
            return null;
        if (origin == BoardSessionRecord.ManualOrigin && !await store.IsSessionVisibleInProjectAsync(projectPath, id, cancellationToken))
            throw new BoardValidationException("Choose an existing session from this project.");
        var name = string.IsNullOrWhiteSpace(displayName) ? "Working session" : displayName.Trim();
        if (name.Length > 120) name = name[..120];
        var record = await store.LinkSessionAsync(projectPath, existing.Id, id, tabId, selection, cli, name, origin, cancellationToken, creationOnly);
        if (record is null)
            return null;
        var live = await liveSessions.GetLiveSessionsAsync(cancellationToken);
        return (await SessionDtosAsync(projectPath, [record], live, cancellationToken))[0];
    }

    public async Task<BoardSessionDto?> RenameSessionAsync(string projectPath, string idOrKey, string sessionId, string displayName, CancellationToken cancellationToken = default)
    {
        var name = displayName?.Trim() ?? string.Empty;
        if (name.Length == 0)
            throw new BoardValidationException("Session name cannot be empty.");
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (existing is null)
            return null;
        var record = await store.RenameSessionAsync(projectPath, existing.Id, sessionId, name, cancellationToken);
        if (record is null)
            return null;
        var live = await liveSessions.GetLiveSessionsAsync(cancellationToken);
        return (await SessionDtosAsync(projectPath, [record], live, cancellationToken))[0];
    }

    public async Task<bool> UnlinkSessionAsync(string projectPath, string idOrKey, string sessionId, CancellationToken cancellationToken = default)
    {
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        return existing is not null && await store.UnlinkSessionAsync(projectPath, existing.Id, sessionId, cancellationToken);
    }

    // ------------------------------------------------------------------ mapping

    private async Task<BoardCardResponse> ToDetailAsync(BoardCardDetailRecord detail, CancellationToken cancellationToken)
    {
        var desktopCards = await store.GetDesktopActivityAsync(detail.Card.ProjectPath, [detail.Card.Id], DateTime.UtcNow, cancellationToken);
        var desktop = desktopCards?.GetValueOrDefault(detail.Card.Id);
        var live = await liveSessions.GetLiveSessionsAsync(cancellationToken);
        var sessions = await SessionDtosAsync(detail.Card.ProjectPath, detail.Sessions, live, cancellationToken);
        var hasActiveAutomation = sessions.Any(s => s.Active && s.IsAutomation)
            || (await GetRunningLaunchesAsync(detail.Card.ProjectPath, cancellationToken))
                .Any(run => run.CardId == detail.Card.Id);
        // The working agent is the first live session that is not an Automation's (see GetCardListResponseAsync).
        var active = sessions.FirstOrDefault(s => s.Active && !s.IsAutomation && IsWorkflowAgent(s.Origin, detail.Card.WorkflowMode == BoardWorkflowModes.Agent));
        var summary = ToSummary(detail.Card, active?.Id, active?.TabId);
        // Older comments may have been written before their session was linked.
        // Resolve those labels on read without rewriting historical comment rows.
        var authors = new Dictionary<string, BoardAuthor?>();
        // Research comments are versions of the card's research (VIBE-410): the Research section and its
        // history show them, so the discussion does not.
        var comments = await ResolveAuthorsAsync(detail.Comments.Where(comment => !BoardResearchText.IsAutomatic(comment.Author)).ToList(), authors, cancellationToken);
        var notes = await ResolveAuthorsAsync(detail.Notes, authors, cancellationToken);
        var jiraUrl = summary.JiraIssueKey is null ? null : await GetJiraIssueUrlAsync(detail.Card.ProjectPath, detail.Card.Id, cancellationToken);
        IReadOnlyList<BoardJiraDeliveryDto> jiraDeliveries = summary.JiraIssueKey is null ? [] : (await store.GetJiraDeliveriesAsync(detail.Card.ProjectPath, detail.Card.Id, cancellationToken))
            .Select(d => new BoardJiraDeliveryDto(d.SourceId, d.Kind, d.Status, d.Message)).ToList();
        var epicCards = await GetLiveEpicCardsAsync(detail.Card.ProjectPath, detail.Epic is null ? detail.InEpics : [detail.Epic, .. detail.InEpics], cancellationToken);
        return new BoardCardResponse(
            summary.Id, summary.Key, summary.ColumnId, summary.Position, summary.Title, summary.Description,
            summary.Assignee, summary.Priority, summary.Points, summary.Tags, summary.Blocked, summary.CommentCount,
            summary.ActiveSessionId, summary.ActiveTabId, summary.CreatedAt, summary.UpdatedAt,
            comments,
            detail.Commits.Select(ToDto).ToList(),
            sessions,
            detail.Attachments.Select(ToDto).ToList(),
            detail.Card.BaseLlmOptions,
            notes, summary.Type, summary.BoardId, summary.Flagged, hasActiveAutomation, summary.DisplayId, summary.AgentMade,
            (await GetWaitingLaunchCardsAsync(detail.Card.ProjectPath, [detail.Card.Id], cancellationToken)).Count > 0,
            summary.AgentMadeBy, summary.AgentMadeSessionId, summary.JiraIssueKey,
            summary.WorkflowMode, summary.ManagerSelection, summary.ManagerBaseLlmOptions)
        {
            HasActiveDesktopAgent = desktop?.IsActive == true,
            DesktopAppName = desktop?.AppName,
            RemoteCreated = summary.RemoteCreated,
            JiraIssueUrl = jiraUrl,
            JiraDeliveries = jiraDeliveries,
            RemoteProvider = summary.RemoteProvider,
            RemoteIssueKey = summary.RemoteIssueKey,
            RemoteIssueUrl = summary.RemoteProvider switch
            {
                TrackerProviders.Jira => jiraUrl,
                TrackerProviders.Ado => await GetAdoWorkItemUrlAsync(detail.Card.ProjectPath, detail.Card.Id, cancellationToken),
                _ => null
            },
            RemoteDeliveries = summary.RemoteProvider switch
            {
                TrackerProviders.Jira => jiraDeliveries,
                TrackerProviders.Ado => (await store.GetAdoDeliveriesAsync(detail.Card.ProjectPath, detail.Card.Id, cancellationToken))
                    .Select(d => new BoardJiraDeliveryDto(d.SourceId, d.Kind, d.Status, d.Message)).ToList(),
                _ => []
            },
            CodeLinks = detail.CodeLinks,
            GhostReason = detail.Card.GhostReason,
            Pinned = detail.Card.Pinned,
            AgentSkip = (await GetAgentSkipsAsync(detail.Card.ProjectPath, [detail.Card.Id], cancellationToken)).GetValueOrDefault(detail.Card.Id),
            LinkedCards = detail.LinkedCards.Select(card => ToDto(card, detail.Card.ProjectPath)).ToList(),
            PreviousWork = BoardHandoffService.WithFileStatus(detail.PreviousWork, detail.Card.ProjectPath),
            Research = ToResearchDto(detail.Research),
            Epic = detail.Epic is null ? null : ToDto(detail.Epic, detail.Card.ProjectPath, epicCards),
            InEpics = ToMemberships(detail, epicCards),
            FileCandidates = detail.PreviousWork is null && detail.Commits.Count > 0
                ? await store.GetHandoffCandidatesAsync(detail.Card.ProjectPath, detail.Card.Id, cancellationToken) : []
        };
    }

    private async Task<string?> GetJiraIssueUrlAsync(string project, string cardId, CancellationToken ct)
    {
        var links = await store.GetJiraLinksForCardAsync(project, cardId, ct);
        if (links.Count == 0) return null;
        var connections = await store.GetJiraConnectionsAsync(ct);
        foreach (var link in links)
        {
            var connection = connections.FirstOrDefault(c => c.Id == link.SiteId && IsProject(c.ProjectPath, project));
            if (connection is not null && JiraIssueUrl(connection, link.IssueKey) is { } url) return url;
        }
        return null;
    }

    /// <summary>The work item page from the saved organization and project, never from a pulled value.</summary>
    private async Task<string?> GetAdoWorkItemUrlAsync(string project, string cardId, CancellationToken ct)
    {
        var links = await store.GetAdoLinksForCardAsync(project, cardId, ct);
        if (links.Count == 0) return null;
        var connections = await store.GetAdoConnectionsAsync(ct);
        foreach (var link in links)
        {
            var connection = connections.FirstOrDefault(c => c.Id == link.ConnectionId && IsProject(c.ProjectPath, project));
            if (connection is not null && AdoWorkItemUrl(connection, link.WorkItemId) is { } url) return url;
        }
        return null;
    }

    private static bool IsProject(string connectionProject, string project) =>
        string.Equals(BoardPaths.NormalizeProjectPath(connectionProject), BoardPaths.NormalizeProjectPath(project), BoardPaths.ProjectPathComparison);

    private static string? JiraIssueUrl(BoardJiraConnectionRecord connection, string issueKey)
    {
        try { return Jira.JiraSite.Parse(connection.SiteUrl).Origin + "/browse/" + Uri.EscapeDataString(issueKey); }
        catch (Jira.JiraConfigException) { return null; }
    }

    private static string? AdoWorkItemUrl(BoardAdoConnectionRecord connection, int workItemId) =>
        AzureDevOps.AdoBoardLink.IsOrganization(connection.Organization) && AzureDevOps.AdoBoardLink.IsName(connection.Project)
            ? AzureDevOps.AdoBoardLink.WorkItemUrl(connection.Organization, connection.Project, workItemId)
            : null;

    private async Task<List<BoardCommentDto>> ResolveAuthorsAsync(IReadOnlyList<BoardCommentRecord> rows, Dictionary<string, BoardAuthor?> authors, CancellationToken cancellationToken)
    {
        var result = new List<BoardCommentDto>(rows.Count);
        foreach (var row in rows)
            result.Add(ToDto(row with { Author = await ResolveAuthorAsync(row.Author, authors, cancellationToken) }));
        return result;
    }

    private async Task<BoardAuthor> ResolveAuthorAsync(BoardAuthor author, Dictionary<string, BoardAuthor?> authors, CancellationToken cancellationToken)
    {
        if (author.Kind != BoardAuthor.AgentKind || !BoardAuthor.IsGenericAgentLabel(author.Label)
            || string.IsNullOrWhiteSpace(author.SessionId))
            return author;
        if (!authors.TryGetValue(author.SessionId, out var resolved))
        {
            resolved = await store.FindSessionAuthorAsync(author.SessionId, cancellationToken);
            authors[author.SessionId] = resolved;
        }
        return resolved ?? author;
    }

    internal static BoardCardSummaryResponse ToSummary(BoardCardRecord card, string? activeSessionId, string? activeTabId) => new(
        card.Id, card.Key, card.ColumnId, card.Position, card.Title, card.Description, PresentAssignee(card.Assignee), card.Priority,
        card.Points, card.Tags.ToList(), card.Blocked, card.CommentCount, activeSessionId, activeTabId, card.CreatedUtc, card.UpdatedUtc,
        card.BaseLlmOptions, card.Type, card.BoardId, card.Flagged, DisplayId: card.DisplayId, AgentMade: card.AgentMade,
        AgentMadeBy: card.AgentMadeBy, AgentMadeSessionId: card.AgentMadeSessionId, JiraIssueKey: card.JiraIssueKey,
        WorkflowMode: card.WorkflowMode, ManagerSelection: PresentAssignee(card.ManagerSelection), ManagerBaseLlmOptions: card.ManagerBaseLlmOptions)
    {
        // Jira first, as the Jira fields always have been; a card is linked to one tracker in practice.
        RemoteProvider = card.JiraIssueKey is not null ? TrackerProviders.Jira : card.AdoWorkItemId is not null ? TrackerProviders.Ado : null,
        RemoteIssueKey = card.JiraIssueKey ?? (card.AdoWorkItemId is int id ? AzureDevOps.AdoFieldMapping.Key(id) : null),
        GhostReason = card.GhostReason,
        RemoteCreated = card.RemoteCreated,
        Pinned = card.Pinned
    };

    private static bool IsWorkflowAgent(string origin, bool agentWorkflow) => agentWorkflow
        ? origin == "agent_manager"
        : origin is not ("chat" or "code_review");

    private static string NormalizeWorkflowMode(string? value)
    {
        var mode = value?.Trim().ToLowerInvariant() ?? BoardWorkflowModes.Manual;
        if (mode is not (BoardWorkflowModes.Manual or BoardWorkflowModes.Agent))
            throw new BoardValidationException("Workflow must be manual or agent.");
        return mode;
    }

    // Whether an Agent card needs its own manager depends on its board (one with a board manager
    // does not) and on the AI board manager switch, so the store decides that inside the card's
    // write transaction. A manager the card does name must still be a launchable selection.
    private static void ValidateManager(string mode, string? selection)
    {
        if (mode == BoardWorkflowModes.Agent && !string.IsNullOrWhiteSpace(selection) && !BoardSelection.TryParse(selection, out _))
            throw new BoardValidationException("Choose a manager agent for the Agent workflow.");
    }

    private static BaseLlmOptions? NormalizeManagerOptions(string? selection, BaseLlmOptions? options)
    {
        if (options is null) return null;
        if (!BoardSelection.TryParse(selection, out var parsed) || parsed is null || (parsed.IsEnvironment || parsed.IsPreset))
            throw new BoardValidationException("Manager base options require a base CLI manager. Saved environments use their own launch settings.");
        return NormalizeBaseOptions(selection, options);
    }

    internal static BoardColumnResponse ToDto(BoardColumnRecord column) =>
        new(column.Id, column.Name, column.Position, column.Color, column.BoardId, column.IsDefaultForNewCards);

    internal static BoardSummaryResponse ToDto(BoardRecord board, IReadOnlyList<BoardColumnRecord> columns, IReadOnlyDictionary<string, int> counts) =>
        new(board.Id, board.Name, board.Position, board.CreatedUtc,
            counts.TryGetValue(board.Id, out var count) ? count : 0,
            columns.Where(c => c.BoardId == board.Id).OrderBy(c => c.Position).Select(ToDto).ToList(), board.EffectiveDisplayPrefix);

    internal static BoardCommentDto ToDto(BoardCommentRecord comment) =>
        new(comment.Id, new BoardAuthorDto(comment.Author.Kind, comment.Author.Label, comment.Author.Cli, comment.Author.SessionId), comment.Body, comment.CreatedUtc, BoardAttention.IsAttention(comment.Changes), BoardCommentPurpose.Read(comment.Changes), BoardJiraCommentPolicy.ShouldSync(comment.Changes));

    internal static BoardAttachmentDto ToDto(BoardAttachmentRecord attachment) =>
        new(attachment.Id, attachment.Name, attachment.DataUrl, attachment.MimeType, attachment.Bytes, attachment.CreatedUtc);

    internal static BoardCommitDto ToDto(BoardCommitRecord commit) =>
        new(commit.Sha, commit.ShortSha, commit.Author, commit.Message, commit.CommittedUtc, commit.LinkedUtc);

    internal static BoardSessionDto ToDto(BoardSessionRecord session, IReadOnlyDictionary<string, string> live)
    {
        var active = live.TryGetValue(session.SessionId, out var liveTab);
        return new BoardSessionDto(session.SessionId, active ? liveTab : session.TabId, session.DisplayName,
            session.Cli, session.Selection, session.Origin, session.CreatedUtc, active,
            session.Origin == BoardSessionRecord.AutomationOrigin);
    }

    private static bool IsAutomation(BoardSessionRecord session, IReadOnlySet<string>? automationIds) =>
        IsAutomationSession(session.Origin, session.SessionId, automationIds);

    /// <summary>
    /// The working-agent rule (VB-6Q8ZS-68): a session an Automation owns (its link origin, or a session an
    /// Automation run recorded) stays linked to the card it came from but is never the card's working agent,
    /// and never blocks Start work, which may launch an agent beside it. The card list, card detail, activity
    /// poll and launch gate all decide through this.
    /// </summary>
    internal static bool IsAutomationSession(string? origin, string sessionId, IReadOnlySet<string>? automationIds) =>
        origin is BoardSessionRecord.AutomationOrigin or "code_review" or "lane_review" || automationIds?.Contains(sessionId) == true;

    private async Task<List<BoardSessionDto>> SessionDtosAsync(string projectPath,
        IReadOnlyList<BoardSessionRecord> sessions, IReadOnlyDictionary<string, string> live, CancellationToken cancellationToken)
    {
        if (sessions.Count == 0) return [];
        var automationIds = await store.GetAutomationSessionIdsAsync(projectPath,
            sessions.Select(s => s.SessionId).ToList(), cancellationToken);
        var reviewIds = await store.GetReviewSessionIdsAsync(projectPath, sessions.Select(s => s.SessionId).ToList(), cancellationToken);
        var nonCodingIds = await store.GetNonCodingSessionIdsAsync(projectPath, sessions.Select(s => s.SessionId).ToList(), cancellationToken);
        return sessions.Select(s => ToDto(s, live) with { IsAutomation = IsAutomation(s, automationIds),
            IsReview = s.Origin == "code_review" || reviewIds.Contains(s.SessionId),
            IsNonCoding = nonCodingIds.Contains(s.SessionId) || reviewIds.Contains(s.SessionId) }).ToList();
    }

    // ------------------------------------------------------------------ normalisation

    /// <summary>
    /// Terminal sessions are <c>Guid.NewGuid().ToString()</c> (D format). Accept that or the
    /// 32-hex N form the Sessions form also recognises; reject everything else so a payload
    /// cannot be stored and later interpolated into the replay UI.
    /// </summary>
    internal static string NormalizeSessionId(string? sessionId)
    {
        var id = sessionId?.Trim() ?? string.Empty;
        if (id.Length == 0)
            throw new BoardValidationException("A session id is required.");
        if (id.Length > MaxSessionIdLength
            || (!Guid.TryParseExact(id, "D", out var guid) && !Guid.TryParseExact(id, "N", out guid))
            || guid == Guid.Empty)
            throw new BoardValidationException("That does not look like a session id.");
        return guid.ToString("D");
    }

    /// <summary>
    /// Short shas from the UI must resolve to exactly one linked commit — the same rule the
    /// snapshot reader uses — so an ambiguous prefix cannot delete every match.
    /// </summary>
    private async Task<string?> ResolveUniqueLinkedShaAsync(string projectPath, string cardId, string sha, CancellationToken cancellationToken)
    {
        var normalized = BoardCommitService.NormalizeSha(sha);
        var linked = await store.GetCommitsAsync(projectPath, cardId, cancellationToken);
        var matches = linked.Where(c => c.Sha.StartsWith(normalized, StringComparison.Ordinal)).ToList();
        if (matches.Count == 0)
            return null;
        if (matches.Count > 1)
            throw new BoardValidationException("That short sha matches more than one linked commit. Use the full sha.");
        return matches[0].Sha;
    }

    internal static string? NormalizeTitle(string? value)
    {
        var title = value?.Trim();
        if (string.IsNullOrEmpty(title))
            return null;
        if (title.Length > MaxTitleLength)
            throw new BoardValidationException($"Title is too long (max {MaxTitleLength} characters).");
        return title;
    }

    internal static string NormalizeDescription(string? value)
    {
        var text = (value ?? string.Empty).Replace("\r\n", "\n").Trim();
        if (text.Length > MaxDescriptionLength)
            throw new BoardValidationException($"Description is too long (max {MaxDescriptionLength} characters).");
        return text;
    }

    internal static string? NormalizePriority(string? value)
    {
        var priority = value?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(priority) ? null
            : BoardPriorities.IsValid(priority) ? priority
            : throw new BoardValidationException($"Priority must be one of: {string.Join(", ", BoardPriorities.All)}.");
    }

    internal static string? NormalizeCardType(string? value)
    {
        var type = value?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(type))
            return null;
        type = type switch
        {
            "research" or "research spike" or "spike" => BoardCardTypes.ResearchSpike,
            "chore/tech debt" or "chore / tech debt" or "tech debt" => BoardCardTypes.Chore,
            _ => type
        };
        return BoardCardTypes.IsValid(type)
            ? type
            : throw new BoardValidationException($"Type must be one of: {string.Join(", ", BoardCardTypes.All)}.");
    }

    /// <summary>
    /// The board filter for who created the card. Blank means every card; <c>agent</c> and
    /// <c>human</c> are the stored origins, and <c>jira</c> and <c>ado</c> are the cards linked to
    /// that tracker (human excludes both). Anything else is a bad request rather than a silent
    /// empty board.
    /// </summary>
    internal static string? NormalizeCardOrigin(string? value)
    {
        var origin = value?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(origin) ? null
            : origin is "agent" or "human" or "jira" or "ado" or "remote" ? origin
            : throw new BoardValidationException("Origin must be agent, human, jira, ado or remote.");
    }

    internal static bool IsClearValue(System.Text.Json.JsonElement element) =>
        element.ValueKind == System.Text.Json.JsonValueKind.Null
        || (element.ValueKind == System.Text.Json.JsonValueKind.String && string.IsNullOrWhiteSpace(element.GetString()));

    internal static int? NormalizePoints(System.Text.Json.JsonElement element)
    {
        int parsed;
        switch (element.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Null:
            case System.Text.Json.JsonValueKind.Undefined:
                return null;
            case System.Text.Json.JsonValueKind.Number:
                if (!element.TryGetInt32(out parsed))
                    throw new BoardValidationException("Points must be a whole number.");
                break;
            case System.Text.Json.JsonValueKind.String:
                var text = element.GetString()?.Trim();
                if (string.IsNullOrEmpty(text))
                    return null;
                if (!int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out parsed))
                    throw new BoardValidationException("Points must be a whole number.");
                break;
            default:
                throw new BoardValidationException("Points must be a whole number.");
        }
        if (!AllowedPoints.Contains(parsed))
            throw new BoardValidationException($"Points must be one of: {string.Join(", ", AllowedPoints)}.");
        return parsed;
    }

    // Saved assignees from before the Grok wire name was "grok" still parse. Present the
    // current key so a card assigned to base:grok-4.6 lines up with the picker.
    internal static string? PresentAssignee(string? assignee) =>
        BoardSelection.TryParse(assignee, out var selection) && selection is not null
            ? selection.Key
            : assignee;

    internal static string? NormalizeAssignee(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        if (!BoardSelection.TryParse(text, out var selection))
            throw new BoardValidationException("Assignee must be an LLM picker key like base:claude or env:7:codex.");
        return selection!.Key;
    }

    private static BaseLlmOptions? NormalizeBaseOptions(string? selection, BaseLlmOptions? options)
    {
        if (options is null || !BoardSelection.TryParse(selection, out var parsed) || parsed is null || (parsed.IsEnvironment || parsed.IsPreset))
            return null;
        try { return BaseLlmOptionsBuilder.Normalize(parsed.Llm, options); }
        catch (ArgumentException ex) { throw new BoardValidationException(ex.Message); }
    }

    private async Task<BaseLlmOptions?> WithLaunchDefaultsAsync(string? selection, BaseLlmOptions? options,
        CancellationToken cancellationToken)
    {
        // An explicit object (including empty) wins. Snapshot preferences only on assignment;
        // ordinary edits and launches must not silently change a card's saved configuration.
        if (options is not null || !BoardSelection.TryParse(selection, out var parsed) || parsed is null
            || parsed.IsEnvironment || parsed.IsPreset) return options;
        var json = await store.GetLaunchDefaultsJsonAsync(parsed.Llm, cancellationToken);
        return LlmPickerPreferenceService.ParseLaunchDefaults(parsed.Llm, json);
    }

    internal static IReadOnlyList<string>? NormalizeTags(List<string>? tags)
    {
        if (tags is null)
            return null;
        var cleaned = tags
            .Select(t => (t ?? string.Empty).Trim())
            .Where(t => t.Length > 0)
            .Select(t => t.Length > MaxTagLength ? t[..MaxTagLength] : t)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxTags)
            .ToList();
        return cleaned;
    }

    /// <summary>Empty and whitespace mean "the default board"; anything else is passed through trimmed.</summary>
    internal static string? NormalizeBoardId(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeBoardName(string? value)
    {
        var name = value?.Trim();
        if (string.IsNullOrEmpty(name))
            return null;
        if (name.Length > MaxBoardNameLength)
            throw new BoardValidationException($"Board name is too long (max {MaxBoardNameLength} characters).");
        return name;
    }

    private static string? NormalizeColumnName(string? value)
    {
        var name = value?.Trim();
        if (string.IsNullOrEmpty(name))
            return null;
        return name.Length > MaxColumnNameLength ? name[..MaxColumnNameLength] : name;
    }

    private static string? NormalizeColor(string? value)
    {
        var color = value?.Trim();
        if (string.IsNullOrEmpty(color))
            return null;
        return HexColorPattern().IsMatch(color) ? color.ToLowerInvariant() : null;
    }

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColorPattern();

    [GeneratedRegex(@"^data:image/(?<type>png|jpeg|jpg|gif|webp);base64,[A-Za-z0-9+/=\s]+$", RegexOptions.IgnoreCase)]
    private static partial Regex ImageDataUrlPattern();
}
