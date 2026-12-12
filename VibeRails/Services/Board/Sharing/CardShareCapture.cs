using System.Security.Cryptography;
using System.Text.Json;
using VibeRails.DB;
using VibeRails.Services.Board.Sync;

namespace VibeRails.Services.Board.Sharing;

/// <summary>Exports the saved card, never arbitrary paths or live checkout contents.</summary>
public sealed class CardShareCapture(IBoardStore boards, ISessionStore sessions, IChatSummaryStore summaries)
{
    public const int MaxBytes = 64 * 1024 * 1024;
    public async Task<CardShareDocument> CaptureAsync(string project, string identity, CancellationToken ct)
    {
        var card = await boards.FindCardAsync(project, identity, ct) ?? throw new BoardValidationException("Card not found.");
        var metadata = await boards.GetSyncActivityAsync(project, card.BoardId, card.Id, ct)
            ?? throw new BoardValidationException("Card not found.");
        if (metadata.Attachments.Any(a => a.Bytes < 0 || a.Bytes > MaxBytes)
            || metadata.Attachments.Sum(a => a.Bytes) > MaxBytes * 3L / 4)
            throw TooLarge();
        var detail = await boards.GetCardDetailAsync(project, card.Id, ct) ?? throw new BoardValidationException("Card not found.");
        var board = await boards.GetBoardAsync(project, card.BoardId, ct);
        var lane = await boards.GetColumnAsync(project, card.ColumnId, ct);
        var files = new List<CardShareAttachment>();
        long budget = 0;
        foreach (var file in detail.Attachments)
        {
            if (file.Bytes < 0 || file.Bytes > MaxBytes || (budget += ((file.Bytes + 2) / 3 * 4)) > MaxBytes) throw TooLarge();
            var loaded = await boards.GetAttachmentContentAsync(project, card.Id, file.Id, ct)
                ?? throw new BoardValidationException("An attachment changed while preparing the share. Try again.");
            if (loaded.Content.LongLength != file.Bytes) throw new BoardValidationException("An attachment changed while preparing the share. Try again.");
            files.Add(new(file.Name, file.MimeType, file.Bytes, file.CreatedUtc, Convert.ToBase64String(loaded.Content)));
        }
        var commits = new List<CardShareCommit>();
        foreach (var commit in detail.Commits)
        {
            var saved = await boards.GetCommitSnapshotAsync(project, card.Id, commit.Sha, ct);
            var content = saved?.Files.Select(f => new CardShareFile(f.FileName, f.OriginalContent, f.ModifiedContent)).ToList() ?? [];
            budget += content.Sum(f => (long)f.Before.Length + f.After.Length);
            if (budget > MaxBytes) throw TooLarge();
            commits.Add(new(commit.Sha, commit.Author, commit.Message, commit.CommittedUtc, content,
                saved is null ? "This commit has no saved local diff." : null));
        }
        var recordings = new List<CardShareSession>();
        foreach (var session in detail.Sessions)
        {
            if (!Guid.TryParse(session.SessionId, out var id)) throw new BoardValidationException("A linked session has an invalid recording identity.");
            var outcome = await sessions.GetSessionByIdAsync(session.SessionId, ct);
            var summary = string.Join("\n\n", (await summaries.GetChatSummariesBySessionAsync(session.SessionId, ct))
                .OrderBy(s => s.Date).Select(s => s.SummaryText));
            recordings.Add(new(id, session.DisplayName, session.Cli, session.Origin, session.CreatedUtc,
                outcome?.EndedUTC, outcome?.ExitCode, string.IsNullOrEmpty(summary) ? null : summary));
        }
        var evidence = new List<CardShareEvidence>();
        if (detail.PreviousWork is { } handoff)
            evidence.Add(new("handoff", "Previous work", "Saved", handoff.CreatedUtc ?? card.UpdatedUtc,
                $"Outcome\n{handoff.Outcome}\n\nDecisions\n{handoff.Decisions}\n\nValidation\n{handoff.Validation}\n\nOutstanding\n{handoff.Outstanding}\n\nFiles\n"
                + string.Join("\n", handoff.Files.Select(f => $"{f.Path}: {f.Reason}"))));
        for (var offset = 0; ; offset += 50)
        {
            var reviews = await boards.GetReviewsAsync(project, card.Id, offset, ct);
            foreach (var review in reviews)
            {
                var full = await boards.GetReviewAsync(project, card.Id, review.Id, ct) ?? review;
                evidence.Add(new("review", full.Reviewer + " review", full.Result ?? full.ProcessStatus, full.CreatedUtc,
                    $"Scope: {full.ScopeDescription ?? full.Scope}\nBase: {full.BaseCommit}\nHead: {full.HeadCommit}\n\nFindings\n{full.Findings}\n\nValidation\n{full.Validation}\n\nLimitations\n{full.Limitations}\n{full.CaptureLimitations}"));
            }
            if (reviews.Count < 50) break;
            if (evidence.Count > 100000) throw TooLarge();
        }
        for (var offset = 0; ; offset += 50)
        {
            var checks = await boards.GetChecksAsync(project, card.Id, offset, ct);
            foreach (var check in checks)
            {
                var full = await boards.GetCheckAsync(project, card.Id, check.Id, ct) ?? check;
                evidence.Add(new("check", full.Tool, full.Status, full.StartedUtc,
                    $"Scope: {full.Scope}\nBase: {full.BaseCommit}\nHead: {full.HeadCommit}\n\n{full.Summary}\n\n{string.Join("\n", full.Limitations)}\n\n{full.ResultJson}"));
            }
            if (checks.Count < 50) break;
            if (evidence.Count > 100000) throw TooLarge();
        }
        var snapshot = new CardShareSnapshot(1, card.Key, card.DisplayId, card.Title, card.Description,
            board?.Name ?? "Board", lane?.Name ?? "", card.Type, card.Priority,
            BoardSelection.TryParse(card.Assignee, out var assignee) ? "base:" + assignee!.Cli : null, card.Points, card.Tags,
            card.Blocked, card.Flagged, card.CreatedUtc, card.UpdatedUtc,
            Discussion(detail),
            (await boards.GetCardHistoryAsync(project, card.Id, ct)).Select(c => HistoryEntry(c, card.Key)).ToList(), recordings, commits, files,
            metadata.LinkedCards.Select(c => new CardShareRelated(c.Key, c.DisplayId, c.Title)).ToList(), evidence)
        {
            CodeLinks = detail.CodeLinks.Count == 0 ? null : detail.CodeLinks.Select(link => new CardShareCodeLink(link.Url, link.Kind, link.Label)).ToList()
        };
        // Serialize the complete card once: these bytes are both the transfer body and the content hash.
        var json = JsonSerializer.SerializeToUtf8Bytes(snapshot, CardSharingJsonContext.Default.CardShareSnapshot);
        if (json.Length > MaxBytes - 1024) throw TooLarge();
        var current = await boards.FindCardAsync(project, card.Id, ct);
        // Research is append-only and does not touch UpdatedUtc. A version removed or
        // superseded while we were collecting evidence must not go into a public share.
        var research = await boards.GetResearchHistoryAsync(project, card.Id, 1, ct);
        if (current is null || current.UpdatedUtc != card.UpdatedUtc || research is null
            || research.Total != detail.Research.Total || research.Latest != detail.Research.Latest)
            throw new BoardValidationException("The card changed while preparing the share. Try again.");
        return new(snapshot, json, Convert.ToHexStringLower(SHA256.HashData(json)));
    }
    /// <summary>
    /// Comments and notes in the order they were written. The card's research appears as it stands
    /// (VIBE-410): the newest version under the name of whoever changed it last, in place of the
    /// first automatic findings. Removed research is not published.
    /// </summary>
    private static List<CardShareEntry> Discussion(BoardCardDetailRecord detail)
    {
        var entries = detail.Comments.Concat(detail.Notes).DistinctBy(entry => entry.Id)
            .Where(entry => !BoardResearchText.IsAutomatic(entry.Author))
            .Select(entry => new CardShareEntry(entry.Author.Label, entry.Author.Purpose, entry.Body, entry.CreatedUtc)).ToList();
        if (detail.Research.Latest is { Text: { } findings } latest)
            entries.Add(new(latest.Author.Label, null, "## Research\n\n" + findings, latest.CreatedUtc));
        return entries.OrderBy(entry => entry.CreatedUtc).ToList();
    }

    private static CardShareEntry HistoryEntry(BoardCommentRecord entry, string cardKey)
    {
        // Use the existing portable-field projection, including its assignee normalization.
        // Raw change JSON and generated summaries can contain local launch configuration.
        var portable = BoardSyncService.ToWire(new(entry, cardKey));
        var body = portable.Body;
        if (portable.Changes is { ValueKind: JsonValueKind.Object } changes)
        {
            foreach (var field in changes.EnumerateObject())
            {
                // A research version's text is published once, as the research stands, in the discussion
                // (VIBE-410). Its history entry says what happened and why, so a public page never
                // carries an earlier version or research that was removed.
                if (field.NameEquals(BoardResearchText.ChangeField))
                {
                    body += "\n\n" + ResearchLine(field.Value);
                    continue;
                }
                body += "\n\n" + field.Name;
                foreach (var value in field.Value.EnumerateObject())
                    body += "\n" + value.Name + ": " + (value.Value.ValueKind == JsonValueKind.String
                        ? value.Value.GetString() : value.Value.GetRawText());
            }
        }
        return new(entry.Author.Label, entry.Author.Purpose, body, entry.CreatedUtc);
    }
    // "Research updated: <summary>" or "Research removed: <summary>", from a version's change entry.
    private static string ResearchLine(JsonElement research)
    {
        var to = research.ValueKind == JsonValueKind.Object && research.TryGetProperty("to", out var value) ? value : default;
        string? Text(string name) =>
            to.ValueKind == JsonValueKind.Object && to.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        var line = Text("text") is null ? "Research removed" : "Research updated";
        return Text("summary") is { Length: > 0 } summary ? line + ": " + summary : line;
    }

    private static BoardValidationException TooLarge() => new("The complete card exceeds the 64 MiB sharing transfer limit. No partial card was published.");
}

/// <summary>A captured snapshot with its single serialization, hashed once and transferred as-is.</summary>
public sealed record CardShareDocument(CardShareSnapshot Snapshot, byte[] Json, string Hash);
