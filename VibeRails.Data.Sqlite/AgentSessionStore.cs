using Microsoft.Data.Sqlite;
using VibeRails.DB;

namespace VibeRails.Data.Sqlite;

/// <summary>Only a terminal host initializes state.db. A standalone stdio client may see no file or an older schema.</summary>
internal sealed class AgentSessionStore : IAgentSessionStore
{
    private readonly string statePath;
    private readonly string connectionString;

    internal AgentSessionStore(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString) { Mode = SqliteOpenMode.ReadOnly };
        statePath = builder.DataSource;
        this.connectionString = builder.ToString();
    }

    public async Task<AgentIdentity?> GetIdentityAsync(string sessionId, CancellationToken ct)
    {
        if (!File.Exists(statePath)) return null;
        using var db = await SqliteConnectionFactory.OpenAsync(connectionString, ct, readOnly: true);
        SqliteMigrationRunner.RequireGenerationAtMost(db, StateDatabaseSchema.Generation, "state.db");
        if (!SqliteSchema.HasColumn(db, null, "SessionAgents", "AgentName")) return null;
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT a.AgentName, s.Cli FROM SessionAgents a JOIN Sessions s ON a.SessionId=s.Id
            WHERE a.SessionId=$id
            """;
        cmd.Parameters.AddWithValue("$id", sessionId);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetString(0), reader.GetString(1)) : null;
    }

    public async Task<int?> GetOwnerPidAsync(string sessionId, CancellationToken ct)
    {
        if (!File.Exists(statePath)) return null;
        using var db = await SqliteConnectionFactory.OpenAsync(connectionString, ct, readOnly: true);
        SqliteMigrationRunner.RequireGenerationAtMost(db, StateDatabaseSchema.Generation, "state.db");
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT OwnerPid FROM Sessions WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", sessionId);
        return await cmd.ExecuteScalarAsync(ct) is long pid && pid is > 0 and <= int.MaxValue ? (int)pid : null;
    }

    public async Task<IReadOnlyList<AgentSessionCandidate>> GetOpenAsync(CancellationToken ct)
    {
        if (!File.Exists(statePath)) return [];
        using var db = await SqliteConnectionFactory.OpenAsync(connectionString, ct, readOnly: true);
        SqliteMigrationRunner.RequireGenerationAtMost(db, StateDatabaseSchema.Generation, "state.db");
        if (!SqliteSchema.HasColumn(db, null, "SessionAgents", "AgentName")) return [];
        using var cmd = db.CreateCommand();
        // Never project SessionDisplayName: it can be a first-input preview or a resume label
        // containing one. It only verifies that the generated title still applies.
        cmd.CommandText = """
            SELECT s.Id, s.Cli, a.AgentName, a.Repository,
                   COALESCE(q.LastTitle, a.TabTitle),
                   CASE WHEN q.Cancelled=1 AND q.Attempts=0 AND q.SummaryGeneration=q.GenerationCount
                        THEN q.LastSummary END
            FROM Sessions s JOIN SessionAgents a ON a.SessionId=s.Id
            LEFT JOIN ConversationTitleRequests q ON q.SessionId=s.Id
                AND s.ConversationTitleEligible=1 AND q.LastTitle=s.SessionDisplayName
            WHERE s.EndedUTC IS NULL
            ORDER BY s.StartedUTC, s.Id;
            """;
        using var reader = await cmd.ExecuteReaderAsync(ct);
        var agents = new List<AgentSessionCandidate>();
        while (await reader.ReadAsync(ct))
            agents.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
        return agents;
    }
}
