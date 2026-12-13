using System.Globalization;
using Microsoft.Data.Sqlite;
using VibeRails.DB;

namespace VibeRails.Data.Sqlite;

/// <summary>
/// Decoy credentials in the normal state database (VIBE-399, additive component <c>decoys/1</c>).
/// Reads never create or migrate anything: the commit hook asks for markers on every commit, so a
/// database without the tables (the feature was never used, or an older file) simply reads as
/// empty. The schema is ensured once, before this instance's first write.
/// </summary>
public sealed class DecoyStore : IDecoyStore
{
    private readonly string _connectionString;
    private readonly Lazy<bool> _schema;

    public DecoyStore(string connectionString)
    {
        _connectionString = connectionString;
        _schema = new Lazy<bool>(() =>
        {
            StateDatabaseSchema.Ensure(connectionString);
            return true;
        }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <inheritdoc />
    public async Task AddBaitAsync(DecoyBait bait, CancellationToken ct = default)
    {
        _ = _schema.Value;
        using var db = SqliteConnectionFactory.Open(_connectionString);
        using var transaction = db.BeginTransaction();
        using (var insert = db.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO DecoyBaits (Id, RootPath, Directory, CreatedUTC, RemovedUTC)
                VALUES ($id, $root, $directory, $created, $removed);
                """;
            insert.Parameters.AddWithValue("$id", bait.Id);
            insert.Parameters.AddWithValue("$root", bait.RootPath);
            insert.Parameters.AddWithValue("$directory", bait.Directory);
            insert.Parameters.AddWithValue("$created", bait.CreatedUTC.ToString("O"));
            insert.Parameters.AddWithValue("$removed", (object?)bait.RemovedUTC?.ToString("O") ?? DBNull.Value);
            await insert.ExecuteNonQueryAsync(ct);
        }
        foreach (var marker in bait.Markers)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO DecoyMarkers (BaitId, Marker, RelativePath, Kind)
                VALUES ($bait, $marker, $path, $kind);
                """;
            command.Parameters.AddWithValue("$bait", bait.Id);
            command.Parameters.AddWithValue("$marker", marker.Marker);
            command.Parameters.AddWithValue("$path", marker.RelativePath);
            command.Parameters.AddWithValue("$kind", marker.Kind);
            await command.ExecuteNonQueryAsync(ct);
        }
        transaction.Commit();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DecoyBait>> ListBaitsAsync(bool includeRemoved, CancellationToken ct = default)
    {
        using var db = OpenForRead();
        if (db is null || !HasTable(db, "DecoyBaits") || !HasTable(db, "DecoyMarkers")) return [];
        var baits = new List<(string Id, string Root, string Directory, DateTime Created, DateTime? Removed)>();
        using (var command = db.CreateCommand())
        {
            command.CommandText = includeRemoved
                ? "SELECT Id, RootPath, Directory, CreatedUTC, RemovedUTC FROM DecoyBaits ORDER BY CreatedUTC DESC;"
                : "SELECT Id, RootPath, Directory, CreatedUTC, RemovedUTC FROM DecoyBaits WHERE RemovedUTC IS NULL ORDER BY CreatedUTC DESC;";
            using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                baits.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), ParseUtc(reader.GetString(3)),
                    reader.IsDBNull(4) ? null : ParseUtc(reader.GetString(4))));
        }
        if (baits.Count == 0) return [];

        var markers = new Dictionary<string, List<DecoyMarker>>(StringComparer.Ordinal);
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT BaitId, Marker, RelativePath, Kind FROM DecoyMarkers ORDER BY BaitId, RelativePath, Marker;";
            using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (!markers.TryGetValue(reader.GetString(0), out var list))
                    markers[reader.GetString(0)] = list = [];
                list.Add(new DecoyMarker(reader.GetString(2), reader.GetString(3), reader.GetString(1)));
            }
        }
        return baits.Select(bait => new DecoyBait(bait.Id, bait.Root, bait.Directory, bait.Created, bait.Removed,
            markers.TryGetValue(bait.Id, out var list) ? list : [])).ToList();
    }

    /// <inheritdoc />
    public async Task MarkRemovedAsync(string baitId, DateTime removedUtc, CancellationToken ct = default)
    {
        _ = _schema.Value;
        using var db = SqliteConnectionFactory.Open(_connectionString);
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE DecoyBaits SET RemovedUTC=$removed WHERE Id=$id AND RemovedUTC IS NULL;";
        command.Parameters.AddWithValue("$id", baitId);
        command.Parameters.AddWithValue("$removed", removedUtc.ToString("O"));
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc />
    public async Task<bool> TryAddAlertAsync(DecoyAlert alert, CancellationToken ct = default)
    {
        _ = _schema.Value;
        using var db = SqliteConnectionFactory.Open(_connectionString);
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO DecoyAlerts (Id, DedupeKey, BaitId, RelativePath, Evidence, SessionId, Provider,
                UpstreamHost, StatusCode, ToolName, ToolInput, LastUserPrompt, CreatedUTC)
            VALUES ($id, $key, $bait, $path, $evidence, $session, $provider, $host, $status, $tool, $input, $prompt, $created);
            """;
        command.Parameters.AddWithValue("$id", alert.Id);
        command.Parameters.AddWithValue("$key", alert.DedupeKey);
        command.Parameters.AddWithValue("$bait", alert.BaitId);
        command.Parameters.AddWithValue("$path", alert.RelativePath);
        command.Parameters.AddWithValue("$evidence", alert.Evidence);
        command.Parameters.AddWithValue("$session", (object?)alert.SessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("$provider", alert.Provider);
        command.Parameters.AddWithValue("$host", (object?)alert.UpstreamHost ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", alert.StatusCode);
        command.Parameters.AddWithValue("$tool", (object?)alert.ToolName ?? DBNull.Value);
        command.Parameters.AddWithValue("$input", (object?)alert.ToolInput ?? DBNull.Value);
        command.Parameters.AddWithValue("$prompt", (object?)alert.LastUserPrompt ?? DBNull.Value);
        command.Parameters.AddWithValue("$created", alert.CreatedUTC.ToString("O"));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DecoyAlert>> ListAlertsAsync(int limit, CancellationToken ct = default)
    {
        using var db = OpenForRead();
        if (db is null || !HasTable(db, "DecoyAlerts")) return [];
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT Id, DedupeKey, BaitId, RelativePath, Evidence, SessionId, Provider, UpstreamHost, StatusCode,
                ToolName, ToolInput, LastUserPrompt, CreatedUTC
            FROM DecoyAlerts ORDER BY CreatedUTC DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<DecoyAlert>();
        while (await reader.ReadAsync(ct))
        {
            result.Add(new DecoyAlert(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), NullableString(reader, 5), reader.GetString(6), NullableString(reader, 7),
                reader.GetInt32(8), NullableString(reader, 9), NullableString(reader, 10), NullableString(reader, 11),
                ParseUtc(reader.GetString(12))));
        }
        return result;
    }

    // Read-only, and only when the file exists: a commit in a repository on a machine that never
    // ran VibeRails must not create a state database.
    private SqliteConnection? OpenForRead()
    {
        var path = new SqliteConnectionStringBuilder(_connectionString).DataSource;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        return SqliteConnectionFactory.Open(_connectionString, readOnly: true);
    }

    private static bool HasTable(SqliteConnection db, string table)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name;";
        command.Parameters.AddWithValue("$name", table);
        return command.ExecuteScalar() is not null;
    }

    private static string? NullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTime ParseUtc(string value) =>
        DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
