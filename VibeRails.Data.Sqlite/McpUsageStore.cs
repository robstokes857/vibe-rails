using System.Globalization;
using Microsoft.Data.Sqlite;
using VibeRails.DB;

namespace VibeRails.Data.Sqlite;

/// <summary>Each host writes only its own completed calls. WAL serializes batches across hosts.</summary>
internal sealed class McpUsageStore(string path) : IMcpUsageStore
{
    private const int Generation = 1;
    internal const string FileName = "mcp_usage.db";
    private readonly string connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();

    internal static void EnsureSchema(SqliteConnection db)
    {
        SqliteMigrationRunner.RequireGenerationAtMost(db, Generation, FileName);
        SqliteMigrationRunner.Apply(db, "mcp-usage", 1, MigrationKind.Additive, (connection, tx) =>
            SqliteSchema.Execute(connection, tx, """
                CREATE TABLE McpInvocations (
                    Id INTEGER PRIMARY KEY,
                    StartedUtc TEXT NOT NULL,
                    DurationMs REAL NOT NULL CHECK (DurationMs >= 0),
                    ToolName TEXT NOT NULL,
                    Outcome TEXT NOT NULL CHECK (Outcome IN ('success','tool_error','exception','cancelled')),
                    Transport TEXT NOT NULL CHECK (Transport IN ('stdio','http')),
                    SessionId TEXT,
                    AgentName TEXT,
                    Cli TEXT
                );
                CREATE INDEX idx_mcp_invocations_time ON McpInvocations(StartedUtc);
                CREATE INDEX idx_mcp_invocations_tool ON McpInvocations(ToolName, StartedUtc);
                CREATE INDEX idx_mcp_invocations_session ON McpInvocations(SessionId, StartedUtc) WHERE SessionId IS NOT NULL;
                """));
        SqliteMigrationRunner.StampGeneration(db, Generation);
        SqliteConnectionFactory.EnsureWalMode(db);
    }

    private static string Utc(DateTime value) => value.Kind == DateTimeKind.Utc
        ? value.ToString("O", CultureInfo.InvariantCulture)
        : throw new ArgumentException("MCP usage timestamps must be UTC.", nameof(value));

    // Read a single committed WAL snapshot. Only the new, private destination takes a writer
    // lock. Never archive an arbitrary SQLite file, its free pages or future payload columns.
    internal static void CopyMetadata(SqliteConnection source, SqliteConnection destination, CancellationToken ct)
    {
        SqliteMigrationRunner.RequireGenerationAtMost(source, Generation, FileName);
        EnsureSchema(destination);
        using var read = source.BeginTransaction(deferred: true);
        using var select = source.CreateCommand();
        select.Transaction = read;
        select.CommandText = """
            SELECT Id, StartedUtc, DurationMs, ToolName, Outcome, Transport, SessionId, AgentName, Cli
            FROM McpInvocations ORDER BY Id
            """;
        using var rows = select.ExecuteReader();
        using var write = destination.BeginTransaction();
        // The migration runner stamps a new file with the current machine and process.
        // Keep the receipt but omit that local provenance from the exported copy.
        SqliteSchema.Execute(destination, write, """
            PRAGMA secure_delete=ON;
            UPDATE SchemaMigrations SET AppliedBy=NULL WHERE Component='mcp-usage';
            """);
        using var insert = destination.CreateCommand();
        insert.Transaction = write;
        insert.CommandText = """
            INSERT INTO McpInvocations (Id, StartedUtc, DurationMs, ToolName, Outcome, Transport, SessionId, AgentName, Cli)
            VALUES ($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8)
            """;
        for (var i = 0; i < rows.FieldCount; i++) insert.Parameters.AddWithValue("$p" + i, DBNull.Value);
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < rows.FieldCount; i++) insert.Parameters[i].Value = rows.GetValue(i);
            insert.ExecuteNonQuery();
        }
        write.Commit();
    }

    public void Append(IReadOnlyList<McpInvocation> calls)
    {
        if (calls.Count == 0) return;
        using var db = SqliteConnectionFactory.Open(connectionString);
        EnsureSchema(db);
        using var tx = db.BeginTransaction();
        using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO McpInvocations (StartedUtc, DurationMs, ToolName, Outcome, Transport, SessionId, AgentName, Cli)
            VALUES ($started, $duration, $tool, $outcome, $transport, $session, $agent, $cli)
            """;
        var started = insert.Parameters.Add("$started", SqliteType.Text);
        var duration = insert.Parameters.Add("$duration", SqliteType.Real);
        var tool = insert.Parameters.Add("$tool", SqliteType.Text);
        var outcome = insert.Parameters.Add("$outcome", SqliteType.Text);
        var transport = insert.Parameters.Add("$transport", SqliteType.Text);
        var session = insert.Parameters.Add("$session", SqliteType.Text);
        var agent = insert.Parameters.Add("$agent", SqliteType.Text);
        var cli = insert.Parameters.Add("$cli", SqliteType.Text);
        foreach (var call in calls)
        {
            started.Value = Utc(call.StartedUtc);
            duration.Value = call.DurationMs;
            tool.Value = call.ToolName;
            outcome.Value = call.Outcome;
            transport.Value = call.Transport;
            session.Value = (object?)call.SessionId ?? DBNull.Value;
            agent.Value = (object?)call.AgentName ?? DBNull.Value;
            cli.Value = (object?)call.Cli ?? DBNull.Value;
            insert.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public IReadOnlyList<McpUsageCount> GetCounts(DateTime startUtc, DateTime endUtc)
    {
        var start = Utc(startUtc);
        var end = Utc(endUtc);
        if (!File.Exists(path)) return [];
        using var db = SqliteConnectionFactory.Open(connectionString, readOnly: true);
        SqliteMigrationRunner.RequireGenerationAtMost(db, Generation, FileName);
        if (!SqliteSchema.HasColumn(db, null, "McpInvocations", "StartedUtc")) return [];
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT ToolName, Outcome, Transport, SessionId, AgentName, Cli, COUNT(*)
            FROM McpInvocations WHERE StartedUtc >= $start AND StartedUtc < $end
            GROUP BY ToolName, Outcome, Transport, SessionId, AgentName, Cli
            ORDER BY ToolName, Outcome, Transport, SessionId, AgentName, Cli
            """;
        cmd.Parameters.AddWithValue("$start", start);
        cmd.Parameters.AddWithValue("$end", end);
        using var reader = cmd.ExecuteReader();
        List<McpUsageCount> counts = [];
        while (reader.Read())
            counts.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetInt64(6)));
        return counts;
    }
}
