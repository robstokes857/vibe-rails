namespace VibeRails.Services.Board;

public sealed record BoardCardPageQuery(
    int PageSize = 30,
    string? ColumnId = null,
    int Offset = 0,
    string? Q = null,
    string? Assignee = null,
    string? Type = null,
    string? Priority = null,
    string? Tag = null,
    string? ContinuationToken = null,
    string? Origin = null,
    bool? Ghost = null);

public sealed record BoardCardLanePage(
    string ColumnId,
    int TotalCount,
    int FilteredCount,
    int NextOffset,
    bool HasMore,
    string? ContinuationToken = null,
    bool RestartRequired = false);

public sealed record BoardCardPage(
    IReadOnlyList<BoardCardRecord> Cards,
    IReadOnlyList<BoardCardLanePage> Lanes,
    IReadOnlyList<string> Assignees,
    IReadOnlyList<string> Tags,
    int TotalCount,
    int FilteredCount,
    int BlockedCount,
    long RemainingPoints,
    int FlaggedCount = 0)
{
    /// <summary>
    /// Every epic on the board with its listed cards (VIBE-443), whatever the filters are. Read with
    /// the first page only; a lane's further pages leave it null.
    /// </summary>
    public IReadOnlyList<BoardEpicRecord>? Epics { get; init; }
}

public partial interface IBoardStore
{
    /// <summary>
    /// With no column, reads all open cards and the first page of each completed lane.
    /// Column requests page that lane. Continuations echo the lane token; a changed filtered
    /// order restarts at zero and sets <see cref="BoardCardLanePage.RestartRequired"/>.
    /// Counts and filter choices cover the entire board.
    /// </summary>
    Task<BoardCardPage> GetCardsPageAsync(string projectPath, BoardCardPageQuery query,
        CancellationToken cancellationToken = default, string? boardId = null);
}
