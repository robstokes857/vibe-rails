using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Services;
using VibeRails.Services.Board;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Utils;

namespace VibeRails.Jobs;

/// <summary>
/// Drains one completed local session per tick. Session sharing is always on; the export
/// service owns serialization, compression, transport, cross-process exclusion, and the durable
/// <c>ExportedUTC</c> acknowledgement; this job only schedules eligible work. Explicit shares go
/// first and always upload. The ordinary queue skips Automation noise (<see cref="SessionUploadPolicy"/>)
/// by stamping <c>ExportSkippedUTC</c> instead of uploading it (VIBE-388).
/// </summary>
public sealed class SessionDataDrainJob : JobBase
{
    internal static readonly TimeSpan DrainInterval = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan SessionSettleDelay = TimeSpan.FromMinutes(1);

    /// <summary>Backoff applied after a session's first failed attempt.</summary>
    internal static readonly TimeSpan MinRetryBackoff = TimeSpan.FromMinutes(2);

    /// <summary>Ceiling on the backoff. A session is deferred, never abandoned.</summary>
    internal static readonly TimeSpan MaxRetryBackoff = TimeSpan.FromHours(6);

    /// <summary>Most sessions one tick stamps as not uploaded before it stops looking (VIBE-388).</summary>
    internal const int MaxSkipsPerTick = 50;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISessionDataExportService _exportService;
    private readonly TimeProvider _timeProvider;
    private readonly HostedAccountKeys? _accounts;

    public SessionDataDrainJob(
        ILogger<SessionDataDrainJob> logger,
        ISystemResourceService resources,
        IServiceScopeFactory scopeFactory,
        ISessionDataExportService exportService,
        HostedAccountKeys? accounts = null)
        : this(
            logger,
            resources,
            scopeFactory,
            exportService,
            TimeProvider.System,
            accounts)
    {
    }

    internal SessionDataDrainJob(
        ILogger<SessionDataDrainJob> logger,
        ISystemResourceService resources,
        IServiceScopeFactory scopeFactory,
        ISessionDataExportService exportService,
        TimeProvider timeProvider,
        HostedAccountKeys? accounts = null)
        : base(logger, resources)
    {
        _scopeFactory = scopeFactory;
        _exportService = exportService;
        _timeProvider = timeProvider;
        _accounts = accounts;
    }

    protected override TimeSpan Interval => DrainInterval;
    protected override JobPriority Priority => JobPriority.Low;

    protected override async Task ExecuteJob(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The sweep only ever deletes leftover spool files; it never reads or sends anything.
        await _exportService.SweepOrphanedSpoolAsync(cancellationToken);

        // Sharing is always on. A missing API key or export URL still stops the upload inside
        // the export service; this gate only skips the database query when transport cannot run.
        if (!_exportService.IsConfigured)
            return;

        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository>();
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var key = ParserConfigs.GetApiKey();
        var fingerprint = SessionSharingService.KeyFingerprint(key);
        // A share requested under an earlier key of this same account (linked again since) is this
        // account's work too (VIBE-377). The current key's account is asked once and then recorded.
        if (_accounts is not null) await _accounts.ResolveAsync(key, cancellationToken);
        var fingerprints = _accounts?.SameAccountFingerprints(fingerprint) ?? [fingerprint];
        var pending = await repository.GetNextSharedSessionAsync(fingerprints, nowUtc, cancellationToken)
            ?? await NextAutomaticUploadAsync(scope.ServiceProvider, nowUtc, cancellationToken);

        if (pending is null)
            return;

        var sessionId = pending.SessionId;

        // Deliberately one session per tick. Failed/non-acknowledged exports remain unmarked and
        // are retried by a later tick; there is no whole-database fallback.
        var result = await _exportService.ExportSessionAsync(sessionId, cancellationToken);

        // Busy is not a failure of this session — another export (or another root backend) holds
        // the gate, so the same session is simply picked up again on the next tick.
        if (result.Status is SessionDataExportStatus.Success or SessionDataExportStatus.Busy)
            return;

        // Defer rather than abandon. Every transient network condition surfaces as the same
        // UploadFailed, so a failure *cap* would silently discard recoverable sessions; a growing
        // backoff instead stops one bad session from holding the queue head while still retrying
        // it forever. The attempt count came out with the selection, so this is a single write.
        var attempts = pending.Attempts + 1;
        var backoff = BackoffFor(attempts);

        // Anchored on a reading taken AFTER the attempt, not on the one that opened the tick. A
        // failing upload can itself consume the whole first backoff before it gives up (a hung
        // single POST burns exactly PayloadTimeout, which equals MinRetryBackoff), and a deadline
        // measured from before the attempt would then be written already expired - handing the
        // queue head straight back to the session this is supposed to move out of the way.
        // nowUtc still drives the selection parameters above, so those stay consistent with
        // each other.
        var failedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var deferred = await repository.DeferSessionExportAsync(
            sessionId,
            failedAtUtc + backoff,
            cancellationToken);

        _logger.LogWarning(
            "Session data export failed. SessionId={SessionId} Status={Status} Attempts={Attempts} RetryIn={Backoff} Detail={Detail}",
            sessionId,
            result.Status,
            attempts,
            backoff,
            result.Detail ?? "none");
        Serilog.Log.Warning(
            "[SessionDataExport] Failed. sessionId={SessionId} status={Status} attempts={Attempts} retryIn={Backoff} deferred={Deferred} detail={Detail}",
            sessionId,
            result.Status,
            attempts,
            backoff,
            deferred,
            result.Detail ?? "none");
    }

    /// <summary>
    /// The oldest settled session the automatic upload sends, after stamping each older one that
    /// <see cref="SessionUploadPolicy"/> keeps off viberails.ai. A stamp is one small UPDATE, so a
    /// run of Automation sessions clears within a tick instead of costing a minute each; the cap
    /// keeps the tick short. Stamped sessions leave the queue and retention prunes them.
    /// </summary>
    private async Task<UnexportedSessionRef?> NextAutomaticUploadAsync(
        IServiceProvider services,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        var repository = services.GetRequiredService<IRepository>();
        var endedBeforeUtc = nowUtc - SessionSettleDelay;
        for (var skipped = 0; skipped < MaxSkipsPerTick; skipped++)
        {
            var candidate = await repository.GetOldestUnexportedSessionAsync(endedBeforeUtc, nowUtc, cancellationToken);
            if (candidate is null)
                return null;
            var upload = SessionUploadPolicy.For(candidate.StartSource, candidate.Cli);
            if (upload == AutomaticUpload.Upload
                || (upload == AutomaticUpload.UploadIfCardLinked
                    && await IsCardLinkedAsync(services, candidate.SessionId, cancellationToken)))
                return candidate;

            // False means another root backend exported or stamped it first. Stop rather than
            // risk re-reading the same row; the next tick starts from the current queue head.
            if (!await repository.MarkSessionExportSkippedAsync(candidate.SessionId, nowUtc, cancellationToken))
                return null;
            Serilog.Log.Information(
                "[SessionDataExport] Not uploaded (Automation). sessionId={SessionId} source={Source} cli={Cli}",
                candidate.SessionId,
                candidate.StartSource,
                candidate.Cli);
        }
        return null;
    }

    /// <summary>
    /// Whether a Board card lists this session. When the Board cannot answer, the session uploads,
    /// as every session did before VIBE-388: a missed skip costs an upload, a wrong one loses the
    /// session from the card's history on viberails.ai.
    /// </summary>
    private async Task<bool> IsCardLinkedAsync(IServiceProvider services, string sessionId, CancellationToken cancellationToken)
    {
        var board = services.GetService<IBoardStore>();
        if (board is null)
            return true;
        try
        {
            return (await board.GetSessionCardLinksAsync(sessionId, cancellationToken)).Count > 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read Board card links for session {SessionId}; uploading it.", sessionId);
            Serilog.Log.Warning(
                "[SessionDataExport] Card links unreadable; uploading. sessionId={SessionId} error={Error}",
                sessionId,
                ex.GetType().Name);
            return true;
        }
    }

    /// <summary>
    /// Exponential backoff from <see cref="MinRetryBackoff"/>, clamped to
    /// <see cref="MaxRetryBackoff"/>. <paramref name="attempts"/> is the count including the
    /// failure being recorded, so the first failure yields the minimum.
    /// </summary>
    internal static TimeSpan BackoffFor(int attempts)
    {
        if (attempts <= 1)
            return MinRetryBackoff;

        // Shift is capped well below the point where the multiply could overflow a long.
        var shift = Math.Min(attempts - 1, 20);
        var ticks = MinRetryBackoff.Ticks << shift;
        return ticks >= MaxRetryBackoff.Ticks ? MaxRetryBackoff : TimeSpan.FromTicks(ticks);
    }
}
