using VibeRails.Data.Abstractions;
using VibeRails.Services;
using VibeRails.Services.Diagnostics;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Utils;

namespace VibeRails.Jobs;

/// <summary>
/// Deletes local copies of settled sessions after their retention window: uploaded ones, and
/// Automation runs the upload policy kept off viberails.ai (VIBE-388), which have no remote copy.
/// Always on. Open sessions, sessions still waiting to upload and pending shares are kept.
/// </summary>
public sealed class DataRetentionJob(
    ILogger<DataRetentionJob> logger,
    ISystemResourceService resources,
    IDataRetentionStore store,
    IFeatureLog featureLog,
    IServiceScopeFactory scopeFactory) : JobBase(logger, resources)
{
    private readonly ProxyRetentionSchedule _proxySchedule = new();

    protected override TimeSpan Interval => TimeSpan.FromMinutes(5);
    protected override JobPriority Priority => JobPriority.Low;

    protected override async Task ExecuteJob(CancellationToken cancellationToken)
    {
        // Reuse the archive drain's machine-wide lock. Retention cannot race preparation or
        // acknowledgment, and multiple root backends cannot prune the same data simultaneously.
        using var lease = CrossProcessFileLock.TryAcquire(CrossProcessFileLock.BesideStateDatabase(
            ParserConfigs.GetStatePath(), SessionDataExportService.LockFileName));
        if (lease is null)
            return;
        var nowUtc = DateTime.UtcNow;
        // IGlobalCache is scoped; the schedule keeps this process's in-memory copy of the deferral.
        using var scope = scopeFactory.CreateScope();
        var cache = scope.ServiceProvider.GetRequiredService<IGlobalCache>();
        var includeProxy = await _proxySchedule.IsDueAsync(cache, nowUtc);
        var result = await store.PruneAsync(nowUtc, includeProxy, cancellationToken);
        if (includeProxy && result.ProxyPruneComplete && result.ProxyExchangesDeleted == 0)
            await _proxySchedule.DeferAsync(cache, nowUtc, result.NextProxyExpiryUtc);
        if (result.SessionsDeleted == 0 && result.StateRowsDeleted == 0
            && result.ProxyExchangesDeleted == 0 && result.EmbeddingRowsDeleted == 0)
            return;
        // Not "backed-up": a skipped Automation session is deleted without ever having been uploaded.
        var message = $"Local retention removed {result.SessionsDeleted} sessions, {result.StateRowsDeleted} session records, "
            + $"{result.ProxyExchangesDeleted} proxy exchanges, and {result.EmbeddingRowsDeleted} embedding rows.";
        logger.LogInformation("{Message}", message);
        featureLog.Write("data-retention", "pruned", message, subject: "Local data", status: "succeeded");
    }
}
