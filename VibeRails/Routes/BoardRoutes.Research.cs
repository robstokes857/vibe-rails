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
    }
}
