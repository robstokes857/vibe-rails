using Microsoft.Data.Sqlite;

namespace VibeRails.Services.Board;

public sealed partial class BoardStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<BoardSearchTileRecord>> GetLocalSearchTilesAsync(IReadOnlyList<string> cardIds,
        CancellationToken cancellationToken = default)
    {
        if (cardIds.Count == 0) return [];
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var ids = string.Join(',', cardIds.Select((id, index) => command.Parameters.AddWithValue($"$card{index}", id).ParameterName));
        command.CommandText = CardSelect("''", ", board.Name AS BoardName, lane.Name AS LaneName, origin.BoardId IS NOT NULL AS Shared")
            + $"""

            JOIN BoardColumns lane ON lane.Id = c.ColumnId
            JOIN Boards board ON board.Id = lane.BoardId
            LEFT JOIN BoardSharedOrigins origin ON origin.BoardId = board.Id
            WHERE c.Id IN ({ids}) AND c.DeletedUTC IS NULL;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var boardName = reader.GetOrdinal("BoardName");
        var laneName = reader.GetOrdinal("LaneName");
        var shared = reader.GetOrdinal("Shared");
        var tiles = new List<BoardSearchTileRecord>();
        while (await reader.ReadAsync(cancellationToken))
            tiles.Add(new(ReadCard(reader), reader.GetString(boardName), reader.GetString(laneName), reader.GetBoolean(shared)));
        return tiles;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BoardRecord>> GetLocalBoardsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = BoardSelectSql + " ORDER BY ProjectPath, Position, Id;";
        var boards = new List<BoardRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) boards.Add(ReadBoard(reader));
        return boards;
    }

    /// <inheritdoc />
    public async Task<BoardCardRecord?> FindLocalCardAsync(string idOrKey, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadLocalCardAsync(connection, null, idOrKey, cancellationToken);
    }

    private static async Task<BoardCardRecord?> ReadLocalCardAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string idOrKey, CancellationToken cancellationToken)
    {
        var input = idOrKey.Trim();
        var byId = await ReadOneCardAsync(connection, transaction,
            CardSelectSql + " WHERE c.Id = $input AND c.DeletedUTC IS NULL LIMIT 1;",
            [("$input", input)], cancellationToken);
        // Imported shared boards can retain stored legacy keys such as VB-1. Those are
        // project-local aliases too, so only random permanent keys get global resolution.
        if (byId is not null || !BoardKeys.TryParseStored(input, out var key)) return byId;
        return await ReadOneCardAsync(connection, transaction,
            CardSelectSql + " WHERE c.CardKey = $input COLLATE NOCASE AND c.DeletedUTC IS NULL LIMIT 1;",
            [("$input", key)], cancellationToken);
    }
}
