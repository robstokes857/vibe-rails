using Microsoft.Data.Sqlite;

namespace VibeRails.Services.Board;

public sealed partial class BoardStore
{
    private const string ResearchSchemaSql = """
        CREATE TABLE IF NOT EXISTS BoardResearchSettings (
            BoardId TEXT PRIMARY KEY REFERENCES Boards(Id) ON DELETE CASCADE,
            Enabled INTEGER NOT NULL DEFAULT 0, EnabledUTC TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS BoardResearchRuns (
            CardId TEXT PRIMARY KEY REFERENCES BoardCards(Id) ON DELETE CASCADE,
            RunId TEXT NOT NULL, State TEXT NOT NULL, Snapshot TEXT NOT NULL,
            StartedUTC TEXT NOT NULL, Brief TEXT NULL, Reason TEXT NULL
        );
        CREATE TABLE IF NOT EXISTS BoardResearchUsage (
            RunId TEXT PRIMARY KEY, CardId TEXT NOT NULL REFERENCES BoardCards(Id) ON DELETE CASCADE,
            InputTokens INTEGER NOT NULL, OutputTokens INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS IX_BoardResearchUsage_Card ON BoardResearchUsage(CardId);
        """;

    // Kept separate so a still-running older backend cannot cancel agent attempts as ineligible.
    private const string AgentResearchSchemaSql = """
        CREATE TABLE IF NOT EXISTS BoardAgentResearchRuns (
            CardId TEXT PRIMARY KEY REFERENCES BoardCards(Id) ON DELETE CASCADE,
            RunId TEXT NOT NULL, State TEXT NOT NULL, Snapshot TEXT NOT NULL,
            StartedUTC TEXT NOT NULL, Brief TEXT NULL, Reason TEXT NULL
        );
        CREATE TRIGGER IF NOT EXISTS BoardAgentResearch_Disabled
        AFTER UPDATE OF Enabled ON BoardResearchSettings WHEN NEW.Enabled = 0
        BEGIN
            UPDATE BoardAgentResearchRuns SET State = 'cancelled', Reason = 'disabled'
            WHERE State IN ('queued','running') AND CardId IN
                (SELECT c.Id FROM BoardCards c JOIN BoardColumns k ON k.Id = c.ColumnId WHERE k.BoardId = NEW.BoardId);
        END;
        """;

    private static string ResearchRunTable(bool agentMade) => agentMade ? "BoardAgentResearchRuns" : "BoardResearchRuns";

    private const string ResearchEligibleSql = """
        c.DeletedUTC IS NULL AND (c.AgentMade = 0 OR c.ResearchAgentEligible = 1)
        AND s.Enabled = 1 AND c.CreatedUTC >= s.EnabledUTC
        AND (COALESCE(c.RemoteCreated, 0) = 0 OR EXISTS
            (SELECT 1 FROM BoardComments m WHERE m.CardId = c.Id AND m.Kind = 'created'
                AND json_valid(m.Changes) AND json_extract(m.Changes, '$.researchEligible.to') = 1))
        AND NOT EXISTS (SELECT 1 FROM BoardSharedOrigins o WHERE o.BoardId = k.BoardId)
        AND NOT EXISTS (SELECT 1 FROM BoardJiraConnections j WHERE j.BoardId = k.BoardId)
        AND NOT EXISTS (SELECT 1 FROM BoardAdoConnections a WHERE a.BoardId = k.BoardId)
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetResearchDiscussionAsync(string projectPath, string cardId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT substr(m.Body, 1, 601) FROM BoardComments m
            JOIN BoardCards c ON c.Id = m.CardId
            WHERE c.Id = $id AND c.ProjectPath = $project{ProjectPathCollation} AND c.DeletedUTC IS NULL
                AND m.Kind IN ('comment', 'note') AND m.DiscussionHidden = 0
                AND NOT EXISTS (SELECT 1 FROM BoardDeletedComments d WHERE d.CommentId = m.Id)
            ORDER BY m.CreatedUTC DESC, m.Id DESC LIMIT 3;
            """;
        cmd.Parameters.AddWithValue("$id", cardId);
        cmd.Parameters.AddWithValue("$project", NormalizeProjectPath(projectPath));
        var excerpts = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var text = reader.GetString(0);
            excerpts.Add(text.Length > 600 ? text[..580] + "\n[truncated]" : text);
        }
        return excerpts;
    }

    /// <inheritdoc />
    public async Task<BoardResearchSettings?> GetResearchSettingsAsync(string projectPath, string boardId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        if (await ReadBoardAsync(db, null, NormalizeProjectPath(projectPath), boardId, ct) is null) return null;
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Enabled, EnabledUTC FROM BoardResearchSettings WHERE BoardId = $id";
        cmd.Parameters.AddWithValue("$id", boardId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetBoolean(0), ParseDb(reader.GetString(1))) : new();
    }

    /// <inheritdoc />
    public async Task<BoardResearchSettings?> SaveResearchSettingsAsync(string projectPath, string boardId, bool enabled, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        var project = NormalizeProjectPath(projectPath);
        if (await ReadBoardAsync(db, tx, project, boardId, ct) is null) return null;
        await RequireWritableBoardAsync(db, tx, boardId, ct);
        var now = DateTime.UtcNow;
        await ResearchExecuteAsync(db, tx, """
            INSERT INTO BoardResearchSettings (BoardId, Enabled, EnabledUTC) VALUES ($id, $enabled, $now)
            ON CONFLICT(BoardId) DO UPDATE SET Enabled = excluded.Enabled,
                EnabledUTC = CASE WHEN BoardResearchSettings.Enabled = 0 AND excluded.Enabled = 1
                    THEN excluded.EnabledUTC ELSE BoardResearchSettings.EnabledUTC END;
            """, ct, ("$id", boardId), ("$enabled", enabled), ("$now", ToDb(now)));
        if (!enabled)
            await ResearchExecuteAsync(db, tx, """
                UPDATE BoardResearchRuns SET State = 'cancelled', Reason = 'disabled'
                WHERE State IN ('queued','running') AND CardId IN
                    (SELECT c.Id FROM BoardCards c JOIN BoardColumns k ON k.Id = c.ColumnId WHERE k.BoardId = $id);
                """, ct, ("$id", boardId));
        await tx.CommitAsync(ct);
        return await GetResearchSettingsAsync(projectPath, boardId, ct);
    }

    private static async Task<bool> ResearchEligibleAsync(SqliteConnection db, SqliteTransaction? tx, string cardId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            SELECT 1 FROM BoardCards c JOIN BoardColumns k ON k.Id = c.ColumnId
            JOIN BoardResearchSettings s ON s.BoardId = k.BoardId WHERE c.Id = $id AND {ResearchEligibleSql};
            """;
        cmd.Parameters.AddWithValue("$id", cardId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    /// <inheritdoc />
    public async Task<BoardResearchStatus?> GetResearchStatusAsync(string projectPath, string cardId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var card = await ReadCardAsync(db, null, NormalizeProjectPath(projectPath), cardId, ct);
        if (card is null) return null;
        await ReconcileResearchAsync(db, null, projectPath, card.Id, ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT State, Brief,
                COALESCE((SELECT SUM(InputTokens) FROM BoardResearchUsage WHERE CardId = $id), 0),
                COALESCE((SELECT SUM(OutputTokens) FROM BoardResearchUsage WHERE CardId = $id), 0), Reason, StartedUTC
            FROM {ResearchRunTable(card.AgentMade)} WHERE CardId = $id;
            """;
        cmd.Parameters.AddWithValue("$id", card.Id);
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                var expired = reader.GetString(0) == "running" && ParseDb(reader.GetString(5)) < DateTime.UtcNow.AddMinutes(-5);
                return new(expired ? "failed" : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetInt32(2), reader.GetInt32(3), expired ? "interrupted" : reader.IsDBNull(4) ? null : reader.GetString(4));
            }
        }
        return new(await ResearchEligibleAsync(db, null, card.Id, ct) ? "queued" : "off");
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetResearchCandidatesAsync(string projectPath, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await ReconcileResearchAsync(db, null, projectPath, null, ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT c.Id FROM BoardCards c JOIN BoardColumns k ON k.Id = c.ColumnId
            JOIN BoardResearchSettings s ON s.BoardId = k.BoardId
            LEFT JOIN BoardResearchRuns r ON r.CardId = c.Id
            LEFT JOIN BoardAgentResearchRuns a ON a.CardId = c.Id
            WHERE c.ProjectPath = $project{ProjectPathCollation} AND {ResearchEligibleSql}
                AND (CASE WHEN c.AgentMade <> 0 THEN a.State ELSE r.State END IS NULL
                     OR CASE WHEN c.AgentMade <> 0 THEN a.State ELSE r.State END = 'queued')
            ORDER BY c.CreatedUTC, c.Id LIMIT 10;
            """;
        cmd.Parameters.AddWithValue("$project", NormalizeProjectPath(projectPath));
        var ids = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) ids.Add(reader.GetString(0));
        return ids;
    }

    /// <inheritdoc />
    public async Task<BoardResearchClaim?> ClaimResearchAsync(string projectPath, string cardId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        var card = await ReadCardAsync(db, tx, NormalizeProjectPath(projectPath), cardId, ct);
        if (card is null) return null;
        await ReconcileResearchAsync(db, tx, projectPath, card.Id, ct);
        if (!await ResearchEligibleAsync(db, tx, card.Id, ct))
        {
            await tx.CommitAsync(ct);
            return null;
        }
        var claim = new BoardResearchClaim(NewId("research"), card, BoardResearchSnapshot.Of(card));
        var table = ResearchRunTable(card.AgentMade);
        var wrote = await ResearchExecuteAsync(db, tx, $"""
            INSERT INTO {table} (CardId, RunId, State, Snapshot, StartedUTC)
            VALUES ($id, $run, 'running', $snapshot, $now)
            ON CONFLICT(CardId) DO UPDATE SET RunId = excluded.RunId, State = 'running', Snapshot = excluded.Snapshot,
                StartedUTC = excluded.StartedUTC, Reason = NULL
            WHERE {table}.State = 'queued';
            """, ct, ("$id", card.Id), ("$run", claim.RunId), ("$snapshot", claim.Snapshot), ("$now", ToDb(DateTime.UtcNow)));
        await tx.CommitAsync(ct);
        return wrote == 1 ? claim : null;
    }

    private static async Task<bool> ResearchCurrentAsync(SqliteConnection db, SqliteTransaction? tx, BoardResearchClaim claim, CancellationToken ct)
    {
        var card = await ReadCardAsync(db, tx, NormalizeProjectPath(claim.Card.ProjectPath), claim.Card.Id, ct);
        if (card is null || BoardResearchSnapshot.Of(card) != claim.Snapshot || !await ResearchEligibleAsync(db, tx, card.Id, ct)) return false;
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT 1 FROM {ResearchRunTable(card.AgentMade)} WHERE CardId = $id AND RunId = $run AND State = 'running' AND StartedUTC > $cutoff";
        cmd.Parameters.AddWithValue("$id", card.Id);
        cmd.Parameters.AddWithValue("$run", claim.RunId);
        cmd.Parameters.AddWithValue("$cutoff", ToDb(DateTime.UtcNow.AddMinutes(-5)));
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    /// <inheritdoc />
    public async Task<bool> IsResearchCurrentAsync(BoardResearchClaim claim, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await ResearchCurrentAsync(db, null, claim, ct);
    }

    /// <inheritdoc />
    public async Task RecordResearchUsageAsync(BoardResearchClaim claim, int inputTokens, int outputTokens, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        await WriteResearchUsageAsync(db, tx, claim, inputTokens, outputTokens, ct);
        await tx.CommitAsync(ct);
    }

    private static Task<int> WriteResearchUsageAsync(SqliteConnection db, SqliteTransaction tx, BoardResearchClaim claim,
        int inputTokens, int outputTokens, CancellationToken ct) => ResearchExecuteAsync(db, tx, $"""
            INSERT INTO BoardResearchUsage (RunId, CardId, InputTokens, OutputTokens)
            SELECT $run, Id, $input, $output FROM BoardCards WHERE Id = $id AND ProjectPath = $project{ProjectPathCollation} AND DeletedUTC IS NULL
            ON CONFLICT(RunId) DO UPDATE SET InputTokens = MAX(InputTokens, excluded.InputTokens),
                OutputTokens = MAX(OutputTokens, excluded.OutputTokens);
            """, ct, ("$run", claim.RunId), ("$id", claim.Card.Id), ("$project", NormalizeProjectPath(claim.Card.ProjectPath)),
            ("$input", Math.Max(0, inputTokens)), ("$output", Math.Max(0, outputTokens)));

    /// <inheritdoc />
    public async Task<bool> FinishResearchAsync(BoardResearchClaim claim, string state, string? brief,
        IReadOnlyList<BoardResearchLink> links, int inputTokens, int outputTokens, string? reason, CancellationToken ct = default)
    {
        if (state is not ("complete" or "failed" or "cancelled") || brief?.Length > 20_000 || links.Count > 16)
            throw new BoardValidationException("Invalid research result.");
        await using var db = await OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        var current = await ResearchCurrentAsync(db, tx, claim, ct);
        await WriteResearchUsageAsync(db, tx, claim, inputTokens, outputTokens, ct);
        if (!current) { state = "stale"; brief = null; reason = "card_changed"; }
        var updated = await ResearchExecuteAsync(db, tx, $"""
            UPDATE {ResearchRunTable(claim.Card.AgentMade)} SET State = $state, Brief = $brief, Reason = $reason
            WHERE CardId = $id AND RunId = $run AND State = 'running';
            """, ct, ("$state", state), ("$brief", brief), ("$reason", reason), ("$id", claim.Card.Id), ("$run", claim.RunId));
        if (updated == 1 && current && state == "complete" && !string.IsNullOrWhiteSpace(brief))
        {
            var targets = new List<string>();
            foreach (var link in links)
            {
                var target = await ReadCardAsync(db, tx, claim.Card.ProjectPath, link.CardId, ct);
                if (target is null || target.Id == claim.Card.Id || await IsImportedBoardAsync(db, tx, target.BoardId, ct)) continue;
                targets.Add(target.Id);
            }
            await InsertDraftLinksAsync(db, tx, claim.Card, targets.Distinct().ToList(), ct);
            await ResearchExecuteAsync(db, tx, """
                INSERT INTO BoardComments (Id, CardId, AuthorKind, AuthorLabel, Body, CreatedUTC, Kind, Changes)
                VALUES ($id, $card, 'system', 'Card research', $body, $now, 'comment', '{"syncToJira":{"to":false}}');
                """, ct, ("$id", NewId("cm")), ("$card", claim.Card.Id), ("$body", "## Research\n\n" + brief), ("$now", ToDb(DateTime.UtcNow)));
            await TouchCardAsync(db, tx, claim.Card.Id, ct);
        }
        await tx.CommitAsync(ct);
        return updated == 1 && current;
    }

    /// <inheritdoc />
    public async Task<bool> SetResearchActionAsync(string projectPath, string cardId, bool retry, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        var card = await ReadCardAsync(db, tx, NormalizeProjectPath(projectPath), cardId, ct);
        if (card is null) return false;
        await RequireWritableBoardAsync(db, tx, card.BoardId, ct);
        if (retry && !await ResearchEligibleAsync(db, tx, card.Id, ct))
            throw new BoardValidationException("Automatic research is not enabled for this card.");
        await ResearchExecuteAsync(db, tx, $"""
            INSERT INTO {ResearchRunTable(card.AgentMade)} (CardId, RunId, State, Snapshot, StartedUTC)
            VALUES ($id, $run, $state, '', $now)
            ON CONFLICT(CardId) DO UPDATE SET RunId = excluded.RunId, State = excluded.State,
                Snapshot = '', StartedUTC = excluded.StartedUTC, Reason = NULL;
            """, ct, ("$id", card.Id), ("$run", NewId("research")), ("$state", retry ? "queued" : "cancelled"), ("$now", ToDb(DateTime.UtcNow)));
        await tx.CommitAsync(ct);
        return true;
    }

    // Eligibility can disappear through a cross-board move, tracker connection or an older writer.
    // Persist cancellation so later reads/moves cannot resurrect a pending attempt we already released.
    private static async Task ReconcileResearchAsync(SqliteConnection db, SqliteTransaction? tx, string project,
        string? cardId, CancellationToken ct)
    {
        foreach (var table in new[] { "BoardResearchRuns", "BoardAgentResearchRuns" })
            await ResearchExecuteAsync(db, tx, $"""
            UPDATE {table} SET State = 'cancelled', Reason = 'ineligible'
            WHERE State IN ('queued','running') AND ($id IS NULL OR CardId = $id)
                AND CardId IN (SELECT Id FROM BoardCards WHERE ProjectPath = $project{ProjectPathCollation})
                AND NOT EXISTS (
                    SELECT 1 FROM BoardCards c JOIN BoardColumns k ON k.Id = c.ColumnId
                    JOIN BoardResearchSettings s ON s.BoardId = k.BoardId
                    WHERE c.Id = {table}.CardId AND {ResearchEligibleSql});
            """, ct, ("$project", NormalizeProjectPath(project)), ("$id", cardId));
    }

    private static async Task<int> ResearchExecuteAsync(SqliteConnection db, SqliteTransaction? tx, string sql,
        CancellationToken ct, params (string Key, object? Value)[] values)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (key, value) in values) cmd.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
