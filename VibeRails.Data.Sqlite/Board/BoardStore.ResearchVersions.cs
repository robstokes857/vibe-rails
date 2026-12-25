using System.Data;
using Microsoft.Data.Sqlite;

namespace VibeRails.Services.Board;

/// <summary>
/// Research versions (VIBE-410). A version is a Card Log row: the Research comment automatic research
/// writes, or a <c>change</c> row whose <c>Changes</c> carries <c>research</c> (see
/// <see cref="BoardResearchText"/>). The newest row is the research as it stands. This file only ever
/// inserts rows, so every create, update and removal stays in BoardComments, where Board sync and the
/// data backup already read it. No table, migration or backfill.
/// </summary>
public sealed partial class BoardStore
{
    private const string ResearchCommentSql =
        $"m.Kind = 'comment' AND m.AuthorKind = 'system' AND m.AuthorLabel = '{BoardResearchText.AutomaticLabel}'";

    // The instr test keeps json_type away from the long Changes of ordinary history; json_type then
    // decides, and only on JSON that parses.
    private const string ResearchVersionRowsSql = $"""
        FROM BoardComments m
        WHERE m.CardId = $card AND m.DiscussionHidden = 0
          AND (({ResearchCommentSql})
            OR (m.Kind = 'change' AND CASE WHEN instr(m.Changes, '"research"') > 0 AND json_valid(m.Changes)
                THEN json_type(m.Changes, '$.research.to') = 'object' ELSE 0 END))
        """;

    /// <inheritdoc />
    public async Task<BoardResearchHistory?> GetResearchHistoryAsync(string projectPath, string cardId, int limit, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var snapshot = connection.BeginTransaction(deferred: true);
        var card = await ReadCardAsync(connection, snapshot, NormalizeProjectPath(projectPath), cardId, cancellationToken);
        return card is null ? null : await ReadResearchHistoryAsync(connection, snapshot, card.Id, limit, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<BoardResearchVersion?> SaveResearchVersionAsync(string projectPath, string cardId, BoardResearchSave save, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(save);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        var card = await ReadCardForWriteAsync(connection, transaction, NormalizeProjectPath(projectPath), cardId, cancellationToken);
        if (card is null) return null;
        var latest = (await ReadResearchHistoryAsync(connection, transaction, card.Id, 1, cancellationToken)).Latest;
        RequireResearchChange(latest, save);
        var now = NotBefore(DateTime.UtcNow, latest);
        if (save.Text is null && save.Author.Kind == BoardAuthor.UserKind)
            await HideResearchCommentsAsync(connection, transaction, card.Id, save.Author, now, cancellationToken);
        await InsertLogEntryAsync(connection, transaction, card.Id, save.Author, BoardCommentKinds.Change,
            ResearchLogBody(latest, save), BoardResearchText.ToChanges(save.Text, save.Summary), now, cancellationToken);
        await ExpireResearchRequestAsync(connection, transaction, card.Id, cancellationToken);
        // Read back what History will show, so the caller gets the stored id, author and time.
        var saved = (await ReadResearchHistoryAsync(connection, transaction, card.Id, 1, cancellationToken)).Latest;
        await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    // The store is the last check: a save must change something, and an edit made from an older read is refused.
    private static void RequireResearchChange(BoardResearchVersion? latest, BoardResearchSave save)
    {
        if (save.Text?.Length > BoardResearchText.MaxLength)
            throw new BoardValidationException($"Research is limited to {BoardResearchText.MaxLength:N0} characters.");
        if (save.ExpectedLatestId != latest?.Id)
            throw new BoardConflictException("The research changed while you were editing it. Read it again, then repeat your change.");
        if (save.Text is null && latest?.Text is null)
            throw new BoardValidationException("This card has no research to remove.");
        if (save.Text is not null && save.Text == latest?.Text)
            throw new BoardValidationException("The research already reads this way; nothing was saved.");
    }

    // Versions are read in the order they were written, by their stored time. A clock that stepped
    // back, or two saves in one tick, must not file this version at or before the one it replaces.
    private static DateTime NotBefore(DateTime now, BoardResearchVersion? latest) =>
        latest is not null && latest.CreatedUtc >= now ? latest.CreatedUtc.AddTicks(1) : now;

    /// <summary>The readable History line of a version; the text itself is in <c>Changes</c>.</summary>
    private static string ResearchLogBody(BoardResearchVersion? latest, BoardResearchSave save)
    {
        var action = save.Text is null ? "Research removed" : latest?.Text is null ? "Research saved" : "Research updated";
        return save.Summary is null ? action : action + ": " + save.Summary;
    }

    // A user removing research also hides its Research comments, which is what deleting them did before
    // VIBE-410: older versions and the hosted Board stop listing them. The rows stay, and stay in the
    // research history here, because a later version follows them.
    private static async Task HideResearchCommentsAsync(SqliteConnection connection, SqliteTransaction transaction, string cardId,
        BoardAuthor author, DateTime now, CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"""
                SELECT m.Id FROM BoardComments m
                WHERE m.CardId = $card AND {ResearchCommentSql} AND m.DiscussionHidden = 0
                  AND NOT EXISTS (SELECT 1 FROM BoardDeletedComments d WHERE d.CommentId = m.Id)
                ORDER BY m.rowid;
                """;
            command.Parameters.AddWithValue("$card", cardId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetString(0));
        }
        // The deletedComment entry hides the comment here (InsertLogEntryAsync) and on viberails.ai.
        foreach (var id in ids)
            await InsertLogEntryAsync(connection, transaction, cardId, author, BoardCommentKinds.Change,
                "Deleted a comment", DeletedCommentChanges(id), now, cancellationToken);
    }

    /// <summary>
    /// A merge adds the source card's research, as it stood, to the target's: the rule a merge has for
    /// descriptions. It is one more version by the person who merged, so the target's earlier versions
    /// and their order stay as they were. Research that was removed on the source is not brought back,
    /// and the source's own versions stay in its log. The merge does not copy the source's Research
    /// comments (CopyDiscussionAsync): they would read as the target's own earlier findings.
    /// </summary>
    private static async Task MergeResearchAsync(SqliteConnection connection, SqliteTransaction transaction,
        ResearchMerge merge, CancellationToken cancellationToken)
    {
        var found = (await ReadResearchHistoryAsync(connection, transaction, merge.Source.Id, 1, cancellationToken)).Text;
        if (found is null) return;
        var latest = (await ReadResearchHistoryAsync(connection, transaction, merge.Target.Id, 1, cancellationToken)).Latest;
        // Research is drawn like a comment, so it can show an attached image. The merge gave the source's
        // files new ids on the target: its research must name those, as its description and comments do.
        var text = BoardResearchText.Merge(latest?.Text, merge.MapText(found), merge.Source.DisplayId);
        if (text == latest?.Text) return;
        var save = new BoardResearchSave(BoardAuthor.User(), text, "Merged in the research of " + merge.Source.DisplayId, latest?.Id);
        await InsertLogEntryAsync(connection, transaction, merge.Target.Id, save.Author, BoardCommentKinds.Change,
            ResearchLogBody(latest, save), BoardResearchText.ToChanges(save.Text, save.Summary), NotBefore(DateTime.UtcNow, latest), cancellationToken);
    }

    /// <summary>The two cards of a merge and how the merge rewrites the source's text for the target (its attachment ids).</summary>
    private sealed record ResearchMerge(BoardCardRecord Source, BoardCardRecord Target, Func<string, string> MapText);

    /// <summary>The newest <paramref name="limit"/> versions, oldest first, and how many there are in all.</summary>
    private static async Task<BoardResearchHistory> ReadResearchHistoryAsync(SqliteConnection connection, SqliteTransaction? transaction,
        string cardId, int limit, CancellationToken cancellationToken)
    {
        // The rowids below are valid only within one snapshot. A concurrent card deletion
        // can otherwise free a rowid for a comment from an unrelated card between queries.
        await using var snapshot = transaction is null ? connection.BeginTransaction(deferred: true) : null;
        transaction ??= snapshot;
        var rows = await ReadResearchRowsAsync(connection, transaction, cardId, cancellationToken);
        if (rows.Count == 0) return BoardResearchHistory.Empty;
        var wanted = rows.Skip(Math.Max(0, rows.Count - Math.Max(1, limit))).ToList();
        return new(await ReadResearchVersionsAsync(connection, transaction, cardId, wanted, cancellationToken), rows.Count);
    }

    // The order they were written in, from values every copy of the row keeps: the time, then the id.
    // Never rowid. A restored backup has new rowids; moving a card to another board republishes its
    // Research comment as a new row; an older version's merge copies the other card's in. All three keep
    // the time the text was written, and insertion order would put first findings after every later correction.
    // Texts are not read here: a card detail needs one version, however long the history is.
    private static async Task<List<long>> ReadResearchRowsAsync(SqliteConnection connection, SqliteTransaction? transaction,
        string cardId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT m.rowid, m.Kind = 'comment' AND EXISTS (SELECT 1 FROM BoardDeletedComments d WHERE d.CommentId = m.Id)
            {ResearchVersionRowsSql} ORDER BY m.CreatedUTC, m.Id;
            """;
        command.Parameters.AddWithValue("$card", cardId);
        var rows = new List<(long RowId, bool Deleted)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) rows.Add((reader.GetInt64(0), reader.GetBoolean(1)));
        // Deleting the Research comment was how research was removed before VIBE-410. With nothing saved
        // after it, that research is gone; with a later version, it is an earlier step of the history.
        while (rows.Count > 0 && rows[^1].Deleted) rows.RemoveAt(rows.Count - 1);
        return rows.Select(row => row.RowId).ToList();
    }

    private static async Task<IReadOnlyList<BoardResearchVersion>> ReadResearchVersionsAsync(SqliteConnection connection, SqliteTransaction? transaction,
        string cardId, IReadOnlyList<long> rows, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // CASE evaluates lazily: json_type only reads the change rows, whose JSON the row query checked.
        command.CommandText = """
            SELECT m.Id, m.AuthorKind, m.AuthorLabel, m.AuthorCli, m.SessionId, m.CreatedUTC, m.Kind, m.Body,
                CASE WHEN m.Kind = 'change' THEN
                    CASE WHEN json_type(m.Changes, '$.research.to.text') = 'text' THEN json_extract(m.Changes, '$.research.to.text') END END,
                CASE WHEN m.Kind = 'change' THEN
                    CASE WHEN json_type(m.Changes, '$.research.to.summary') = 'text' THEN json_extract(m.Changes, '$.research.to.summary') END END
            FROM BoardComments m WHERE m.CardId = $card AND m.rowid IN (SELECT value FROM json_each($rows)) ORDER BY m.CreatedUTC, m.Id;
            """;
        command.Parameters.AddWithValue("$card", cardId);
        command.Parameters.AddWithValue("$rows", "[" + string.Join(',', rows) + "]");
        var versions = new List<BoardResearchVersion>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) versions.Add(ReadResearchVersion(reader));
        return versions;
    }

    private static BoardResearchVersion ReadResearchVersion(SqliteDataReader reader)
    {
        static string? Text(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : row.GetString(column);
        var author = new BoardAuthor(reader.GetString(1), reader.GetString(2), Text(reader, 3), Text(reader, 4));
        var text = reader.GetString(6) == BoardCommentKinds.Comment ? BoardResearchText.WithoutHeading(reader.GetString(7)) : Text(reader, 8);
        return new(reader.GetString(0), author, ParseDb(reader.GetString(5)), text, Text(reader, 9));
    }
}
