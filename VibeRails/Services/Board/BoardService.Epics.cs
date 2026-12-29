using VibeRails.DTOs;

namespace VibeRails.Services.Board;

public partial interface IBoardService
{
    /// <summary>
    /// Changes an epic card's list and nothing else in its description (VIBE-443). A replaced list
    /// must still read as the caller last saw it; otherwise this is a conflict.
    /// </summary>
    Task<BoardCardResponse?> UpdateEpicAsync(string projectPath, string idOrKey, UpdateBoardEpicRequest request,
        CancellationToken cancellationToken = default, BoardAuthor? author = null);
}

public sealed partial class BoardService
{
    public async Task<BoardCardResponse?> UpdateEpicAsync(string projectPath, string idOrKey, UpdateBoardEpicRequest request,
        CancellationToken cancellationToken = default, BoardAuthor? author = null)
    {
        if (request.Add is null == request.Items is null)
            throw new BoardValidationException("Send the cards to add, or the whole list with the list it replaces.");
        var edit = new BoardEpicEdit(ToEpicItems(request.Add), ToEpicItems(request.Items), ToEpicItems(request.Expected));
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (existing is null) return null;
        var updated = await store.UpdateCardAsync(projectPath, existing.Id, new BoardCardPatch { Epic = edit }, cancellationToken, author);
        return updated is null ? null : await GetCardAsync(projectPath, updated.Id, cancellationToken);
    }

    private static List<BoardEpicItem>? ToEpicItems(IReadOnlyList<BoardEpicItemRequest>? items)
    {
        if (items is null) return null;
        if (items.Count > BoardEpics.MaxCards)
            throw new BoardValidationException($"An epic can list up to {BoardEpics.MaxCards} cards.");
        return items.Select(item => new BoardEpicItem(EpicKey(item?.Key), item!.Ordered)).ToList();
    }

    // The key goes into the description as written, so only the shapes the list can read back are taken.
    private static string EpicKey(string? value)
    {
        var key = value?.Trim().ToUpperInvariant() ?? "";
        if (BoardKeys.TryParseStored(key, out var stored)) return stored;
        return BoardKeys.TryParse(key, out var prefix, out var number) ? BoardKeys.Format(prefix, number)
            : throw new BoardValidationException("Each card needs its key, such as VB-ABCDE-12.");
    }

    /// <summary>Which of these epics' cards an agent is on now. Only this project's sessions and desktop apps are known.</summary>
    private async Task<HashSet<string>> GetLiveEpicCardsAsync(string projectPath, IEnumerable<BoardEpicRecord> epics, CancellationToken cancellationToken)
    {
        var ids = epics.SelectMany(epic => epic.Items.Select(item => item.Card).Append(epic.Card))
            .Where(card => card is not null && IsProject(card.ProjectPath, projectPath)).Select(card => card!.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return ids;
        var live = await liveSessions.GetLiveSessionsAsync(cancellationToken);
        var working = new HashSet<string>(StringComparer.Ordinal);
        if (live.Count > 0)
        {
            var sessions = (await store.GetSessionsForProjectAsync(projectPath, cancellationToken))
                .Where(session => live.ContainsKey(session.SessionId) && ids.Contains(session.CardId)).ToList();
            var automations = await store.GetAutomationSessionIdsAsync(projectPath, sessions.Select(session => session.SessionId).ToList(), cancellationToken);
            foreach (var session in sessions)
                if (!IsAutomation(session, automations) && (IsWorkflowAgent(session.Origin, false) || IsWorkflowAgent(session.Origin, true)))
                    working.Add(session.CardId);
        }
        var desktops = await store.GetDesktopActivityAsync(projectPath, ids.ToList(), DateTime.UtcNow, cancellationToken);
        foreach (var (cardId, desktop) in desktops ?? new Dictionary<string, BoardDesktopActivity>())
            if (desktop.IsActive) working.Add(cardId);
        return working;
    }

    private async Task<IReadOnlyList<BoardEpicDto>?> ToEpicDtosAsync(string projectPath, IReadOnlyList<BoardEpicRecord>? epics, CancellationToken cancellationToken)
    {
        if (epics is null) return null;
        var live = await GetLiveEpicCardsAsync(projectPath, epics, cancellationToken);
        return epics.Select(epic => ToDto(epic, projectPath, live)).ToList();
    }

    private static BoardEpicDto ToDto(BoardEpicRecord epic, string projectPath, IReadOnlySet<string> live) =>
        new(ToDto(epic.Card, projectPath, live), epic.Items.Select(item => new BoardEpicItemDto(item.Item.Key, item.Item.Ordered, item.Item.Label,
            item.Card is null ? null : ToDto(item.Card, projectPath, live))).ToList());

    private static BoardEpicCardDto ToDto(BoardEpicCardRecord card, string projectPath, IReadOnlySet<string> live) =>
        new(card.Id, card.Key, card.DisplayId, card.Title, card.BoardId, card.BoardName, card.ColumnId, card.LaneName, card.LaneColor,
            card.Blocked, card.Flagged, IsProject(card.ProjectPath, projectPath), live.Contains(card.Id));

    /// <summary>This card's place in each epic that lists it.</summary>
    private static List<BoardEpicMembershipDto> ToMemberships(BoardCardDetailRecord detail, IReadOnlySet<string> live)
    {
        var project = detail.Card.ProjectPath;
        return detail.InEpics.Select(epic =>
        {
            var rows = BoardEpicProgress.Rows(epic.Items);
            var row = rows.First(row => row.Item.Card?.Id == detail.Card.Id);
            var next = rows.FirstOrDefault(other => ReferenceEquals(other.WaitsFor, row));
            return new BoardEpicMembershipDto(ToDto(epic.Card, project, live), row.Number, rows.Count(other => other.Number is not null),
                row.WaitsFor?.Item.Card is { } waits ? ToDto(waits, project, live) : null,
                next?.Item.Card is { } after ? ToDto(after, project, live) : null);
        }).ToList();
    }
}
