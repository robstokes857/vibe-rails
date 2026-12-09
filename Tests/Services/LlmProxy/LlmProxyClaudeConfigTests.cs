using Moq;
using VibeRails.Interfaces;
using VibeRails.Services;
using TokenSaver;
using VibeRails.Services.LlmClis;
using VibeRails.Services.LlmProxy;
using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Services.LlmProxy;

/// <summary>
/// Pins the Claude Code side of the local LLM proxy. Claude routes its Anthropic API traffic
/// through us via ANTHROPIC_BASE_URL (proxy endpoint) + ANTHROPIC_CUSTOM_HEADERS (the session/tab
/// tokens the proxy validates). Two invariants matter most:
///  - the base URL must NOT include "/v1" — Claude Code appends "/v1/messages" itself, so a base
///    ending in "/v1" would double it to "/v1/v1/messages";
///  - the custom-headers value is newline-separated "Name: Value" pairs with the exact header
///    names the proxy auth-gate checks.
/// See VibeRails/Routes/LlmAnthropicProxyRoutes.cs and TokenSaver/README.md.
/// </summary>
// Shares the process-global VIBERAILS_TEST_FAKE_CLI env var with CommandServiceTests; the shared
// collection serializes the two classes so their ctor/Dispose set+restore of the flag can't race.
[Collection("ProcessEnvIsolation")]
public class LlmProxyClaudeConfigTests : IDisposable
{
    [Fact]
    public void CorporateHeadersArePreservedWhileInheritedLocalCredentialsAreReplaced()
    {
        var headers = LlmProxyClaudeConfig.BuildCustomHeaders("new-session", "new-tab", "new-terminal",
            "Authorization: Bearer corporate-token\r\nX-Gateway-Project: team\r\nviberails_session: old-session\nVIBERAILS_TAB: old-tab\nviberails_terminal_session: old-terminal");
        Assert.Contains("Authorization: Bearer corporate-token\n", headers);
        Assert.Contains("X-Gateway-Project: team\n", headers);
        Assert.Contains("viberails_session: new-session", headers);
        Assert.Contains("viberails_tab: new-tab", headers);
        Assert.DoesNotContain("old-", headers);
    }

    private readonly string? _originalFakeCliFlag;

    public LlmProxyClaudeConfigTests()
    {
        // Isolate from any caller-set fake-CLI override that would short-circuit PrepareSession
        // before the LLM-specific env injection runs.
        _originalFakeCliFlag = Environment.GetEnvironmentVariable("VIBERAILS_TEST_FAKE_CLI");
        Environment.SetEnvironmentVariable("VIBERAILS_TEST_FAKE_CLI", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("VIBERAILS_TEST_FAKE_CLI", _originalFakeCliFlag);
    }

    [Theory]
    [InlineData("http://127.0.0.1:4321", "http://127.0.0.1:4321/llm/anthropic")]
    [InlineData("http://127.0.0.1:4321/", "http://127.0.0.1:4321/llm/anthropic")]
    [InlineData("http://127.0.0.1:4321///", "http://127.0.0.1:4321/llm/anthropic")]
    [InlineData("", "http://127.0.0.1:0/llm/anthropic")]
    [InlineData("   ", "http://127.0.0.1:0/llm/anthropic")]
    public void BuildAnthropicBaseUrl_NormalizesAndAppendsProxyPath(string apiBaseUrl, string expected)
    {
        Assert.Equal(expected, LlmProxyClaudeConfig.BuildAnthropicBaseUrl(apiBaseUrl));
    }

    [Fact]
    public void BuildAnthropicBaseUrl_DoesNotIncludeV1()
    {
        // Claude Code appends "/v1/messages" to the base URL. If the base already ended in "/v1",
        // requests would hit "/v1/v1/messages" and 404. Guard the invariant explicitly.
        var baseUrl = LlmProxyClaudeConfig.BuildAnthropicBaseUrl("http://127.0.0.1:4321");

        Assert.EndsWith("/llm/anthropic", baseUrl);
        Assert.DoesNotContain("/v1", baseUrl);
    }

    [Fact]
    public void BuildCustomHeaders_IsNewlineSeparatedNameValuePairs()
    {
        var headers = LlmProxyClaudeConfig.BuildCustomHeaders("session-abc", "tab-xyz");

        Assert.Equal("viberails_session: session-abc\nviberails_tab: tab-xyz", headers);
    }

    [Fact]
    public void BuildCustomHeaders_AppendsTerminalSessionLineWhenProvided()
    {
        var headers = LlmProxyClaudeConfig.BuildCustomHeaders(
            "session-abc", "tab-xyz", " 0f8c2a11-5c82-4f6e-9d1a-3b7e8f2c4a55 ");

        Assert.Equal(
            "viberails_session: session-abc\nviberails_tab: tab-xyz\n"
            + "viberails_terminal_session: 0f8c2a11-5c82-4f6e-9d1a-3b7e8f2c4a55",
            headers);
    }

    [Fact]
    public void BuildCustomHeaders_OmitsTerminalSessionLineWhenUnknown()
    {
        // Session-less launches (and older call sites) must produce the exact two-line value the
        // proxy has always accepted — no trailing newline, no empty header.
        var headers = LlmProxyClaudeConfig.BuildCustomHeaders("session-abc", "tab-xyz", null);

        Assert.Equal("viberails_session: session-abc\nviberails_tab: tab-xyz", headers);
    }

    [Fact]
    public void BuildCustomHeaders_UsesTheHeaderNamesTheProxyValidates()
    {
        // The proxy auth-gate (LlmAnthropicProxyRoutes.IsProxyHeaderAuthenticated) reads these
        // exact header names, shared with the Codex path. Keep them in lockstep.
        Assert.Equal(LlmProxyCodexConfig.SessionHeaderName, LlmProxyClaudeConfig.SessionHeaderName);
        Assert.Equal(LlmProxyCodexConfig.TabHeaderName, LlmProxyClaudeConfig.TabHeaderName);

        var headers = LlmProxyClaudeConfig.BuildCustomHeaders("s", "t");
        Assert.Contains($"{LlmProxyClaudeConfig.SessionHeaderName}: s", headers);
        Assert.Contains($"{LlmProxyClaudeConfig.TabHeaderName}: t", headers);
    }

    [Fact]
    public void BuildClaudeProxyEnvironment_SetsBaseUrlAndCustomHeaders()
    {
        var env = LlmProxyClaudeConfig.BuildClaudeProxyEnvironment(
            "http://127.0.0.1:4321", "session-abc", "tab-xyz");

        Assert.Equal("http://127.0.0.1:4321/llm/anthropic", env[LlmProxyClaudeConfig.BaseUrlVariable]);
        Assert.Equal("viberails_session: session-abc\nviberails_tab: tab-xyz", env[LlmProxyClaudeConfig.CustomHeadersVariable]);
    }

    [Fact]
    public void BuildClaudeProxyEnvironment_OptsBackIntoToolSearch()
    {
        // A custom ANTHROPIC_BASE_URL makes Claude Code disable MCP tool search and send every MCP
        // tool schema up front (~40k tokens per session, measured 2026-09-27). The proxy copies
        // tool_reference blocks through verbatim, so the documented ENABLE_TOOL_SEARCH=true opt-in
        // must ride alongside the base URL — never one without the other.
        var env = LlmProxyClaudeConfig.BuildClaudeProxyEnvironment(
            "http://127.0.0.1:4321", "session-abc", "tab-xyz");

        Assert.Equal("ENABLE_TOOL_SEARCH", LlmProxyClaudeConfig.ToolSearchVariable);
        Assert.Equal("true", env[LlmProxyClaudeConfig.ToolSearchVariable]);
        Assert.Equal(3, env.Count);
    }

    [Fact]
    public void BuildClaudeProxyEnvironment_LeavesToolSearchToClaudeWhenTheRouteMayRejectIt()
    {
        // A gateway that translates for Bedrock or similar may reject tool_reference blocks.
        var env = LlmProxyClaudeConfig.BuildClaudeProxyEnvironment(
            "http://127.0.0.1:4321", "session-abc", "tab-xyz", toolSearch: false);

        Assert.False(env.ContainsKey(LlmProxyClaudeConfig.ToolSearchVariable));
        Assert.Equal("http://127.0.0.1:4321/llm/anthropic", env[LlmProxyClaudeConfig.BaseUrlVariable]);
    }

    [Theory]
    // No gateway: the provider default, which accepts tool_reference.
    [InlineData("", false, true)]
    [InlineData("  ", false, true)]
    // The first-party API named explicitly, as Settings' "Anthropic API key" choice saves it.
    [InlineData("https://api.anthropic.com", false, true)]
    [InlineData("https://API.Anthropic.com/v1", false, true)]
    [InlineData("https://api.anthropic.com:443/v1", false, true)]
    // Anything else needs the user's opt-in.
    [InlineData("https://gateway.example/v1", false, false)]
    [InlineData("https://gateway.example/v1", true, true)]
    [InlineData("http://api.anthropic.com", false, false)]
    [InlineData("https://api.anthropic.com:8443", false, false)]
    [InlineData("https://api.anthropic.com.gateway.example", false, false)]
    [InlineData("https://gateway.example/api.anthropic.com", false, false)]
    // An unrecoverable inherited destination fails closed at the relay; don't promise tool search.
    [InlineData(LlmProxyUpstream.Unavailable, false, false)]
    public void KeepsToolSearch_OnlyWhereTheRouteIsKnownOrDeclaredToAcceptToolReference(
        string upstream, bool optIn, bool expected)
    {
        Assert.Equal(expected, LlmProxyClaudeConfig.KeepsToolSearch(upstream, optIn));
    }

    [Fact]
    public async Task PrepareSession_Claude_RoutesThroughAnthropicProxy()
    {
        var service = CreateService(claudeLlmProxyEnabled: true);

        var prepared = await service.PrepareSessionAsync(LLM.Claude, envName: null, extraArgs: null);

        Assert.True(
            prepared.Environment.TryGetValue("ANTHROPIC_BASE_URL", out var baseUrl),
            "Expected ANTHROPIC_BASE_URL to point Claude at the local proxy.");
        Assert.Equal("http://127.0.0.1:4321/llm/anthropic", baseUrl);

        Assert.True(
            prepared.Environment.TryGetValue("ANTHROPIC_CUSTOM_HEADERS", out var customHeaders),
            "Expected ANTHROPIC_CUSTOM_HEADERS to carry the proxy session/tab tokens.");
        Assert.Equal("viberails_session: test-session-token\nviberails_tab: test-tab-token", customHeaders);

        Assert.True(
            prepared.Environment.TryGetValue("ENABLE_TOOL_SEARCH", out var toolSearch),
            "Expected ENABLE_TOOL_SEARCH so the custom base URL does not disable MCP tool search.");
        Assert.Equal("true", toolSearch);

        // The launch command itself stays clean — the proxy is env-based, tokens never hit argv.
        Assert.StartsWith("claude", prepared.LaunchCommand);
        Assert.DoesNotContain("ANTHROPIC_BASE_URL", prepared.LaunchCommand);
        Assert.DoesNotContain("test-session-token", prepared.LaunchCommand);
    }

    [Fact]
    public async Task PrepareSession_Claude_DoesNotRouteThroughAnthropicProxyWhenClaudeLlmProxyDisabled()
    {
        var service = CreateService(claudeLlmProxyEnabled: false);

        var prepared = await service.PrepareSessionAsync(LLM.Claude, envName: null, extraArgs: null);

        Assert.False(prepared.Environment.ContainsKey("ANTHROPIC_BASE_URL"));
        Assert.False(prepared.Environment.ContainsKey("ANTHROPIC_CUSTOM_HEADERS"));
        Assert.False(prepared.Environment.ContainsKey("ENABLE_TOOL_SEARCH"));
    }

    [Fact]
    public async Task PrepareSession_Claude_DoesNotRouteThroughAnthropicProxyWhenOnlyCodexLlmProxyEnabled()
    {
        var service = CreateService(codexLlmProxyEnabled: true, claudeLlmProxyEnabled: false);

        var prepared = await service.PrepareSessionAsync(LLM.Claude, envName: null, extraArgs: null);

        Assert.False(prepared.Environment.ContainsKey("ANTHROPIC_BASE_URL"));
        Assert.False(prepared.Environment.ContainsKey("ANTHROPIC_CUSTOM_HEADERS"));
        Assert.False(prepared.Environment.ContainsKey("ENABLE_TOOL_SEARCH"));
    }

    [Theory]
    [InlineData(LLM.Codex)]
    [InlineData(LLM.Antigravity)]
    [InlineData(LLM.Copilot)]
    [InlineData(LLM.OpenCode)]
    [InlineData(LLM.Glm52)]
    [InlineData(LLM.Grok46)]
    [InlineData(LLM.Glm53)]
    [InlineData(LLM.Glm54)]
    [InlineData(LLM.DeepSeekV4Pro)]
    [InlineData(LLM.KimiK3)]
    public async Task PrepareSession_NonClaude_DoesNotSetAnthropicProxyEnv(LLM llm)
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(llm, envName: null, extraArgs: null);

        Assert.False(
            prepared.Environment.ContainsKey("ANTHROPIC_BASE_URL"),
            $"ANTHROPIC_BASE_URL must only be set for LLM.Claude, not {llm}.");
        Assert.False(
            prepared.Environment.ContainsKey("ANTHROPIC_CUSTOM_HEADERS"),
            $"ANTHROPIC_CUSTOM_HEADERS must only be set for LLM.Claude, not {llm}.");
        Assert.False(
            prepared.Environment.ContainsKey("ENABLE_TOOL_SEARCH"),
            $"ENABLE_TOOL_SEARCH rides with the Claude proxy env only, not {llm}.");
    }

    [Fact]
    public async Task PrepareSession_Claude_EmbedsTerminalSessionIdInCustomHeaders()
    {
        var service = CreateService(claudeLlmProxyEnabled: true);

        var prepared = await service.PrepareSessionAsync(
            LLM.Claude, envName: null, extraArgs: null, sessionId: "sess-1234");

        Assert.True(
            prepared.Environment.TryGetValue("ANTHROPIC_CUSTOM_HEADERS", out var customHeaders));
        Assert.EndsWith("viberails_terminal_session: sess-1234", customHeaders);
    }

    [Fact]
    public async Task PrepareSession_Claude_OmitsTerminalSessionHeaderWithoutSession()
    {
        var service = CreateService(claudeLlmProxyEnabled: true);

        var prepared = await service.PrepareSessionAsync(LLM.Claude, envName: null, extraArgs: null);

        Assert.True(
            prepared.Environment.TryGetValue("ANTHROPIC_CUSTOM_HEADERS", out var customHeaders));
        Assert.DoesNotContain("viberails_terminal_session", customHeaders);
    }

    private static CommandService CreateService(bool codexLlmProxyEnabled = false, bool claudeLlmProxyEnabled = false)
    {
        var fileService = CreateFileService();
        var envService = new LlmCliEnvironmentService(
            new ClaudeLlmCliEnvironment(fileService.Object),
            new CodexLlmCliEnvironment(fileService.Object),
            new AntigravityLlmCliEnvironment(fileService.Object),
            new CopilotLlmCliEnvironment(fileService.Object),
            new OpencodeLlmCliEnvironment(fileService.Object),
            new GrokLlmCliEnvironment(fileService.Object),
            fileService.Object);
        var proxyContext = new Mock<ILocalLlmProxyContext>();
        proxyContext.Setup(x => x.ApiBaseUrl).Returns("http://127.0.0.1:4321");
        proxyContext.Setup(x => x.SessionToken).Returns("test-session-token");
        proxyContext.Setup(x => x.TabToken).Returns("test-tab-token");
        var proxySettings = new Mock<ILlmProxySettingsService>();
        proxySettings.Setup(x => x.GetSettings())
            .Returns(new LlmProxySettings(codexLlmProxyEnabled, CodexLlmProxySettings.ModeSubscription, claudeLlmProxyEnabled));
        return new CommandService(
            envService,
            proxyContext.Object,
            proxySettings.Object,
            new LlmProxySessionState(),
            fileService.Object,
            () => new VibeRails.Utils.Settings { CreateVibeStoryTracking = false });
    }

    private static Mock<IFileService> CreateFileService()
    {
        var fileService = new Mock<IFileService>();
        fileService.Setup(x => x.GetUserProfilePath()).Returns(Path.Combine(Path.GetTempPath(), "viberails-grok-tests"));
        fileService.Setup(x => x.FileExists(It.IsAny<string>())).Returns(false);
        fileService.Setup(x => x.DirectoryExists(It.IsAny<string>())).Returns(false);
        fileService
            .Setup(x => x.WriteAllTextAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<FileMode>(),
                It.IsAny<FileShare>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        fileService
            .Setup(x => x.ReadAllTextAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Empty);
        return fileService;
    }
}
