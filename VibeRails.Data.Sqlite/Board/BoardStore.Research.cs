using System.Text;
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

    // Only 10.14.15 used this separate queue. Keep its status available until a modern attempt.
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

    // board-research/3 (VIBE-402, additive, no backfill): the description an attempt read (Basis), the
    // attempt number in its round (Tries), when it ended, and the card edit already judged a small change.
    // Rows older versions wrote keep NULLs here and never restart automatically.
    private static readonly string[] ResearchRoundColumnsSql =
    [
        "ALTER TABLE BoardResearchRuns ADD COLUMN Basis TEXT",
        "ALTER TABLE BoardResearchRuns ADD COLUMN Tries INTEGER",
        "ALTER TABLE BoardResearchRuns ADD COLUMN EndedUTC TEXT",
        "ALTER TABLE BoardResearchRuns ADD COLUMN CheckedUTC TEXT"
    ];

    // One local row per card. Requests are bound to the saved edit and preceding attempt (possibly none).
    // A claim changes the run id, so even older workers consume the request exactly once.
    private const string ResearchProgressSchemaSql = """
        CREATE TABLE IF NOT EXISTS BoardResearchProgress (
            CardId TEXT PRIMARY KEY REFERENCES BoardCards(Id) ON DELETE CASCADE,
            RunId TEXT, CardUpdatedUTC TEXT, RequestedUTC TEXT, Step INTEGER, SourceCount INTEGER
        );
        CREATE INDEX IF NOT EXISTS IX_BoardResearchProgress_Requested
            ON BoardResearchProgress(RequestedUTC) WHERE RequestedUTC IS NOT NULL;
        """;

    private const string ResearchProgressJoin = """
        LEFT JOIN BoardResearchProgress p ON p.CardId = c.Id AND p.RunId IS r.RunId
            AND (p.RequestedUTC IS NULL OR p.CardUpdatedUTC = c.UpdatedUTC)
        """;

    // Creation by a person, an agent or a tracker qualifies. Synced cards still need the
    // hosted creation marker so another desktop's uploaded cards don't start duplicate work.
    private const string ResearchSourceSql = """
        c.DeletedUTC IS NULL
        AND (COALESCE(c.RemoteCreated, 0) = 0 OR EXISTS
            (SELECT 1 FROM BoardComments m WHERE m.CardId = c.Id AND m.Kind = 'created'
                AND json_valid(m.Changes) AND json_extract(m.Changes, '$.researchEligible.to') = 1))
        AND NOT EXISTS (SELECT 1 FROM BoardSharedOrigins o WHERE o.BoardId = k.BoardId)
        """;

    // Admit a pre-upgrade card only on explicit request. A transfer refresh (step zero with no
    // run) survives edits. A request in the card dialog is valid only for the matching saved edit.
    private const string AgentResearchCutoffSql = "(SELECT AppliedUTC FROM SchemaMigrations WHERE Component = 'board-research' AND Version = 7)";
    private const string ResearchNewCardSql = $"""
        (CASE WHEN c.AgentMade = 1 THEN
            c.CreatedUTC >= {AgentResearchCutoffSql}
            AND NOT EXISTS (SELECT 1 FROM BoardAgentResearchRuns legacy WHERE legacy.CardId = c.Id)
        ELSE c.CreatedUTC >= (SELECT AppliedUTC FROM SchemaMigrations WHERE Component = 'board-research' AND Version = 4) END)
        """;
    private const string ResearchAdmittedSql = $"""
        (r.CardId IS NOT NULL OR {ResearchNewCardSql} OR p.RequestedUTC IS NOT NULL OR EXISTS (
            SELECT 1 FROM BoardResearchProgress transfer
            WHERE transfer.CardId = c.Id AND transfer.RunId IS NULL AND transfer.Step = 0))
        """;
    private const string ResearchEligibleSql = $"{ResearchSourceSql} AND {ResearchAdmittedSql}";

    /// <summary>A shorter description waits: research needs something to go on.</summary>
    internal const int ResearchMinimumDescription = 20;
    private const int ResearchQueuePage = 10;
    /// <summary>Why an attempt ended when its card became an epic. It starts over if the card stops being one.</summary>
    private const string EpicReason = "epic";
    private static readonly TimeSpan ResearchQuiet = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ResearchRetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ResearchExpiry = TimeSpan.FromMinutes(5);

    private static readonly string ResearchDescribedSql =
        $"length(trim(c.Description, ' ' || char(9, 10, 13))) >= {ResearchMinimumDescription}";

    // Older MCP links have no marker. Only the recorded creator's own pre-upgrade link can
    // be attribution. The creation cutoff still keeps those cards out of the automatic queue.
    // An explicit work mark (0) or a launch that refined the origin always wins. Creator
    // progress and commits also count when the old link or an unlinked card has no marker.
    private const string ResearchSessionWorkSql = $"""
        (w.Origin <> 'mcp' OR COALESCE(w.CreationOnly,
            c.AgentMade = 1 AND w.SessionId IS c.AgentMadeSessionId AND w.CreatedUTC < {AgentResearchCutoffSql}, 0) <> 1)
        """;
    private const string ResearchWorkStartedSql = $"""
        (c.ResearchWorkStarted IS 1
            OR EXISTS (SELECT 1 FROM BoardCardSessions w WHERE w.CardId = c.Id AND {ResearchSessionWorkSql})
            OR EXISTS (SELECT 1 FROM BoardAdditionalCardSessions w WHERE w.CardId = c.Id AND {ResearchSessionWorkSql})
            OR EXISTS (SELECT 1 FROM BoardDesktopActivity w WHERE w.CardId = c.Id
                AND w.ClientId <> 'creator' AND w.CreationOnly IS NOT 1)
            OR (c.AgentMadeSessionId IS NOT NULL AND (
                EXISTS (SELECT 1 FROM BoardComments w WHERE w.CardId = c.Id AND w.SessionId = c.AgentMadeSessionId
                    AND w.AuthorKind = 'agent' AND w.Kind IN ('comment','note'))
                OR EXISTS (SELECT 1 FROM BoardSessionCommits w WHERE w.CardId = c.Id AND w.SessionId = c.AgentMadeSessionId)))
            OR EXISTS (SELECT 1 FROM BoardLaunchEvents w WHERE w.CardId = c.Id AND w.RunId IS NOT NULL))
        """;

    // Older roots cancel every 'running' attempt on an agent card during their queue scan.
    // Distinguish just that lease on disk. The worker and UI see the same running state.
    private const string AgentRunning = "agent_running";
    private const string RunningStatesSql = $"'running','{AgentRunning}'";

    // The one retry, after a failed attempt or one whose backend died while it ran.
    private const string ResearchRetrySql = $"""
        (r.Tries = 1 AND ((r.State = 'failed' AND (r.EndedUTC <= $retry OR p.RequestedUTC IS NOT NULL))
            OR (r.State IN ({RunningStatesSql}) AND r.StartedUTC <= $expired)))
        """;

    private const string ResearchCompareSql = """
        r.Basis IS NOT NULL AND c.UpdatedUTC > COALESCE(r.CheckedUTC, '') AND c.Description <> r.Basis
        """;

    // An explicit request can skip the quiet period and change threshold, but still checks the
    // source, description, work and running attempt. Only older versions write State = 'queued'.
    // For automatic rounds the claim judges the change size and CheckedUTC skips known small edits.
    private static readonly string ResearchDueSql = $"""
        {ResearchEligibleSql} AND (r.State = 'queued' OR ({ResearchDescribedSql} AND (c.UpdatedUTC <= $quiet OR p.RequestedUTC IS NOT NULL)
            AND NOT {ResearchWorkStartedSql} AND (r.CardId IS NULL OR {ResearchRetrySql}
                OR (p.RequestedUTC IS NOT NULL AND (r.State NOT IN ({RunningStatesSql}) OR r.StartedUTC <= $expired))
                OR (r.State = 'stale' AND r.Reason IN ('attachments_changed','project_changed','{EpicReason}'))
                OR ({ResearchCompareSql}
                    AND (r.State IN ('complete', 'failed', 'stale') OR (r.State IN ({RunningStatesSql}) AND r.StartedUTC <= $expired))))))
        """;

    private static void AddResearchTimes(SqliteCommand cmd, DateTime now)
    {
        cmd.Parameters.AddWithValue("$quiet", ToDb(now - ResearchQuiet));
        cmd.Parameters.AddWithValue("$retry", ToDb(now - ResearchRetryDelay));
        cmd.Parameters.AddWithValue("$expired", ToDb(now - ResearchExpiry));
    }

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

    private static async Task<bool> ResearchEligibleAsync(SqliteConnection db, SqliteTransaction? tx, string cardId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            SELECT {EpicTextSql} FROM BoardCards c JOIN BoardColumns k ON k.Id = c.ColumnId
            WHERE c.Id = $id AND {ResearchSourceSql};
            """;
        cmd.Parameters.AddWithValue("$id", cardId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) && !IsEpicText(reader, 0);
    }

    // An epic card only lists other cards, and research runs on each of those (VIBE-443). SQL finds the
    // descriptions worth parsing; the parser decides, so a list quoted in a code block is not one.
    private static bool IsEpicText(SqliteDataReader row, int column) => !row.IsDBNull(column) && BoardEpics.IsEpic(row.GetString(column));

    /// <inheritdoc />
    public async Task<BoardResearchStatus?> GetResearchStatusAsync(string projectPath, string cardId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var card = await ReadCardAsync(db, null, NormalizeProjectPath(projectPath), cardId, ct);
        if (card is null) return null;
        await ReconcileResearchAsync(db, null, projectPath, card.Id, ct);
        return await ReadResearchDetailAsync(db, null, card, ct);
    }

    /// <inheritdoc />
    public Task<BoardResearchStatus?> SendResearchNowAsync(string projectPath, string cardId, DateTime dueUtc, CancellationToken ct = default) =>
        QueueResearchAsync(projectPath, cardId, new(DueUtc: dueUtc), ct);

    /// <inheritdoc />
    public Task<BoardResearchStatus?> RequestResearchAsync(string projectPath, string cardId, string requestToken, CancellationToken ct = default) =>
        QueueResearchAsync(projectPath, cardId, new(Token: requestToken), ct);

    private readonly record struct ResearchRequestCondition(DateTime? DueUtc = null, string? Token = null);

    // Editing or removing research appends a version without changing the card timestamp. Retire
    // the pending request in that same transaction. Running attempts check ExpectedLatestId.
    private static Task ExpireResearchRequestAsync(SqliteConnection db, SqliteTransaction tx, string cardId, CancellationToken ct) =>
        ResearchExecuteAsync(db, tx, """
            UPDATE BoardResearchProgress SET RequestedUTC = NULL, CardUpdatedUTC = NULL
            WHERE CardId = $id AND RequestedUTC IS NOT NULL;
            """, ct, ("$id", cardId));

    private async Task<BoardResearchStatus?> QueueResearchAsync(string projectPath, string cardId,
        ResearchRequestCondition condition, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        var card = await ReadCardAsync(db, tx, NormalizeProjectPath(projectPath), cardId, ct);
        if (card is null) return null;
        var status = await ReadResearchDetailAsync(db, tx, card, ct);
        if (condition.DueUtc is { } dueUtc)
        {
            if (status.Progress is not { State: "queued", DueUtc: { } due } || due != dueUtc || due <= DateTime.UtcNow)
                throw new BoardConflictException("The research countdown changed. Check the current status.");
        }
        else if (status.RequestToken is null || status.RequestToken != condition.Token)
            throw new BoardConflictException("Research is no longer available for this version of the card. Check the current status.");

        await ResearchExecuteAsync(db, tx, """
            INSERT INTO BoardResearchProgress (CardId, RunId, CardUpdatedUTC, RequestedUTC)
            SELECT c.Id, r.RunId, c.UpdatedUTC, $now FROM BoardCards c
            LEFT JOIN BoardResearchRuns r ON r.CardId = c.Id WHERE c.Id = $id
            ON CONFLICT(CardId) DO UPDATE SET RunId = excluded.RunId, CardUpdatedUTC = excluded.CardUpdatedUTC,
                RequestedUTC = excluded.RequestedUTC, SourceCount = NULL,
                Step = CASE WHEN excluded.RunId IS NULL AND BoardResearchProgress.Step = 0 THEN 0 END;
            """, ct, ("$id", card.Id), ("$now", ToDb(DateTime.UtcNow)));
        await tx.CommitAsync(ct);
        return QueuedResearch(condition.DueUtc is null ? null : status.Reason, null) with
        {
            InputTokens = status.InputTokens, OutputTokens = status.OutputTokens
        };
    }

    /// <inheritdoc />
    public async Task<bool> ReportResearchStepAsync(BoardResearchClaim claim, int step, int sourceCount, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await using var tx = claim.RenewLease ? db.BeginTransaction() : null;
        var now = DateTime.UtcNow;
        var cutoff = ToDb(now - ResearchExpiry);
        if (claim.RenewLease)
        {
            // Older workers expire a claim five minutes after StartedUTC. Keep that lease
            // current, saving the original clock against this run only, even across versions.
            var renewed = await ResearchExecuteAsync(db, tx, $"""
                UPDATE BoardResearchRuns SET StartedUTC = $now, AttemptRunId = RunId,
                    AttemptStartedUTC = CASE WHEN AttemptRunId = RunId THEN AttemptStartedUTC ELSE StartedUTC END
                WHERE CardId = $id AND RunId = $run AND State IN ({RunningStatesSql}) AND StartedUTC > $cutoff;
                """, ct, ("$id", claim.Card.Id), ("$run", claim.RunId), ("$now", ToDb(now)), ("$cutoff", cutoff));
            if (renewed == 0) return false;
        }
        var reported = await ResearchExecuteAsync(db, tx, $"""
            INSERT INTO BoardResearchProgress (CardId, RunId, Step, SourceCount)
            SELECT CardId, RunId, $step, $sources FROM BoardResearchRuns
            WHERE CardId = $id AND RunId = $run AND State IN ({RunningStatesSql}) AND StartedUTC > $cutoff
            ON CONFLICT(CardId) DO UPDATE SET RunId = excluded.RunId, CardUpdatedUTC = NULL,
                RequestedUTC = NULL, Step = excluded.Step, SourceCount = excluded.SourceCount;
            """, ct, ("$id", claim.Card.Id), ("$run", claim.RunId), ("$step", step), ("$sources", sourceCount), ("$cutoff", cutoff));
        if (tx is not null) await tx.CommitAsync(ct);
        return reported == 1;
    }

    private static async Task<BoardResearchStatus> ReadResearchDetailAsync(SqliteConnection db, SqliteTransaction? tx,
        BoardCardRecord card, CancellationToken ct)
    {
        if (BoardEpics.IsEpic(card.Description)) return new("off");
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            SELECT {ResearchStatusColumns}, r.Brief, r.RunId,
                legacy.State AS LegacyState, legacy.Reason AS LegacyReason, legacy.Brief AS LegacyBrief,
                (SELECT m.Id {ResearchVersionRowsSql} ORDER BY m.CreatedUTC DESC, m.Id DESC LIMIT 1) AS VersionId,
                COALESCE((SELECT SUM(InputTokens) FROM BoardResearchUsage WHERE CardId = c.Id), 0) AS InputTokens,
                COALESCE((SELECT SUM(OutputTokens) FROM BoardResearchUsage WHERE CardId = c.Id), 0) AS OutputTokens,
                ({ResearchSourceSql}) AS EligibleSource, {ResearchAdmittedSql} AS Admitted
            FROM BoardCards c JOIN BoardColumns k ON k.Id = c.ColumnId
            LEFT JOIN BoardResearchRuns r ON r.CardId = c.Id
            LEFT JOIN BoardAgentResearchRuns legacy ON legacy.CardId = c.Id AND c.AgentMade = 1 AND r.CardId IS NULL
            {ResearchProgressJoin} WHERE c.Id = $card;
            """;
        cmd.Parameters.AddWithValue("$card", card.Id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new("off");
        var source = reader.GetBoolean(reader.GetOrdinal("EligibleSource"));
        var eligible = source && reader.GetBoolean(reader.GetOrdinal("Admitted"));
        var status = !eligible && reader["LegacyState"] is string legacy
            ? new BoardResearchStatus(legacy, Reason: reader["LegacyReason"] as string)
            : ReadResearchStatus(reader, eligible);
        var canRequest = source && !status.Pending && CanStartResearch(reader);
        return status with
        {
            // An optimistic concurrency check, never a credential. The run changes even on failure,
            // when the card timestamp may stay the same and a delayed second click could otherwise win.
            RequestToken = canRequest ? Hash(Encoding.UTF8.GetBytes(
                $"{card.Id}\0{reader["UpdatedUTC"]}\0{reader["RunId"]}\0{reader["VersionId"]}")) : null,
            Brief = status.Pending ? null : (reader["Brief"] as string ?? reader["LegacyBrief"] as string),
            InputTokens = reader.GetInt32(reader.GetOrdinal("InputTokens")),
            OutputTokens = reader.GetInt32(reader.GetOrdinal("OutputTokens"))
        };
    }

    // The dialog and the activity batch share the same decision. Only materialize the two texts
    // for a changed description the worker hasn't already judged small.
    private static readonly string ResearchStatusColumns = $"""
        r.State, r.Reason, r.StartedUTC, c.UpdatedUTC, p.RequestedUTC, p.Step, p.SourceCount,
        {ResearchDescribedSql} AS Described, {ResearchWorkStartedSql} AS Working,
        CASE WHEN r.AttemptRunId = r.RunId THEN r.AttemptStartedUTC END AS AttemptStartedUTC,
        r.EndedUTC, CASE WHEN r.Basis IS NOT NULL THEN r.Tries END AS Tries,
        CASE WHEN {ResearchCompareSql} THEN r.Basis END AS Basis,
        CASE WHEN {ResearchCompareSql} THEN c.Description END AS Description
        """;

    private static BoardResearchStatus ReadResearchStatus(SqliteDataReader row, bool eligible)
    {
        var state = row["State"] as string;
        if (state == AgentRunning) state = "running";
        var reason = row["Reason"] as string;
        if (state == "running" && ParseDb((string)row["StartedUTC"]) <= DateTime.UtcNow - ResearchExpiry)
            (state, reason) = ("failed", "interrupted");
        if (!eligible) return new(state ?? "off", Reason: reason);

        if (state == "queued") return QueuedResearch(reason, null); // An older version's explicit Retry.
        if (state == "running") return new(state, Reason: reason)
        {
            Progress = new(state, StartedUtc: ParseDb(row["AttemptStartedUTC"] as string ?? (string)row["StartedUTC"]),
                Step: row["Step"] is long step ? (int)step : null,
                SourceCount: row["SourceCount"] is long count ? (int)count : null)
        };
        return state is null ? FirstResearchStatus(row) : FinishedResearchStatus(row, state, reason);
    }

    private static BoardResearchStatus FirstResearchStatus(SqliteDataReader row)
    {
        if (row.GetBoolean(row.GetOrdinal("Working"))) return new("skipped");
        if (!row.GetBoolean(row.GetOrdinal("Described"))) return new("waiting", Reason: "description");
        return QueuedResearch(null, QuietUntil(row));
    }

    private static bool CanStartResearch(SqliteDataReader row) =>
        row.GetBoolean(row.GetOrdinal("Described")) && !row.GetBoolean(row.GetOrdinal("Working"));

    private static BoardResearchStatus FinishedResearchStatus(SqliteDataReader row, string state, string? reason)
    {
        DateTime? ended = row["EndedUTC"] is string at ? ParseDb(at) : null;
        if (CanStartResearch(row))
        {
            if (NextResearchAttempt(row, state, ended) is { } next) return next;
            if (row["RequestedUTC"] is string) return QueuedResearch(null, null);
        }
        return new(state, Reason: reason)
        {
            Progress = state is "complete" or "failed" ? new(state, EndedUtc: ended) : null
        };
    }

    private static BoardResearchStatus QueuedResearch(string? reason, DateTime? due) =>
        new("queued", Reason: reason) { Progress = new("queued", due, Retry: reason == "retry") };

    private static DateTime? QuietUntil(SqliteDataReader row) =>
        row["RequestedUTC"] is string ? null : ParseDb((string)row["UpdatedUTC"]) + ResearchQuiet;

    // A large change gets a fresh round even during the retry delay, just as in ResearchTry.
    private static BoardResearchStatus? NextResearchAttempt(SqliteDataReader row, string state, DateTime? ended)
    {
        if (state is not ("complete" or "failed" or "stale")) return null;
        if (StartsOver(state, row["Reason"] as string)) return QueuedResearch(row["Reason"] as string, QuietUntil(row));
        if (row["Basis"] is string basis && BoardResearchChange.IsLarge(basis, (string)row["Description"]))
            return QueuedResearch("changed", QuietUntil(row));
        if (state != "failed" || row["Tries"] is not 1L) return null;
        var quietUntil = QuietUntil(row);
        var retry = ended + ResearchRetryDelay;
        return QueuedResearch("retry", retry > quietUntil ? retry : quietUntil);
    }

    // One scoped read for the loaded tiles, independent of how many live sessions each has.
    // Skip the brief, usage ledger and all ineligible cards. Only the worker/detail reconciles runs.
    private static async Task<Dictionary<string, BoardResearchProgress>> ReadResearchActivityAsync(
        SqliteConnection db, string project, string boardId, string cardIdsJson, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT {ResearchStatusColumns}, c.Id, {EpicTextSql} AS EpicText
            FROM BoardCards c JOIN BoardColumns k ON k.Id = c.ColumnId AND k.ProjectPath = c.ProjectPath
            LEFT JOIN BoardResearchRuns r ON r.CardId = c.Id
            {ResearchProgressJoin}
            WHERE k.BoardId = $board AND c.ProjectPath = $project{ProjectPathCollation}
                AND c.Id IN (SELECT value FROM json_each($cards)) AND {ResearchEligibleSql};
            """;
        cmd.Parameters.AddWithValue("$project", project);
        cmd.Parameters.AddWithValue("$board", boardId);
        cmd.Parameters.AddWithValue("$cards", cardIdsJson);
        var result = new Dictionary<string, BoardResearchProgress>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (!IsEpicText(reader, reader.GetOrdinal("EpicText")) && ReadResearchStatus(reader, eligible: true).Progress is { } progress)
                result.Add((string)reader["Id"], progress);
        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetResearchCandidatesAsync(string projectPath, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await ReconcileResearchAsync(db, null, projectPath, null, ct);
        await using var cmd = db.CreateCommand();
        // CROSS JOIN makes SQLite start at the small request index, even when it is empty.
        // The ordinary queue keeps its creation index and never sorts the entire backlog.
        var joins = """
            JOIN BoardColumns k ON k.Id = c.ColumnId
            LEFT JOIN BoardResearchRuns r ON r.CardId = c.Id
            """;
        var due = $"c.ProjectPath = $project{ProjectPathCollation} AND {ResearchDueSql}";
        // Epics are due like any other card and are never claimed (VIBE-443). Nothing is stored about that, so a
        // card that stops being one is simply due again. They are passed over here, because only the parser
        // can tell; LIMIT -1 keeps each part's order, and reading stops at the tenth card.
        cmd.CommandText = $"""
            SELECT * FROM (
                SELECT c.Id, {EpicTextSql} FROM BoardResearchProgress p
                CROSS JOIN BoardCards c ON c.Id = p.CardId AND c.UpdatedUTC = p.CardUpdatedUTC
                {joins}
                WHERE p.RequestedUTC IS NOT NULL AND p.RunId IS r.RunId AND {due}
                ORDER BY p.RequestedUTC LIMIT -1
            )
            UNION ALL
            SELECT * FROM (
                SELECT c.Id, {EpicTextSql} FROM BoardCards c {joins} {ResearchProgressJoin}
                WHERE p.RequestedUTC IS NULL AND {due}
                ORDER BY c.CreatedUTC, c.Id LIMIT -1
            );
            """;
        cmd.Parameters.AddWithValue("$project", NormalizeProjectPath(projectPath));
        AddResearchTimes(cmd, DateTime.UtcNow);
        var ids = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (ids.Count < ResearchQueuePage && await reader.ReadAsync(ct))
            if (!IsEpicText(reader, 1)) ids.Add(reader.GetString(0));
        return ids;
    }

    private sealed record DueResearch(string? RunId, string? State, string? Basis, bool Retry, string CardUpdated,
        string? Reason, bool Requested);

    private static async Task<DueResearch?> ReadDueResearchAsync(SqliteConnection db, SqliteTransaction tx, string cardId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            SELECT r.RunId, r.State, r.Basis, {ResearchRetrySql}, c.UpdatedUTC, r.Reason, p.RequestedUTC IS NOT NULL
            FROM BoardCards c JOIN BoardColumns k ON k.Id = c.ColumnId
            LEFT JOIN BoardResearchRuns r ON r.CardId = c.Id
            {ResearchProgressJoin}
            WHERE c.Id = $id AND {ResearchDueSql};
            """;
        cmd.Parameters.AddWithValue("$id", cardId);
        AddResearchTimes(cmd, DateTime.UtcNow);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2), !reader.IsDBNull(3) && reader.GetBoolean(3), reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetBoolean(6));
    }

    /// <inheritdoc />
    public async Task<BoardResearchClaim?> ClaimResearchAsync(string projectPath, string cardId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        var card = await ReadCardAsync(db, tx, NormalizeProjectPath(projectPath), cardId, ct);
        if (card is null) return null;
        await ReconcileResearchAsync(db, tx, projectPath, card.Id, ct);
        var due = BoardEpics.IsEpic(card.Description) ? null : await ReadDueResearchAsync(db, tx, card.Id, ct);
        var tries = due is null ? null : ResearchTry(due, card.Description);
        if (due is null || tries is null)
        {
            if (due is not null) await RecordSmallChangeAsync(db, tx, card.Id, due, ct);
            await tx.CommitAsync(ct);
            return null;
        }
        var claim = new BoardResearchClaim(NewId("research"), card, BoardResearchSnapshot.Of(card))
        {
            ExpectedLatestId = (await ReadResearchHistoryAsync(db, tx, card.Id, 1, ct)).Latest?.Id
        };
        var wrote = await WriteResearchClaimAsync(db, tx, claim, tries.Value, due.RunId, ct);
        await tx.CommitAsync(ct);
        return wrote == 1 ? claim : null;
    }

    // An attempt that ended because of something other than the description gets a new round with the same text.
    private static bool StartsOver(string? state, string? reason) =>
        state == "stale" && reason is "attachments_changed" or "project_changed" or EpicReason;

    // Sending a scheduled retry early still consumes try 2. Only an idle card can request a new round.
    private static int? ResearchTry(DueResearch due, string description) =>
        due.State is null or "queued" || StartsOver(due.State, due.Reason)
        || (due.Basis is not null && BoardResearchChange.IsLarge(due.Basis, description)) ? 1
        : due.Retry ? 2 : due.Requested ? 1 : null;

    // Keep findings and the append-only history intact. Invalidate the claim in the same
    // transaction as the evidence change. Normal eligibility, work and quiet checks still apply.
    private static Task<int> ResearchAttachmentsChangedAsync(SqliteConnection db, SqliteTransaction tx, string id, CancellationToken ct) =>
        ResearchExecuteAsync(db, tx, $"""
            UPDATE BoardResearchRuns SET State = 'stale', Reason = 'attachments_changed'
            WHERE CardId = $id AND State IN ({RunningStatesSql},'complete','failed','stale','queued');
            """, ct, ("$id", id));

    private static Task<int> RequeueTransferredResearchAsync(SqliteConnection db, SqliteTransaction tx, string id, bool refresh, CancellationToken ct) =>
        // An unchecked second move must not inherit the first destination's request. Do not create
        // a synthetic attempt or use 'queued', which means an older client's immediate Retry.
        ResearchExecuteAsync(db, tx, $"""
            UPDATE BoardResearchProgress SET Step = NULL, RequestedUTC = NULL, CardUpdatedUTC = NULL
            WHERE CardId = $id AND RunId IS NULL AND Step = 0;
            INSERT INTO BoardResearchProgress (CardId, Step)
            SELECT c.Id, 0 FROM BoardCards c JOIN BoardColumns k ON k.Id = c.ColumnId
            WHERE c.Id = $id AND $refresh AND NOT {ResearchNewCardSql}
                AND {ResearchSourceSql} AND NOT {ResearchWorkStartedSql}
                AND NOT EXISTS (SELECT 1 FROM BoardResearchRuns r WHERE r.CardId = c.Id)
            ON CONFLICT(CardId) DO UPDATE SET RunId = NULL, Step = 0, SourceCount = NULL,
                RequestedUTC = NULL, CardUpdatedUTC = NULL;
            UPDATE BoardResearchRuns SET State = 'stale', Reason = CASE WHEN $refresh THEN 'project_changed' ELSE 'transferred' END
            WHERE CardId = $id AND ($refresh OR State IN ({RunningStatesSql},'queued'));
            """, ct, ("$refresh", refresh), ("$id", id));

    // A small change since the last attempt read the card: judged once, until the next edit.
    private static Task<int> RecordSmallChangeAsync(SqliteConnection db, SqliteTransaction tx, string cardId, DueResearch due, CancellationToken ct) =>
        ResearchExecuteAsync(db, tx, "UPDATE BoardResearchRuns SET CheckedUTC = $checked WHERE CardId = $id AND RunId = $run;",
            ct, ("$checked", due.CardUpdated), ("$id", cardId), ("$run", due.RunId));

    // Conditional on the row the claim transaction judged, so two roots never claim the same attempt.
    private static Task<int> WriteResearchClaimAsync(SqliteConnection db, SqliteTransaction tx, BoardResearchClaim claim, int tries,
        string? seenRunId, CancellationToken ct) => ResearchExecuteAsync(db, tx, """
            INSERT INTO BoardResearchRuns (CardId, RunId, State, Snapshot, StartedUTC, Basis, Tries)
            VALUES ($id, $run, $state, $snapshot, $now, $basis, $tries)
            ON CONFLICT(CardId) DO UPDATE SET RunId = excluded.RunId, State = excluded.State, Snapshot = excluded.Snapshot,
                StartedUTC = excluded.StartedUTC, Brief = NULL, Reason = NULL, Basis = excluded.Basis,
                Tries = excluded.Tries, EndedUTC = NULL, CheckedUTC = NULL
            WHERE BoardResearchRuns.RunId = $seen;
            """, ct, ("$id", claim.Card.Id), ("$run", claim.RunId), ("$snapshot", claim.Snapshot), ("$now", ToDb(DateTime.UtcNow)),
            ("$state", claim.Card.AgentMade ? AgentRunning : "running"), ("$basis", claim.Card.Description), ("$tries", tries), ("$seen", seenRunId));

    private static async Task<(string? StaleReason, BoardResearchVersion? Latest)> CheckResearchClaimAsync(
        SqliteConnection db, SqliteTransaction? tx, BoardResearchClaim claim, CancellationToken ct)
    {
        var card = await ReadCardAsync(db, tx, NormalizeProjectPath(claim.Card.ProjectPath), claim.Card.Id, ct);
        if (card is not null && BoardEpics.IsEpic(card.Description)) return (EpicReason, null);
        // A typo fix, title edit, comment or lane move keeps the attempt; a large description change ends it.
        if (card is null || BoardResearchChange.IsLarge(claim.Card.Description, card.Description)
            || !await ResearchEligibleAsync(db, tx, card.Id, ct)) return ("card_changed", null);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT 1 FROM BoardResearchRuns WHERE CardId = $id AND RunId = $run AND State IN ({RunningStatesSql}) AND StartedUTC > $cutoff";
        cmd.Parameters.AddWithValue("$id", card.Id);
        cmd.Parameters.AddWithValue("$run", claim.RunId);
        cmd.Parameters.AddWithValue("$cutoff", ToDb(DateTime.UtcNow - ResearchExpiry));
        if (await cmd.ExecuteScalarAsync(ct) is null) return ("card_changed", null);
        // An agent may have corrected the findings or the owner may have removed them while
        // the provider was working. Check again inside the transaction that publishes the result.
        var latest = (await ReadResearchHistoryAsync(db, tx, card.Id, 1, ct)).Latest;
        return (latest?.Id == claim.ExpectedLatestId ? null : "research_changed", latest);
    }

    /// <inheritdoc />
    public async Task<bool> IsResearchCurrentAsync(BoardResearchClaim claim, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return (await CheckResearchClaimAsync(db, null, claim, ct)).StaleReason is null;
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
        if (state is not ("complete" or "failed" or "cancelled") || brief?.Length > 20_000 || links.Count > BoardResearchLink.MaxCount)
            throw new BoardValidationException("Invalid research result.");
        await using var db = await OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        var (staleReason, latest) = await CheckResearchClaimAsync(db, tx, claim, ct);
        await WriteResearchUsageAsync(db, tx, claim, inputTokens, outputTokens, ct);
        if (staleReason is not null) { state = "stale"; brief = null; reason = staleReason; }
        var updated = await ResearchExecuteAsync(db, tx, $"""
            UPDATE BoardResearchRuns SET State = $state, Brief = $brief, Reason = $reason, EndedUTC = $now
            WHERE CardId = $id AND RunId = $run AND State IN ({RunningStatesSql});
            """, ct, ("$state", state), ("$brief", brief), ("$reason", reason), ("$now", ToDb(DateTime.UtcNow)),
            ("$id", claim.Card.Id), ("$run", claim.RunId));
        if (updated == 1 && state == "complete" && !string.IsNullOrWhiteSpace(brief))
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
                """, ct, ("$id", NewId("cm")), ("$card", claim.Card.Id), ("$body", "## Research\n\n" + brief),
                ("$now", ToDb(NotBefore(DateTime.UtcNow, latest))));
            await TouchCardAsync(db, tx, claim.Card.Id, ct);
        }
        await tx.CommitAsync(ct);
        return updated == 1 && staleReason is null;
    }

    // A card may lose its eligible source, for example if it belongs to a read-only shared copy.
    // Persist cancellation so later reads/moves cannot resurrect a pending attempt we already released.
    private static async Task ReconcileResearchAsync(SqliteConnection db, SqliteTransaction? tx, string project,
        string? cardId, CancellationToken ct)
    {
        await ResearchExecuteAsync(db, tx, $"""
            UPDATE BoardResearchRuns SET State = 'cancelled', Reason = 'ineligible'
            WHERE State IN ('queued',{RunningStatesSql}) AND ($id IS NULL OR CardId = $id)
                AND CardId IN (SELECT Id FROM BoardCards WHERE ProjectPath = $project{ProjectPathCollation})
                AND NOT EXISTS (
                    SELECT 1 FROM BoardCards c JOIN BoardColumns k ON k.Id = c.ColumnId
                    WHERE c.Id = BoardResearchRuns.CardId AND {ResearchSourceSql});
            UPDATE BoardAgentResearchRuns SET State = 'cancelled', Reason = 'ineligible'
            WHERE State IN ('queued','running') AND ($id IS NULL OR CardId = $id)
                AND CardId IN (SELECT Id FROM BoardCards WHERE ProjectPath = $project{ProjectPathCollation});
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
