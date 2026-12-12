using VibeRails.DTOs;

namespace VibeRails.Services.Board;

public partial interface IBoardService
{
    /// <summary>
    /// A card's newest <paramref name="limit"/> research versions, oldest first, with the count of all
    /// of them (VIBE-410). Null for an unknown card.
    /// </summary>
    Task<BoardResearchHistory?> GetResearchAsync(string projectPath, string idOrKey, int limit = 1, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves a new research version from <paramref name="edit"/>: the whole text, or one passage replaced
    /// in the current text. Earlier versions are kept. Null for an unknown card.
    /// </summary>
    Task<BoardResearchVersion?> SaveResearchAsync(string projectPath, string idOrKey, BoardAuthor author, BoardResearchEdit edit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a removal while keeping the history. If supplied, <paramref name="expectedLatestId"/>
    /// must still be the newest version when the removal is written.
    /// </summary>
    Task<BoardResearchVersion?> RemoveResearchAsync(string projectPath, string idOrKey, BoardAuthor author, string? reason,
        CancellationToken cancellationToken = default, string? expectedLatestId = null);
}

public sealed partial class BoardService
{
    /// <summary>How many changes the card dialog's History lists. One more version is read as the base of the oldest.</summary>
    public const int ResearchHistoryLimit = 30;

    public async Task<BoardResearchHistory?> GetResearchAsync(string projectPath, string idOrKey, int limit = 1, CancellationToken cancellationToken = default)
    {
        var card = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        return card is null ? null : await store.GetResearchHistoryAsync(projectPath, card.Id, limit, cancellationToken);
    }

    public async Task<BoardResearchVersion?> SaveResearchAsync(string projectPath, string idOrKey, BoardAuthor author, BoardResearchEdit edit, CancellationToken cancellationToken = default)
    {
        var card = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (card is null) return null;
        var summary = BoardResearchText.NormalizeSummary(edit.Summary, required: author.Kind == BoardAuthor.AgentKind);
        var latest = (await store.GetResearchHistoryAsync(projectPath, card.Id, 1, cancellationToken))?.Latest;
        var text = BoardResearchText.Apply(latest?.Text, edit);
        // Pinned to the version the edit was made from: a change that landed in between is refused, not overwritten.
        return await store.SaveResearchVersionAsync(projectPath, card.Id, new(author, text, summary, latest?.Id), cancellationToken);
    }

    public async Task<BoardResearchVersion?> RemoveResearchAsync(string projectPath, string idOrKey, BoardAuthor author, string? reason,
        CancellationToken cancellationToken = default, string? expectedLatestId = null)
    {
        var card = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (card is null) return null;
        var summary = BoardResearchText.NormalizeSummary(reason, required: author.Kind == BoardAuthor.AgentKind);
        expectedLatestId ??= (await store.GetResearchHistoryAsync(projectPath, card.Id, 1, cancellationToken))?.Latest?.Id;
        return await store.SaveResearchVersionAsync(projectPath, card.Id, new(author, null, summary, expectedLatestId), cancellationToken);
    }

    internal static BoardResearchVersionDto ToDto(BoardResearchVersion version) =>
        new(version.Id, new BoardAuthorDto(version.Author.Kind, version.Author.Label, version.Author.Cli, version.Author.SessionId),
            version.CreatedUtc, version.Text, version.Summary);

    /// <summary>The card response's research: null when the card has none.</summary>
    internal static BoardResearchDto? ToResearchDto(BoardResearchHistory history) =>
        history.Latest is { } latest ? new(ToDto(latest), history.Total) : null;

    internal static BoardResearchHistoryResponse? ToHistoryResponse(BoardResearchHistory? history) =>
        history is null ? null : new(history.Versions.Select(ToDto).ToList(), history.Total);
}
