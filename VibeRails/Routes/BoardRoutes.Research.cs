using VibeRails.Services.Board;
using VibeRails.Services.Board.Research;

namespace VibeRails.Routes;

public static partial class BoardRoutes
{
    private static void MapResearch(WebApplication app)
    {
        var routes = app.MapGroup("/api/v1/board");
        routes.MapGet("/cards/{card}/research", (IBoardStore store, string card, CancellationToken ct) =>
            RunAsync(async () => OkOrNotFound(await store.GetResearchStatusAsync(Project(), card, ct), "Card")));
        // Only expedite an existing countdown. The worker still owns claims and the single retry.
        routes.MapPost("/cards/{card}/research/send-now", ([Microsoft.AspNetCore.Mvc.FromServices] BoardResearchService research,
            string card, DateTime dueUtc, CancellationToken ct) =>
            RunAsync(async () => OkOrNotFound(await research.SendNowAsync(Project(), card, dueUtc, ct), "Card")));
        // An idle card can start a fresh round, including after its automatic retry failed.
        routes.MapPost("/cards/{card}/research/request", ([Microsoft.AspNetCore.Mvc.FromServices] BoardResearchService research,
            string card, string requestToken, CancellationToken ct) =>
            RunAsync(async () => OkOrNotFound(await research.RequestAsync(Project(), card, requestToken, ct), "Card")));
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
