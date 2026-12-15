using VibeRails.Services.Board;
using VibeRails.Services.Board.Tracker;
using VibeRails.Services.Integrations.VibeCodeRemote;

namespace VibeRails.Services.Jira;

/// <summary>Creates the existing public replay capability for an explicitly linked Jira session.</summary>
public interface IJiraSessionSharing
{
    Task<SessionShareResponse> CreateAsync(Guid sessionId, string displayName, CancellationToken cancellationToken);
}

public sealed class JiraSessionSharing(SessionSharingService sharing) : IJiraSessionSharing
{
    public Task<SessionShareResponse> CreateAsync(Guid sessionId, string displayName, CancellationToken cancellationToken) =>
        sharing.CreateAsync(sessionId, displayName, cancellationToken);
}

/// <summary>Drains future local Board activity under the same lock as Jira connection edits and pulls.</summary>
public sealed class JiraDeliveryService(IBoardStore store, IJiraSecretStore secrets, IJiraCommentClient client,
    IJiraSessionSharing sharing, JiraPullLock jiraLock, TrackerDeliveryBackoff? backoff = null)
{
    /// <summary>The most events one drain sends; the rest wait for the next drain.</summary>
    public const int MaxPerDrain = 20;
    private readonly TrackerDeliveryBackoff _backoff = backoff ?? new TrackerDeliveryBackoff();

    public async Task DrainAsync(CancellationToken cancellationToken)
    {
        using var held = jiraLock.TryAcquire();
        if (held is null) return;
        await store.RecoverJiraDeliveriesAsync(cancellationToken);
        var connections = await store.GetJiraConnectionsAsync(cancellationToken);
        // Updates wait, and never fail, while their connection is rate limited (until its
        // Retry-After) or has no usable token (expired or missing, until it is saved again). They are
        // left out of the read, so they never crowd other connections out of a drain (VIBE-423).
        var waiting = new HashSet<string>(_backoff.Waiting(DateTime.UtcNow), StringComparer.Ordinal);
        foreach (var saved in connections)
        {
            if (saved.AuthStatus == BoardJiraAuthStatus.Expired || string.IsNullOrWhiteSpace(secrets.ReadToken(saved.Id)))
                waiting.Add(saved.Id);
        }
        var sends = 0;
        foreach (var delivery in await store.GetPendingJiraDeliveriesAsync(waiting, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sends >= MaxPerDrain) break;
            // Held back earlier in this drain: later updates keep their order behind the first.
            if (waiting.Contains(delivery.ConnectionId)) continue;
            var connection = connections.SingleOrDefault(c => c.Id == delivery.ConnectionId
                && string.Equals(BoardPaths.NormalizeProjectPath(c.ProjectPath), delivery.ProjectPath, BoardPaths.ProjectPathComparison));
            var card = await store.GetCardDetailAsync(delivery.ProjectPath, delivery.CardId, cancellationToken);
            var links = await store.GetJiraLinksForCardAsync(delivery.ProjectPath, delivery.CardId, cancellationToken);
            var source = card?.Comments.Concat(card.Notes).FirstOrDefault(c => c.Id == delivery.SourceId);
            if (connection is null || card is null || !links.Any(l => l.SiteId == delivery.ConnectionId && l.IssueId == delivery.IssueId)
                || (delivery.Kind == "session" && !card.Sessions.Any(s => s.SessionId == delivery.SourceId))
                || (delivery.Kind == "comment" && source is null))
            {
                await FinishAsync(delivery, "pending", "cancelled", "The Jira connection or source activity is no longer linked.", null, cancellationToken);
                continue;
            }
            var token = secrets.ReadToken(connection.Id);
            if (string.IsNullOrWhiteSpace(token))
            {
                waiting.Add(connection.Id);
                continue;
            }
            if (!await store.SetJiraDeliveryAsync(delivery.Id, "pending", "sending", null, null, cancellationToken)) continue;
            sends++;
            try
            {
                var url = delivery.Url;
                if (delivery.Kind == "session" && url is null)
                {
                    if (!Guid.TryParse(delivery.SourceId, out var sessionId))
                        throw new JiraConfigException("The linked session does not have a valid recording ID.");
                    var name = $"{links.First(l => l.SiteId == connection.Id).IssueKey} · {delivery.Body}";
                    var share = await sharing.CreateAsync(sessionId, name[..Math.Min(name.Length, 160)], cancellationToken);
                    if (!share.Success)
                    {
                        // A local "busy" (another link is being created in this process) definitely
                        // sent nothing, so the event goes back to pending for the next drain. Every
                        // other outcome stays failed: a request whose network outcome is unknown is
                        // never retried blindly, and a missing account would block the queue.
                        await FinishAsync(delivery, "sending", share.Status == "busy" ? "pending" : "failed",
                            share.Message, null, cancellationToken);
                        continue;
                    }
                    url = share.Url;
                    // Save the capability before posting. No blind re-creation or re-post after a crash.
                    await store.SetJiraDeliveryAsync(delivery.Id, "sending", "sending", null, url, cancellationToken);
                }
                var body = delivery.Kind == "comment" ? BoardJiraCommentPolicy.OutboundBody(delivery.Body, source?.Author) : delivery.Body;
                var result = await client.AddCommentAsync(connection.SiteUrl, connection.Email, token, delivery.IssueId,
                    body, url is null ? [] : [url], cancellationToken);
                if (result.RateLimited)
                {
                    // A 429 posted nothing. This connection waits out its Retry-After; others go on.
                    _backoff.RateLimited(connection.Id, result.RetryAfter, DateTime.UtcNow);
                    waiting.Add(connection.Id);
                    await FinishAsync(delivery, "sending", "pending", "Jira rate limited this update. It is sent again shortly.", url, cancellationToken);
                    continue;
                }
                if (result.Refused)
                {
                    // A refused token posted nothing. Its updates wait for a new token instead of
                    // failing one by one, and the connection shows Expired, as a pull would mark it.
                    waiting.Add(connection.Id);
                    await FinishAsync(delivery, "sending", "pending",
                        "Jira refused the saved API token. Save a new one in Board settings; this update is sent then.", url, cancellationToken);
                    await MarkExpiredAsync(connection, cancellationToken);
                    continue;
                }
                await FinishAsync(delivery, "sending", result.Success ? "sent" : result.MayHavePosted ? "uncertain" : "failed",
                    result.Message, url, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (JiraConfigException ex)
            {
                await FinishAsync(delivery, "sending", "failed", ex.Message, null, cancellationToken);
            }
            catch (Exception)
            {
                await FinishAsync(delivery, "sending", "uncertain",
                    "Delivery could not be confirmed. Check Jira and Sharing links before posting again.", null, cancellationToken);
            }
        }
    }

    // Re-read under the lock this drain holds, so only the auth status changes.
    private async Task MarkExpiredAsync(BoardJiraConnectionRecord connection, CancellationToken cancellationToken)
    {
        var current = await store.GetJiraConnectionAsync(connection.ProjectPath, connection.BoardId, cancellationToken);
        if (current is not null && current.Id == connection.Id && current.AuthStatus != BoardJiraAuthStatus.Expired)
            await store.SaveJiraConnectionAsync(current with { AuthStatus = BoardJiraAuthStatus.Expired }, cancellationToken);
    }

    private Task<bool> FinishAsync(BoardJiraDelivery delivery, string expected, string status, string message, string? url, CancellationToken ct) =>
        store.SetJiraDeliveryAsync(delivery.Id, expected, status, message, url, ct);
}
