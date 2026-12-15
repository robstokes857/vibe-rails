using System.Text.Json;

namespace VibeRails.Services.Board;

/// <summary>A durable outbound event. Public replay URLs remain local to this ledger.</summary>
public sealed record BoardJiraDelivery(string Id, string CardId, string ProjectPath, string ConnectionId,
    string IssueId, string Kind, string SourceId, string Body, string Status, string? Message, string? Url);

/// <summary>
/// Per-comment tracker policy, separate from hosted Board synchronization. Despite its name,
/// <c>Changes.syncToJira.to=false</c> is the generic "do not send this to the card's tracker" flag:
/// both the Jira and the Azure DevOps delivery triggers honour it. The key keeps its name because
/// an older binary writes it, and its <c>false</c> must suppress Azure DevOps delivery too.
/// </summary>
public static class BoardJiraCommentPolicy
{
    /// <summary>
    /// The text a queued comment posts. The queue triggers (every binary's) store
    /// "{AuthorLabel}: {Body}", which credits an agent usefully but turns a person's comment into
    /// "You: …" under their own tracker account. A person's comment is posted as written.
    /// </summary>
    public static string OutboundBody(string queuedBody, BoardAuthor? author)
    {
        if (author is not { Kind: BoardAuthor.UserKind }) return queuedBody;
        var prefix = author.Label + ": ";
        return queuedBody.StartsWith(prefix, StringComparison.Ordinal) && queuedBody.Length > prefix.Length
            ? queuedBody[prefix.Length..]
            : queuedBody;
    }

    public static string? Changes(BoardAuthor author, bool syncToJira)
    {
        var purpose = BoardCommentPurpose.Changes(author);
        return syncToJira ? purpose : purpose is null ? "{\"syncToJira\":{\"to\":false}}"
            : purpose[..^1] + ",\"syncToJira\":{\"to\":false}}";
    }

    public static bool ShouldSync(string? changes)
    {
        if (string.IsNullOrWhiteSpace(changes)) return true;
        try
        {
            using var json = JsonDocument.Parse(changes);
            return !json.RootElement.TryGetProperty("syncToJira", out var field)
                || field.ValueKind != JsonValueKind.Object || !field.TryGetProperty("to", out var value)
                || value.ValueKind != JsonValueKind.False;
        }
        catch (JsonException) { return true; }
    }
}

public partial interface IBoardStore
{
    /// <summary>Reads bounded pending events; callers serialize delivery with the Jira lock.</summary>
    Task<IReadOnlyList<BoardJiraDelivery>> GetPendingJiraDeliveriesAsync(CancellationToken cancellationToken = default);
    /// <summary>The same, leaving out connections that may not be sent to now (rate limited, or waiting for a token).</summary>
    async Task<IReadOnlyList<BoardJiraDelivery>> GetPendingJiraDeliveriesAsync(IReadOnlyCollection<string> skipConnections,
        CancellationToken cancellationToken = default) =>
        (await GetPendingJiraDeliveriesAsync(cancellationToken)).Where(d => !skipConnections.Contains(d.ConnectionId)).ToList();
    /// <summary>Reads local delivery status for a live card in its owning project.</summary>
    Task<IReadOnlyList<BoardJiraDelivery>> GetJiraDeliveriesAsync(string projectPath, string cardId, CancellationToken cancellationToken = default);
    /// <summary>Compare-and-set transition; a crash during sending must never cause a blind repost.</summary>
    Task<bool> SetJiraDeliveryAsync(string id, string expectedStatus, string status, string? message, string? url, CancellationToken cancellationToken = default);
    /// <summary>After acquiring the cross-process lock, surface interrupted writes without retrying them.</summary>
    Task RecoverJiraDeliveriesAsync(CancellationToken cancellationToken = default);
}
