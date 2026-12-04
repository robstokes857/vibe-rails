using VibeRails.DTOs;

namespace VibeRails.Services.Board;

public partial interface IBoardService
{
    /// <summary>Projects the dashboard's already-ranked search hits as lane card tiles.</summary>
    Task<IReadOnlyList<BoardSearchTileResponse>> GetSearchCardTilesAsync(string currentProject,
        IReadOnlyList<string> cardIds, CancellationToken cancellationToken = default);
}

public sealed partial class BoardService
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<BoardSearchTileResponse>> GetSearchCardTilesAsync(string currentProject,
        IReadOnlyList<string> cardIds, CancellationToken cancellationToken = default)
    {
        var records = await store.GetLocalSearchTilesAsync(cardIds, cancellationToken);
        var tiles = new List<BoardSearchTileResponse>(records.Count);
        foreach (var project in records.GroupBy(record => record.Card.ProjectPath))
        {
            var locations = project.ToDictionary(record => record.Card.Id, StringComparer.Ordinal);
            var summaries = await GetCardTileSummariesAsync(project.Key, project.Select(record => record.Card).ToList(), cancellationToken);
            foreach (var summary in summaries)
            {
                var location = locations[summary.Id];
                tiles.Add(new(summary, location.BoardName, location.ColumnName,
                    IsProject(project.Key, currentProject), location.Shared));
            }
        }
        return tiles;
    }
}
