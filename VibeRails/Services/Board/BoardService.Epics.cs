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

    // Keys already on the list come back exactly as the list has them; the store checks the shape of new ones.
    private static List<BoardEpicItem>? ToEpicItems(IReadOnlyList<BoardEpicItemRequest>? items) =>
        items?.Select(item => new BoardEpicItem(item?.Key?.Trim().ToUpperInvariant() ?? "", item?.Ordered ?? false) { PickedCardId = item?.CardId }).ToList();

    /// <summary>The cards an agent is on now, and the desktop app that worked on each card.</summary>
    private sealed record EpicAgents(HashSet<string> Working, Dictionary<string, string> DesktopApps);

    /// <summary>Who is on these epics' cards. Only this project's sessions and desktop apps are known.</summary>
    private async Task<EpicAgents> GetEpicAgentsAsync(string projectPath, IEnumerable<BoardEpicRecord> epics, CancellationToken cancellationToken)
    {
        var ids = epics.SelectMany(epic => epic.Items.Select(item => item.Card).Append(epic.Card))
            .Where(card => card is not null && IsProject(card.ProjectPath, projectPath)).Select(card => card!.Id).ToHashSet(StringComparer.Ordinal);
        var working = new HashSet<string>(StringComparer.Ordinal);
        var apps = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ids.Count == 0) return new(working, apps);
        var live = await liveSessions.GetLiveSessionsAsync(cancellationToken);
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
        {
            apps[cardId] = desktop.AppName;
            if (desktop.IsActive) working.Add(cardId);
        }
        return new(working, apps);
    }

    private async Task<IReadOnlyList<BoardEpicDto>?> ToEpicDtosAsync(string projectPath, IReadOnlyList<BoardEpicRecord>? epics, CancellationToken cancellationToken)
    {
        if (epics is null) return null;
        var agents = await GetEpicAgentsAsync(projectPath, epics, cancellationToken);
        return epics.Select(epic => ToDto(epic, projectPath, agents)).ToList();
    }

    private static BoardEpicDto ToDto(BoardEpicRecord epic, string projectPath, EpicAgents agents) =>
        new(ToDto(epic.Card, projectPath, agents), epic.Items.Select(item => new BoardEpicItemDto(item.Item.Key, item.Item.Ordered, item.Item.Label,
            item.Card is null ? null : ToDto(item.Card, projectPath, agents))).ToList());

    private static BoardEpicCardDto ToDto(BoardEpicCardRecord card, string projectPath, EpicAgents agents) =>
        new(card.Id, card.Key, card.DisplayId, card.Title, card.BoardId, card.BoardName, card.ColumnId, card.LaneName, card.LaneColor,
            card.Blocked, card.Flagged, IsProject(card.ProjectPath, projectPath), agents.Working.Contains(card.Id),
            card.Assignee, agents.DesktopApps.GetValueOrDefault(card.Id));

    /// <summary>This card's place in each epic that lists it.</summary>
    private static List<BoardEpicMembershipDto> ToMemberships(BoardCardDetailRecord detail, EpicAgents agents)
    {
        var project = detail.Card.ProjectPath;
        return detail.InEpics.Select(epic =>
        {
            var rows = BoardEpicProgress.Rows(epic.Items);
            var row = rows.First(row => row.Item.Card?.Id == detail.Card.Id);
            var next = rows.FirstOrDefault(other => ReferenceEquals(other.WaitsFor, row));
            return new BoardEpicMembershipDto(ToDto(epic.Card, project, agents), row.Number, rows.Count(other => other.Number is not null),
                row.WaitsFor?.Item.Card is { } waits ? ToDto(waits, project, agents) : null,
                next?.Item.Card is { } after ? ToDto(after, project, agents) : null);
        }).ToList();
    }
}
