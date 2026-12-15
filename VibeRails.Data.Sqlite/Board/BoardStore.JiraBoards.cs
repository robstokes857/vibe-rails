using System.Data;

namespace VibeRails.Services.Board;

public sealed partial class BoardStore
{
    /// <inheritdoc />
    public async Task<BoardJiraConnectionRecord> EnsureDedicatedJiraBoardAsync(
        string projectPath, string connectionId, CancellationToken cancellationToken = default, bool newBoard = false)
    {
        var project = NormalizeProjectPath(projectPath);
        await using var db = await OpenAsync(cancellationToken);
        await using var transaction = db.BeginTransaction(IsolationLevel.Serializable);
        BoardJiraConnectionRecord current;
        await using (var read = db.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = JiraConnectionSelect + $" WHERE Id = $id AND ProjectPath = $project{ProjectPathCollation};";
            read.Parameters.AddWithValue("$id", connectionId);
            read.Parameters.AddWithValue("$project", project);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new BoardValidationException("The Jira connection changed. Reopen Board settings and retry.");
            current = ReadJiraConnection(reader);
        }
        await RequireWritableBoardAsync(db, transaction, current.BoardId, cancellationToken);
        var name = DedicatedJiraBoardName(current);
        if (current.DedicatedBoard)
        {
            // Save creates the board before Connect reads the Jira board's name, so a new board
            // starts as "Jira · {board id}". Replace only that provisional label, in the same
            // transaction as the name check, so a user's rename wins (as Azure DevOps does).
            var provisional = DedicatedJiraBoardName(current with { JiraBoardName = null });
            if (!string.IsNullOrWhiteSpace(current.JiraBoardName) && name != provisional)
            {
                await using var rename = db.CreateCommand();
                rename.Transaction = transaction;
                rename.CommandText = $"""
                    UPDATE Boards SET Name = $name, UpdatedUTC = $now
                    WHERE Id = $board AND ProjectPath = $project{ProjectPathCollation} AND Name = $provisional;
                    """;
                rename.Parameters.AddWithValue("$name", name);
                rename.Parameters.AddWithValue("$now", ToDb(DateTime.UtcNow));
                rename.Parameters.AddWithValue("$board", current.BoardId);
                rename.Parameters.AddWithValue("$project", project);
                rename.Parameters.AddWithValue("$provisional", provisional);
                await rename.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            return current;
        }

        var target = await DedicateBoardAsync(db, transaction, project, current.BoardId, name,
            current.ColumnMap, current.OverflowColumnId,
            "EXISTS (SELECT 1 FROM BoardJiraLinks j WHERE j.CardId = c.Id AND j.SiteId = $connection)", current.Id,
            BoardAuthor.System("Jira"), "The Jira source board no longer exists.", newBoard, cancellationToken);

        await using (var move = db.CreateCommand())
        {
            move.Transaction = transaction;
            move.CommandText = """
                UPDATE BoardJiraConnections SET BoardId = $board, DedicatedBoard = 1,
                    ColumnMap = $map, OverflowColumnId = $overflow WHERE Id = $id;
                """;
            move.Parameters.AddWithValue("$board", target.BoardId);
            move.Parameters.AddWithValue("$map", (object?)target.ColumnMap ?? DBNull.Value);
            move.Parameters.AddWithValue("$overflow", (object?)target.OverflowColumnId ?? DBNull.Value);
            move.Parameters.AddWithValue("$id", current.Id);
            await move.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return current with
        {
            BoardId = target.BoardId, DedicatedBoard = true, ColumnMap = target.ColumnMap, OverflowColumnId = target.OverflowColumnId
        };
    }

    private static string DedicatedJiraBoardName(BoardJiraConnectionRecord connection)
    {
        var name = "Jira · " + (connection.JiraBoardName ?? connection.JiraBoardId ?? new Uri(connection.SiteUrl).Host.Split('.')[0]);
        return name.Length <= MaxDedicatedBoardNameLength ? name : name[..MaxDedicatedBoardNameLength];
    }
}
