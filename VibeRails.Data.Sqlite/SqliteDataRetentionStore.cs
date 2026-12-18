using System.Globalization;
using Microsoft.Data.Sqlite;
using VibeRails.Data.Abstractions;
using VibeRails.Services.BertV2;

namespace VibeRails.Data.Sqlite;

/// <summary>
/// Resumable, bounded retention. Acknowledged completed sessions, and completed sessions the
/// automatic upload decided not to send (<c>ExportSkippedUTC</c>, VIBE-388), are the deletion
/// boundary; open/undecided sessions and unattributed proxy records are never inferred or removed.
/// </summary>
/// <remarks>
/// Every write transaction here touches exactly one database file. SQLite's BEGIN IMMEDIATE takes
/// the write lock on every ATTACHed database as well as the main one, so a cross-file join inside a
/// write transaction held state.db's writer lock for the whole proxy scan and blocked every other
/// process for 7-15 s per tick (VB-U2CEM-80). The proxy database is attached only for the read-only
/// candidate lookup and detached before any state.db write; the proxy prune reads its proof from
/// state.db on a separate connection and attaches nothing.
/// </remarks>
public sealed class SqliteDataRetentionStore(
    string stateConnectionString,
    string proxyDatabasePath,
    string? vectorDatabasePath = null) : IDataRetentionStore
{
    internal const int StateBatchSize = 5000;
    internal const int MaxStateBatches = 20;
    internal const int ProxyBatchSize = 50;
    internal const int MaxProxyBatches = 10;
    internal const int VectorBatchSize = 500;

    public Task<DataRetentionResult> PruneAsync(DateTime nowUtc, CancellationToken cancellationToken)
        => PruneAsync(nowUtc, includeProxy: true, cancellationToken);

    public async Task<DataRetentionResult> PruneAsync(DateTime nowUtc, bool includeProxy, CancellationToken cancellationToken)
    {
        if (nowUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Retention requires UTC.", nameof(nowUtc));
        try
        {
            var (proxyDeleted, proxyComplete, nextProxyExpiryUtc) = includeProxy
                ? await PruneProxyAsync(nowUtc, cancellationToken)
                : (0L, false, null);
            await using var state = await SqliteConnectionFactory.OpenAsync(
                new SqliteConnectionStringBuilder(stateConnectionString) { Pooling = false }.ToString(), cancellationToken);
            var candidates = await ReadCandidatesAsync(state, nowUtc, cancellationToken);

            var tables = await ReadTablesAsync(state, cancellationToken);
            var hasLegacyCleanedReference = tables.Contains("CleanedUserInput")
                && SqliteSchema.HasColumn(state, null, "UserInputs", "CleanedId");
            long stateDeleted = 0;
            long embeddingsDeleted = 0;
            var sessionsDeleted = 0;
            var batches = 0;
            foreach (var sessionId in candidates)
            {
                // Every child delete is its own commit. The parent is deliberately retained until
                // all children are gone so an interruption resumes the same indexed work next tick.
                foreach (var (table, predicate, unlinkColumn) in new (string, string, string?)[]
                {
                    ("InputFileChanges", "UserInputId IN (SELECT Id FROM UserInputs WHERE SessionId=$id)", null),
                    ("InputFileChanges", "PreviousInputId IN (SELECT Id FROM UserInputs WHERE SessionId=$id)", "PreviousInputId"),
                    // Historical databases have both UserInputs.CleanedId -> CleanedUserInput
                    // and CleanedUserInput.UserInputId -> UserInputs. Break the reverse link
                    // first, including surviving inputs, while preserving their original text.
                    ("UserInputs", "CleanedId IN (SELECT Id FROM CleanedUserInput WHERE SessionId=$id)", "CleanedId"),
                    ("CleanedUserInput", "SessionId=$id", null),
                    ("ClaudePlans", "SessionId=$id", null),
                    ("UserInputs", "SessionId=$id", null),
                    ("SessionLogs", "SessionId=$id", null),
                    ("TerminalSessionLogs", "SessionId=$id", null),
                    ("sessionOutPut", "SessionId=$id", null),
                    ("ChatSummary", "SessionId=$id", null)
                })
                {
                    if (!tables.Contains(table) || (unlinkColumn == "CleanedId" && !hasLegacyCleanedReference))
                        continue;
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (batches >= MaxStateBatches)
                            return new(sessionsDeleted, stateDeleted, proxyDeleted, embeddingsDeleted, proxyComplete, nextProxyExpiryUtc);
                        await using var transaction = state.BeginTransaction(deferred: false);
                        using var delete = state.CreateCommand();
                        delete.Transaction = transaction;
                        // Keep surviving diffs when their comparison input ages out. Unlinking
                        // is bounded just like deletion, using the PreviousInputId index.
                        var action = unlinkColumn is not null ? $"UPDATE {table} SET {unlinkColumn}=NULL" : $"DELETE FROM {table}";
                        delete.CommandText = $"""
                            {action} WHERE rowid IN (
                                SELECT rowid FROM {table} WHERE ({predicate}) LIMIT $limit
                            ) AND EXISTS (SELECT 1 FROM Sessions WHERE Id=$id AND EndedUTC < $cutoff AND {Settled})
                              AND NOT EXISTS (SELECT 1 FROM SessionShareUploads WHERE SessionId=$id AND CompletedUTC IS NULL);
                            """;
                        delete.Parameters.AddWithValue("$id", sessionId);
                        delete.Parameters.AddWithValue("$limit", StateBatchSize);
                        delete.Parameters.AddWithValue("$cutoff", ToDb(nowUtc.AddMonths(-1)));
                        var removed = await delete.ExecuteNonQueryAsync(cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                        if (unlinkColumn is null)
                            stateDeleted += removed;
                        if (removed == 0)
                            break;
                        batches++;
                        Checkpoint(state);
                        if (removed < StateBatchSize)
                            break;
                    }
                }
                // Derived embeddings go BEFORE the parent row. The vector store has no session
                // table to join against, so the Sessions row is the only thing that makes this
                // session a retention candidate at all -- delete it first and an interruption
                // orphans the vectors permanently, leaving the pruned text searchable for good.
                var (vectorsDone, vectorsRemoved) = await PruneSessionVectorsAsync(sessionId, cancellationToken);
                embeddingsDeleted += vectorsRemoved;
                if (!vectorsDone)
                    continue;

                await using (var transaction = state.BeginTransaction(deferred: false))
                {
                    using var delete = state.CreateCommand();
                    delete.Transaction = transaction;
                    delete.CommandText = "UPDATE Sessions SET ParentSessionId='' WHERE ParentSessionId=$id;";
                    delete.Parameters.AddWithValue("$id", sessionId);
                    await delete.ExecuteNonQueryAsync(cancellationToken);
                    delete.CommandText = $"""
                        DELETE FROM Sessions WHERE Id=$id AND EndedUTC < $cutoff AND {Settled}
                        AND NOT EXISTS (SELECT 1 FROM SessionShareUploads WHERE SessionId=$id AND CompletedUTC IS NULL);
                        """;
                    delete.Parameters.AddWithValue("$cutoff", ToDb(nowUtc.AddMonths(-1)));
                    sessionsDeleted += await delete.ExecuteNonQueryAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }
                Checkpoint(state);
            }
            return new(sessionsDeleted, stateDeleted, proxyDeleted, embeddingsDeleted, proxyComplete, nextProxyExpiryUtc);
        }
        catch (SqliteException ex)
        {
            throw new StorageException("Local retention could not finish; committed batches will resume next time.", ex.SqliteErrorCode is 5 or 6, ex);
        }
    }

    /// <summary>
    /// A session retention may delete once it is old enough: uploaded and acknowledged, or one the
    /// automatic upload decided not to send (VIBE-388), so it was never going to be backed up.
    /// </summary>
    private const string Settled = "(ExportedUTC IS NOT NULL OR ExportSkippedUTC IS NOT NULL)";

    /// <summary>
    /// The oldest settled completed sessions whose proxy exchanges are all gone. The proxy
    /// database is attached for this read only and detached again before any write transaction:
    /// a BEGIN IMMEDIATE would otherwise lock proxy_exchanges.db for every state batch.
    /// </summary>
    private async Task<List<string>> ReadCandidatesAsync(SqliteConnection state, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var (proxyAttached, proxyUsable) = await AttachProxyAsync(state, cancellationToken);
        try
        {
            var candidates = new List<string>();
            using var select = state.CreateCommand();
            var eligible = """
                s.EndedUTC IS NOT NULL AND s.EndedUTC < $cutoff
                  AND NOT EXISTS (SELECT 1 FROM SessionShareUploads q WHERE q.SessionId=s.Id AND q.CompletedUTC IS NULL)
                """ + (proxyUsable ? " AND NOT EXISTS (SELECT 1 FROM retention_proxy.ProxyExchanges p WHERE p.SessionId=s.Id)" : "");
            // One arm per partial index (idx_sessions_retention, idx_sessions_retention_skipped):
            // an OR of the two would scan every session instead.
            select.CommandText = $"""
                SELECT Id, EndedUTC FROM (SELECT s.Id, s.EndedUTC FROM Sessions s
                    WHERE s.ExportedUTC IS NOT NULL AND {eligible} ORDER BY s.EndedUTC, s.Id LIMIT 20)
                UNION
                SELECT Id, EndedUTC FROM (SELECT s.Id, s.EndedUTC FROM Sessions s
                    WHERE s.ExportSkippedUTC IS NOT NULL AND {eligible} ORDER BY s.EndedUTC, s.Id LIMIT 20)
                ORDER BY EndedUTC, Id LIMIT 20;
                """;
            select.Parameters.AddWithValue("$cutoff", ToDb(nowUtc.AddMonths(-1)));
            await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                    candidates.Add(reader.GetString(0));
            }
            return candidates;
        }
        finally
        {
            if (proxyAttached)
                await DetachProxyAsync(state, cancellationToken);
        }
    }

    /// <summary>
    /// Deletes expired exchanges one session at a time.
    /// The proof (each session's rowid high-water mark) is read from state.db on its own connection
    /// first, so the proxy connection attaches nothing and its write transactions lock only
    /// proxy_exchanges.db. Per-session lookups use IX_ProxyExchanges_SessionId. The former
    /// date-range scan read SessionId, the LAST column of ~1 MB rows,
    /// which walks each row's overflow chain: 7-11 s per tick on a 40 GB file that had nothing to delete.
    /// </summary>
    /// <returns>
    /// Rows deleted, whether nothing eligible remains, and the next confirmed backup's deadline.
    /// A pass stopped by the batch cap must resume on the next tick.
    /// </returns>
    private async Task<(long Deleted, bool Complete, DateTime? NextExpiryUtc)> PruneProxyAsync(
        DateTime nowUtc, CancellationToken cancellationToken)
    {
        if (!File.Exists(proxyDatabasePath))
            return (0, true, null);
        var (proofs, nextExpiryUtc) = await ReadProxyProofsAsync(nowUtc, cancellationToken);
        if (proofs.Count == 0)
            return (0, true, nextExpiryUtc);
        await using var proxy = await SqliteConnectionFactory.OpenAsync(
            new SqliteConnectionStringBuilder { DataSource = proxyDatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString(), cancellationToken);
        using (var check = proxy.CreateCommand())
        {
            check.CommandText = "SELECT 1 FROM pragma_table_info('ProxyExchanges') WHERE name='SessionId';";
            if (await check.ExecuteScalarAsync(cancellationToken) is null)
                return (0, true, nextExpiryUtc);
        }
        // A spooled request (proxy-exchanges/4) keeps its body in ProxyRequestBlocks, which has no
        // foreign key: its blocks go in the same transaction as the row, or they stay forever.
        bool blocks;
        using (var check = proxy.CreateCommand())
        {
            check.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='ProxyRequestBlocks';";
            blocks = await check.ExecuteScalarAsync(cancellationToken) is not null;
        }
        long total = 0;
        var batches = 0;
        foreach (var proof in proofs)
        {
            // The session index already orders rows by rowid. Both deletes must select the same batch.
            var eligible = proof.SkippedCutoffUtc.HasValue
                ? "SessionId=$id AND rowid > $boundary AND CreatedUTC < $cutoff"
                : "SessionId=$id AND rowid <= $boundary";
            var batch = $"SELECT rowid FROM ProxyExchanges WHERE {eligible} ORDER BY rowid LIMIT $limit";
            // A plain read first: a session with nothing to delete, the common case, never takes
            // the write lock that the TokenSaver proxy in every tab child needs.
            using (var probe = proxy.CreateCommand())
            {
                probe.CommandText = $"SELECT 1 FROM ProxyExchanges WHERE {eligible} LIMIT 1;";
                proof.Bind(probe);
                if (await probe.ExecuteScalarAsync(cancellationToken) is null)
                    continue;
            }
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (batches >= MaxProxyBatches)
                    return (total, false, nextExpiryUtc);
                await using var transaction = proxy.BeginTransaction(deferred: false);
                if (blocks)
                {
                    using var parts = proxy.CreateCommand();
                    parts.Transaction = transaction;
                    parts.CommandText = $"DELETE FROM ProxyRequestBlocks WHERE ExchangeId IN (SELECT Id FROM ProxyExchanges WHERE rowid IN ({batch}));";
                    proof.Bind(parts);
                    parts.Parameters.AddWithValue("$limit", ProxyBatchSize);
                    await parts.ExecuteNonQueryAsync(cancellationToken);
                }
                using var delete = proxy.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = $"DELETE FROM ProxyExchanges WHERE rowid IN ({batch});";
                proof.Bind(delete);
                delete.Parameters.AddWithValue("$limit", ProxyBatchSize);
                var removed = await delete.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                total += removed;
                if (removed == 0)
                    break;
                batches++;
                Checkpoint(proxy);
                if (removed < ProxyBatchSize)
                    break;
            }
        }
        return (total, true, nextExpiryUtc);
    }

    /// <summary>
    /// An acknowledged snapshot covers only rows through its largest rowid. A queued exchange
    /// can have an earlier CreatedUTC and still arrive after the snapshot. For a skipped Automation
    /// later uploaded by a share, only the uncovered rows keep the seven-day age policy.
    /// </summary>
    private async Task<(List<ProxyProof> Proofs, DateTime? NextExpiryUtc)> ReadProxyProofsAsync(
        DateTime nowUtc, CancellationToken cancellationToken)
    {
        await using var state = await SqliteConnectionFactory.OpenAsync(
            new SqliteConnectionStringBuilder(stateConnectionString) { Pooling = false }.ToString(), cancellationToken);
        var proofs = new List<ProxyProof>();
        DateTime? nextExpiryUtc = null;
        if (!SqliteSchema.HasColumn(state, null, "Sessions", "ExportedProxyMaxRowId"))
            return (proofs, null);
        using var select = state.CreateCommand();
        const string covered = "ExportedUTC IS NOT NULL AND ExportedProxyCoverage='included' AND ExportedProxyMaxRowId IS NOT NULL";
        select.CommandText = $"""
            SELECT Id, Boundary, ExportedUTC FROM (
                SELECT Id, EndedUTC, ExportedProxyMaxRowId AS Boundary, ExportedUTC FROM Sessions
                WHERE EndedUTC IS NOT NULL AND {covered}
                  AND NOT EXISTS (SELECT 1 FROM SessionShareUploads q WHERE q.SessionId=Sessions.Id AND q.CompletedUTC IS NULL)
                UNION ALL
                SELECT Id, EndedUTC, CASE WHEN {covered} THEN ExportedProxyMaxRowId ELSE 0 END, NULL FROM Sessions
                WHERE EndedUTC IS NOT NULL AND ExportSkippedUTC IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM SessionShareUploads q WHERE q.SessionId=Sessions.Id AND q.CompletedUTC IS NULL))
            ORDER BY EndedUTC, Id;
            """;
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.IsDBNull(2))
            {
                proofs.Add(new(reader.GetString(0), reader.GetInt64(1), nowUtc.AddDays(-7)));
                continue;
            }
            // An old exchange may have spent days waiting for upload. Give it a full day locally
            // after the server acknowledgement, and keep it if we cannot establish that time.
            if (!DateTime.TryParseExact(reader.GetString(2), "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var acknowledgedUtc)
                || acknowledgedUtc.Kind != DateTimeKind.Utc || acknowledgedUtc > nowUtc)
                continue;
            var expiryUtc = acknowledgedUtc.AddHours(24);
            if (expiryUtc <= nowUtc)
                proofs.Add(new(reader.GetString(0), reader.GetInt64(1), null));
            else if (nextExpiryUtc is null || expiryUtc < nextExpiryUtc)
                nextExpiryUtc = expiryUtc;
        }
        return (proofs, nextExpiryUtc);
    }

    private readonly record struct ProxyProof(string SessionId, long Boundary, DateTime? SkippedCutoffUtc)
    {
        public void Bind(SqliteCommand command)
        {
            command.Parameters.AddWithValue("$id", SessionId);
            command.Parameters.AddWithValue("$boundary", Boundary);
            if (SkippedCutoffUtc is { } cutoff)
                command.Parameters.AddWithValue("$cutoff", ToDb(cutoff));
        }
    }

    /// <summary>
    /// Removes this session's per-message and aggregate embeddings, and their vec0 rows, from the
    /// vector database. Bounded per call; returns Done=false when more remain, so the caller keeps
    /// the Sessions row and the next tick resumes.
    /// </summary>
    private async Task<(bool Done, long Deleted)> PruneSessionVectorsAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(vectorDatabasePath) || !File.Exists(vectorDatabasePath))
            return (true, 0);
        await using var vectors = BertVectorDatabase.Open(vectorDatabasePath);
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var tables = vectors.CreateCommand())
        {
            tables.CommandText = "SELECT name FROM sqlite_schema WHERE type IN ('table','view');";
            await using var reader = await tables.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                present.Add(reader.GetString(0));
        }

        var targets = new List<(string DocTable, string VecTable, string Id)>();
        // Aggregate chunks carry a real SessionId column.
        if (present.Contains(BertSearchSchema.SessionDocumentTableName))
            await CollectAsync(vectors, targets,
                BertSearchSchema.SessionDocumentTableName, BertSearchSchema.SessionVectorTableName,
                $"SELECT Id FROM {BertSearchSchema.SessionDocumentTableName} WHERE SessionId=$key LIMIT $limit;",
                sessionId, cancellationToken);
        // Per-message documents are keyed "<sessionId>:<userInputId>" with no SessionId column.
        if (present.Contains(BertSearchSchema.DocumentTableName) && targets.Count < VectorBatchSize)
            await CollectAsync(vectors, targets,
                BertSearchSchema.DocumentTableName, BertSearchSchema.VectorTableName,
                $@"SELECT Id FROM {BertSearchSchema.DocumentTableName} WHERE Id LIKE $prefix ESCAPE '\' LIMIT $limit;",
                EscapeLike(sessionId) + ":%", cancellationToken);

        if (targets.Count == 0)
            return (true, 0);

        long deleted = 0;
        await using (var transaction = vectors.BeginTransaction(deferred: false))
        {
            foreach (var (docTable, vecTable, id) in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var delete = vectors.CreateCommand();
                delete.Transaction = transaction;
                // One id at a time: vec0 virtual tables support deletion by primary key, not by
                // subquery. Mirrors BertVectorDatabase.PurgeLegacySecretDocuments.
                delete.CommandText = $"DELETE FROM {vecTable} WHERE Id=$id; DELETE FROM {docTable} WHERE Id=$id;";
                delete.Parameters.AddWithValue("$id", id);
                deleted += await delete.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        Checkpoint(vectors);
        return (targets.Count < VectorBatchSize, deleted);
    }

    private static async Task CollectAsync(SqliteConnection connection,
        List<(string, string, string)> targets, string docTable, string vecTable, string sql,
        string key, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$prefix", key);
        command.Parameters.AddWithValue("$limit", VectorBatchSize - targets.Count);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            targets.Add((docTable, vecTable, reader.GetString(0)));
    }

    /// <summary>Escapes LIKE wildcards so a session id containing % or _ cannot over-match.</summary>
    private static string EscapeLike(string value) => value
        .Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <returns>Whether the proxy file was attached at all, and whether it has a usable schema.</returns>
    private async Task<(bool Attached, bool Usable)> AttachProxyAsync(SqliteConnection state, CancellationToken cancellationToken)
    {
        if (!File.Exists(proxyDatabasePath))
            return (false, false);
        using var command = state.CreateCommand();
        command.CommandText = "ATTACH DATABASE $path AS retention_proxy;";
        command.Parameters.AddWithValue("$path", proxyDatabasePath);
        await command.ExecuteNonQueryAsync(cancellationToken);
        // pragma_table_info's schema argument avoids selecting a same-named main table.
        command.CommandText = "SELECT 1 FROM pragma_table_info('ProxyExchanges', 'retention_proxy') WHERE name='SessionId';";
        return (true, await command.ExecuteScalarAsync(cancellationToken) is not null);
    }

    private static async Task DetachProxyAsync(SqliteConnection state, CancellationToken cancellationToken)
    {
        using var command = state.CreateCommand();
        command.CommandText = "DETACH DATABASE retention_proxy;";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<HashSet<string>> ReadTablesAsync(SqliteConnection state, CancellationToken cancellationToken)
    {
        using var command = state.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_schema WHERE type='table';";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken))
            tables.Add(reader.GetString(0));
        return tables;
    }

    private static void Checkpoint(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
        command.ExecuteNonQuery();
    }

    private static string ToDb(DateTime value) => value.ToString("O", CultureInfo.InvariantCulture);
}
