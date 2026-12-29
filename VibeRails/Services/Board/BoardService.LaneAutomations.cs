using System.Text;
using VibeRails.DTOs;

namespace VibeRails.Services.Board;

/// <summary>
/// One lane Automation as an agent should read it (VB-34): its name, a one-line summary built
/// from its own definition (Worker, prompt, scripts), where its output lands, and whether the
/// scheduler would run it for an entry recorded now. <see cref="Unavailable"/> names the gate
/// that would consume the entry without a run; <see cref="ActiveRunId"/> is the self-overlap
/// guard's waiting reason. Both are evaluated at read time; the scheduler re-checks them on
/// each attempt after the entry settles.
/// </summary>
public sealed record BoardLaneAutomationInfo(
    long JobId,
    string Name,
    string Summary,
    string Output,
    string? Unavailable,
    string? ActiveRunId,
    bool ActiveRunIsRunning,
    string? Description = null, string? DefinitionId = null, IReadOnlyList<string>? CardTypes = null)
{
    public bool WouldQueue => Unavailable is null && ActiveRunId is null;
    public bool AppliesTo(string cardType) => CardTypes is null || CardTypes.Contains(cardType);
}

/// <summary>A card's lane entry that the scheduler has not consumed yet.</summary>
public sealed record BoardPendingLaneAutomationInfo(BoardLaneAutomationInfo Automation, string ColumnId, DateTime DueUtc);

/// <summary>
/// A move with the caller's choices. <see cref="SkipLaneAutomations"/> is per call and never
/// sticky; the skip is recorded as a comment by <see cref="Author"/> when one is supplied, with
/// <see cref="SkipReason"/> (an agent must give one, VIBE-338).
/// </summary>
public sealed record BoardCardMoveRequest(string ColumnIdOrName, int? Position = null, bool SkipLaneAutomations = false, BoardAuthor? Author = null,
    string? SkipReason = null, string? BoardId = null, bool RefreshResearch = false);

/// <summary>
/// What a lane entry does (or did) beyond moving the card. <see cref="EnteredLane"/> is false for
/// a same-lane reposition, which records no entry. <see cref="Automations"/> are the destination
/// lane's Agents and Actions in their run order, as the lane panel lists them. The report says
/// nothing about the old lane-Automation queue (see <c>DescribeLaneAutomationsAsync</c>).
/// </summary>
public sealed record BoardLaneEntryReport(
    string LaneName,
    bool EnteredLane,
    bool SkippedByCaller,
    IReadOnlyList<BoardLaneAutomationInfo> Automations,
    DateTime AtUtc, BoardMoveLane? Destination = null)
{
    /// <summary>The lane has Automations for this card type, but the card is an epic, which runs none (VIBE-443).</summary>
    public bool SkippedForEpic { get; init; }
}

public sealed record BoardCardMoveResult(BoardCardResponse Card, BoardLaneEntryReport LaneEntry);

public partial interface IBoardService
{
    /// <summary>Moves a card and reports what the destination lane triggers. Same validation as the plain move.</summary>
    Task<BoardCardMoveResult?> MoveCardAsync(string projectPath, string idOrKey, BoardCardMoveRequest move, CancellationToken cancellationToken = default);
    /// <summary>The lane-entry report a move would produce, without moving.</summary>
    Task<BoardLaneEntryReport?> PreviewMoveAsync(string projectPath, string idOrKey, string columnIdOrName, bool skipLaneAutomations = false, CancellationToken cancellationToken = default, string? boardId = null);
    Task<IReadOnlyList<BoardLaneAutomationInfo>> GetLaneAutomationsAsync(string projectPath, string columnId, CancellationToken cancellationToken = default);
    /// <summary>Lane Automations for several lanes with one definition read; every requested lane is a key.</summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<BoardLaneAutomationInfo>>> GetLaneAutomationsByLaneAsync(string projectPath, IReadOnlyList<string> columnIds, CancellationToken cancellationToken = default);
    /// <summary>Null when the card does not exist; empty when nothing is pending.</summary>
    Task<IReadOnlyList<BoardPendingLaneAutomationInfo>?> GetPendingLaneAutomationsAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default);
}

public sealed partial class BoardService
{
    /// <summary>The settling delay the store's lane-entry triggers apply (DueUnixMs = now + 60 s).</summary>
    public const int LaneAutomationSettleSeconds = 60;

    private const int AutomationNameChars = 80;
    private const int WorkerPromptChars = 120;

    private async Task<(string Project, string Id, string Name, BoardMoveLane? Target)> ResolveMoveLaneAsync(
        BoardCardRecord card, string columnIdOrName, string? boardId, CancellationToken ct)
    {
        // Preserve repository scoping on drag/drop, legacy requests and lane-only MCP calls.
        if (boardId is null)
        {
            var lane = await FindColumnAsync(card.ProjectPath, columnIdOrName, ct, NormalizeBoardId(card.BoardId))
                ?? throw new BoardValidationException($"Lane not found: {columnIdOrName}");
            return (card.ProjectPath, lane.Id, lane.Name, null);
        }
        var lanes = await store.GetMoveLanesAsync(boardId, ct);
        var wanted = columnIdOrName.Trim();
        var target = lanes.FirstOrDefault(x => x.ColumnId == wanted)
            ?? lanes.FirstOrDefault(x => string.Equals(x.ColumnName, wanted, StringComparison.OrdinalIgnoreCase))
            ?? throw new BoardValidationException("Choose a lane on a writable destination board.");
        if (!IsProject(target.ProjectPath, card.ProjectPath) && (card.JiraIssueKey is not null || card.AdoWorkItemId is not null))
            throw new BoardValidationException("A linked tracker card must stay in its connection's project.");
        return (target.ProjectPath, target.ColumnId, target.ColumnName, target);
    }

    public async Task<BoardCardMoveResult?> MoveCardAsync(string projectPath, string idOrKey, BoardCardMoveRequest move, CancellationToken cancellationToken = default)
    {
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (existing is null)
            return null;
        var column = await ResolveMoveLaneAsync(existing, move.ColumnIdOrName, move.BoardId, cancellationToken);
        if (move.RefreshResearch && IsProject(column.Project, projectPath))
            throw new BoardValidationException("Research refresh is available when transferring to a different project.");
        if (move.Position is < 0)
            throw new BoardValidationException("Position cannot be negative.");
        var entering = !string.Equals(column.Id, existing.ColumnId, StringComparison.Ordinal);
        var moved = await store.MoveCardAsync(projectPath, existing.Id, column.Id, move.Position, move.SkipLaneAutomations,
            cancellationToken, move.Author, column.Target is null ? null : new(column.Target, move.RefreshResearch));
        if (moved is null)
            return null;
        var automations = entering
            ? await DescribeLaneAutomationsAsync(store, moved.ProjectPath, column.Id, cancellationToken, moved.Type)
            : [];
        var forEpic = automations.Count > 0 && BoardEpics.IsEpic(moved.Description);
        if (forEpic) automations = [];
        if (entering && move.SkipLaneAutomations && automations.Count > 0 && move.Author is not null)
        {
            // The skip leaves no pending row behind, so the card itself must say why no run
            // followed this entry. Best effort after the move commits, like other rail writes.
            // A lane workflow note, like skip_lane_step's: it stays out of Jira and Azure DevOps.
            await store.AddCommentAsync(moved.ProjectPath, existing.Id, move.Author, SkipComment(column.Name, automations, move.SkipReason),
                cancellationToken, syncToJira: false);
        }
        var card = await GetCardAsync(moved.ProjectPath, moved.Id, cancellationToken);
        return card is null
            ? null
            : new BoardCardMoveResult(card, new BoardLaneEntryReport(column.Name, entering, move.SkipLaneAutomations, automations, moved.UpdatedUtc, column.Target) { SkippedForEpic = forEpic });
    }

    public async Task<BoardLaneEntryReport?> PreviewMoveAsync(
        string projectPath, string idOrKey, string columnIdOrName, bool skipLaneAutomations = false, CancellationToken cancellationToken = default, string? boardId = null)
    {
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (existing is null)
            return null;
        var column = await ResolveMoveLaneAsync(existing, columnIdOrName, boardId, cancellationToken);
        var entering = !string.Equals(column.Id, existing.ColumnId, StringComparison.Ordinal);
        var automations = entering
            ? await DescribeLaneAutomationsAsync(store, column.Project, column.Id, cancellationToken, existing.Type)
            : [];
        // Asked even when the lane runs nothing, so a move that would be refused says so before anyone confirms it.
        var description = IsProject(column.Project, existing.ProjectPath) ? existing.Description
            : await store.GetTransferredDescriptionAsync(existing, cancellationToken);
        var forEpic = automations.Count > 0 && BoardEpics.IsEpic(description);
        return new BoardLaneEntryReport(column.Name, entering, skipLaneAutomations, forEpic ? [] : automations, DateTime.UtcNow, column.Target) { SkippedForEpic = forEpic };
    }

    public Task<IReadOnlyList<BoardLaneAutomationInfo>> GetLaneAutomationsAsync(string projectPath, string columnId, CancellationToken cancellationToken = default) =>
        DescribeLaneAutomationsAsync(store, projectPath, columnId, cancellationToken);

    public Task<IReadOnlyDictionary<string, IReadOnlyList<BoardLaneAutomationInfo>>> GetLaneAutomationsByLaneAsync(string projectPath, IReadOnlyList<string> columnIds, CancellationToken cancellationToken = default) =>
        DescribeLaneAutomationsByLaneAsync(store, projectPath, columnIds, cancellationToken);

    public async Task<IReadOnlyList<BoardPendingLaneAutomationInfo>?> GetPendingLaneAutomationsAsync(string projectPath, string idOrKey, CancellationToken cancellationToken = default)
    {
        var existing = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (existing is null)
            return null;
        var pending = await store.GetPendingLaneAutomationsAsync(projectPath, existing.Id, cancellationToken);
        if (pending.Count == 0)
            return [];
        var described = (await store.DescribeLaneAutomationsAsync(projectPath, pending.Select(p => p.JobId).Distinct().ToList(), cancellationToken))
            .ToDictionary(d => d.JobId, Describe);
        return pending.Select(p => new BoardPendingLaneAutomationInfo(described[p.JobId], p.ColumnId, p.DueUtc)).ToList();
    }

    /// <summary>
    /// A lane's on-entry steps as the lane panel's run order shows them: its current Agent and
    /// Action selections and nothing else. Shared with the launch prompt, which has the store but
    /// not the service.
    /// <para>
    /// A Job id that an older version saved for the lane (the board/6 and board/7 tables) stays
    /// stored and is not listed. This version neither shows nor runs it, and listing it as
    /// "Retired Automation #id" gave agents a step to plan around, wait for or skip that nobody
    /// could see in the dashboard (VIBE-372). The entries the old triggers still queue for such a
    /// lane are left alone for the same reason: nothing here runs them, so a move reports none of
    /// them as cancelled.
    /// </para>
    /// </summary>
    internal static async Task<IReadOnlyList<BoardLaneAutomationInfo>> DescribeLaneAutomationsAsync(IBoardStore store, string projectPath,
        string columnId, CancellationToken cancellationToken, string? cardType = null)
    {
        var result = new List<BoardLaneAutomationInfo>();
        var current = await store.GetLaunchLaneAsync(projectPath, columnId, cancellationToken);
        foreach (var selected in current?.Selections ?? [])
        {
            var types = selected.CardTypes;
            if (types is { Count: 0 } || cardType is not null && types is not null && !types.Contains(cardType)) continue;
            var restricted = types is not null && types.Count < BoardCardTypes.All.Count ? types : null;
            var summary = $"Single {selected.DefinitionType}; {selected.Gate} gate";
            if (restricted is not null) summary += $"; card types: {string.Join(", ", restricted.Select(BoardCardTypes.Label))}";
            result.Add(new(0, selected.DefinitionId, summary, "Linked run evidence", null, null, false,
                DefinitionId: selected.DefinitionId, CardTypes: restricted));
        }
        return result;
    }

    internal static async Task<IReadOnlyDictionary<string, IReadOnlyList<BoardLaneAutomationInfo>>> DescribeLaneAutomationsByLaneAsync(
        IBoardStore store, string projectPath, IReadOnlyList<string> columnIds, CancellationToken cancellationToken, string? cardType = null)
    {
        var result = new Dictionary<string, IReadOnlyList<BoardLaneAutomationInfo>>(StringComparer.Ordinal);
        foreach (var id in columnIds.Distinct()) result[id] = await DescribeLaneAutomationsAsync(store, projectPath, id, cancellationToken, cardType);
        return result;
    }

    /// <summary>
    /// Wording comes from the definition, not from the Automation's kind: a review Worker, a
    /// PR-opening Worker and a script-only workflow all read the same way.
    /// </summary>
    internal static BoardLaneAutomationInfo Describe(BoardLaneAutomationDefinition definition)
    {
        var name = definition.Name is null
            ? $"Automation #{definition.JobId}"
            : OneLine(definition.Name, AutomationNameChars);
        var unavailable = definition.Name is null ? "no longer exists"
            : definition.Deleted ? "was deleted"
            : !definition.InProject ? "belongs to another repository"
            : !definition.Enabled ? "is disabled"
            : !definition.HasActions ? "has no actions"
            : null;

        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(definition.Description))
            parts.Add(BoardPromptComposer.SanitizeLine(definition.Description, 2000));
        if (definition.WorkerName is not null)
        {
            var worker = new StringBuilder("Worker \"").Append(OneLine(definition.WorkerName, AutomationNameChars)).Append('"');
            if (definition.WorkerCli.Length > 0) worker.Append(" (").Append(definition.WorkerCli).Append(')');
            if (definition.WorkerPrompt.Length > 0) worker.Append(": \"").Append(OneLine(definition.WorkerPrompt, WorkerPromptChars)).Append('"');
            parts.Add(worker.ToString());
        }
        if (definition.ScriptPaths.Count > 0)
        {
            var names = definition.ScriptPaths.Take(3).Select(path => OneLine(Path.GetFileName(path), AutomationNameChars));
            parts.Add($"{definition.ScriptPaths.Count} script{(definition.ScriptPaths.Count == 1 ? "" : "s")} ({string.Join(", ", names)}{(definition.ScriptPaths.Count > 3 ? ", …" : "")})");
        }
        var summary = parts.Count > 0 ? string.Join(" + ", parts)
            : definition.Name is null ? "definition unavailable"
            : "no actions";
        if (definition.Purpose == "code_review") summary = "Purpose: Code review. " + summary;
        var output = definition.Purpose == "code_review" ? "a durable report in Code reviews (begin_board_review/save_board_review); next: save handoff, inspect destination Automations, then decide movement using the Board workflow; poll get_board_reviews for the report"
            : definition.WorkerName is not null ? "a Worker terminal run linked to the card's Sessions rail"
            : definition.ScriptPaths.Count > 0 ? "script output recorded on the card's Sessions rail"
            : "nothing";
        return new BoardLaneAutomationInfo(definition.JobId, name, summary, output, unavailable, definition.ActiveRunId, definition.ActiveRunIsRunning, definition.Description);
    }

    internal static string SkipComment(string laneName, IReadOnlyList<BoardLaneAutomationInfo> automations, string? reason = null) =>
        $"Moved to {laneName}; lane Automations skipped at the caller's request: {QuotedNames(automations)}."
        + (string.IsNullOrWhiteSpace(reason) ? "" : $" Reason: {reason.Trim()}");

    internal static string QuotedNames(IEnumerable<BoardLaneAutomationInfo> automations) =>
        string.Join(", ", automations.Select(a => $"\"{a.Name}\""));

    /// <summary>First line only, control and bidi characters removed, bounded. Definitions are user data too.</summary>
    internal static string OneLine(string? value, int maxChars)
    {
        var text = value ?? string.Empty;
        var end = text.IndexOfAny(['\r', '\n']);
        if (end >= 0) text = text[..end];
        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (BoardPromptComposer.IsBidiControl(character))
                continue;
            builder.Append(char.IsControl(character) ? ' ' : character);
        }
        text = builder.ToString().Trim();
        while (text.Contains("  ", StringComparison.Ordinal))
            text = text.Replace("  ", " ", StringComparison.Ordinal);
        return text.Length <= maxChars ? text : text[..(maxChars - 1)].TrimEnd() + "…";
    }
}
