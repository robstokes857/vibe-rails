using System.Security.Cryptography;
using System.Text;

namespace VibeRails.Services.Board;

/// <summary>Desktop-only badge state. DueUtc is the earliest possible start, including any retry delay.</summary>
public sealed record BoardResearchProgress(string State, DateTime? DueUtc = null, DateTime? EndedUtc = null,
    bool Retry = false, DateTime? StartedUtc = null, int? Step = null, int? SourceCount = null);
/// <summary>
/// Current research attempt; the brief is also saved as an ordinary, syncable comment. Besides the
/// stored states, <c>queued</c> means an attempt is scheduled, <c>waiting</c> that the description
/// is too short and <c>skipped</c> that agent work started before any research.
/// </summary>
public sealed record BoardResearchStatus(string State, string? Brief = null, int InputTokens = 0,
    int OutputTokens = 0, string? Reason = null)
{
    /// <summary>Same progress as the tile. No badge for excluded, waiting or skipped cards.</summary>
    public BoardResearchProgress? Progress { get; init; }

    /// <summary>Concurrency marker for starting a fresh round on this saved card. Absent while pending or ineligible.</summary>
    public string? RequestToken { get; init; }

    /// <summary>Whether an attempt is running or will start by itself. Launches never wait for it.</summary>
    public bool Pending => State is "queued" or "running";
}

/// <summary>Whether a card's description changed enough to research it again (VIBE-402).</summary>
public static class BoardResearchChange
{
    /// <summary>
    /// True when more than half of <paramref name="researched"/>, the text an attempt read, differs in
    /// <paramref name="current"/>. The text both share at the start and the end is unchanged; what is
    /// left of the longer one counts as changed. Any text after an empty description is a change.
    /// </summary>
    public static bool IsLarge(string? researched, string? current)
    {
        var before = (researched ?? "").Trim();
        var after = (current ?? "").Trim();
        if (before.Length == 0) return after.Length > 0;
        var shortest = Math.Min(before.Length, after.Length);
        var prefix = 0;
        while (prefix < shortest && before[prefix] == after[prefix]) prefix++;
        var suffix = 0;
        while (suffix < shortest - prefix && before[^(suffix + 1)] == after[^(suffix + 1)]) suffix++;
        var changed = Math.Max(before.Length, after.Length) - prefix - suffix;
        return changed * 2 > before.Length;
    }
}
/// <summary>A conditional claim shared by every root backend, without storing credentials.</summary>
public sealed record BoardResearchClaim(string RunId, BoardCardRecord Card, string Snapshot)
{
    /// <summary>The version current at claim time, or null if no research had been saved.</summary>
    public string? ExpectedLatestId { get; init; }
    /// <summary>Renew the five-minute lease on progress for attempts with an extended deadline.</summary>
    public bool RenewLease { get; init; }
}
/// <summary>A proposed relationship, validated again inside the completion transaction.</summary>
public sealed record BoardResearchLink(string CardId, string Reason)
{
    /// <summary>Maximum number of distinct link proposals accepted on completion.</summary>
    public const int MaxCount = 16;
}

/// <summary>Identifies the exact card state used to research an attempt.</summary>
public static class BoardResearchSnapshot
{
    /// <summary>
    /// Stored with each claim. Versions before VIBE-402's change rule rejected a result after any card
    /// activity; the current version only rejects one after a large description change.
    /// </summary>
    public static string Of(BoardCardRecord card) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join('\0', card.BoardId, card.ColumnId, card.Title, card.Description, card.Type, card.UpdatedUtc.Ticks.ToString()))));
}

public partial interface IBoardStore
{
    /// <summary>Reads at most three recent visible discussion excerpts, bounded before materialization.</summary>
    Task<IReadOnlyList<string>> GetResearchDiscussionAsync(string projectPath, string cardId, CancellationToken ct = default);
    /// <summary>Reads current research state and cumulative confirmed usage for a project-scoped card.</summary>
    Task<BoardResearchStatus?> GetResearchStatusAsync(string projectPath, string cardId, CancellationToken ct = default);
    /// <summary>Shortens just the displayed countdown, conditional on the card still awaiting that attempt.</summary>
    Task<BoardResearchStatus?> SendResearchNowAsync(string projectPath, string cardId, DateTime dueUtc, CancellationToken ct = default);
    /// <summary>Requests one new round if the eligible card and previous attempt still match the displayed status.</summary>
    Task<BoardResearchStatus?> RequestResearchAsync(string projectPath, string cardId, string requestToken, CancellationToken ct = default);
    /// <summary>Reports progress, renewing an extended lease. Returns false for an expired or replaced claim.</summary>
    Task<bool> ReportResearchStepAsync(BoardResearchClaim claim, int step, int sourceCount, CancellationToken ct = default);
    /// <summary>Lists a bounded batch of due cards, with explicit requests first.</summary>
    Task<IReadOnlyList<string>> GetResearchCandidatesAsync(string projectPath, CancellationToken ct = default);
    /// <summary>Atomically claims a due attempt across root processes, or records a small change.</summary>
    Task<BoardResearchClaim?> ClaimResearchAsync(string projectPath, string cardId, CancellationToken ct = default);
    /// <summary>Checks the claim, card eligibility, description and current research version.</summary>
    Task<bool> IsResearchCurrentAsync(BoardResearchClaim claim, CancellationToken ct = default);
    /// <summary>Records cumulative confirmed usage for an attempt, even if that attempt was cancelled or replaced.</summary>
    Task RecordResearchUsageAsync(BoardResearchClaim claim, int inputTokens, int outputTokens, CancellationToken ct = default);
    /// <summary>Records the outcome; current successful attempts save their brief, comment and valid links atomically.</summary>
    Task<bool> FinishResearchAsync(BoardResearchClaim claim, string state, string? brief, IReadOnlyList<BoardResearchLink> links,
        int inputTokens, int outputTokens, string? reason, CancellationToken ct = default);
}
