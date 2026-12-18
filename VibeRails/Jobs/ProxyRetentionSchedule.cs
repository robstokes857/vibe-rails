using System.Globalization;
using VibeRails.Services;

namespace VibeRails.Jobs;

/// <summary>
/// Shares an idle pass's next check across root backends. Wake for the earliest confirmed backup
/// deadline, or after <see cref="RecheckInterval"/> to reconsider skipped uploads and pending shares.
/// Ignore implausible deferrals so a wrong clock cannot silence retention.
/// </summary>
public sealed class ProxyRetentionSchedule
{
    // Older builds can defer a full eight hours across a newly eligible backup.
    public const string CacheKey = "retention.proxy.nextBackupCheckUtc";
    public static readonly TimeSpan RecheckInterval = TimeSpan.FromHours(8);
    private DateTime? _dueUtc;

    /// <summary>True when the proxy pass should run now.</summary>
    public async Task<bool> IsDueAsync(IGlobalCache cache, DateTime nowUtc)
    {
        if (_dueUtc is { } due)
        {
            if (nowUtc < due && due <= nowUtc + RecheckInterval)
                return false;
            _dueUtc = null;
        }
        if (DateTime.TryParseExact(await cache.GetAsync(CacheKey), "O", CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var persisted)
            && nowUtc < persisted && persisted <= nowUtc + RecheckInterval)
        {
            _dueUtc = persisted;
            return false;
        }
        return true;
    }

    /// <summary>Records that a completed pass found nothing, so the next check waits.</summary>
    public async Task DeferAsync(IGlobalCache cache, DateTime nowUtc, DateTime? nextProxyExpiryUtc = null)
    {
        var due = nowUtc + RecheckInterval;
        if (nextProxyExpiryUtc is { } expiry && expiry < due)
            due = expiry;
        await cache.SetAsync(CacheKey, due.ToString("O", CultureInfo.InvariantCulture));
        _dueUtc = due;
    }
}
