using Microsoft.Data.Sqlite;

namespace VibeRails.Services.Board;

public sealed partial class BoardStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<BoardMoveLane>> GetMoveLanesAsync(string? boardId, CancellationToken cancellationToken = default)
    {
        await using var db = await OpenAsync(cancellationToken);
        await using var command = db.CreateCommand();
        // Project discovery must neither seed other projects nor disclose cards, settings or credentials.
        // As in Board sync, a retained disabled link pauses publication. New boards can publish automatically.
        command.CommandText = $"""
            SELECT b.ProjectPath, b.Id, b.Name, k.Id, k.Name,
                (b.SyncEnabled = 1 OR NOT EXISTS (SELECT 1 FROM BoardSyncLinks l WHERE l.BoardId = b.Id))
                AND NOT EXISTS (SELECT 1 FROM BoardJiraConnections j WHERE j.BoardId = b.Id AND j.DedicatedBoard = 1)
                AND NOT EXISTS (SELECT 1 FROM BoardAdoConnections a WHERE a.BoardId = b.Id AND a.DedicatedBoard = 1)
            FROM Boards b JOIN BoardColumns k ON k.BoardId = b.Id AND k.ProjectPath = b.ProjectPath{ProjectPathCollation}
            WHERE ($board IS NULL OR b.Id = $board)
                AND NOT EXISTS (SELECT 1 FROM BoardSharedOrigins o WHERE o.BoardId = b.Id)
            ORDER BY b.ProjectPath, b.Position, b.Id, k.Position, k.Id;
            """;
        command.Parameters.AddWithValue("$board", (object?)boardId ?? DBNull.Value);
        var lanes = new List<BoardMoveLane>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            lanes.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetBoolean(5)));
        return lanes;
    }

    /// <inheritdoc />
    public async Task<string> GetTransferredDescriptionAsync(BoardCardRecord card, CancellationToken cancellationToken = default)
    {
        await using var db = await OpenAsync(cancellationToken);
        await using var tx = db.BeginTransaction(deferred: true);
        return await PortableEpicAsync(db, tx, card, cancellationToken);
    }

    private static async Task<BoardCardRecord> TransferProjectAsync(SqliteConnection db, SqliteTransaction tx,
        BoardCardRecord card, string destination, CancellationToken ct)
    {
        card = card with { Description = await PortableEpicAsync(db, tx, card, ct) };
        if (card.JiraIssueKey is not null || card.AdoWorkItemId is not null)
            throw new BoardValidationException("A linked tracker card must stay in its connection's project.");
        if (await IsDeletedCardIdentityAsync(db, tx, destination, card.Id, card.Key, ct)
            || await DisplayIdOwnerAsync(db, tx, destination, card.Key, card.Id, ct) is not null)
            throw new BoardConflictException("The permanent card key is already reserved in the destination project.");
        // Old cards derived their permanent key from project and number. Freeze that key before changing either.
        if (card.StoredKey is null && await ScalarLongAsync(db, tx,
            "SELECT COUNT(*) FROM BoardCards WHERE CardKey = $key COLLATE NOCASE;", ("$key", card.Key), ct) > 0)
            throw new BoardConflictException("Another card already uses this legacy key.");

        var prefix = await EnsureProjectKeyPrefixAsync(db, tx, destination, ct);
        var number = await AllocateCardNumberAsync(db, tx, destination, 0, ct);
        var displayId = await AllocateDisplayIdAsync(db, tx, destination, card.BoardId, card.Id, ct, number);
        // The launch triggers consume NEW.ProjectPath. A separate lane update would queue work in the wrong project.
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE BoardCards SET ProjectPath = $project, Number = $number, CardKey = $key, DisplayId = $display,
                ColumnId = $column, Description = $description, UpdatedUTC = $now WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$project", destination);
        command.Parameters.AddWithValue("$number", number);
        command.Parameters.AddWithValue("$key", card.Key);
        command.Parameters.AddWithValue("$display", displayId);
        command.Parameters.AddWithValue("$column", card.ColumnId);
        command.Parameters.AddWithValue("$description", card.Description);
        command.Parameters.AddWithValue("$now", ToDb(card.UpdatedUtc));
        command.Parameters.AddWithValue("$id", card.Id);
        await command.ExecuteNonQueryAsync(ct);
        return card with { ProjectPath = destination, KeyPrefix = prefix, Number = number, StoredKey = card.Key, StoredDisplayId = displayId };
    }
}
