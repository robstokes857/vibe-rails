using Microsoft.Extensions.DependencyInjection;
using Moq;
using VibeRails.Services.Board;
using VibeRails.Services.GitPreflight;
using VibeRails.Services.BertV2;
using VibeRails.Services.Mcp;
using VibeRails.Services.Mcp.HostShell;
using VibeRails.Services.Mcp.Tools;
using VibeRails.Services.Mcp.WebResearch;
using Xunit;

namespace Tests.Services.Mcp;

/// <summary>
/// Tests for the `vb mcp` stdio entry point. Verifies the trigger and that the minimal BERT
/// read-path + tools are registered. We assert on service descriptors rather than resolving
/// them, so no ONNX model is loaded.
/// </summary>
[Collection("ProcessEnvIsolation")] // reads ParserConfigs.GetStatePath (process-global)
public class McpStdioHostTests
{
    [Fact]
    public void ConfigureServices_ResolvesWorkflowAndSnapshotDependencies()
    {
        var services = new ServiceCollection();
        McpStdioHost.ConfigureServices(services);
        services.AddSingleton(Mock.Of<IBoardStore>());
        services.AddSingleton(Mock.Of<IBoardService>());
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<BoardWorkflowService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<RulesTool>());
        // add_ado_comment works from any terminal: the stdio host resolves its comment service and client.
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<VibeRails.Services.AzureDevOps.AdoCommentService>());
        Assert.IsType<VibeRails.Services.AzureDevOps.AzureDevOpsClient>(
            provider.GetRequiredService<VibeRails.Services.AzureDevOps.IAdoCommentClient>());
        Assert.Same(provider.GetRequiredService<IGitStagedSnapshotProvider>(),
            provider.GetRequiredService<IGitWorkingTreeSnapshotProvider>());
    }

    [Fact]
    public void ConfigureServices_EveryRegistrationHasItsDependencies()
    {
        // Retiring PR Reviewer removed the registration that had been supplying ICliWrapper to this
        // host. GitHubCodeLinkLandingCheck (BoardService -> ghost service -> landing check) still
        // needed it, so every Board and Launch tool failed over stdio with a generic "An error
        // occurred invoking" while the descriptor tests above stayed green. The test above mocks
        // IBoardService and so never walked that chain. ValidateOnBuild checks each type-activated
        // registration's constructor without invoking factories, so no database or model is opened.
        var services = new ServiceCollection();
        McpStdioHost.ConfigureServices(services);
        services.AddLogging();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });

        Assert.Contains(services, d => d.ServiceType == typeof(VibeRails.Services.Cli.ICliWrapper));
    }

    [Theory]
    [InlineData(new[] { "mcp" }, true)]
    [InlineData(new[] { "MCP" }, true)]
    [InlineData(new[] { "mcp", "--anything" }, true)]
    [InlineData(new[] { "--vs-code-v1" }, false)]
    [InlineData(new[] { "--env", "mcp" }, false)] // "mcp" only triggers as the first arg
    [InlineData(new string[0], false)]
    public void IsRequested_MatchesOnlyMcpSubcommand(string[] args, bool expected)
    {
        Assert.Equal(expected, McpStdioHost.IsRequested(args));
    }

    [Fact]
    public void ConfigureServices_RegistersSearchToolAndReadPath()
    {
        var services = new ServiceCollection();
        McpStdioHost.ConfigureServices(services);

        // The search tool and its real BERT-backed dependency must be wired.
        Assert.Contains(services, d => d.ServiceType == typeof(SessionSearchTool));
        Assert.Contains(services, d => d.ServiceType == typeof(VibeRails.Services.Board.BoardSearchService));
        // HostShellTools/WebResearchTools + their backing services are intentionally not registered
        // now (see MapRegisterServices, security review 2026-07-02).
        Assert.Contains(services, d => d.ServiceType == typeof(IUnifiedSearchService));
        Assert.Contains(services, d => d.ServiceType == typeof(IBertV2BgeEmbedder));
        Assert.Contains(services, d => d.ServiceType == typeof(IBertSearchDbService));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(VibeRails.Services.PythonScripts.IPythonScriptService));
    }

    [Fact]
    public void ConfigureServices_RegistersTokenSaverToolAndItsHttpClient()
    {
        // This is the transport that matters for the pause tools: the CLI spawns `vb mcp` and hands
        // it the environment naming the proxy to call. Registered here but not in MapRegisterServices
        // would mean agents silently have no way to pause, with nothing failing to say so.
        var services = new ServiceCollection();
        McpStdioHost.ConfigureServices(services);

        Assert.Contains(services, d => d.ServiceType == typeof(TokenSaverTool));
        Assert.Contains(services, d => d.ServiceType == typeof(SessionSharingTool));
        Assert.Contains(services, d => d.ServiceType == typeof(SessionHandoffTool));
        Assert.Contains(services, d => d.ServiceType == typeof(AgentDiscoveryTool));
        Assert.Contains(services, d => d.ServiceType == typeof(VibeRails.DB.IAgentSessionStore));
        Assert.Contains(services, d => d.ServiceType == typeof(ReviewRequestTool));
        Assert.Contains(services, d => d.ServiceType == typeof(BoardAgentLaunchTool));
        Assert.Contains(services, d => d.ServiceType == typeof(BoardAgentOptionsTool));
        Assert.Contains(services, d => d.ServiceType == typeof(DesktopMcpActivityTracker));
        Assert.Contains(services, d => d.ServiceType == typeof(IHttpClientFactory));
    }

    [Fact]
    public void ConfigureServices_RegistersTheBoardToolAndItsOwnStore()
    {
        // The kanban tools must work from ANY terminal (the CLI spawns `vb mcp` with no VibeRails
        // tab involved), so the stdio host carries the board store + service itself — the store is
        // registered as a lazy factory so this test never opens state.db.
        var services = new ServiceCollection();
        McpStdioHost.ConfigureServices(services);

        Assert.Contains(services, d => d.ServiceType == typeof(BoardTool));
        Assert.Contains(services, d => d.ServiceType == typeof(VibeRails.Services.Jira.JiraCommentService));
        Assert.Contains(services, d => d.ServiceType == typeof(VibeRails.Services.Jira.IJiraCommentClient));
        Assert.Contains(services, d => d.ServiceType == typeof(VibeRails.Services.AzureDevOps.AdoCommentService));
        Assert.Contains(services, d => d.ServiceType == typeof(VibeRails.Services.AzureDevOps.IAdoCommentClient));
        Assert.Contains(services, d => d.ServiceType == typeof(VibeRails.Services.Board.IBoardStore));
        Assert.Contains(services, d => d.ServiceType == typeof(VibeRails.Services.Board.IBoardService));
        Assert.Contains(services, d => d.ServiceType == typeof(VibeRails.Services.Board.IBoardProjectResolver));
        Assert.Contains(services, d => d.ServiceType == typeof(VibeRails.Services.Board.IBoardCommitService));
        Assert.Contains(services, d => d.ServiceType == typeof(VibeRails.Services.Board.IBoardLiveSessionProbe));
        // No dashboard repository in this short-lived child: its constructor runs the full migration pass.
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(VibeRails.DB.IRepository));
    }

    [Fact]
    public void ConfigureServices_ResolvesSearchDbService_NotJustRegistersIt()
    {
        // Descriptor assertions alone let a real outage through: BertSearchDbService moved to a
        // (vectorDatabasePath, stateDatabasePath) ctor while this host still registered it by type
        // activation, so the descriptor existed but every resolution threw "Unable to resolve
        // service for type 'System.String'" -- i.e. search_history was dead over stdio.
        // Resolving IBertSearchDbService touches no ONNX model and opens no database: the ctor
        // only validates its two path strings.
        var services = new ServiceCollection();
        McpStdioHost.ConfigureServices(services);
        using var provider = services.BuildServiceProvider(validateScopes: true);

        var search = provider.GetRequiredService<IBertSearchDbService>();

        Assert.EndsWith("search.db", search.VectorDatabasePath);
        Assert.EndsWith("state.db", search.StateDatabasePath);
    }
}
