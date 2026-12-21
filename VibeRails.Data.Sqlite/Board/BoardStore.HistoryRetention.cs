using System.Text.Json;
using Microsoft.Data.Sqlite;
using VibeRails.Data.Sqlite;

namespace VibeRails.Services.Board;

public sealed partial class BoardStore
{
    // No payload or author in the receipt. A replay must still find the entry id, and a new
    // acknowledgement cannot take its sequence. The same card/board deletions retire the receipt.
    private const string HistoryRetentionSchemaSql = """
        CREATE TABLE BoardPrunedChanges (
            Id TEXT PRIMARY KEY,
            BoardId TEXT NOT NULL REFERENCES Boards(Id) ON DELETE CASCADE,
            CardId TEXT NOT NULL REFERENCES BoardCards(Id) ON DELETE CASCADE,
            RemoteSeq INTEGER
        ) WITHOUT ROWID;
        CREATE INDEX IX_BoardPrunedChanges_Sequence ON BoardPrunedChanges(BoardId, RemoteSeq);
        CREATE INDEX IX_BoardPrunedChanges_Card ON BoardPrunedChanges(CardId);
        CREATE INDEX IX_BoardComments_SettledChanges ON BoardComments(CardId, RemoteSeq)
            WHERE Kind = 'change' AND SyncBoardId IS NULL AND RemoteSeq > 0;
        CREATE INDEX IX_BoardComments_History
            ON BoardComments(CardId, Kind, CreatedUTC, SyncBoardId, RemoteSeq, TransferRemoteSeq, Id)
            WHERE Kind IN ('created', 'change', 'deleted');
        """;

    private const int LayoutBatch = 128;
    private const int ChangeBatch = 64;

    /// <inheritdoc />
    public async Task<BoardHistoryPruneResult> PruneHistoryAsync(BoardHistoryCursor cursor,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var db = await OpenAsync(cancellationToken);
            db.DefaultTimeout = 1;
            return await PruneHistoryBatchAsync(db, cursor, cancellationToken);
        }
        catch (SqliteException ex) when (SqliteTransientLock.IsTransientLock(ex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(cursor, 0, 0);
        }
    }

    private static async Task<BoardHistoryPruneResult> PruneHistoryBatchAsync(
        SqliteConnection db, BoardHistoryCursor cursor, CancellationToken cancellationToken)
    {
        // No writer lock during selection. A concurrent change invalidates the WAL snapshot
        // instead of letting us delete against stale delivery state. Retry on a later tick.
        await using var tx = db.BeginTransaction(deferred: true);
        var (board, layouts) = cursor == default || cursor.BoardId is not null
            ? await FindExpiredLayoutsAsync(db, tx, cursor.BoardId, cancellationToken) : (null, 0);
        var (card, sequence, ids) = cursor == default || cursor.CardId is not null
            ? await FindSupersededChangesAsync(db, tx, cursor, cancellationToken) : (null, 0L, new List<long>());
        cancellationToken.ThrowIfCancellationRequested();
        if (layouts > 0)
        {
            await ExecuteSharingAsync(db, tx, """
                DELETE FROM BoardHistory WHERE rowid IN (
                    SELECT rowid FROM BoardHistory WHERE BoardId = $board
                    ORDER BY CreatedUTC, rowid LIMIT $count);
                """, cancellationToken, ("$board", board!), ("$count", layouts));
        }
        if (ids.Count > 0)
        {
            await using var prune = db.CreateCommand();
            prune.Transaction = tx;
            // The general discussion delete trigger invalidates every open Board poll. These
            // changes are invisible to both tiles and the editor. Preserve the stamp inside
            // this transaction only, where no other writer's update can be lost.
            prune.CommandText = "SELECT Stamp FROM BoardChangeStamp WHERE Id = 1;";
            var stamp = await prune.ExecuteScalarAsync(cancellationToken);
            prune.CommandText = """
                INSERT INTO BoardPrunedChanges (Id, BoardId, CardId, RemoteSeq)
                SELECT m.Id, k.BoardId, m.CardId, m.RemoteSeq FROM BoardComments m
                JOIN BoardCards c ON c.Id = m.CardId JOIN BoardColumns k ON k.Id = c.ColumnId
                WHERE m.rowid IN (SELECT value FROM json_each($rows));
                DELETE FROM BoardComments WHERE rowid IN (SELECT value FROM json_each($rows));
                UPDATE BoardChangeStamp SET Stamp = $stamp WHERE Id = 1;
                """;
            prune.Parameters.AddWithValue("$rows", "[" + string.Join(',', ids) + "]");
            prune.Parameters.AddWithValue("$stamp", stamp ?? DBNull.Value);
            await prune.ExecuteNonQueryAsync(cancellationToken);
        }
        await tx.CommitAsync(cancellationToken);
        var afterBoard = layouts == LayoutBatch ? cursor.BoardId ?? "" : board;
        return new(new(afterBoard, card, sequence), layouts, ids.Count);
    }

    // Seek from one BoardId to the next in IX_BoardHistory_BoardTime. A deleted board has no
    // layout to retain. Leave the empty id used by older binaries for unassigned lanes alone.
    private static async Task<(string? Board, int Count)> FindExpiredLayoutsAsync(
        SqliteConnection db, SqliteTransaction tx, string? after, CancellationToken ct)
    {
        for (var i = 0; i < 32; i++)
        {
            var board = await ScalarStringAsync(db, tx,
                "SELECT BoardId FROM BoardHistory WHERE BoardId > $after ORDER BY BoardId LIMIT 1;",
                ("$after", after ?? ""), ct);
            if (board is null) return (null, 0);
            var count = await ScalarLongAsync(db, tx, """
                SELECT COUNT(*) FROM (
                    SELECT 1 FROM BoardHistory WHERE BoardId = $board
                    LIMIT $batch OFFSET (CASE WHEN EXISTS (SELECT 1 FROM Boards WHERE Id = $board)
                        THEN $keep ELSE 0 END));
                """, ("$board", board), ct, ("$batch", LayoutBatch), ("$keep", HistoryLimit));
            if (count > 0) return (board, (int)count);
            after = board;
        }
        return (after, 0);
    }

    private readonly record struct Edit(long Row, string Card, long Seq, long Cursor);

    // Walk the partial index in small windows. Look ahead 100 entries so we never trim a
    // card's recent changes, even on a board dominated by another card. Never scan a whole
    // card to find out whether it is busy. Only dense windows need their JSON inspected.
    private static async Task<(string? Card, long Sequence, List<long> Rows)> FindSupersededChangesAsync(
        SqliteConnection db, SqliteTransaction tx, BoardHistoryCursor cursor, CancellationToken ct)
    {
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT m.rowid, m.CardId, m.RemoteSeq,
                CASE WHEN o.BoardId IS NULL AND r.Id IS NULL THEN COALESCE(l.Cursor, 0) ELSE 0 END
            FROM BoardComments m INDEXED BY IX_BoardComments_SettledChanges
            JOIN BoardCards c ON c.Id = m.CardId JOIN BoardColumns k ON k.Id = c.ColumnId
            LEFT JOIN BoardSyncLinks l ON l.BoardId = k.BoardId
            LEFT JOIN BoardSharedOrigins o ON o.BoardId = k.BoardId
            LEFT JOIN BoardSyncRebuilds r ON r.BoardId = k.BoardId AND r.CompletedUTC IS NULL
            WHERE m.Kind = 'change' AND m.SyncBoardId IS NULL AND m.RemoteSeq > 0
              AND (m.CardId, m.RemoteSeq) > ($card, $seq)
            ORDER BY m.CardId, m.RemoteSeq LIMIT $window;
            """;
        command.Parameters.AddWithValue("$card", cursor.CardId ?? "");
        command.Parameters.AddWithValue("$seq", cursor.Sequence);
        command.Parameters.AddWithValue("$window", ChangeBatch + HistoryLimit);
        var edits = new List<Edit>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                edits.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3)));

        if (edits.Count <= HistoryLimit) return (null, 0, []);
        // Revisit the lookahead on the next pass. A short window reached the end of the index.
        var next = default(BoardHistoryCursor);
        if (edits.Count == ChangeBatch + HistoryLimit)
        {
            var last = edits[ChangeBatch - 1];
            next = new(null, last.Card, last.Seq);
        }

        // Count only the confirmed prefix of each card. A neighbouring card or an entry
        // beyond the pull cursor cannot contribute to its 100 retained changes.
        var expired = new List<long>();
        foreach (var card in edits.Where(e => e.Seq <= e.Cursor).GroupBy(e => e.Card))
        {
            if (card.Count() > HistoryLimit)
                await CollectSupersededEditsAsync(db, tx, card.ToList(), expired, ct);
        }
        return (next.CardId, next.Sequence, expired);
    }

    // The edits belong to one card in ascending server order. Only supersede a plain
    // field edit if its replacement also comes later in local replay order.
    private static async Task CollectSupersededEditsAsync(SqliteConnection db, SqliteTransaction tx,
        List<Edit> edits, List<long> expired, CancellationToken ct)
    {
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        // Replay uses the durable insertion sequence when present. A data restore can give
        // the rows new rowids. Older entries without a sequence precede all sequenced ones.
        command.CommandText = """
            SELECT m.Changes, o.Sequence FROM BoardComments m
            LEFT JOIN BoardSyncEntryOrder o ON o.EntryId = m.Id
            WHERE m.rowid = $row
              AND NOT EXISTS (SELECT 1 FROM BoardSyncRejectedFields WHERE EntryId = m.Id)
              AND NOT EXISTS (SELECT 1 FROM BoardDeletedComments WHERE CommentId = m.Id)
              AND NOT EXISTS (SELECT 1 FROM BoardAttentionRequests WHERE CommentId = m.Id)
              AND NOT EXISTS (SELECT 1 FROM BoardPrunedChanges WHERE Id = m.Id);
            """;
        var row = command.Parameters.Add("$row", SqliteType.Integer);
        var newer = new Dictionary<string, (bool Sequenced, long Position)>(StringComparer.Ordinal);
        for (var i = edits.Count - 1; i >= 0; i--)
        {
            var edit = edits[i];
            row.Value = edit.Row;
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || reader.IsDBNull(0)) continue;
            if (PlainField(reader.GetString(0)) is not { } field) continue;
            var order = reader.IsDBNull(1) ? (false, edit.Row) : (true, reader.GetInt64(1));
            if (!newer.TryGetValue(field, out var later) || later.CompareTo(order) < 0)
                newer[field] = order;
            else if (later.CompareTo(order) > 0 && i < edits.Count - HistoryLimit)
                expired.Add(edit.Row);
        }
    }

    private static string? PlainField(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var fields = doc.RootElement.EnumerateObject();
            if (!fields.MoveNext()) return null;
            var field = fields.Current;
            if (fields.MoveNext() || field.Value.ValueKind != JsonValueKind.Object
                || !field.Value.TryGetProperty("to", out var to)) return null;
            return IsReplaceableValue(field.Name, to.ValueKind) ? field.Name : null;
        }
        catch (JsonException) { return null; }
    }

    private static bool IsReplaceableValue(string field, JsonValueKind kind) => field switch
    {
        "title" or "description" or "priority" or "type" or "lane" => kind == JsonValueKind.String,
        "flagged" or "blocked" => kind is JsonValueKind.True or JsonValueKind.False,
        "points" => kind is JsonValueKind.Number or JsonValueKind.Null,
        "tags" => kind == JsonValueKind.Array,
        "context" => kind == JsonValueKind.Object,
        _ => false
    };
}
