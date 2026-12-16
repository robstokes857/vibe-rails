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
        var builder = new SqliteConnectionStringBuilder(connectionString) { Mode = SqliteOpenMode.ReadWrite };
        statePath = builder.DataSource;
        this.connectionString = builder.ToString();
    }

    public async Task RecordLaunchAsync(string sessionId, string agentName, string repository, string tabTitle, CancellationToken ct)
    {
        using var db = await SqliteConnectionFactory.OpenAsync(connectionString, ct);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO SessionAgents(SessionId, AgentName, Repository, TabTitle)
            VALUES ($id, $name, $repository, $title);
            """;
        cmd.Parameters.AddWithValue("$id", sessionId);
        cmd.Parameters.AddWithValue("$name", agentName);
        cmd.Parameters.AddWithValue("$repository", repository);
        cmd.Parameters.AddWithValue("$title", tabTitle);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task MarkConnectedAsync(string sessionId, CancellationToken ct)
    {
        using var db = await SqliteConnectionFactory.OpenAsync(connectionString, ct);
        SqliteMigrationRunner.RequireGenerationAtMost(db, StateDatabaseSchema.Generation, "state.db");
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE SessionAgents SET McpSeen=1 WHERE SessionId=$id AND McpSeen=0";
        cmd.Parameters.AddWithValue("$id", sessionId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<AgentSessionCandidate>> GetOpenAsync(CancellationToken ct)
    {
        if (!File.Exists(statePath)) return [];
        using var db = await SqliteConnectionFactory.OpenAsync(connectionString, ct, readOnly: true);
        SqliteMigrationRunner.RequireGenerationAtMost(db, StateDatabaseSchema.Generation, "state.db");
        if (!SqliteSchema.HasColumn(db, null, "SessionAgents", "McpSeen")) return [];
        using var cmd = db.CreateCommand();
        // Never project SessionDisplayName: it can be a first-input preview or a resume label
        // containing one. It only verifies that the generated title still applies.
        cmd.CommandText = """
            SELECT s.Id, s.Cli, a.AgentName, a.Repository,
                   COALESCE(q.LastTitle, a.TabTitle),
                   CASE WHEN q.Cancelled=1 AND q.Attempts=0 AND q.SummaryGeneration=q.GenerationCount
                        THEN q.LastSummary END, a.McpSeen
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
                reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetBoolean(6)));
        return agents;
    }
}
