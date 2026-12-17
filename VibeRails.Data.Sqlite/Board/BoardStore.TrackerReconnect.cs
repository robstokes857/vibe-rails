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
    /// <remarks><c>ReconnectedUTC</c> is set when a Save reuses the id and <c>RefreshedUTC</c> when a
    /// writing pull after it has gone through every page, replacing the untouched imports it read.</remarks>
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

    // Constant identifiers per provider. Every external value is a parameter.
    private static (string Connections, string Links, string LinkConnection, string LinkItem, string PullAuthor) TrackerTables(string provider) => provider switch
    {
        "jira" => ("BoardJiraConnections", "BoardJiraLinks", "SiteId", "IssueId", "Jira"),
        "ado" => ("BoardAdoConnections", "BoardAdoLinks", "ConnectionId", "WorkItemId", AdoAuthorLabel),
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

    // Only the transaction inserting the replacement may remove the old card. If validation,
    // insertion or linking fails, rollback retains the original card and its tracker identity.
    private static async Task<bool> TryReplaceImportAsync(SqliteConnection db, SqliteTransaction transaction,
        string provider, string project, string connectionId, object itemId, CancellationToken cancellationToken)
    {
        var tables = TrackerTables(provider);
        await using var select = db.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = UntouchedImportsSql(tables.Links, tables.LinkConnection, tables.LinkItem);
        select.Parameters.AddWithValue("$provider", provider);
        select.Parameters.AddWithValue("$connection", connectionId);
        select.Parameters.AddWithValue("$project", project);
        select.Parameters.AddWithValue("$pullAuthor", tables.PullAuthor);
        select.Parameters.AddWithValue("$item", itemId);
        if (await select.ExecuteScalarAsync(cancellationToken) is not string id ||
            await ReadCardForWriteAsync(db, transaction, project, id, cancellationToken) is not { } card)
            return false;
        await DeleteCardInTransactionAsync(db, transaction, project, card, BoardAuthor.System(tables.PullAuthor),
            trackerTombstones: false, cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async Task CompleteTrackerReconnectAsync(string provider, string connectionId, CancellationToken cancellationToken = default)
    {
        await using var db = await OpenAsync(cancellationToken);
        await using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE BoardTrackerRetiredConnections SET RefreshedUTC = $now
            WHERE Provider = $provider AND ConnectionId = $id AND ReconnectedUTC IS NOT NULL AND RefreshedUTC IS NULL;
            """;
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$id", connectionId);
        command.Parameters.AddWithValue("$now", ToDb(DateTime.UtcNow));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Live cards this connection imported before the reconnect, for the requested item,
    /// that hold nothing the import did not write: only the "created" Card Log row and the pull's
    /// own notes, no flag, block or pin, no write after those rows (a move or edit touches the
    /// card), and no row in any table that records work on a card. A card imported after the
    /// reconnect is already fresh, so a pull that stopped part way and runs again never replaces
    /// it twice. When in doubt the card is kept: keeping an untouched card costs nothing, since its
    /// link still makes it "already imported".
    /// </summary>
    private static string UntouchedImportsSql(string links, string linkConnection, string linkItem)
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
            JOIN BoardTrackerRetiredConnections r ON r.Provider = $provider AND r.ConnectionId = $connection
            WHERE l.{linkConnection} = $connection AND l.{linkItem} = $item
              AND c.ProjectPath = $project{ProjectPathCollation} AND c.DeletedUTC IS NULL
              AND r.RefreshedUTC IS NULL AND c.CreatedUTC < r.ReconnectedUTC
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
