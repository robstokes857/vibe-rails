using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using VibeRails.Data.Sqlite;
using VibeRails.DB;
using VibeRails.Services;
using VibeRails.Services.AgentTools;
using VibeRails.Services.Mcp;
using VibeRails.Services.Mcp.Tools;
using VibeRails.Services.Terminal;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services.Mcp;

public sealed class AgentDiscoveryToolTests
{
    private const string WorkerVariable = "VIBERAILS_TEST_AGENT_FIXTURE";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string path = Path.Combine(Tests.DB.RealDataDirectoryIsolation.StateDirectory, $"{Guid.NewGuid():N}.db");
    private static string Connection(string path) => new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();

    private static async Task<AgentSessionPresence> LaunchAsync(string path, string id, AgentLaunchLabel launch,
        SessionStart? start = null)
    {
        var project = Path.Combine(Path.GetTempPath(), "private-directory", launch.Project);
        var repository = new Repository(Connection(path));
        await repository.CreateSessionAsync(id, LlmParser.ToWireName(launch.Cli), null,
            project, Environment.ProcessId, start: start ?? SessionStart.TerminalCli);
        return Assert.IsType<AgentSessionPresence>(await AgentSessionPresence.LaunchAsync(
            repository, id, launch with { Project = project }, Ct));
    }

    private static async Task<AgentList> ListAsync(AgentDiscoveryTool tool) => Read(await tool.ListActiveAgents(Ct));

    private static AgentList Read(string json)
    {
        Assert.DoesNotContain("private-", json);
        return Assert.IsType<AgentList>(JsonSerializer.Deserialize(json, AgentDiscoveryJson.Default.AgentList));
    }

    [Fact]
    public async Task TwoCodexSessionsAndAnotherProcessInAnotherRepositoryHaveDistinctIdsAndNoRecordings()
    {
        var first = Guid.NewGuid().ToString();
        var second = Guid.NewGuid().ToString();
        using var one = await LaunchAsync(path, first, new(LLM.Codex, "client", Title: "VIBE-1 · Editor"), SessionStart.Board("work"));
        using var two = await LaunchAsync(path, second, new(LLM.Codex, "client", Title: "Tests"));
        var repo = new Repository(Connection(path));
        await repo.InsertUserInputAsync(first, 1, new string('a', 300), null);
        var titles = new ConversationTitleStore(Connection(path));
        var now = DateTime.UtcNow.AddSeconds(1);
        var work = Assert.IsType<ConversationTitleWork>(await titles.ClaimAsync(now, Ct));
        Assert.True(await titles.CompleteAsync(work, "Editor", now, Ct, "Keep unsaved edits when switching tabs."));
        await repo.InsertUserInputAsync(second, 1, "private-input", null);
        await repo.LogSessionOutputAsync(second, "private-output"u8.ToArray());
        await repo.SaveSessionOutputAndMarkProcessedAsync(second, "private-transcript", Ct);
        Assert.Equal("private-input", (await repo.GetSessionDisplayInfoAsync(second)).DisplayName);
        var tool = new AgentDiscoveryTool(new AgentSessionStore(Connection(path)), new(first));

        await VerifyOtherWindowAsync(tool, first, second);
        Assert.Equal(3, (await new AgentSessionStore(Connection(path)).GetOpenAsync(Ct)).Count);
        // Wait for the OS to finish releasing process handles after an abrupt termination.
        var released = Stopwatch.StartNew();
        while ((await ListAsync(tool)).Agents.Count == 3)
        {
            Assert.True(released.Elapsed < TimeSpan.FromSeconds(5), "A crashed window still appears active");
            await Task.Delay(30, Ct);
        }
        Assert.Equal(2, (await ListAsync(tool)).Agents.Count);
        Assert.True(await repo.UpdateChatHistorySessionNameAsync(first, "My new label", Ct));
        var renamed = Assert.Single((await ListAsync(tool)).Agents, a => a.IsCaller);
        Assert.Equal(("My new label", "My new label"), (renamed.Title, renamed.Summary));
        await repo.CompleteSessionAsync(first, 0);
        var remaining = await ListAsync(tool);
        Assert.Null(remaining.CallerSessionId);
        Assert.Equal(second, Assert.Single(remaining.Agents).SessionId);
        two.OnClosed();
        Assert.Empty((await ListAsync(tool)).Agents);
    }

    private async Task VerifyOtherWindowAsync(AgentDiscoveryTool tool, string first, string second)
    {
        var info = new ProcessStartInfo(PathExecutable.Resolve("dotnet"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { typeof(AgentDiscoveryToolTests).Assembly.Location, "-explicit", "only",
                "-method", $"{typeof(AgentDiscoveryToolTests).FullName}.{nameof(OtherWindow)}", "-noLogo", "-noColor", "-reporter", "quiet" }
        };
        info.Environment[WorkerVariable] = path;
        using var child = Process.Start(info)!;
        McpClient? client = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            client = await McpClient.CreateAsync(new StreamClientTransport(child.StandardInput.BaseStream,
                child.StandardOutput.BaseStream), cancellationToken: deadline.Token);
            var reply = await client.CallToolAsync("list_active_agents", cancellationToken: deadline.Token);
            var remote = Read(Assert.Single(reply.Content.OfType<TextContentBlock>()).Text);
            var result = await ListAsync(tool);
            Assert.Equal(first, result.CallerSessionId);
            Assert.Equal(3, result.Agents.Select(x => x.SessionId).Distinct().Count());
            Assert.All(result.Agents, x => Assert.Equal("Running", x.Status));
            var self = Assert.Single(result.Agents, x => x.IsCaller);
            Assert.Equal((first, "client", "Codex", "Editor", "Keep unsaved edits when switching tabs."),
                (self.SessionId, self.Repository, self.AgentName, self.Title, self.Summary));
            var peer = Assert.Single(result.Agents, x => x.SessionId == second);
            Assert.Equal(("client", "Codex", "Tests", "Tests"), (peer.Repository, peer.AgentName, peer.Title, peer.Summary));
            var other = Assert.Single(result.Agents, x => x.Repository == "server");
            Assert.Equal(("Reviewer", "Claude"), (other.AgentName, other.Cli));
            Assert.Equal(other.SessionId, remote.CallerSessionId);
            Assert.Equal(other.SessionId, Assert.Single(remote.Agents, a => a.IsCaller).SessionId);
            Assert.Equal(result.Agents.Select(a => a.SessionId), remote.Agents.Select(a => a.SessionId));
        }
        finally
        {
            // Crash this test-only owner. No terminal cleanup or EndedUTC write can run.
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(Ct);
            if (client is not null) await client.DisposeAsync();
        }
    }

    // A separate executable xUnit process, following SettingsFileProcessTests. Never a product switch.
    [Fact(Explicit = true)]
    public async Task OtherWindow()
    {
        var file = Path.GetFullPath(Environment.GetEnvironmentVariable(WorkerVariable)!);
        Assert.StartsWith(Path.Combine(Path.GetTempPath(), "viberails-tests-state") + Path.DirectorySeparatorChar, file);
        Assert.True(Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _));
        var third = Guid.NewGuid().ToString();
        using var terminal = await LaunchAsync(file, third, new(LLM.Claude, "server", "Reviewer"), SessionStart.CommandLine);
        Environment.SetEnvironmentVariable(LocalToolApiContext.CurrentSessionIdVariable, third);
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSqliteAgentSessions(_ => file);
        McpStdioHost.ConfigureServices(builder.Services);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        await builder.Build().RunAsync(deadline.Token);
    }

    [Fact]
    public async Task StdioDisconnectHidesAnAgentEvenIfTheShellSurvivesAndReconnectRetainsId()
    {
        var id = Guid.NewGuid().ToString();
        using var terminal = await LaunchAsync(path, id, new(LLM.Codex, "client"));
        var store = new AgentSessionStore(Connection(path));
        var tool = new AgentDiscoveryTool(store, new(null));
        using var connection = new AgentSessionConnection(store, new(id));
        await connection.StartAsync(Ct);
        var timeout = Stopwatch.StartNew();
        while (!Assert.Single(await store.GetOpenAsync(Ct)).McpSeen)
        {
            Assert.True(timeout.Elapsed < TimeSpan.FromSeconds(10));
            await Task.Delay(20, Ct);
        }
        Assert.False(Assert.Single((await ListAsync(tool)).Agents).IsCaller);
        using (var concurrent = AgentSessionPresence.Connect(Guid.Parse(id)))
        {
            await connection.StopAsync(Ct);
            Assert.Equal(id, Assert.Single((await ListAsync(tool)).Agents).SessionId);
        }
        Assert.Empty((await ListAsync(tool)).Agents);
        using var reconnected = AgentSessionPresence.Connect(Guid.Parse(id));
        Assert.Equal(id, Assert.Single((await ListAsync(tool)).Agents).SessionId);
        terminal.OnClosed();
        Assert.Empty((await ListAsync(tool)).Agents);
    }

    [Fact]
    public async Task NoShellOrOtherProfileAndNoDatabaseCreationFromStandaloneDiscovery()
    {
        var tool = new AgentDiscoveryTool(new AgentSessionStore(Connection(path)), new(null));
        Assert.Empty((await ListAsync(tool)).Agents);
        Assert.False(File.Exists(path));
        using var foreign = await LaunchAsync(path + ".other", Guid.NewGuid().ToString(), new(LLM.Codex, "private-project"));
        var id = Guid.NewGuid().ToString();
        var repo = new Repository(Connection(path));
        await repo.CreateSessionAsync(id, "Shell", null, ".", Environment.ProcessId);
        Assert.Null(await AgentSessionPresence.LaunchAsync(repo, id, new(LLM.Shell, "."), Ct));
        Assert.Empty((await ListAsync(tool)).Agents);
    }
}
