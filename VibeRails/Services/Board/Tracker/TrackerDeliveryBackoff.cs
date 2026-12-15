using System.Collections.Concurrent;

namespace VibeRails.Services.Board.Tracker;

/// <summary>
/// When each rate-limited tracker connection may be sent to again (VIBE-423). A 429 holds back only
/// the connection that got it, for its Retry-After (a minute when none is given, at most fifteen),
/// so other connections keep draining. One per process: the drains are scoped, the backoff is not.
/// Connection ids are unique across trackers (<c>jira_</c>, <c>ado_</c>), so Jira and Azure DevOps
/// share it.
/// </summary>
public sealed class TrackerDeliveryBackoff
{
    public static readonly TimeSpan DefaultWait = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(15);
    private readonly ConcurrentDictionary<string, DateTime> _notBeforeUtc = new(StringComparer.Ordinal);

    public void RateLimited(string connectionId, TimeSpan? retryAfter, DateTime nowUtc)
    {
        var wait = retryAfter is { } given && given > TimeSpan.Zero ? given : DefaultWait;
        _notBeforeUtc[connectionId] = nowUtc + (wait < MaxWait ? wait : MaxWait);
    }

    /// <summary>The connections still waiting at <paramref name="nowUtc"/>.</summary>
    public IReadOnlyCollection<string> Waiting(DateTime nowUtc)
    {
        var waiting = new List<string>();
        foreach (var (connectionId, notBefore) in _notBeforeUtc)
        {
            if (notBefore > nowUtc)
                waiting.Add(connectionId);
            else
                _notBeforeUtc.TryRemove(new KeyValuePair<string, DateTime>(connectionId, notBefore));
        }
        return waiting;
    }
}
