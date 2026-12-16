using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using VibeRails.Data.Abstractions;
using VibeRails.Data.Sqlite;
using VibeRails.DB;
using Xunit;

namespace Tests.DB;

public sealed class McpUsageStoreTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);
    private static readonly McpInvocation Sample = new(Start, 2.25, "get_board_card", "success", "stdio",
        Guid.NewGuid().ToString(), "Reviewer", "Codex");
    private readonly string root = Directory.CreateTempSubdirectory("vb-usage-").FullName;
    private string State => Path.Combine(root, "state.db");
    private string Usage => Path.Combine(root, "mcp_usage.db");
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private ServiceProvider Services() => new ServiceCollection().AddSqliteMcpUsage(_ => State).BuildServiceProvider();

    [Fact]
    public void DurableCountsAreSeparatedByTimeAgentSessionToolAndOutcomeWithoutCreatingState()
    {
        using (var host = Services())
        {
            var store = host.GetRequiredService<IMcpUsageStore>();
            Assert.Empty(store.GetCounts(Start, Start.AddDays(1)));
            Assert.Throws<ArgumentException>(() => store.GetCounts(DateTime.SpecifyKind(Start, DateTimeKind.Unspecified), Start));
            Assert.False(File.Exists(Usage));
            store.Append([Sample, Sample, Sample with { StartedUtc = Start.AddTicks(-1) },
                Sample with { StartedUtc = Start.AddDays(1) }, Sample with { Outcome = "tool_error" },
                Sample with { SessionId = Guid.NewGuid().ToString() }, Sample with { AgentName = "Worker" },
                Sample with { ToolName = "list_active_agents" }, Sample with { Outcome = "cancelled" },
                Sample with { Transport = "http", SessionId = null, AgentName = null, Cli = null }]);
        }
        using var restarted = Services();
        var counts = restarted.GetRequiredService<IMcpUsageStore>().GetCounts(Start, Start.AddDays(1));
        Assert.Equal(7, counts.Count);
        Assert.Equal(8, counts.Sum(x => x.Calls));
        Assert.Contains(new McpUsageCount("get_board_card", "success", "stdio", Sample.SessionId, "Reviewer", "Codex", 2), counts);
        Assert.Contains(new McpUsageCount("get_board_card", "success", "http", null, null, null, 1), counts);
        Assert.False(File.Exists(State));
        Assert.True(File.Exists(Usage));
        using var db = Open(Usage);
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", command.ExecuteScalar());
        command.CommandText = "SELECT DurationMs FROM McpInvocations WHERE Id = 1";
        Assert.Equal(Sample.DurationMs, command.ExecuteScalar());
        Assert.Single(SqliteMigrationRunner.ReadReceipts(db));
    }

    [Fact]
    public async Task ConcurrentFirstWritesRemainIndependentOfTheStateWriterAndUseOneMigration()
    {
        using var history = Open(State);
        using var query = history.CreateCommand();
        query.CommandText = "CREATE TABLE Existing(Value TEXT); INSERT INTO Existing VALUES ('intact'); PRAGMA data_version";
        var initial = query.ExecuteScalar();
        using var held = history.BeginTransaction(deferred: false);
        var writers = Enumerable.Range(0, 6).Select(i => Task.Run(() =>
        {
            var store = new McpUsageStore(Usage);
            var call = Sample with { SessionId = Guid.NewGuid().ToString(), AgentName = "worker" + i };
            for (var n = 0; n < 5; n++) store.Append([call, call]);
        }, Ct)).ToArray();
        await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        held.Rollback();
        query.CommandText = "PRAGMA data_version";
        Assert.Equal(initial, query.ExecuteScalar());
        query.CommandText = "SELECT group_concat(name) FROM sqlite_schema WHERE type='table'";
        Assert.Equal("Existing", query.ExecuteScalar());
        var counts = new McpUsageStore(Usage).GetCounts(Start, Start.AddDays(1));
        Assert.Equal(6, counts.Count);
        Assert.All(counts, c => Assert.Equal(10, c.Calls));
        using var usage = Open(Usage);
        Assert.Single(SqliteMigrationRunner.ReadReceipts(usage));
    }

    [Fact]
    public void BatchFailuresRollBackAndANewerGenerationIsNeverOverwritten()
    {
        var store = new McpUsageStore(Usage);
        Assert.Throws<SqliteException>(() => store.Append([Sample, Sample with { Outcome = "invalid" }]));
        Assert.Empty(store.GetCounts(Start, Start.AddDays(1)));
        using var db = Open(Usage);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA user_version=99";
        cmd.ExecuteNonQuery();
        Assert.Throws<StorageException>(() => store.Append([Sample]));
        Assert.Throws<StorageException>(() => store.GetCounts(Start, Start.AddDays(1)));
        Assert.Equal(99, SqliteMigrationRunner.ReadGeneration(db));
        Assert.False(File.Exists(State));
    }

    [Fact]
    public async Task UsageSnapshotIsStandaloneAndIncludesOnlyCommittedInvocationColumns()
    {
        var store = new McpUsageStore(Usage);
        store.Append([Sample, Sample, Sample with { ToolName = "search_history", Outcome = "tool_error" },
            Sample with { SessionId = null, AgentName = "Desktop", Cli = null, Transport = "http" }]);
        var expected = store.GetCounts(Start, Start.AddDays(1));
        using var live = Open(Usage);
        using var change = live.CreateCommand();
        change.CommandText = """
            CREATE TABLE Unrelated(Value TEXT);
            INSERT INTO Unrelated VALUES ('private text');
            ALTER TABLE McpInvocations ADD COLUMN FutureField TEXT DEFAULT 'private data';
            """;
        change.ExecuteNonQuery();
        var recovery = Path.Combine(root, "recovery.db");
        var snapshots = new SqliteDatabaseSnapshotStore();
        using (var tx = live.BeginTransaction(deferred: false))
        {
            change.Transaction = tx;
            change.CommandText = "UPDATE McpInvocations SET Outcome='cancelled'";
            change.ExecuteNonQuery();
            await snapshots.CreateMcpUsageSnapshotAsync(Usage, recovery, Ct);
            tx.Commit();
        }
        Assert.All(store.GetCounts(Start, Start.AddDays(1)), count => Assert.Equal("cancelled", count.Outcome));
        await Assert.ThrowsAnyAsync<IOException>(() => snapshots.CreateMcpUsageSnapshotAsync(Usage, recovery, Ct));
        // Restore using the single exported file. No original WAL or sidecar is available.
        var restoredPath = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "restore")).FullName, "mcp_usage.db");
        File.Copy(recovery, restoredPath);
        var restored = new McpUsageStore(restoredPath);
        Assert.Equal(expected, restored.GetCounts(Start, Start.AddDays(1)));
        using var copy = Open(restoredPath);
        Assert.Null(Assert.Single(SqliteMigrationRunner.ReadReceipts(copy)).AppliedBy);
        Assert.NotNull(Assert.Single(SqliteMigrationRunner.ReadReceipts(live)).AppliedBy);
        Assert.False(SqliteSchema.HasColumn(copy, null, "McpInvocations", "FutureField"));
        Assert.False(SqliteSchema.HasColumn(copy, null, "Unrelated", "Value"));
        using var check = copy.CreateCommand();
        check.CommandText = "PRAGMA integrity_check";
        Assert.Equal("ok", check.ExecuteScalar());
        restored.Append([Sample]);
        Assert.Equal(5, restored.GetCounts(Start, Start.AddDays(1)).Sum(x => x.Calls));
    }

    private static SqliteConnection Open(string path) => SqliteConnectionFactory.Open(
        new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}
