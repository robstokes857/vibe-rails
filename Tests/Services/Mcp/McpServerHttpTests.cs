using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Moq;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Services.BertV2;
using VibeRails.Services.Board;
using VibeRails.Services.Terminal;
using VibeRails.Services.Mcp;
using VibeRails.Services.Mcp.HostShell;
using VibeRails.Services.Mcp.Tools;
using VibeRails.Services.Mcp.WebResearch;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services.Mcp;

/// <summary>
/// End-to-end protocol tests: hosts the in-process MCP server on a real loopback Kestrel
/// — the same AddMcpServer().WithHttpTransport() + MapMcp("/mcp") wiring Program.cs uses —
/// and drives it through VibeRails' own <see cref="McpClientService"/> over the Streamable
/// HTTP transport. This proves the registration is AOT-shaped correctly, the endpoint is
/// reachable, every tool lists, and the DI-injected <see cref="SessionSearchTool"/> resolves
/// and runs. The real BGE/sqlite-vec search is substituted with a deterministic fake so the
/// test needs no model files or database; the live search is exercised by the runtime smoke.
/// </summary>
public class McpServerHttpTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private Uri _endpoint = null!;
    // One shared client for the whole Kestrel test class instead of the SDK creating and disposing
    // its own internal HttpClient per ConnectAsync (which clogs TCP ports across a run).
    private static readonly HttpClient SharedClient = new();

    private static readonly string[] ExpectedTools =
    {
        "validate_vca",
        "request_stop_bypass",
        "get_stop_bypass_status",
        "search_history",
        "pause_token_saver",
        "resume_token_saver",
        "get_token_saver_status",
        "create_session_share_link",
        "get_session_handoff",
        "list_active_agents",
        "send_agent_message", "receive_agent_messages", "acknowledge_agent_messages",
        "request_review",
        "add_jira_comment",
        "add_ado_comment",
        // Lane and board structure (VIBE-342): listed, never pre-approved for a Board launch.
        "create_board_column", "update_board_column", "create_board", "update_board",
        "list_launch_catalog", "list_launch_projects", "get_launch_definition", "save_launch_preset", "save_launch_action",
        "retire_launch_definition", "list_launch_bindings", "save_launch_binding", "run_launch",
        "get_launch_run", "list_launch_runs", "cancel_launch_run", "retry_launch_run", "resolve_uncertain_launch_run",
        "list_launch_attachments", "add_launch_attachment", "read_launch_attachment", "read_launch_run_attachment", "remove_launch_attachment",

    };

    public async ValueTask InitializeAsync()
    {
        var port = PortFinder.FindOpenPort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

        // Stand in for the real BGE/sqlite-vec search so the test is hermetic.
        builder.Services.AddSingleton<IUnifiedSearchService>(new FakeUnifiedSearchService());
        builder.Services.AddScoped<SessionSearchTool>();
        builder.Services.AddHttpClient(TokenSaverTool.HttpClientName);
        builder.Services.AddScoped<TokenSaverTool>();
        builder.Services.AddAgentSessionMcp();
        builder.Services.AddSingleton(Mock.Of<IMcpUsageStore>());
        builder.Services.AddSingleton(Mock.Of<VibeRails.DB.IAgentSessionStore>(s =>
            s.GetOpenAsync(It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<VibeRails.DB.AgentSessionCandidate>>(
                Array.Empty<VibeRails.DB.AgentSessionCandidate>())));
        builder.Services.AddSessionSharingMcp();
        builder.Services.AddSessionHandoffMcp();
        builder.Services.AddReviewRequestMcp();
        builder.Services.AddBoardAgentLaunchMcp();
        builder.Services.AddSingleton(Mock.Of<IBoardService>());
        builder.Services.AddSingleton(Mock.Of<IBoardProjectResolver>());
        builder.Services.AddSingleton(Mock.Of<IBoardStore>());
        builder.Services.AddSingleton(provider => new DesktopMcpActivityTracker(provider.GetRequiredService<IBoardStore>(), false, _ => null, TimeProvider.System));
        builder.Services.AddHostedService(provider => provider.GetRequiredService<DesktopMcpActivityTracker>());
        builder.Services.AddSingleton(Mock.Of<VibeRails.Launches.ILaunchStore>());
        builder.Services.AddSingleton(Mock.Of<VibeRails.Services.Jobs.IAutomationScriptService>());
        builder.Services.AddScoped<VibeRails.Services.Launches.LaunchService>();
        builder.Services.AddScoped<LaunchTool>();
        builder.Services.AddScoped<BoardTool>();
        builder.Services.AddScoped<BoardReviewService>();
        builder.Services.AddScoped<BoardWorkflowService>();
        VibeRails.Services.GitPreflight.GitPreflightServiceCollectionExtensions.AddGitSnapshots(builder.Services);
        builder.Services.AddScoped<RulesTool>();

        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new() { Name = "viberails-mcp-test", Version = "1.0.0" };
            })
            .WithVibeRailsHttpTransport()
            .WithVibeRailsTools();

        _app = builder.Build();
        _app.MapMcp("/mcp");
        await _app.StartAsync();
        _endpoint = new Uri($"http://127.0.0.1:{port}/mcp");
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private async Task<McpClientService> ConnectAsync(CancellationToken ct = default, ILogger<McpClientService>? logger = null)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = _endpoint,
                Name = "viberails-mcp-test",
                TransportMode = HttpTransportMode.StreamableHttp,
            },
            SharedClient,
            NullLoggerFactory.Instance,
            ownsHttpClient: false);

        return await McpClientService.ConnectAsync(transport, logger, cancellationToken: ct);
    }

    [Fact]
    public async Task ClientLogsPreserveUntrustedDetailsWithoutAllowingForgedLines()
    {
        var logger = new CapturingClientLogger();
        await using var client = await ConnectAsync(TestContext.Current.CancellationToken, logger);
        // Not named "untrusted": CodeQL's C# sensitive-name heuristic matches "trusted" and then
        // reports every log of the tool name as cleartext storage of a credential (#47–#50).
        const string forgedToolName = "missing-tool\r\nFORGED secret-token";
        try { await client.CallToolAsync(forgedToolName, [], TestContext.Current.CancellationToken); }
        catch (Exception) { /* Both an MCP error reply and an SDK exception are legitimate here. */ }
        Assert.NotEmpty(logger.Messages);
        Assert.Contains(logger.Messages, message => message.Contains("missing-tool\\r\\nFORGED secret-token", StringComparison.Ordinal));
        Assert.All(logger.Messages, message => {
            Assert.DoesNotContain('\n', message);
            Assert.DoesNotContain('\r', message);
        });
        Assert.All(logger.Exceptions, exception => Assert.Null(exception));
    }

    [Fact]
    public void LogEncodingPreservesPayloadsAndEscapesEveryRecordOrDisplayControl()
    {
        const string payload = "password=owner-keeps-details\\literal\r\nnext\t\u001b[31m\u0085\u2028\u2029\u202E";
        Assert.Equal("password=owner-keeps-details\\\\literal\\r\\nnext\\u0009\\u001B[31m\\u0085\\u2028\\u2029\\u202E",
            McpClientService.EscapeLogText(payload));
        var longPayload = new string('x', 20000);
        Assert.Equal(longPayload, McpClientService.EscapeLogText(longPayload));
        var exception = new InvalidOperationException("meaningful failure", new IOException("underlying cause"));
        var encoded = McpClientService.EscapeLogText(exception.ToString());
        Assert.Contains("InvalidOperationException: meaningful failure", encoded);
        Assert.Contains("IOException: underlying cause", encoded);
    }

    private sealed class CapturingClientLogger : ILogger<McpClientService>
    {
        public List<string> Messages { get; } = [];
        public List<Exception?> Exceptions { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
            Exceptions.Add(exception);
        }
    }

    [Fact]
    public async Task ReadBoardAttachment_ReturnsImageContentOverMcpWithoutFileOrDatabasePaths()
    {
        const string project = "image-test-project";
        var ct = TestContext.Current.CancellationToken;
        var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5XcAAAAASUVORK5CYII=");
        var card = new BoardCardRecord("image-card", project, 1, "lane", 0, "Image", "", null, "medium", null, [], false, 0, DateTime.UtcNow, DateTime.UtcNow);
        Mock.Get(_app.Services.GetRequiredService<IBoardProjectResolver>())
            .Setup(resolver => resolver.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(project);
        var board = Mock.Get(_app.Services.GetRequiredService<IBoardService>());
        board.Setup(service => service.FindCardAsync(project, "image-card", It.IsAny<CancellationToken>())).ReturnsAsync(card);
        board.Setup(service => service.FindAttachmentAsync(project, "image-card", "att-image", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardAttachmentMetadata("att-image", "image-card", "screen.png", "image/png", bytes.Length, DateTime.UtcNow));
        board.Setup(service => service.GetAttachmentContentAsync(project, "image-card", "att-image", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardAttachmentContent(new BoardAttachmentRecord("att-image", "image-card", "screen.png", "image/png", bytes.Length, "", DateTime.UtcNow), bytes));
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions {
            Endpoint = _endpoint, TransportMode = HttpTransportMode.StreamableHttp
        }), cancellationToken: ct);
        var result = await client.CallToolAsync("read_board_attachment", new Dictionary<string, object?> {
            ["attachmentId"] = "att-image", ["card"] = "image-card"
        }, cancellationToken: ct);
        Assert.False(result.IsError == true);
        var image = Assert.Single(result.Content.OfType<ImageContentBlock>());
        Assert.Equal("image/png", image.MimeType);
        Assert.Equal(bytes, image.DecodedData.ToArray());
        Assert.Contains("untrusted task data", Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
    }

    [Theory]
    [InlineData("image/webp", "5 MiB")]
    [InlineData("application/pdf", "PDF")]
    public async Task ReadBoardAttachment_RejectsUnsupportedContentBeforeLoadingBytes(string mime, string reason)
    {
        const string project = "large-image-test-project";
        const string cardId = "large-image-card";
        const string attachmentId = "att-large-image";
        var ct = TestContext.Current.CancellationToken;
        var card = new BoardCardRecord(cardId, project, 1, "lane", 0, "Large image", "", null,
            "medium", null, [], false, 0, DateTime.UtcNow, DateTime.UtcNow);
        var board = Mock.Get(_app.Services.GetRequiredService<IBoardService>());
        Mock.Get(_app.Services.GetRequiredService<IBoardProjectResolver>())
            .Setup(resolver => resolver.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(project);
        board.Setup(service => service.FindCardAsync(project, cardId, It.IsAny<CancellationToken>())).ReturnsAsync(card);
        board.Setup(service => service.FindAttachmentAsync(project, cardId, attachmentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardAttachmentMetadata(attachmentId, cardId, "attachment", mime,
                BoardTool.MaxMcpImageBytes + 1L, DateTime.UtcNow));
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions {
            Endpoint = _endpoint, TransportMode = HttpTransportMode.StreamableHttp
        }), cancellationToken: ct);

        var result = await client.CallToolAsync("read_board_attachment", new Dictionary<string, object?> {
            ["attachmentId"] = attachmentId, ["card"] = cardId
        }, cancellationToken: ct);

        Assert.True(result.IsError);
        Assert.Empty(result.Content.OfType<ImageContentBlock>());
        Assert.Contains(reason, Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
        Assert.Contains("Board viewer", Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
        board.Verify(service => service.GetAttachmentContentAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ListTools_ExposesExpectedToolsAsSnakeCase()
    {
        await using var client = await ConnectAsync(TestContext.Current.CancellationToken);
        var tools = await client.GetAvailableToolsAsync(TestContext.Current.CancellationToken);
        var names = tools.Select(t => t.Name).ToHashSet();

        foreach (var expected in ExpectedTools.Concat(BoardMcpAuthorization.ToolNames))
        {
            Assert.Contains(expected, names);
        }
        Assert.Equal(ExpectedTools.Length + BoardMcpAuthorization.ToolNames.Count, names.Count);
        var validation = Assert.Single(tools, tool => tool.Name == "validate_vca").Description;
        Assert.Contains("request_stop_bypass with a reason and intended commit message", validation);
        Assert.Contains("get_stop_bypass_status", validation);
        Assert.Contains("only after approval, without changing the staged snapshot", validation);
        Assert.Contains("Never substitute --no-verify", validation);
        Assert.Contains("runtime/version mismatch", validation);
        foreach (var name in new[] { "get_board_agent_status", "get_board_reviews" })
        {
            var description = Assert.Single(tools, tool => tool.Name == name).Description;
            Assert.Contains("about once a minute", description);
            Assert.DoesNotContain("10 seconds", description);
        }
    }

    [Fact]
    public async Task JiraCommentToolBindsTextAndSessionLinksWithoutCredentialArguments()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        var tool = Assert.Single(await client.GetAvailableToolsAsync(ct), t => t.Name == "add_jira_comment");
        var properties = tool.JsonSchema.GetProperty("properties");
        Assert.Equal(new[] { "body", "card", "sessionLinks" }, properties.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray());
        var result = await client.CallToolAsync("add_jira_comment", new Dictionary<string, object?>
        {
            ["body"] = "Completed and tested",
            ["sessionLinks"] = new[] { "https://viberails.ai/shared/session?key=" + new string('a', 64) },
            ["card"] = "missing-card"
        }, ct);
        Assert.Contains("FAIL: card not found", result.Text);
        Assert.DoesNotContain("add_jira_comment", BoardMcpAuthorization.ToolNames);
    }

    /// <summary>An explicit outbound write like add_jira_comment: no token or organization argument, and never auto-granted.</summary>
    [Fact]
    public async Task AdoCommentToolBindsTextAndSessionLinksWithoutCredentialArguments()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        var tool = Assert.Single(await client.GetAvailableToolsAsync(ct), t => t.Name == "add_ado_comment");
        var properties = tool.JsonSchema.GetProperty("properties");
        Assert.Equal(new[] { "body", "card", "sessionLinks" }, properties.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray());
        var result = await client.CallToolAsync("add_ado_comment", new Dictionary<string, object?>
        {
            ["body"] = "Completed and tested",
            ["sessionLinks"] = new[] { "https://viberails.ai/shared/session?key=" + new string('a', 64) },
            ["card"] = "missing-card"
        }, ct);
        Assert.Contains("FAIL: card not found", result.Text);
        Assert.DoesNotContain("add_ado_comment", BoardMcpAuthorization.ToolNames);
    }

    [Fact]
    public async Task CommentToolsBindSyncToRemoteAndTheSyncToJiraAlias()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        var tools = await client.GetAvailableToolsAsync(ct);
        foreach (var name in new[] { "add_board_comment", "append_board_note" })
        {
            var properties = Assert.Single(tools, t => t.Name == name).JsonSchema.GetProperty("properties");
            Assert.True(properties.TryGetProperty("syncToRemote", out var remote));
            Assert.True(properties.TryGetProperty("syncToJira", out _));
            Assert.Contains("Azure DevOps work item", remote.GetProperty("description").GetString());
        }
    }

    [Fact]
    public async Task AgentDiscoveryHasNoCallerSelectorOrInheritedDashboardIdentity()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        var tool = Assert.Single(await client.GetAvailableToolsAsync(ct), t => t.Name == "list_active_agents");
        Assert.Empty(tool.JsonSchema.GetProperty("properties").EnumerateObject());
        var result = await client.CallToolAsync("list_active_agents", [], ct);
        Assert.Equal("""{"callerSessionId":null,"agents":[]}""", result.Text);
    }

    [Fact]
    public async Task DashboardCannotSelectOrOperateAnAgentInbox()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        var tools = await client.GetAvailableToolsAsync(ct);
        foreach (var name in new[] { "receive_agent_messages", "acknowledge_agent_messages", "send_agent_message" })
        {
            var schema = Assert.Single(tools, t => t.Name == name).JsonSchema.GetProperty("properties");
            Assert.False(schema.TryGetProperty("callerSessionId", out _));
            var result = await client.CallToolAsync(name, name switch
            {
                "send_agent_message" => new() { ["sessionId"] = Guid.NewGuid().ToString(), ["text"] = "hello" },
                "acknowledge_agent_messages" => new() { ["through"] = 1 },
                _ => new()
            }, ct);
            Assert.Contains("requires this agent's live", result.Text);
        }
    }

    [Fact]
    public async Task HandoffToolHasNoSessionSelectorAndDashboardHasNoTerminalContact()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        var tool = Assert.Single(await client.GetAvailableToolsAsync(ct), t => t.Name == "get_session_handoff");
        Assert.Equal("offset", Assert.Single(tool.JsonSchema.GetProperty("properties").EnumerateObject()).Name);
        var result = await client.CallToolAsync("get_session_handoff", new Dictionary<string, object?>(), ct);
        Assert.Contains("FAIL: Run this tool from a VibeRails terminal", result.Text);
    }

    [Fact]
    public async Task SessionSharingToolResolvesAndExposesOnlyTheLinkNameAndAudience()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        var tool = Assert.Single(await client.GetAvailableToolsAsync(ct), t => t.Name == "create_session_share_link");
        var properties = tool.JsonSchema.GetProperty("properties");
        // The link name and who may open it; never a session id, so only the calling terminal can be shared.
        Assert.Equal(new[] { "displayName", "emails" }, properties.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray());
        var result = await client.CallToolAsync("create_session_share_link", new Dictionary<string, object?>
        {
            ["displayName"] = " " // Exercises binding/DI without sharing a real session.
        }, ct);
        Assert.Contains("FAIL: Enter a link name", result.Text);
        result = await client.CallToolAsync("create_session_share_link", new Dictionary<string, object?>
        {
            ["displayName"] = "Fix bug", ["emails"] = "not an address" // Audience validation also runs before any request.
        }, ct);
        Assert.Contains("FAIL: Enter valid email addresses", result.Text);
    }

    [Fact]
    public async Task RequestReviewToolExposesReviewersNoteAndCardOnlyAndValidatesBeforeAnyCall()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        var tool = Assert.Single(await client.GetAvailableToolsAsync(ct), t => t.Name == "request_review");
        var properties = tool.JsonSchema.GetProperty("properties");
        // Reviewers, a note and a card: never a session id (only the calling terminal is attached), never a send or a signature.
        Assert.Equal(new[] { "cardKey", "note", "reviewers" }, properties.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray());
        Assert.Contains("Nothing is sent by this tool", tool.Description);
        Assert.Contains("cannot sign", tool.Description);
        var result = await client.CallToolAsync("request_review", new Dictionary<string, object?>
        {
            ["reviewers"] = "not-an-address" // Validation runs before the root is contacted.
        }, ct);
        Assert.Contains("FAIL: 'not-an-address' is not an email address.", result.Text);
    }

    [Fact]
    public async Task AssignmentToolsExposeTypedUiOptionsIncludingSpeed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        var tools = await client.GetAvailableToolsAsync(ct);
        foreach (var name in new[] { "create_board_card", "update_board_card" })
        {
            var tool = Assert.Single(tools, t => t.Name == name);
            var properties = tool.JsonSchema.GetProperty("properties");
            Assert.True(properties.TryGetProperty("assignee", out _));
            var options = properties.GetProperty("baseLlmOptions").GetProperty("properties");
            Assert.Equal(new[] { "effort", "mode", "model", "speed", "yolo" },
                options.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray());
        }
        Assert.True(Assert.Single(tools, t => t.Name == "update_board_card").JsonSchema
            .GetProperty("properties").TryGetProperty("clearBaseLlmOptions", out _));
        Assert.Empty(Assert.Single(tools, t => t.Name == "list_board_agent_options").JsonSchema
            .GetProperty("properties").EnumerateObject());
    }

    [Theory]
    [InlineData("create_board_card")]
    [InlineData("update_board_card")]
    public async Task AssignmentCallsBindTypedOptionsOverHttp(string toolName)
    {
        const string project = "assignment-test-project";
        const string cardId = "assignment-card";
        var ct = TestContext.Current.CancellationToken;
        var now = DateTime.UtcNow;
        var options = new BaseLlmOptions(Model: "gpt-6-astra", Effort: "xhigh", Speed: "ultrafast");
        var card = new BoardCardRecord(cardId, project, 1, "lane", 0, "Astra work", "", "base:codex",
            "medium", null, [], false, 0, now, now);
        var saved = new BoardCardResponse(cardId, "PROJ-1", "lane", 0, "Astra work", "", "base:codex",
            "medium", null, [], false, 0, null, null, now, now, [], [], [], [], BaseLlmOptions: options);
        Mock.Get(_app.Services.GetRequiredService<IBoardProjectResolver>())
            .Setup(resolver => resolver.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(project);
        var board = Mock.Get(_app.Services.GetRequiredService<IBoardService>());
        board.Setup(service => service.FindCardAsync(project, cardId, It.IsAny<CancellationToken>())).ReturnsAsync(card);
        CreateBoardCardRequest? createRequest = null;
        UpdateBoardCardRequest? updateRequest = null;
        board.Setup(service => service.CreateCardAsync(project, It.IsAny<CreateBoardCardRequest>(),
                It.IsAny<CancellationToken>(), It.IsAny<BoardAuthor?>(), It.IsAny<string?>()))
            .Callback<string, CreateBoardCardRequest, CancellationToken, BoardAuthor?, string?>((_, request, _, _, _) => createRequest = request)
            .ReturnsAsync(saved);
        board.Setup(service => service.UpdateCardAsync(project, cardId, It.IsAny<UpdateBoardCardRequest>(),
                It.IsAny<CancellationToken>(), It.IsAny<BoardAuthor?>()))
            .Callback<string, string, UpdateBoardCardRequest, CancellationToken, BoardAuthor?>((_, _, request, _, _) => updateRequest = request)
            .ReturnsAsync(saved);
        await using var client = await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions { Endpoint = _endpoint, TransportMode = HttpTransportMode.StreamableHttp },
                SharedClient, NullLoggerFactory.Instance, ownsHttpClient: false),
            new McpClientOptions { ClientInfo = new() { Name = "codex-mcp-client", Version = "1.0.0" } }, cancellationToken: ct);
        var arguments = new Dictionary<string, object?>
        {
            ["assignee"] = "base:codex",
            ["baseLlmOptions"] = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
                """{"model":"gpt-6-astra","effort":"xhigh","speed":"ultrafast"}""")
        };
        arguments[toolName == "create_board_card" ? "title" : "card"] = toolName == "create_board_card" ? "Astra work" : cardId;

        var result = await client.CallToolAsync(toolName, arguments, cancellationToken: ct);

        Assert.False(result.IsError == true);
        Assert.Contains("model=gpt-6-astra; effort=xhigh; speed=ultrafast", Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
        if (toolName == "create_board_card")
        {
            Assert.NotNull(createRequest);
            Assert.Equal("base:codex", createRequest.Assignee);
            Assert.Equal(options, createRequest.BaseLlmOptions);
            Assert.Null(updateRequest);
        }
        else
        {
            Assert.NotNull(updateRequest);
            Assert.Equal("base:codex", updateRequest.Assignee);
            Assert.Equal(options, updateRequest.BaseLlmOptions);
            Assert.False(updateRequest.ClearBaseLlmOptions);
            Assert.Null(createRequest);
        }
    }

    [Fact]
    public async Task StartBoardAgentResolvesAndExposesDelegationWithOnlyCardRequired()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        var tool = Assert.Single(await client.GetAvailableToolsAsync(ct), t => t.Name == "start_board_agent");
        Assert.Equal(new[] { "card", "intent", "selection", "task" },
            tool.JsonSchema.GetProperty("properties").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal("card", Assert.Single(tool.JsonSchema.GetProperty("required").EnumerateArray()).GetString());
        var result = await client.CallToolAsync("start_board_agent", new Dictionary<string, object?>
        {
            ["card"] = " " // Exercises binding/DI without launching a real agent.
        }, ct);
        Assert.Contains("FAIL: Enter a card key", result.Text);
    }

    [Fact]
    public async Task SaveBoardHandoff_TakesATypedHandoffThroughTheSharedSerializerOptions()
    {
        // Regression: the SDK's own JSON context knows protocol and primitive types only, so a tool parameter of an
        // application record (BoardHandoff) threw "JsonTypeInfo metadata ... was not provided" the first time the
        // tools were resolved, taking every tool down with it. WithVibeRailsTools adds AppJsonSerializerContext.
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        var tool = Assert.Single(await client.GetAvailableToolsAsync(ct), t => t.Name == "save_board_handoff");
        var handoff = tool.JsonSchema.GetProperty("properties").GetProperty("handoff");
        Assert.True(handoff.GetProperty("properties").TryGetProperty("outcome", out _));
        Assert.True(handoff.GetProperty("properties").TryGetProperty("files", out _));

        var arguments = new Dictionary<string, object?>
        {
            ["handoff"] = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
                """{"outcome":"Fixed","decisions":"","validation":"Checked","outstanding":"","files":[{"path":"entry.cs","reason":"Start here"}]}"""),
            ["card"] = "VB-2",
        };
        var result = await client.CallToolAsync("save_board_handoff", arguments, ct);
        // The record deserialized and the tool body ran; the mocked store simply has no such card.
        Assert.False(result.IsError);
        Assert.Contains("FAIL: card not found: VB-2", result.Text);
    }

    [Theory]
    [InlineData(null)]          // 2026-07-28: clientInfo on every request, served statelessly
    [InlineData("2025-11-25")]  // initialize handshake: clientInfo sent once, kept by the session
    [InlineData("2025-06-18")]  // the revision Codex 0.160 negotiates
    public async Task AddBoardComment_NamesTheClient_OverHttp_OnEitherProtocolPath(string? protocolVersion)
    {
        // VIBE-61: a sessionless Board write takes the client's handshake name. A legacy client sends it
        // only in initialize, so the production transport keeps a session for it (the SDK's stateless
        // default dropped the name and the write was refused); the current protocol repeats it per request.
        const string project = "author-test-project";
        var ct = TestContext.Current.CancellationToken;
        var card = new BoardCardRecord("author-card", project, 1, "lane", 0, "Author", "", null, "medium", null, [], false, 0, DateTime.UtcNow, DateTime.UtcNow);
        Mock.Get(_app.Services.GetRequiredService<IBoardProjectResolver>())
            .Setup(resolver => resolver.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(project);
        var board = Mock.Get(_app.Services.GetRequiredService<IBoardService>());
        board.Setup(service => service.FindCardAsync(project, "author-card", It.IsAny<CancellationToken>())).ReturnsAsync(card);
        BoardAuthor? written = null;
        bool? syncToJira = null;
        board.Setup(service => service.AddCommentAsync(project, "author-card", It.IsAny<BoardAuthor>(), "Started", It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Callback<string, string, BoardAuthor, string, CancellationToken, bool>((_, _, author, _, _, sync) => { written = author; syncToJira = sync; })
            .ReturnsAsync(new BoardCommentDto("cm_author", new BoardAuthorDto("agent", "Codex", "Codex"), "Started", DateTime.UtcNow));
        await using var client = await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions { Endpoint = _endpoint, TransportMode = HttpTransportMode.StreamableHttp }, SharedClient,
                NullLoggerFactory.Instance, ownsHttpClient: false),
            new McpClientOptions { ClientInfo = new() { Name = "codex-mcp-client", Version = "1.0.0" }, ProtocolVersion = protocolVersion }, cancellationToken: ct);
        Assert.Equal(protocolVersion ?? "2026-07-28", client.NegotiatedProtocolVersion);

        var result = await client.CallToolAsync("add_board_comment", new Dictionary<string, object?> { ["body"] = "Started", ["card"] = "author-card" }, cancellationToken: ct);

        Assert.Contains(" as Codex at ", Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
        Assert.Equal(BoardAuthor.Agent("Codex", "Codex", null), written);
        Assert.True(syncToJira);
        await client.CallToolAsync("add_board_comment", new Dictionary<string, object?>
            { ["body"] = "Started", ["card"] = "author-card", ["syncToJira"] = false }, cancellationToken: ct);
        Assert.False(syncToJira);
        await client.CallToolAsync("add_board_comment", new Dictionary<string, object?>
            { ["body"] = "Started", ["card"] = "author-card", ["syncToRemote"] = true }, cancellationToken: ct);
        Assert.True(syncToJira);
        var reply = await client.CallToolAsync("add_board_comment", new Dictionary<string, object?>
            { ["body"] = "Started", ["card"] = "author-card", ["syncToRemote"] = false, ["syncToJira"] = true }, cancellationToken: ct);
        Assert.False(syncToJira);
        Assert.EndsWith("Not sent to Jira or Azure DevOps.", Assert.Single(reply.Content.OfType<TextContentBlock>()).Text);
    }

    [Fact]
    public async Task AttachBoardSession_RejectsUnknownDesktopCard()
    {
        await using var client = await ConnectAsync(TestContext.Current.CancellationToken);
        var schema = Assert.Single(await client.GetAvailableToolsAsync(TestContext.Current.CancellationToken),
            tool => tool.Name == "attach_board_session").JsonSchema;
        Assert.Equal("boolean", schema.GetProperty("properties").GetProperty("work").GetProperty("type").GetString());
        Assert.DoesNotContain(schema.GetProperty("required").EnumerateArray(), field => field.GetString() == "work");
        var result = await client.CallToolAsync("attach_board_session", new Dictionary<string, object?> { ["card"] = "VB-2" }, TestContext.Current.CancellationToken);
        Assert.Contains("FAIL: card not found", result.Text);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("2025-11-25", false)]
    public async Task DesktopAttachmentAndCompletionTrackTheActualHttpClient(string? protocolVersion, bool aggregate)
    {
        const string project = "desktop-test-project";
        const string cardId = "desktop-card";
        var ct = TestContext.Current.CancellationToken;
        var card = new BoardCardRecord(cardId, project, 1, "lane", 0, "Desktop", "", null, "medium", null, [], false, 0, DateTime.UtcNow, DateTime.UtcNow);
        Mock.Get(_app.Services.GetRequiredService<IBoardProjectResolver>())
            .Setup(resolver => resolver.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(project);
        var board = Mock.Get(_app.Services.GetRequiredService<IBoardService>());
        board.Setup(service => service.FindCardAsync(project, cardId, It.IsAny<CancellationToken>())).ReturnsAsync(card);
        board.Setup(service => service.AddCommentAsync(project, cardId, It.IsAny<BoardAuthor>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), false))
            .ReturnsAsync(new BoardCommentDto("desktop-comment", new BoardAuthorDto("agent", "Codex", "Codex"), "Done", DateTime.UtcNow));
        var store = Mock.Get(_app.Services.GetRequiredService<IBoardStore>());
        var startedIds = new List<string>();
        store.Setup(s => s.StartDesktopActivityAsync(project, cardId, It.IsAny<string>(), "Codex", It.IsAny<DateTime>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .Callback<string, string, string, string, DateTime, CancellationToken, string?>((_, _, id, _, _, _, _) => startedIds.Add(id)).ReturnsAsync(true);
        await using var client = await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions { Endpoint = _endpoint, TransportMode = HttpTransportMode.StreamableHttp },
                SharedClient, NullLoggerFactory.Instance, ownsHttpClient: false),
            new McpClientOptions { ClientInfo = new() { Name = "codex-mcp-client", Version = "1" }, ProtocolVersion = protocolVersion }, cancellationToken: ct);

        var attached = await client.CallToolAsync("attach_board_session", new Dictionary<string, object?> { ["card"] = cardId }, cancellationToken: ct);
        Assert.Contains("Linked desktop activity", Assert.Single(attached.Content.OfType<TextContentBlock>()).Text);
        await client.CallToolAsync("add_board_comment", new Dictionary<string, object?>
            { ["card"] = cardId, ["body"] = "Working", ["syncToJira"] = false }, cancellationToken: ct);
        Assert.Equal(2, startedIds.Count);
        Assert.Equal(startedIds[0], startedIds[1]);
        Assert.DoesNotContain("codex", startedIds[0], StringComparison.OrdinalIgnoreCase);
        // Two instances use the same app name. Stateful clients must own separate marks;
        // stateless clients deliberately share one recent-activity aggregate.
        await using var secondClient = await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions { Endpoint = _endpoint, TransportMode = HttpTransportMode.StreamableHttp },
                SharedClient, NullLoggerFactory.Instance, ownsHttpClient: false),
            new McpClientOptions { ClientInfo = new() { Name = "codex-mcp-client", Version = "1" }, ProtocolVersion = protocolVersion }, cancellationToken: ct);
        await secondClient.CallToolAsync("attach_board_session", new Dictionary<string, object?> { ["card"] = cardId }, cancellationToken: ct);
        Assert.Equal(3, startedIds.Count);
        Assert.Equal(aggregate, startedIds[0] == startedIds[2]);
        var completed = await client.CallToolAsync("complete_board_agent", new Dictionary<string, object?>
            { ["card"] = cardId, ["summary"] = "Implemented and tested" }, cancellationToken: ct);
        Assert.Contains(aggregate ? "expires after 90 seconds" : "activity ended", Assert.Single(completed.Content.OfType<TextContentBlock>()).Text);
        store.Verify(s => s.EndDesktopActivityAsync(startedIds[0], cardId, It.IsAny<CancellationToken>()), aggregate ? Times.Never() : Times.Once());
        store.Verify(s => s.EndDesktopActivityAsync(startedIds[2], cardId, It.IsAny<CancellationToken>()), Times.Never());
        board.Verify(s => s.AttachSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CompleteBoardAgent_RejectsUnknownDesktopCard()
    {
        await using var client = await ConnectAsync(TestContext.Current.CancellationToken);
        var result = await client.CallToolAsync("complete_board_agent", new Dictionary<string, object?>
            { ["summary"] = "Reviewed", ["card"] = "VB-2" }, TestContext.Current.CancellationToken);
        Assert.Contains("FAIL: card not found", result.Text);
    }

    [Fact]
    public async Task CallTool_MissingRequiredArgument_ReportsToolError()
    {
        // Regression: the Explorer used to send {} and report "Call succeeded" because IsError was
        // ignored. A missing required parameter must now surface as a tool error (IsError=true).
        // search_history's `query` is required, so an empty argument map trips schema validation.
        await using var client = await ConnectAsync(TestContext.Current.CancellationToken);
        var result = await client.CallToolAsync("search_history", new Dictionary<string, object?>(), TestContext.Current.CancellationToken);
        Assert.True(result.IsError);
        Assert.NotEmpty(result.Text);
    }

    [Fact]
    public async Task ConnectingAndListingToolsRecordsNoUsage()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var client = await ConnectAsync(ct))
            Assert.NotEmpty(await client.GetAvailableToolsAsync(ct));
        await _app.Services.GetRequiredService<McpUsageRecorder>().StopAsync(ct);
        Mock.Get(_app.Services.GetRequiredService<IMcpUsageStore>()).VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2025-11-25")]
    public async Task UsageCountsOnlyMatchedCallsAndNeverAttributesHttpToATerminal(string? protocolVersion)
    {
        var ct = TestContext.Current.CancellationToken;
        List<McpInvocation> calls = [];
        Mock.Get(_app.Services.GetRequiredService<IMcpUsageStore>())
            .Setup(s => s.Append(It.IsAny<IReadOnlyList<McpInvocation>>()))
            .Callback<IReadOnlyList<McpInvocation>>(calls.AddRange);
        await using var client = await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions { Endpoint = _endpoint, TransportMode = HttpTransportMode.StreamableHttp },
                SharedClient, NullLoggerFactory.Instance, ownsHttpClient: false),
            new McpClientOptions { ClientInfo = new() { Name = "codex-mcp-client", Version = "1" }, ProtocolVersion = protocolVersion },
            cancellationToken: ct);
        await client.ListToolsAsync(cancellationToken: ct);
        await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(async () =>
            await client.CallToolAsync("unknown_private_tool", cancellationToken: ct));
        var success = await client.CallToolAsync("search_history",
            new Dictionary<string, object?> { ["query"] = "private query" }, cancellationToken: ct);
        Assert.NotEqual(true, success.IsError);
        var error = await client.CallToolAsync("search_history", cancellationToken: ct);
        Assert.True(error.IsError);
        var missingFile = await client.CallToolAsync("read_board_attachment",
            new Dictionary<string, object?> { ["attachmentId"] = "missing" }, cancellationToken: ct);
        Assert.True(missingFile.IsError);
        await _app.Services.GetRequiredService<McpUsageRecorder>().StopAsync(ct);
        // Binding a missing required argument throws inside the filter. The SDK converts
        // it to IsError afterwards. A matched tool returning IsError is a distinct outcome.
        Assert.Equal(["success", "exception", "tool_error"], calls.Select(x => x.Outcome));
        Assert.Equal(["search_history", "search_history", "read_board_attachment"], calls.Select(x => x.ToolName));
        Assert.All(calls, call =>
        {
            Assert.Equal(("http", "Codex", "Codex"), (call.Transport, call.Cli, call.AgentName));
            Assert.Null(call.SessionId);
            Assert.Equal(DateTimeKind.Utc, call.StartedUtc.Kind);
            Assert.True(call.DurationMs >= 0);
            Assert.DoesNotContain("private", call.ToString());
            Assert.DoesNotContain("sess-abc", call.ToString());
        });
    }

    [Fact]
    public async Task BlockedAndFailingUsageWriterCannotDelayOrChangeAnMcpResult()
    {
        var ct = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim(false);
        var stored = new TaskCompletionSource<McpInvocation>(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock.Get(_app.Services.GetRequiredService<IMcpUsageStore>())
            .Setup(s => s.Append(It.IsAny<IReadOnlyList<McpInvocation>>()))
            .Callback<IReadOnlyList<McpInvocation>>(batch =>
            {
                if (entered.TrySetResult())
                {
                    unblock.Wait(TimeSpan.FromSeconds(20), ct);
                    throw new IOException("unavailable");
                }
                stored.TrySetResult(batch[0]);
            });
        await using var client = await ConnectAsync(ct);
        try
        {
            var first = client.CallToolAsync("search_history", new() { ["query"] = "first" }, ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False((await first.WaitAsync(TimeSpan.FromSeconds(5), ct)).IsError);
            var second = await client.CallToolAsync("search_history", new() { ["query"] = "second" }, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Contains("sess-abc", second.Text);
        }
        finally { unblock.Set(); }
        Assert.Equal("success", (await stored.Task.WaitAsync(TimeSpan.FromSeconds(5), ct)).Outcome);
    }

    [Fact]
    public async Task InternalToolTimeoutIsRecordedAsAnExceptionWithoutTheMessage()
    {
        var ct = TestContext.Current.CancellationToken;
        List<McpInvocation> calls = [];
        Mock.Get(_app.Services.GetRequiredService<IMcpUsageStore>())
            .Setup(s => s.Append(It.IsAny<IReadOnlyList<McpInvocation>>()))
            .Callback<IReadOnlyList<McpInvocation>>(calls.AddRange);
        await using var client = await ConnectAsync(ct);
        var result = await client.CallToolAsync("search_history", new() { ["query"] = "timeout-fixture" }, ct);
        Assert.True(result.IsError);
        await _app.Services.GetRequiredService<McpUsageRecorder>().StopAsync(ct);
        var call = Assert.Single(calls);
        Assert.Equal("exception", call.Outcome);
        Assert.DoesNotContain("private", call.ToString());
    }

    [Fact]
    public async Task CancellingAnInFlightClientRequestRecordsOneCancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<McpInvocation> calls = [];
        Mock.Get(_app.Services.GetRequiredService<IAgentSessionStore>())
            .Setup(s => s.GetOpenAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken requestToken) =>
            {
                started.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(15), requestToken);
                return Array.Empty<AgentSessionCandidate>();
            });
        Mock.Get(_app.Services.GetRequiredService<IMcpUsageStore>())
            .Setup(s => s.Append(It.IsAny<IReadOnlyList<McpInvocation>>()))
            .Callback<IReadOnlyList<McpInvocation>>(batch =>
            {
                calls.AddRange(batch);
                recorded.TrySetResult();
            });

        await using var client = await ConnectAsync(ct);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = client.CallToolAsync("list_active_agents", new(), request.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await request.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), ct));
        // The client can stop waiting before the server observes its cancellation.
        await recorded.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await _app.Services.GetRequiredService<McpUsageRecorder>().StopAsync(ct);
        var call = Assert.Single(calls);
        Assert.Equal(("list_active_agents", "cancelled"), (call.ToolName, call.Outcome));
    }

    [Theory]
    [InlineData("python_http_smoke")]
    [InlineData("python_script_signing_help")]
    public async Task CallPythonTool_IsUnavailable(string toolName)
    {
        await using var client = await ConnectAsync(TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(() => client.CallToolAsync(
            toolName, new Dictionary<string, object?>(), TestContext.Current.CancellationToken));
        Assert.Contains("Unknown tool", error.Message);
    }

    [Fact]
    public async Task CallSearchHistory_ReturnsFusedHits()
    {
        await using var client = await ConnectAsync(TestContext.Current.CancellationToken);
        var result = await client.CallToolAsync("search_history", new Dictionary<string, object?> { ["query"] = "websocket timeout" }, TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        // The fake returns one fused hit; the tool should surface its session id, agent, and preview.
        Assert.Contains("sess-abc", result.Text);
        Assert.Contains("claude", result.Text);
        Assert.Contains("websocket reconnect", result.Text);
    }

    [Fact]
    public async Task CallSearchHistory_EmptyQueryFails()
    {
        await using var client = await ConnectAsync(TestContext.Current.CancellationToken);
        var result = await client.CallToolAsync("search_history", new Dictionary<string, object?> { ["query"] = "   " }, TestContext.Current.CancellationToken);
        // Empty query is a graceful "FAIL" verdict, not a tool error.
        Assert.False(result.IsError);
        Assert.StartsWith("FAIL", result.Text);
    }

    /// <summary>Deterministic stand-in for the BGE/sqlite-vec unified search.</summary>
    private sealed class FakeUnifiedSearchService : IUnifiedSearchService
    {
        public UnifiedSearchResponse Search(string query, int topK, float[]? queryEmbedding = null)
        {
            if (query == "timeout-fixture") throw new TaskCanceledException("private timeout details", new TimeoutException());
            var hit = new BertSearchHitResponse(
                DocumentId: "doc-1",
                SessionId: "sess-abc",
                UserInputId: 1,
                Sequence: 3,
                TimestampUTC: new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc),
                Cli: "claude",
                EnvironmentName: null,
                WorkingDirectory: "/repo",
                GitCommitHash: null,
                UserTextPreview: "how did we fix the websocket reconnect timeout",
                FileChangeCount: 0,
                Score: 0.42,
                Kind: "input",
                ChunkIndex: null);

            var perMessage = new UnifiedSearchHitGroup("per-message-semantic", "Per-Message Semantic", "", 1, 1, new() { hit });
            var fused = new UnifiedSearchHitGroup("fused", "Fused (RRF)", "", 0, 1, new() { hit });
            return new UnifiedSearchResponse(query, topK, 5, new() { perMessage, fused });
        }
    }

}
