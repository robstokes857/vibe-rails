using VibeRails.DTOs;
using VibeRails.Services.Board;

namespace VibeRails.Routes;

public static partial class BoardRoutes
{
    private static void MapResearch(WebApplication app)
    {
        var routes = app.MapGroup("/api/v1/board");
        routes.MapGet("/boards/{boardId}/research", (IBoardStore store, string boardId, CancellationToken ct) =>
            RunAsync(async () => OkOrNotFound(await store.GetResearchSettingsAsync(Project(), boardId, ct), "Board")));
        routes.MapPut("/boards/{boardId}/research", (IBoardStore store, string boardId, BoardResearchSettings settings, CancellationToken ct) =>
            RunAsync(async () => OkOrNotFound(await store.SaveResearchSettingsAsync(Project(), boardId, settings.Enabled, ct), "Board")));
        // Status only: research has no Retry or Cancel (owner decision, VIBE-402). It starts, retries and
        // stops by itself, and starting agent work on the card ends further research.
        routes.MapGet("/cards/{card}/research", (IBoardStore store, string card, CancellationToken ct) =>
            RunAsync(async () => OkOrNotFound(await store.GetResearchStatusAsync(Project(), card, ct), "Card")));
        // The card dialog's History (VIBE-410): the newest versions with their text, plus one more as the
        // base the oldest listed change is compared with.
        routes.MapGet("/cards/{card}/research/versions", (IBoardService board, string card, CancellationToken ct) =>
            RunAsync(async () => OkOrNotFound(BoardService.ToHistoryResponse(
                await board.GetResearchAsync(Project(), card, BoardService.ResearchHistoryLimit + 1, ct)), "Card")));
        // The owner removing research. It is recorded as a version, so the history keeps the removed text.
        // Agents use delete_board_research: tool credentials are not admitted to this route.
        routes.MapDelete("/cards/{card}/research", (IBoardService board, string card, string? expectedLatestId, CancellationToken ct) =>
            RunAsync(async () => await board.RemoveResearchAsync(Project(), card, BoardAuthor.User(), null, ct, expectedLatestId) is { } removed
                ? Results.Ok(BoardService.ToDto(removed)) : NotFound("Card", card)));
    }
}
