using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Services.Decoys;
using VibeRails.Utils;

namespace VibeRails.Routes;

/// <summary>
/// What Settings > LLMs > Decoy credentials shows (VIBE-399): whether the switch is on, which decoy
/// directories are planted now, and the latest alerts. Root dashboard only. It is deliberately not
/// on any agent contact's allow list: an agent that could list the decoys would know what to avoid.
/// </summary>
public static class DecoyRoutes
{
    internal const int AlertLimit = 20;

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/settings/decoys", async (IDecoyStore store, CancellationToken ct) =>
            Results.Ok(await ReadStatusAsync(store, Config.LoadFresh().DecoyCredentials, ct)))
            .WithName("GetDecoyCredentials");
    }

    internal static async Task<DecoyStatusResponse> ReadStatusAsync(IDecoyStore store, bool enabled, CancellationToken ct)
    {
        var baits = await store.ListBaitsAsync(includeRemoved: true, ct);
        var directories = baits.ToDictionary(bait => bait.Id, bait => bait.Directory, StringComparer.Ordinal);
        var planted = baits
            .Where(bait => bait.RemovedUTC is null)
            .Select(bait => new DecoyPlantedResponse(
                bait.Id,
                bait.Directory,
                bait.CreatedUTC.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                [.. bait.Markers.Select(marker => marker.RelativePath).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]))
            .ToList();
        var alerts = (await store.ListAlertsAsync(AlertLimit, ct))
            .Select(alert => DecoyExchangeScanner.ToPayload(alert, directories.GetValueOrDefault(alert.BaitId) ?? ""))
            .ToList();
        return new DecoyStatusResponse(enabled, planted, alerts);
    }
}
