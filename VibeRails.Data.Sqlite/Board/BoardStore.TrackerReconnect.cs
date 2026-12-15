using System.Data;
using Microsoft.Data.Sqlite;

namespace VibeRails.Services.Board;

public sealed partial class BoardStore
{
    /// <summary>
    /// board-tracker-reconnect/1 (VIBE-423, additive): which source each unlinked tracker connection
    /// pulled, so connecting that source again in the project reuses its id. Bookkeeping only: no
    /// card data, no foreign keys, ignored by older versions.
    /// </summary>
    /// <remarks><c>ReconnectedUTC</c> is set when a Save reuses the id and <c>RefreshedUTC</c> when the
    /// first writing pull after it has replaced the untouched imports.</remarks>
    private const string TrackerReconnectSchemaSql = """
        CREATE TABLE IF NOT EXISTS BoardTrackerRetiredConnections (
            Provider TEXT NOT NULL,
            ConnectionId TEXT NOT NULL,
            ProjectPath TEXT NOT NULL,
            Source TEXT NOT NULL,
            RetiredUTC TEXT NOT NULL,
            ReconnectedUTC TEXT,
            RefreshedUTC TEXT,
            PRIMARY KEY (Provider, ConnectionId)
        );
        CREATE INDEX IF NOT EXISTS IX_BoardTrackerRetiredConnections_Source
            ON BoardTrackerRetiredConnections(Provider, Source, RetiredUTC);
        """;

    // Constant identifiers per provider; every external value is a parameter.
    private static (string Connections, string Links, string LinkConnection, string PullAuthor) TrackerTables(string provider) => provider switch
    {
        "jira" => ("BoardJiraConnections", "BoardJiraLinks", "SiteId", "Jira"),
        "ado" => ("BoardAdoConnections", "BoardAdoLinks", "ConnectionId", AdoAuthorLabel),
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unknown tracker.")
    };

    /// <inheritdoc />
    public async Task<bool> RetireTrackerConnectionAsync(string provider, string projectPath, string boardId, string connectionId,
        string source, CancellationToken cancellationToken = default)
    {
        var tables = TrackerTables(provider);
        var project = NormalizeProjectPath(projectPath);
        await using var db = await OpenAsync(cancellationToken);
        await using var transaction = db.BeginTransaction(IsolationLevel.Serializable);
        await using (var delete = db.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = $"DELETE FROM {tables.Connections} WHERE ProjectPath = $project{ProjectPathCollation} AND BoardId = $board AND Id = $id;";
            delete.Parameters.AddWithValue("$project", project);
            delete.Parameters.AddWithValue("$board", boardId);
            delete.Parameters.AddWithValue("$id", connectionId);
            if (await delete.ExecuteNonQueryAsync(cancellationToken) == 0)
                return false;
        }
        await using (var record = db.CreateCommand())
        {
            record.Transaction = transaction;
            record.CommandText = """
                INSERT INTO BoardTrackerRetiredConnections (Provider, ConnectionId, ProjectPath, Source, RetiredUTC)
                VALUES ($provider, $id, $project, $source, $now)
                ON CONFLICT(Provider, ConnectionId) DO UPDATE SET
                    ProjectPath = excluded.ProjectPath, Source = excluded.Source, RetiredUTC = excluded.RetiredUTC,
                    ReconnectedUTC = NULL, RefreshedUTC = NULL;
                """;
            record.Parameters.AddWithValue("$provider", provider);
            record.Parameters.AddWithValue("$id", connectionId);
            record.Parameters.AddWithValue("$project", project);
            record.Parameters.AddWithValue("$source", source);
            record.Parameters.AddWithValue("$now", ToDb(DateTime.UtcNow));
            await record.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async Task<string?> FindRetiredTrackerConnectionAsync(string provider, string projectPath, string source,
        CancellationToken cancellationToken = default)
    {
        var tables = TrackerTables(provider);
        await using var db = await OpenAsync(cancellationToken);
        await using var command = db.CreateCommand();
        command.CommandText = $"""
            SELECT r.ConnectionId FROM BoardTrackerRetiredConnections r
            WHERE r.Provider = $provider AND r.Source = $source AND r.ProjectPath = $project{ProjectPathCollation}
              AND NOT EXISTS (SELECT 1 FROM {tables.Connections} c WHERE c.Id = r.ConnectionId)
            ORDER BY r.RetiredUTC DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$project", NormalizeProjectPath(projectPath));
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <inheritdoc />
    public async Task<bool> IsTrackerReconnectPendingAsync(string provider, string connectionId, CancellationToken cancellationToken = default)
    {
        await using var db = await OpenAsync(cancellationToken);
        await using var command = db.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM BoardTrackerRetiredConnections
            WHERE Provider = $provider AND ConnectionId = $id AND ReconnectedUTC IS NOT NULL AND RefreshedUTC IS NULL;
            """;
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$id", connectionId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <inheritdoc />
    public async Task MarkTrackerReconnectedAsync(string provider, string connectionId, CancellationToken cancellationToken = default)
    {
        await using var db = await OpenAsync(cancellationToken);
        await using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE BoardTrackerRetiredConnections SET ReconnectedUTC = $now, RefreshedUTC = NULL
            WHERE Provider = $provider AND ConnectionId = $id;
            """;
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$id", connectionId);
        command.Parameters.AddWithValue("$now", ToDb(DateTime.UtcNow));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> ReplaceUntouchedImportsAfterReconnectAsync(string provider, string projectPath, string connectionId,
        CancellationToken cancellationToken = default)
    {
        var tables = TrackerTables(provider);
        var project = NormalizeProjectPath(projectPath);
        await using var db = await OpenAsync(cancellationToken);
        await using var transaction = db.BeginTransaction(IsolationLevel.Serializable);
        await using (var claim = db.CreateCommand())
        {
            // Once per reconnect, in the transaction that deletes: a second pull finds nothing to do.
            claim.Transaction = transaction;
            claim.CommandText = """
                UPDATE BoardTrackerRetiredConnections SET RefreshedUTC = $now
                WHERE Provider = $provider AND ConnectionId = $id AND ReconnectedUTC IS NOT NULL AND RefreshedUTC IS NULL;
                """;
            claim.Parameters.AddWithValue("$provider", provider);
            claim.Parameters.AddWithValue("$id", connectionId);
            claim.Parameters.AddWithValue("$now", ToDb(DateTime.UtcNow));
            if (await claim.ExecuteNonQueryAsync(cancellationToken) == 0)
                return 0;
        }
        var untouched = new List<string>();
        await using (var select = db.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = UntouchedImportsSql(tables.Links, tables.LinkConnection);
            select.Parameters.AddWithValue("$connection", connectionId);
            select.Parameters.AddWithValue("$project", project);
            select.Parameters.AddWithValue("$pullAuthor", tables.PullAuthor);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                untouched.Add(reader.GetString(0));
        }
        var author = BoardAuthor.System(tables.PullAuthor);
        foreach (var cardId in untouched)
        {
            if (await ReadCardForWriteAsync(db, transaction, project, cardId, cancellationToken) is { } card)
                await DeleteCardInTransactionAsync(db, transaction, project, card, author, trackerTombstones: false, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return untouched.Count;
    }

    /// <summary>
    /// Live cards this connection imported that hold nothing the import did not write: only the
    /// "created" Card Log row and the pull's own notes, no flag, block or pin, no write after those
    /// rows (a move or edit touches the card), and no row in any table that records work on a card.
    /// When in doubt the card is kept: keeping an untouched card costs nothing, since its link
    /// still makes it "already imported".
    /// </summary>
    private static string UntouchedImportsSql(string links, string linkConnection)
    {
        string[] work =
        [
            "BoardAttachments", "BoardCardSessions", "BoardAdditionalCardSessions", "BoardCommits", "BoardSessionCommits",
            "BoardCodeLinks", "BoardHandoffs", "BoardReviews", "BoardChecks", "BoardContextSamples", "BoardCardOptions",
            "BoardResearchRuns", "BoardResearchUsage", "BoardAgentResearchRuns", "BoardAttentionRequests", "BoardAgentSkips",
            "BoardCodeQualityExemptions"
        ];
        var noWork = string.Join("\n  AND ", work.Select(table => $"NOT EXISTS (SELECT 1 FROM {table} w WHERE w.CardId = c.Id)"));
        return $"""
            SELECT c.Id FROM BoardCards c JOIN {links} l ON l.CardId = c.Id
            WHERE l.{linkConnection} = $connection AND c.ProjectPath = $project{ProjectPathCollation} AND c.DeletedUTC IS NULL
              AND c.Flagged = 0 AND c.Blocked = 0 AND COALESCE(c.Pinned, 0) = 0
              AND NOT EXISTS (SELECT 1 FROM BoardComments m WHERE m.CardId = c.Id
                  AND NOT (m.Kind = 'created' OR (m.AuthorKind = 'agent' AND m.AuthorLabel = $pullAuthor
                      AND m.AuthorCli IS NULL AND m.SessionId IS NULL)))
              AND julianday(c.UpdatedUTC) <= julianday(COALESCE(
                  (SELECT MAX(m.CreatedUTC) FROM BoardComments m WHERE m.CardId = c.Id), c.CreatedUTC)) + 5.0 / 86400
              AND NOT EXISTS (SELECT 1 FROM BoardCardLinks w WHERE w.CardId = c.Id OR w.LinkedCardId = c.Id)
              AND {noWork}
            ORDER BY c.CreatedUTC, c.Id;
            """;
    }
}
