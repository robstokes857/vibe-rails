using System.Security.Cryptography;
using System.Text;

namespace VibeRails.Services.Board;

/// <summary>Local, explicit permission to research future human-created cards on this board.</summary>
public sealed record BoardResearchSettings(bool Enabled = false, DateTime? EnabledUtc = null);
/// <summary>Current research attempt; the brief is also saved as an ordinary, syncable comment.</summary>
public sealed record BoardResearchStatus(string State, string? Brief = null, int InputTokens = 0,
    int OutputTokens = 0, string? Reason = null)
{
    /// <summary>Whether agent launch should wait for this research attempt.</summary>
    public bool Pending => State is "queued" or "running";
}
/// <summary>A conditional claim shared by every root backend, without storing credentials.</summary>
public sealed record BoardResearchClaim(string RunId, BoardCardRecord Card, string Snapshot);
/// <summary>A proposed relationship, validated again inside the completion transaction.</summary>
public sealed record BoardResearchLink(string CardId, string Reason);

/// <summary>Identifies the exact card state used to research an attempt.</summary>
public static class BoardResearchSnapshot
{
    /// <summary>Reject results after any card activity or move, including edits by older binaries.</summary>
    public static string Of(BoardCardRecord card) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join('\0', card.BoardId, card.ColumnId, card.Title, card.Description, card.Type, card.UpdatedUtc.Ticks.ToString()))));
}

public partial interface IBoardStore
{
    /// <summary>Reads at most three recent visible discussion excerpts, bounded before materialization.</summary>
    Task<IReadOnlyList<string>> GetResearchDiscussionAsync(string projectPath, string cardId, CancellationToken ct = default);
    /// <summary>Reads the Board's research consent, or null for a foreign or missing Board.</summary>
    Task<BoardResearchSettings?> GetResearchSettingsAsync(string projectPath, string boardId, CancellationToken ct = default);
    /// <summary>Changes consent for future cards and cancels pending attempts when disabling it.</summary>
    Task<BoardResearchSettings?> SaveResearchSettingsAsync(string projectPath, string boardId, bool enabled, CancellationToken ct = default);
    /// <summary>Reads current research state and cumulative confirmed usage for a project-scoped card.</summary>
    Task<BoardResearchStatus?> GetResearchStatusAsync(string projectPath, string cardId, CancellationToken ct = default);
    /// <summary>Lists a bounded batch of eligible cards that have not been claimed.</summary>
    Task<IReadOnlyList<string>> GetResearchCandidatesAsync(string projectPath, CancellationToken ct = default);
    /// <summary>Atomically claims an eligible attempt across root processes.</summary>
    Task<BoardResearchClaim?> ClaimResearchAsync(string projectPath, string cardId, CancellationToken ct = default);
    /// <summary>Checks that the claim, card snapshot and Board consent remain current.</summary>
    Task<bool> IsResearchCurrentAsync(BoardResearchClaim claim, CancellationToken ct = default);
    /// <summary>Records cumulative confirmed usage for an attempt, even if that attempt was cancelled or replaced.</summary>
    Task RecordResearchUsageAsync(BoardResearchClaim claim, int inputTokens, int outputTokens, CancellationToken ct = default);
    /// <summary>Records the outcome; current successful attempts save their brief, comment and valid links atomically.</summary>
    Task<bool> FinishResearchAsync(BoardResearchClaim claim, string state, string? brief, IReadOnlyList<BoardResearchLink> links,
        int inputTokens, int outputTokens, string? reason, CancellationToken ct = default);
    /// <summary>Invalidates the current attempt and explicitly queues a retry or records cancellation.</summary>
    Task<bool> SetResearchActionAsync(string projectPath, string cardId, bool retry, CancellationToken ct = default);
}
