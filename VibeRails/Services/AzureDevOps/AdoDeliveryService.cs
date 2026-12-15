using VibeRails.Services.Board;
using VibeRails.Services.Board.Tracker;
using VibeRails.Services.Integrations.VibeCodeRemote;

namespace VibeRails.Services.AzureDevOps;

/// <summary>Creates the existing public replay capability for an explicitly linked Azure DevOps session.</summary>
public interface IAdoSessionSharing
{
    Task<SessionShareResponse> CreateAsync(Guid sessionId, string displayName, CancellationToken cancellationToken);
}

public sealed class AdoSessionSharing(SessionSharingService sharing) : IAdoSessionSharing
{
    public Task<SessionShareResponse> CreateAsync(Guid sessionId, string displayName, CancellationToken cancellationToken) =>
        sharing.CreateAsync(sessionId, displayName, cancellationToken);
}

/// <summary>
/// Drains future local Board activity to linked work items under the same lock as Azure DevOps
/// connection edits and pulls, mirroring <c>JiraDeliveryService</c>. Each event goes pending →
/// sending → sent, failed or uncertain, and an uncertain send is never retried automatically.
/// </summary>
public sealed class AdoDeliveryService(IBoardStore store, IAdoSecretStore secrets, IAdoCommentClient client,
    IAdoSessionSharing sharing, AdoPullLock pullLock, TrackerDeliveryBackoff? backoff = null)
{
    /// <summary>The most events one drain sends; the rest wait for the next drain.</summary>
    public const int MaxPerDrain = 20;
    private readonly TrackerDeliveryBackoff _backoff = backoff ?? new TrackerDeliveryBackoff();

    public async Task DrainAsync(CancellationToken cancellationToken)
    {
        using var held = pullLock.TryAcquire();
        if (held is null) return;
        // A claim left in sending by a process that stopped mid-POST becomes uncertain, never pending.
        await store.RecoverAdoDeliveriesAsync(cancellationToken);
        var connections = await store.GetAdoConnectionsAsync(cancellationToken);
        // Updates wait, and never fail, while their connection is rate limited (until its
        // Retry-After) or has no usable token (expired or missing, until it is saved again). They are
        // left out of the read, so they never crowd other connections out of a drain (VIBE-423).
        var waiting = new HashSet<string>(_backoff.Waiting(DateTime.UtcNow), StringComparer.Ordinal);
        foreach (var saved in connections)
        {
            if (saved.AuthStatus == BoardAdoAuthStatus.Expired || string.IsNullOrWhiteSpace(secrets.ReadToken(saved.Id)))
                waiting.Add(saved.Id);
        }
        var sends = 0;
        foreach (var delivery in await store.GetPendingAdoDeliveriesAsync(waiting, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sends >= MaxPerDrain) break;
            // Held back earlier in this drain: later updates keep their order behind the first.
            if (waiting.Contains(delivery.ConnectionId)) continue;
            var connection = connections.SingleOrDefault(c => c.Id == delivery.ConnectionId
                && string.Equals(BoardPaths.NormalizeProjectPath(c.ProjectPath), delivery.ProjectPath, BoardPaths.ProjectPathComparison));
            var card = await store.GetCardDetailAsync(delivery.ProjectPath, delivery.CardId, cancellationToken);
            var links = await store.GetAdoLinksForCardAsync(delivery.ProjectPath, delivery.CardId, cancellationToken);
            var source = card?.Comments.Concat(card.Notes).FirstOrDefault(c => c.Id == delivery.SourceId);
            if (connection is null || card is null
                || !links.Any(l => l.ConnectionId == delivery.ConnectionId && l.WorkItemId == delivery.WorkItemId)
                || (delivery.Kind == "session" && !card.Sessions.Any(s => s.SessionId == delivery.SourceId))
                || (delivery.Kind == "comment" && source is null))
            {
                await FinishAsync(delivery, "pending", "cancelled", "The Azure DevOps connection or source activity is no longer linked.", null, cancellationToken);
                continue;
            }
            var token = secrets.ReadToken(connection.Id);
            if (string.IsNullOrWhiteSpace(token))
            {
                waiting.Add(connection.Id);
                continue;
            }
            if (!await store.SetAdoDeliveryAsync(delivery.Id, "pending", "sending", null, null, cancellationToken)) continue;
            sends++;
            try
            {
                var url = delivery.Url;
                if (delivery.Kind == "session" && url is null)
                {
                    if (!Guid.TryParse(delivery.SourceId, out var sessionId))
                        throw new AdoConfigException("The linked session does not have a valid recording ID.");
                    var name = $"{AdoFieldMapping.Key(delivery.WorkItemId)} · {delivery.Body}";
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
                    await store.SetAdoDeliveryAsync(delivery.Id, "sending", "sending", null, url, cancellationToken);
                }
                var body = delivery.Kind == "comment" ? BoardJiraCommentPolicy.OutboundBody(delivery.Body, source?.Author) : delivery.Body;
                var result = await client.AddCommentAsync(connection.Organization, connection.Project, token, delivery.WorkItemId,
                    body, url is null ? [] : [url], cancellationToken);
                if (result.RateLimited)
                {
                    // A 429 posted nothing. This connection waits out its Retry-After; others go on.
                    _backoff.RateLimited(connection.Id, result.RetryAfter, DateTime.UtcNow);
                    waiting.Add(connection.Id);
                    await FinishAsync(delivery, "sending", "pending", "Azure DevOps rate limited this update. It is sent again shortly.", url, cancellationToken);
                    continue;
                }
                if (result.Refused)
                {
                    // A refused token posted nothing. Its updates wait for a new token instead of
                    // failing one by one, and the connection shows Expired, as a pull would mark it.
                    waiting.Add(connection.Id);
                    await FinishAsync(delivery, "sending", "pending",
                        "Azure DevOps refused the saved personal access token. Save a new one in Board settings; this update is sent then.", url, cancellationToken);
                    await MarkExpiredAsync(connection, cancellationToken);
                    continue;
                }
                await FinishAsync(delivery, "sending", result.Success ? "sent" : result.MayHavePosted ? "uncertain" : "failed",
                    result.Message, url, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (AdoConfigException ex)
            {
                await FinishAsync(delivery, "sending", "failed", ex.Message, null, cancellationToken);
            }
            catch (Exception)
            {
                await FinishAsync(delivery, "sending", "uncertain",
                    "Delivery could not be confirmed. Check Azure DevOps and Sharing links before posting again.", null, cancellationToken);
            }
        }
    }

    // Re-read under the lock this drain holds, so only the auth status changes.
    private async Task MarkExpiredAsync(BoardAdoConnectionRecord connection, CancellationToken cancellationToken)
    {
        var current = await store.GetAdoConnectionAsync(connection.ProjectPath, connection.BoardId, cancellationToken);
        if (current is not null && current.Id == connection.Id && current.AuthStatus != BoardAdoAuthStatus.Expired)
            await store.SaveAdoConnectionAsync(current with { AuthStatus = BoardAdoAuthStatus.Expired }, cancellationToken);
    }

    private Task<bool> FinishAsync(BoardAdoDelivery delivery, string expected, string status, string message, string? url, CancellationToken ct) =>
        store.SetAdoDeliveryAsync(delivery.Id, expected, status, message, url, ct);
}

/// <summary>Resolves a card's retained work item identity before making one explicit outbound comment.</summary>
public sealed class AdoCommentService(IBoardStore store, IAdoSecretStore secrets, IAdoCommentClient client, AdoPullLock pullLock)
{
    /// <summary>
    /// Posts using the original work item and connection, even when the card has moved to another
    /// local board. <c>Url</c> is the work item page: Azure DevOps documents no per-comment link.
    /// </summary>
    public async Task<(AdoCommentResult Result, string WorkItemKey, string? Url)> PostAsync(
        string project, string cardId, string body, IReadOnlyList<string>? sessionLinks, CancellationToken cancellationToken)
    {
        var content = AzureDevOpsClient.ValidateComment(body, sessionLinks);
        using var held = await pullLock.AcquireInteractiveAsync(cancellationToken)
            ?? throw new AdoConfigException("Azure DevOps is busy connecting or pulling. No comment was posted; try again when it finishes.");
        var links = await store.GetAdoLinksForCardAsync(project, cardId, cancellationToken);
        var connections = await store.GetAdoConnectionsAsync(cancellationToken);
        var targets = (from link in links
                       join connection in connections on link.ConnectionId equals connection.Id
                       where string.Equals(BoardPaths.NormalizeProjectPath(project), BoardPaths.NormalizeProjectPath(connection.ProjectPath),
                           BoardPaths.ProjectPathComparison)
                       select (Link: link, Connection: connection)).ToList();
        if (targets.Count == 0)
            throw new AdoConfigException("This card has no connected Azure DevOps work item. Connect or pull its Azure DevOps board in Board settings first.");
        if (targets.Count != 1)
            throw new AdoConfigException("This card has multiple connected Azure DevOps work items. No comment was posted because the destination is ambiguous.");
        var (workItem, saved) = targets[0];
        var token = secrets.ReadToken(saved.Id);
        if (string.IsNullOrWhiteSpace(token))
            throw new AdoConfigException("No personal access token is saved for this Azure DevOps connection. Reconnect Azure DevOps in Board settings.");
        var result = await client.AddCommentAsync(saved.Organization, saved.Project, token, workItem.WorkItemId,
            content.Body, content.Links, cancellationToken);
        // Built from the saved organization, project and numeric id. Never trust a response URL.
        var url = result.Success ? AdoBoardLink.WorkItemUrl(saved.Organization, saved.Project, workItem.WorkItemId) : null;
        return (result, AdoFieldMapping.Key(workItem.WorkItemId), url);
    }
}
