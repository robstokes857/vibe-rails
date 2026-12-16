using Microsoft.Data.Sqlite;
using Moq;
using VibeRails.Data.Sqlite;
using VibeRails.DB;
using VibeRails.Services;
using VibeRails.Services.Mcp;
using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Services.Mcp;

public sealed class McpUsageRecorderTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("vb-mcp-recorder-").FullName;
    private string State => Path.Combine(root, "state.db");
    private string Usage => Path.Combine(root, "mcp_usage.db");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StandaloneStdioIgnoresAnInheritedIdWithoutALiveTerminalAndDrainsAtShutdown()
    {
        var id = Guid.NewGuid().ToString();
        using var connection = new AgentSessionConnection(new(id));
        await connection.StartAsync(Ct);
        Assert.Null(connection.SessionId);
        var agents = new Mock<IAgentSessionStore>(MockBehavior.Strict);
        var store = new McpUsageStore(Usage);
        using var recorder = new McpUsageRecorder(store, agents.Object, connection);
        await recorder.StartAsync(Ct);
        Assert.False(File.Exists(Usage));
        var start = DateTime.UtcNow;
        recorder.Record("search_history", null, start, 0, "success");
        recorder.Record("search_history", new() { Name = "codex-mcp-client", Version = "1" }, start, 1, "success");
        recorder.Record("search_history", new() { Name = "Desktop\nClient", Version = "1" }, start, 1, "success");
        recorder.Record("search_history", new() { Name = "key=ignore", Version = "1", Title = "API_KEY=private1234" },
            start, 1, "success");
        await recorder.StopAsync(Ct);
        agents.VerifyNoOtherCalls();
        var rows = store.GetCounts(start, start.AddSeconds(1));
        Assert.Equal(4, rows.Sum(row => row.Calls));
        Assert.Contains(rows, r => r.AgentName is null && r.Cli is null);
        Assert.Contains(rows, r => r.AgentName == "Codex" && r.Cli == "Codex");
        Assert.Contains(rows, r => r.AgentName == "Desktop Client" && r.Cli is null);
        Assert.All(rows, row =>
        {
            Assert.Null(row.SessionId);
            Assert.Equal("stdio", row.Transport);
            Assert.DoesNotContain("private1234", row.ToString());
        });
        Assert.False(File.Exists(State));
    }

    [Fact]
    public async Task UnavailableUsageFileNeverFallsBackToTerminalOrMessagingDatabases()
    {
        Directory.CreateDirectory(Usage);
        using var recorder = new McpUsageRecorder(new McpUsageStore(Usage), Mock.Of<IAgentSessionStore>());
        await recorder.StartAsync(Ct);
        recorder.Record("search_history", null, DateTime.UtcNow, 0, "success");
        await recorder.StopAsync(Ct);
        Assert.Empty(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    public async Task RecordingWithALiveTerminalLeavesExistingStateUntouched(bool writable, int legacy)
    {
        var id = Guid.NewGuid().ToString();
        var cs = new SqliteConnectionStringBuilder { DataSource = State, Pooling = false }.ToString();
        var repo = new Repository(cs);
        await repo.CreateSessionAsync(id, "Codex", null, root, Environment.ProcessId);
        using var terminal = await AgentSessionPresence.LaunchAsync(repo, id, new(LLM.Codex, root, "Reviewer"), Ct);
        using var history = SqliteConnectionFactory.Open(cs);
        using var cmd = history.CreateCommand();
        cmd.CommandText = "UPDATE SessionAgents SET McpSeen=$legacy WHERE SessionId=$id";
        cmd.Parameters.AddWithValue("$legacy", legacy);
        cmd.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, cmd.ExecuteNonQuery());
        // The same connection observes any commit by another connection, including schema changes.
        cmd.CommandText = "PRAGMA data_version";
        var before = cmd.ExecuteScalar();

        if (!writable) Directory.CreateDirectory(Usage);
        using var connection = new AgentSessionConnection(new(id));
        await connection.StartAsync(Ct);
        Assert.Equal(id, connection.SessionId);
        var store = new McpUsageStore(Usage);
        using var recorder = new McpUsageRecorder(store, new AgentSessionStore(cs), connection);
        await recorder.StartAsync(Ct);
        var start = DateTime.UtcNow;
        recorder.Record("get_board_card", null, start, 3, "success");
        await connection.StopAsync(Ct);
        await recorder.StopAsync(Ct);

        Assert.Equal(before, cmd.ExecuteScalar());
        cmd.CommandText = "SELECT McpSeen FROM SessionAgents WHERE SessionId=$id";
        Assert.Equal((long)legacy, cmd.ExecuteScalar());
        Assert.Equal(writable, File.Exists(Usage));
        var counts = store.GetCounts(start, start.AddSeconds(1));
        if (writable)
            Assert.Equal(new McpUsageCount("get_board_card", "success", "stdio", id, "Reviewer", "Codex", 1),
                Assert.Single(counts));
        else Assert.Empty(counts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadsLaunchMetadataOnceRedactsLabelsAndFallsBackToTheHandshake(bool hasIdentity)
    {
        var id = Guid.NewGuid().ToString();
        var store = new McpUsageStore(Usage);
        var agents = new Mock<IAgentSessionStore>();
        var lookup = agents.Setup(a => a.GetIdentityAsync(id, It.IsAny<CancellationToken>()));
        if (hasIdentity) lookup.ReturnsAsync(new AgentIdentity("Reviewer\r\nAPI_KEY=private1234", "CODEX"));
        else lookup.ThrowsAsync(new IOException());
        var repo = new Repository(new SqliteConnectionStringBuilder { DataSource = State }.ToString());
        await repo.CreateSessionAsync(id, "Claude", null, root, Environment.ProcessId);
        using var terminal = await AgentSessionPresence.LaunchAsync(repo, id, new(LLM.Claude, root), Ct);
        using var connection = new AgentSessionConnection(new(id));
        await connection.StartAsync(Ct);
        using var recorder = new McpUsageRecorder(store, agents.Object, connection);
        await recorder.StartAsync(Ct);
        var start = DateTime.UtcNow;
        for (var i = 0; i < 300; i++)
            recorder.Record("get_board_card", new() { Name = "claude-code", Version = "1" }, start, i, "success");
        await connection.StopAsync(Ct);
        await recorder.StopAsync(Ct);
        var count = Assert.Single(store.GetCounts(start, start.AddSeconds(1)));
        Assert.Equal(("get_board_card", "success", "stdio", id, 300L),
            (count.ToolName, count.Outcome, count.Transport, count.SessionId, count.Calls));
        if (hasIdentity)
        {
            Assert.Equal("Codex", count.Cli);
            Assert.StartsWith("Reviewer", count.AgentName);
            Assert.DoesNotContain("\n", count.AgentName);
            Assert.DoesNotContain("private1234", count.AgentName);
        }
        else Assert.Equal(("Claude", "Claude"), (count.AgentName, count.Cli));
        agents.Verify(a => a.GetIdentityAsync(id, It.IsAny<CancellationToken>()), Times.Once);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}
