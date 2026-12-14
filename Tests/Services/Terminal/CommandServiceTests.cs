using Moq;
using VibeRails.Interfaces;
using VibeRails.Services;
using TokenSaver;
using VibeRails.Services.LlmClis;
using VibeRails.Services.LlmProxy;
using VibeRails.Services.Terminal;
using VibeRails.Services.Mcp.Tools;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services.Terminal;

/// <summary>
/// Pins the env-var contract for Claude Code's DEC 2026 synchronized output.
/// claude-code 2.1.110+ gates BSU/ESU emission on a hardcoded TERM allowlist
/// our ConPTY child doesn't land on, so CLAUDE_CODE_FORCE_SYNC_OUTPUT=1 is the
/// only reliable way to make it bracket its post-resize redraws. xterm.js v6
/// in the browser then commits one atomic frame per BSU/ESU pair and the
/// resize-reprint flash disappears. See anthropics/claude-code#49584, #55613.
///
/// Also pins the MCP behavior: VibeRails registers its stdio MCP server for every
/// managed agent CLI launch. Codex/OpenCode replace the entry without a removal gap;
/// other CLIs use remove-first repair to restore the current server command.
/// </summary>
// Shares the process-global VIBERAILS_TEST_FAKE_CLI env var with LlmProxyClaudeConfigTests;
// the shared collection serializes the two classes so one can't clear/restore the flag while the
// other is mid-test (which would flake PrepareSession into the echo+sleep fake).
[Collection("ProcessEnvIsolation")]
public partial class CommandServiceTests : IDisposable
{
    private readonly string? _originalFakeCliFlag;
    private readonly string? _originalOpenCodeConfig;
    private readonly string? _originalOpenCodePermission;
    private readonly string? _originalGrokProxyUrl;
    private readonly string? _originalOpenAiBaseUrl;
    private readonly string? _originalAnthropicBaseUrl;
    private readonly string? _originalClaudeUpstream;
    private readonly string? _originalCodexHome;
    private readonly string _originalEnvPath;

    public CommandServiceTests()
    {
        // Isolate from any caller-set fake-CLI override that would short-circuit
        // PrepareSession before the LLM-specific env injection runs.
        _originalFakeCliFlag = Environment.GetEnvironmentVariable("VIBERAILS_TEST_FAKE_CLI");
        _originalOpenCodeConfig = Environment.GetEnvironmentVariable(
            LlmProxyZaiConfig.ConfigContentVariable);
        _originalOpenCodePermission = Environment.GetEnvironmentVariable(BoardMcpOpenCodeAuthorization.PermissionVariable);
        _originalGrokProxyUrl = Environment.GetEnvironmentVariable(
            LlmProxyGrokConfig.ChatProxyBaseUrlVariable);
        Environment.SetEnvironmentVariable("VIBERAILS_TEST_FAKE_CLI", null);
        Environment.SetEnvironmentVariable(LlmProxyZaiConfig.ConfigContentVariable, null);
        Environment.SetEnvironmentVariable(BoardMcpOpenCodeAuthorization.PermissionVariable, null);
        Environment.SetEnvironmentVariable(LlmProxyGrokConfig.ChatProxyBaseUrlVariable, null);
        // A developer's own gateway variables would make routing defer to them.
        _originalOpenAiBaseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
        _originalAnthropicBaseUrl = Environment.GetEnvironmentVariable(LlmProxyClaudeConfig.BaseUrlVariable);
        _originalClaudeUpstream = Environment.GetEnvironmentVariable(LlmProxyUpstream.ClaudeVariable);
        _originalCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        Environment.SetEnvironmentVariable("OPENAI_BASE_URL", null);
        Environment.SetEnvironmentVariable(LlmProxyClaudeConfig.BaseUrlVariable, null);
        Environment.SetEnvironmentVariable(LlmProxyUpstream.ClaudeVariable, null);
        Environment.SetEnvironmentVariable("CODEX_HOME", null);

        // The env-name launch tests resolve GetEnvironmentVariables -> ParserConfigs.GetEnvPath(),
        // a process-global that is empty unless startup set it. Pin it to a temp root here so those
        // tests don't depend on another parallel collection having initialized it first
        // (Path.GetFullPath("") throws otherwise). Same set/restore pattern as
        // LlmCliEnvironmentServiceTests.
        _originalEnvPath = ParserConfigs.GetEnvPath();
        ParserConfigs.SetEnvPath(Path.Combine(Path.GetTempPath(), "viberails-cmdsvc-tests-envs"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("VIBERAILS_TEST_FAKE_CLI", _originalFakeCliFlag);
        Environment.SetEnvironmentVariable(
            LlmProxyZaiConfig.ConfigContentVariable,
            _originalOpenCodeConfig);
        Environment.SetEnvironmentVariable(BoardMcpOpenCodeAuthorization.PermissionVariable, _originalOpenCodePermission);
        Environment.SetEnvironmentVariable(
            LlmProxyGrokConfig.ChatProxyBaseUrlVariable,
            _originalGrokProxyUrl);
        Environment.SetEnvironmentVariable("OPENAI_BASE_URL", _originalOpenAiBaseUrl);
        Environment.SetEnvironmentVariable(LlmProxyClaudeConfig.BaseUrlVariable, _originalAnthropicBaseUrl);
        Environment.SetEnvironmentVariable(LlmProxyUpstream.ClaudeVariable, _originalClaudeUpstream);
        Environment.SetEnvironmentVariable("CODEX_HOME", _originalCodexHome);
        ParserConfigs.SetEnvPath(_originalEnvPath);
    }

    [Fact]
    public async Task PrepareSession_Claude_SetsForceSyncOutputEnvVar()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(LLM.Claude, envName: null, extraArgs: null);

        Assert.True(
            prepared.Environment.TryGetValue("CLAUDE_CODE_FORCE_SYNC_OUTPUT", out var value),
            "Expected CLAUDE_CODE_FORCE_SYNC_OUTPUT to be set for LLM.Claude.");
        Assert.Equal("1", value);
    }

    [Theory]
    [InlineData(LLM.Claude)]
    [InlineData(LLM.Codex)]
    [InlineData(LLM.Copilot)]
    [InlineData(LLM.Antigravity)]
    [InlineData(LLM.OpenCode)]
    [InlineData(LLM.Grok46)]
    public async Task AgentSelfCompletionUsesProcessLocalCredentialsEvenWithoutProxy(LLM llm)
    {
        var prepared = await CreateService().PrepareSessionAsync(llm, null, null);
        Assert.Equal("http://127.0.0.1:4321", prepared.Environment[AgentSessionTool.BaseUrlVariable]);
        Assert.Equal("test-session-token", prepared.Environment[AgentSessionTool.SessionTokenVariable]);
        Assert.Equal("test-tab-token", prepared.Environment[AgentSessionTool.TabTokenVariable]);
        Assert.DoesNotContain("test-session-token", prepared.Command);
        Assert.DoesNotContain("test-tab-token", prepared.Command);
    }

    [Theory]
    [InlineData(LLM.Claude, "claude mcp remove viberails-mcp", "claude mcp add --scope user viberails-mcp -- ")]
    [InlineData(LLM.Antigravity, "agy mcp remove viberails-mcp", "agy mcp add viberails-mcp -- ")]
    [InlineData(LLM.Copilot, "copilot mcp remove viberails-mcp", "copilot mcp add viberails-mcp -- ")]
    public async Task PrepareSession_SupportedClis_AddsVibeRailsMcpSetupCommand(
        LLM llm,
        string expectedRemoveCommand,
        string expectedAddPrefix)
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(llm, envName: null, extraArgs: null);

        Assert.True(prepared.SetupCommands.Count >= 2);
        var remove = prepared.SetupCommands[0];
        Assert.StartsWith(expectedRemoveCommand, remove);
        Assert.EndsWith(ExpectedQuietRedirect(), remove);

        var add = prepared.SetupCommands[1];
        Assert.StartsWith(expectedAddPrefix, add);
        Assert.Contains(" mcp", add);

        Assert.StartsWith(prepared.SetupCommands[0] + "; ", prepared.Command);
        Assert.Contains(expectedAddPrefix, prepared.Command);
        Assert.EndsWith(TypedLaunch(prepared), prepared.Command);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("my-codex", false)]
    [InlineData("my-codex", true)]
    public async Task PrepareSession_Codex_ReplacesMcpWithoutBreakingRunningSessions(string? envName, bool authorizeBoardTools)
    {
        var prepared = await CreateService().PrepareSessionAsync(LLM.Codex, envName, null,
            sessionId: "codex-session", authorizeBoardTools: authorizeBoardTools);

        // A running Codex retains these overrides across config reloads. Removing the server
        // first leaves them without a transport; a single add replaces the old command in place.
        var setup = Assert.Single(prepared.SetupCommands);
        Assert.StartsWith("codex mcp add viberails-mcp -- ", setup);
        Assert.DoesNotContain("codex mcp remove", prepared.Command);
        Assert.Contains("mcp_servers.viberails-mcp.env_vars", prepared.LaunchCommand);
        Assert.StartsWith(setup + "; ", prepared.Command);
        Assert.EndsWith(TypedLaunch(prepared), prepared.Command);
        Assert.Equal(authorizeBoardTools, prepared.Argv!.Any(arg =>
            arg.StartsWith("mcp_servers.viberails-mcp.tools.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task PrepareSession_Codex_SubscriptionModeAddsVibeRailsChatGptProvider()
    {
        var service = CreateService(
            codexLlmProxyEnabled: true,
            codexLlmProxyMode: CodexLlmProxySettings.ModeSubscription);

        var prepared = await service.PrepareSessionAsync(LLM.Codex, envName: null, extraArgs: null);

        Assert.StartsWith("codex ", prepared.LaunchCommand);
        Assert.Contains(LlmProxyCodexConfig.OpenAiProviderName, prepared.LaunchCommand);
        Assert.Contains("http://127.0.0.1:4321/llm/openai/backend-api/codex", prepared.LaunchCommand);
        Assert.Contains("requires_openai_auth=true", prepared.LaunchCommand);
        Assert.Contains($"env_http_headers.{LlmProxyCodexConfig.SessionHeaderName}", prepared.LaunchCommand);
        Assert.Contains($"env_http_headers.{LlmProxyCodexConfig.TabHeaderName}", prepared.LaunchCommand);
        Assert.DoesNotContain("chatgpt_base_url", prepared.LaunchCommand);
        Assert.DoesNotContain("test-session-token", prepared.LaunchCommand);
        Assert.DoesNotContain("test-tab-token", prepared.LaunchCommand);
    }

    [Fact]
    public async Task PrepareSession_Codex_ApiModeAddsVibeRailsOpenAiProxyProvider()
    {
        var service = CreateService(
            codexLlmProxyEnabled: true,
            codexLlmProxyMode: CodexLlmProxySettings.ModeApi);

        var prepared = await service.PrepareSessionAsync(LLM.Codex, envName: null, extraArgs: null);

        Assert.StartsWith("codex ", prepared.LaunchCommand);
        Assert.Contains(LlmProxyCodexConfig.OpenAiProviderName, prepared.LaunchCommand);
        Assert.Contains("http://127.0.0.1:4321/llm/openai/v1", prepared.LaunchCommand);
        Assert.Contains("requires_openai_auth=true", prepared.LaunchCommand);
        Assert.Contains($"env_http_headers.{LlmProxyCodexConfig.SessionHeaderName}", prepared.LaunchCommand);
        Assert.Contains(LocalLlmProxyContext.SessionTokenVariable, prepared.LaunchCommand);
        Assert.Contains($"env_http_headers.{LlmProxyCodexConfig.TabHeaderName}", prepared.LaunchCommand);
        Assert.Contains(LocalLlmProxyContext.TabTokenVariable, prepared.LaunchCommand);
        Assert.DoesNotContain("test-session-token", prepared.LaunchCommand);
        Assert.DoesNotContain("test-tab-token", prepared.LaunchCommand);
        Assert.Equal(
            "test-session-token",
            prepared.Environment[LocalLlmProxyContext.SessionTokenVariable]);
        Assert.Equal(
            "test-tab-token",
            prepared.Environment[LocalLlmProxyContext.TabTokenVariable]);
    }

    [Fact]
    public async Task PrepareSession_Codex_DoesNotAddProxyProviderWhenCodexLlmProxyDisabled()
    {
        var service = CreateService(codexLlmProxyEnabled: false);

        var prepared = await service.PrepareSessionAsync(LLM.Codex, envName: null, extraArgs: null);

        Assert.Equal("codex", prepared.Executable);
        Assert.Equal(new[] { "--config", VibeRailsMcpApproval }, prepared.Argv);
        Assert.DoesNotContain(LlmProxyCodexConfig.OpenAiProviderName, prepared.Command);
        Assert.DoesNotContain("llm/openai", prepared.Command);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrepareSession_Codex_ForwardsSessionIdentityToMcpByName(bool proxyEnabled)
    {
        var service = CreateService(codexLlmProxyEnabled: proxyEnabled);
        const string sessionId = "session-private-to-this-launch";
        var prepared = await service.PrepareSessionAsync(LLM.Codex, null, null, sessionId: sessionId);
        const string forwarding = "mcp_servers.viberails-mcp.env_vars=[\"VIBERAILS_TOOL_CURRENT_SESSION_ID\",\"VIBERAILS_TOOL_CURRENT_TAB_ID\",\"VIBERAILS_TOOL_API_BASE\",\"VIBERAILS_TOOL_SESSION_TOKEN\",\"VIBERAILS_TOOL_TAB_TOKEN\",\"VIBERAILS_AGENT_CONTROL_BASE\",\"VIBERAILS_AGENT_CONTROL_SESSION_TOKEN\",\"VIBERAILS_AGENT_CONTROL_TAB_TOKEN\"]";

        Assert.Contains(forwarding, prepared.Argv!);
        Assert.Contains("mcp_servers.viberails-mcp.env_vars", prepared.LaunchCommand);
        Assert.DoesNotContain(sessionId, prepared.Command);
        Assert.DoesNotContain(prepared.SetupCommands, command => command.Contains("env_vars"));
    }

    [Fact]
    public async Task PrepareSession_Codex_SkipsProxyWhenProviderIsExplicit()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.Codex,
            envName: null,
            extraArgs: ["--config", "model_provider=\"other\""]);

        Assert.DoesNotContain(LlmProxyCodexConfig.OpenAiProviderName, prepared.LaunchCommand);
        Assert.Contains("model_provider", prepared.LaunchCommand);
        Assert.Contains("other", prepared.LaunchCommand);
        Assert.False(prepared.Environment.ContainsKey(LocalLlmProxyContext.SessionTokenVariable));
        Assert.False(prepared.Environment.ContainsKey(LocalLlmProxyContext.TabTokenVariable));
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
    public async Task PrepareSession_NonClaude_DoesNotSetForceSyncOutputEnvVar(LLM llm)
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(llm, envName: null, extraArgs: null);

        Assert.False(
            prepared.Environment.ContainsKey("CLAUDE_CODE_FORCE_SYNC_OUTPUT"),
            $"CLAUDE_CODE_FORCE_SYNC_OUTPUT must only be set for LLM.Claude, not {llm}.");
    }

    [Fact]
    public async Task PrepareSession_Antigravity_UsesAgyExecutable()
    {
        var service = CreateService();

        // Antigravity's binary is `agy`, not the lowercased enum name ("antigravity").
        // The in-app PTY must launch `agy`, or the session fails to start.
        var prepared = await service.PrepareSessionAsync(LLM.Antigravity, envName: null, extraArgs: null);

        Assert.Equal("agy", prepared.Executable);
        Assert.StartsWith("agy ", prepared.LaunchCommand);
        Assert.Equal(new[] { "--settings", AntigravityVibeRailsMcpSettings }, prepared.Argv);
    }

    [Fact]
    public async Task PrepareSession_Antigravity_PassesPromptViaPromptInteractiveFlag()
    {
        var service = CreateService();

        // agy has no positional-prompt form; the initial prompt rides on
        // --prompt-interactive=<text> (mirrors Copilot's --interactive=).
        var prepared = await service.PrepareSessionAsync(
            LLM.Antigravity, envName: null, extraArgs: null, initialPrompt: "hello world");

        Assert.StartsWith("agy ", prepared.LaunchCommand);
        Assert.Contains("--prompt-interactive=", prepared.LaunchCommand);
        Assert.Equal("--prompt-interactive=hello world", prepared.Argv![^1]);
    }

    [Fact]
    public async Task PrepareSession_Opencode_UsesOpencodeExecutable()
    {
        var service = CreateService();

        // OpenCode's binary is `opencode` (== enum name lowercased, so no remap like agy).
        var prepared = await service.PrepareSessionAsync(LLM.OpenCode, envName: null, extraArgs: null);

        Assert.Equal("opencode", prepared.LaunchCommand);
    }

    [Theory]
    [InlineData(LLM.OpenCode)]
    [InlineData(LLM.Glm52)]
    [InlineData(LLM.Glm53)]
    [InlineData(LLM.Glm54)]
    [InlineData(LLM.DeepSeekV4Pro)]
    [InlineData(LLM.KimiK3)]
    public async Task PrepareSession_OpenCodeBackedClis_AddVibeRailsMcpBeforeLaunch(LLM llm)
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(llm, envName: null, extraArgs: null);

        var setup = Assert.Single(prepared.SetupCommands);
        var expectedExecutable = OperatingSystem.IsWindows() ? "opencode.cmd" : "opencode";
        Assert.StartsWith(
            $"{expectedExecutable} mcp add viberails-mcp -- ",
            setup);
        Assert.Contains(" mcp", setup);
        Assert.StartsWith(setup + "; ", prepared.Command);
        Assert.EndsWith(TypedLaunch(prepared), prepared.Command);
    }

    [Fact]
    public async Task PrepareSession_Opencode_PassesPromptViaPromptFlag()
    {
        var service = CreateService();

        // OpenCode's TUI treats a positional arg as the [project] path, not a prompt, so the
        // initial prompt must ride on --prompt (never the default positional branch).
        var prepared = await service.PrepareSessionAsync(
            LLM.OpenCode, envName: null, extraArgs: null, initialPrompt: "hello world");

        Assert.StartsWith("opencode --prompt=", prepared.LaunchCommand);
    }

    [Fact]
    public async Task PrepareSession_Opencode_InjectsZaiProxyConfigAndMarksSessionActive()
    {
        var service = CreateService(openCodeLlmProxyEnabled: true);

        var prepared = await service.PrepareSessionAsync(
            LLM.OpenCode, envName: null, extraArgs: null);

        Assert.True(prepared.OpenCodeProxyActive);
        Assert.Equal(
            "test-session-token",
            prepared.Environment[LocalLlmProxyContext.SessionTokenVariable]);
        Assert.Equal(
            "test-tab-token",
            prepared.Environment[LocalLlmProxyContext.TabTokenVariable]);
        var config = prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable];
        Assert.Contains("http://127.0.0.1:4321/llm/zai/api/paas/v4", config);
        Assert.Contains("http://127.0.0.1:4321/llm/xai/v1", config);
        Assert.Contains("test-session-token", config);
        Assert.Contains("test-tab-token", config);
    }

    [Fact]
    public async Task PrepareSession_Opencode_DoesNotInjectProxyWhenDisabled()
    {
        var service = CreateService(openCodeLlmProxyEnabled: false);

        var prepared = await service.PrepareSessionAsync(
            LLM.OpenCode, envName: null, extraArgs: null);

        Assert.False(prepared.OpenCodeProxyActive);
        Assert.False(prepared.Environment.ContainsKey(LlmProxyZaiConfig.ConfigContentVariable));
    }

    [Fact]
    public async Task PrepareSession_Opencode_PreservesInheritedConfigContent()
    {
        const string inherited = "{\"plugin\":[\"caller-plugin\"]}";
        Environment.SetEnvironmentVariable(LlmProxyZaiConfig.ConfigContentVariable, inherited);
        var service = CreateService(openCodeLlmProxyEnabled: true);

        var prepared = await service.PrepareSessionAsync(
            LLM.OpenCode, envName: null, extraArgs: null);

        Assert.False(prepared.OpenCodeProxyActive);
        Assert.False(prepared.Environment.ContainsKey(LlmProxyZaiConfig.ConfigContentVariable));
        Assert.Equal(
            inherited,
            Environment.GetEnvironmentVariable(LlmProxyZaiConfig.ConfigContentVariable));
    }

    [Fact]
    public async Task PrepareSession_Glm52_UsesOpencodeExecutableWithPinnedModel()
    {
        var service = CreateService();

        // GLM 5.2 is a pseudo-CLI backed by OpenCode. The binary is `opencode` (not `glm52`).
        // OpenCode v2 has no TUI --model flag, so the pin rides OPENCODE_CONFIG_CONTENT, and the
        // launch gets its own private server (--standalone) so that content is the config the
        // session actually resolves instead of whatever a shared background service kept.
        var prepared = await service.PrepareSessionAsync(LLM.Glm52, envName: null, extraArgs: null);

        Assert.Equal("opencode --standalone", prepared.LaunchCommand);
        Assert.Contains(
            "\"model\":\"zai/glm-5.2\"",
            prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable]);
    }

    [Fact]
    public async Task PrepareSession_Glm52_PassesPromptViaPromptFlag()
    {
        var service = CreateService();

        // GLM 5.2 shares OpenCode's --prompt=<text> convention (a positional arg is the
        // project path in OpenCode's TUI, not a prompt).
        var prepared = await service.PrepareSessionAsync(
            LLM.Glm52, envName: null, extraArgs: null, initialPrompt: "hello world");

        Assert.StartsWith("opencode --standalone --prompt=", prepared.LaunchCommand);
    }

    [Fact]
    public async Task PrepareSession_Glm52_InjectsZaiProxyConfig()
    {
        // GLM 5.2 IS the zai provider model, so the Z.AI proxy applies (same as plain OpenCode).
        var service = CreateService(openCodeLlmProxyEnabled: true);

        var prepared = await service.PrepareSessionAsync(LLM.Glm52, envName: null, extraArgs: null);

        Assert.True(prepared.OpenCodeProxyActive);
        Assert.Equal(
            "test-session-token",
            prepared.Environment[LocalLlmProxyContext.SessionTokenVariable]);
        Assert.Equal(
            "test-tab-token",
            prepared.Environment[LocalLlmProxyContext.TabTokenVariable]);
        // The proxy payload and the model pin share one OPENCODE_CONFIG_CONTENT document.
        var config = prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable];
        Assert.Contains("http://127.0.0.1:4321/llm/zai/api/paas/v4", config);
        Assert.Contains("\"model\":\"zai/glm-5.2\"", config);
    }

    [Fact]
    public async Task PrepareSession_Glm52_DoesNotInjectModelWhenEnvIsSet()
    {
        var service = CreateService();

        // For custom env launches, the model is already in CustomArgs (built by the env
        // settings form). CommandService must NOT inject the pin again — and since the v2 CLI
        // rejects a TUI --model flag outright, the caller's flag is lifted out of argv into the
        // inline config instead of being passed through or duplicated. The env's CustomArgs
        // arrive as extraArgs.
        var prepared = await service.PrepareSessionAsync(
            LLM.Glm52,
            envName: "my-glm-env",
            extraArgs: ["--model=zai/glm-5.2", "--auto"]);

        Assert.Equal("opencode --standalone --auto", prepared.LaunchCommand);
        Assert.DoesNotContain("--model", prepared.LaunchCommand);
        Assert.Contains(
            "\"model\":\"zai/glm-5.2\"",
            prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable]);
    }

    [Fact]
    public async Task PrepareSession_Glm52_SetsXdgConfigHomeForEnvIsolation()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.Glm52, envName: "my-glm-env", extraArgs: null);

        Assert.True(
            prepared.Environment.ContainsKey("XDG_CONFIG_HOME"),
            "GLM 5.2 must share OpenCode's XDG_CONFIG_HOME env isolation.");
    }

    [Fact]
    public async Task PrepareSession_Grok46_UsesGrokExecutableWithPinnedModel()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(LLM.Grok46, envName: null, extraArgs: null);

        Assert.Equal("grok", prepared.LaunchCommand);
        Assert.Equal("grok", prepared.Executable);
    }

    [Fact]
    public async Task PrepareSession_Grok46_PassesPromptAsTrailingPositional()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.Grok46, envName: null, extraArgs: null, initialPrompt: "hello world");

        Assert.DoesNotContain("--prompt=", prepared.LaunchCommand);
        Assert.DoesNotContain(" -p ", prepared.LaunchCommand);
        Assert.StartsWith("grok ", prepared.LaunchCommand);
        Assert.DoesNotContain("--model", prepared.LaunchCommand);
        Assert.Contains("hello world", prepared.LaunchCommand);
        Assert.Equal("hello world", prepared.Argv?[^1]);
    }

    [Fact]
    public async Task PrepareSession_Grok46_AddsVibeRailsMcpBeforeLaunch()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(LLM.Grok46, envName: null, extraArgs: null);

        Assert.Equal(2, prepared.SetupCommands.Count);
        Assert.Contains("grok mcp remove viberails-mcp", prepared.SetupCommands[0]);
        Assert.StartsWith("grok mcp add --scope user viberails-mcp -- ", prepared.SetupCommands[1]);
    }

    [Fact]
    public async Task PrepareSession_Grok46_InjectsXaiProxyEnvAndMergesHeaders()
    {
        var service = CreateService(grokLlmProxyEnabled: true);

        var prepared = await service.PrepareSessionAsync(LLM.Grok46, envName: null, extraArgs: null);

        Assert.True(prepared.OpenCodeProxyActive);
        Assert.False(prepared.Environment.ContainsKey(LlmProxyZaiConfig.ConfigContentVariable));
        Assert.Equal(
            "http://127.0.0.1:4321/llm/cli-chat/v1",
            prepared.Environment[LlmProxyGrokConfig.ChatProxyBaseUrlVariable]);
        Assert.False(prepared.Environment.ContainsKey(LlmProxyGrokConfig.ModelsBaseUrlVariable));
        Assert.Equal(
            "test-session-token",
            prepared.Environment[LocalLlmProxyContext.SessionTokenVariable]);
        Assert.Equal(
            "test-tab-token",
            prepared.Environment[LocalLlmProxyContext.TabTokenVariable]);
        Assert.DoesNotContain("test-session-token", prepared.LaunchCommand);
        Assert.DoesNotContain("GROK_HOME", prepared.Environment.Keys);
    }

    [Fact]
    public async Task PrepareSession_Grok46_ApiModeAlsoSetsModelsBaseUrl()
    {
        var service = CreateService(
            grokLlmProxyEnabled: true,
            grokLlmProxyMode: CodexLlmProxySettings.ModeApi);

        var prepared = await service.PrepareSessionAsync(LLM.Grok46, envName: null, extraArgs: null);

        Assert.Equal(
            "http://127.0.0.1:4321/llm/cli-chat/v1",
            prepared.Environment[LlmProxyGrokConfig.ChatProxyBaseUrlVariable]);
        Assert.Equal(
            "http://127.0.0.1:4321/llm/cli-chat/v1",
            prepared.Environment[LlmProxyGrokConfig.ModelsBaseUrlVariable]);
    }

    [Fact]
    public async Task PrepareSession_Grok46_DoesNotInjectModelWhenEnvIsSet()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.Grok46,
            envName: "my-grok-env",
            extraArgs: ["-m=grok-4.6", "--yolo"]);

        Assert.Equal("grok -m=grok-4.6 --yolo", prepared.LaunchCommand);
        Assert.Equal(
            1,
            prepared.LaunchCommand.Split(' ').Count(tok => tok.StartsWith("-m") || tok.StartsWith("--model")));
    }

    [Fact]
    public async Task PrepareSession_Grok46_KeepsACallerSelectedModel()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.Grok46,
            envName: null,
            extraArgs: ["--model", "grok-4.7"]);

        Assert.Equal("grok --model grok-4.7", prepared.LaunchCommand);
    }

    [Fact]
    public async Task PrepareSession_Grok46_DoesNotSetGrokHomeOrXdgConfigHome()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.Grok46, envName: "my-grok-env", extraArgs: null);

        Assert.False(prepared.Environment.ContainsKey("XDG_CONFIG_HOME"));
        Assert.False(prepared.Environment.ContainsKey("GROK_HOME"));
    }

    [Fact]
    public async Task PrepareSession_Grok46_SkipsProxyWhenChatProxyUrlAlreadySet()
    {
        Environment.SetEnvironmentVariable(LlmProxyGrokConfig.ChatProxyBaseUrlVariable, "http://example.test/v1");
        try
        {
            var service = CreateService(grokLlmProxyEnabled: true);

            var prepared = await service.PrepareSessionAsync(LLM.Grok46, envName: null, extraArgs: null);

            Assert.False(prepared.OpenCodeProxyActive);
            Assert.False(prepared.Environment.ContainsKey(LlmProxyGrokConfig.ChatProxyBaseUrlVariable));
        }
        finally
        {
            Environment.SetEnvironmentVariable(LlmProxyGrokConfig.ChatProxyBaseUrlVariable, null);
        }
    }

    [Fact]
    public async Task PrepareSession_Glm53_UsesOpencodeExecutableWithPinnedModel()
    {
        var service = CreateService();

        // GLM 5.3 is a pseudo-CLI backed by OpenCode. The binary is `opencode` (not `glm53`),
        // and the pin is zai-coding-plan/glm-5.3 — GLM 5.3 ships under the zai-coding-plan
        // provider in the live OpenCode catalog, not plain zai. OpenCode v2 has no TUI --model
        // flag, so the pin rides OPENCODE_CONFIG_CONTENT behind a --standalone private server.
        var prepared = await service.PrepareSessionAsync(LLM.Glm53, envName: null, extraArgs: null);

        Assert.Equal("opencode --standalone", prepared.LaunchCommand);
        Assert.Contains(
            "\"model\":\"zai-coding-plan/glm-5.3\"",
            prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable]);
    }

    [Fact]
    public async Task PrepareSession_Glm53_PassesPromptViaPromptFlag()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.Glm53, envName: null, extraArgs: null, initialPrompt: "hello world");

        Assert.StartsWith("opencode --standalone --prompt=", prepared.LaunchCommand);
    }

    [Fact]
    public async Task PrepareSession_Glm53_InjectsOpenCodeProxyConfigWithoutRemappingCodingPlanProvider()
    {
        // GLM 5.3 is OpenCode-backed, so the OpenCode proxy config is injected — but it only
        // remaps the zai/xai providers. The pinned zai-coding-plan provider must NOT appear in
        // the injected config as a provider override: its traffic deliberately goes direct to
        // Z.AI (no token saver). The model key naming zai-coding-plan/glm-5.3 is the pin itself.
        var service = CreateService(openCodeLlmProxyEnabled: true);

        var prepared = await service.PrepareSessionAsync(LLM.Glm53, envName: null, extraArgs: null);

        Assert.True(prepared.OpenCodeProxyActive);
        Assert.Equal(
            "test-session-token",
            prepared.Environment[LocalLlmProxyContext.SessionTokenVariable]);
        Assert.Equal(
            "test-tab-token",
            prepared.Environment[LocalLlmProxyContext.TabTokenVariable]);
        var config = prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable];
        Assert.Contains("http://127.0.0.1:4321/llm/zai/api/paas/v4", config);
        Assert.Contains("http://127.0.0.1:4321/llm/xai/v1", config);
        Assert.Contains("\"model\":\"zai-coding-plan/glm-5.3\"", config);
        Assert.DoesNotContain("\"zai-coding-plan\":", config);
    }

    [Fact]
    public async Task PrepareSession_Glm53_DoesNotInjectModelWhenEnvIsSet()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.Glm53,
            envName: "my-glm53-env",
            extraArgs: ["--model=zai-coding-plan/glm-5.3", "--auto"]);

        Assert.Equal("opencode --standalone --auto", prepared.LaunchCommand);
        Assert.DoesNotContain("--model", prepared.LaunchCommand);
        Assert.Contains(
            "\"model\":\"zai-coding-plan/glm-5.3\"",
            prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable]);
    }

    [Fact]
    public async Task PrepareSession_Glm53_SetsXdgConfigHomeForEnvIsolation()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.Glm53, envName: "my-glm53-env", extraArgs: null);

        Assert.True(
            prepared.Environment.ContainsKey("XDG_CONFIG_HOME"),
            "GLM 5.3 must share OpenCode's XDG_CONFIG_HOME env isolation.");
    }

    [Fact]
    public async Task PrepareSession_Glm54_UsesOpencodeExecutableWithPinnedModel()
    {
        var service = CreateService();

        // GLM 5.4 is an OpenCode-backed pseudo-CLI like GLM 5.3 and pins the same
        // zai-coding-plan provider (added 2026-12-09).
        var prepared = await service.PrepareSessionAsync(LLM.Glm54, envName: null, extraArgs: null);

        Assert.Equal("opencode --standalone", prepared.LaunchCommand);
        Assert.Contains(
            "\"model\":\"zai-coding-plan/glm-5.4\"",
            prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable]);
    }

    [Fact]
    public async Task PrepareSession_Glm54_PassesPromptViaPromptFlag()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.Glm54, envName: null, extraArgs: null, initialPrompt: "hello world");

        Assert.StartsWith("opencode --standalone --prompt=", prepared.LaunchCommand);
    }

    [Fact]
    public async Task PrepareSession_Glm54_InjectsOpenCodeProxyConfigWithoutRemappingCodingPlanProvider()
    {
        // Like GLM 5.3: the proxy config is injected, but the pinned zai-coding-plan
        // provider is not remapped, so GLM 5.4's traffic goes direct to Z.AI.
        var service = CreateService(openCodeLlmProxyEnabled: true);

        var prepared = await service.PrepareSessionAsync(LLM.Glm54, envName: null, extraArgs: null);

        Assert.True(prepared.OpenCodeProxyActive);
        var config = prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable];
        Assert.Contains("\"model\":\"zai-coding-plan/glm-5.4\"", config);
        Assert.DoesNotContain("\"zai-coding-plan\":", config);
    }

    [Fact]
    public async Task PrepareSession_DeepSeekV4Pro_UsesOpencodeExecutableWithPinnedModel()
    {
        var service = CreateService();

        // DeepSeek V4 Pro is a pseudo-CLI backed by OpenCode. The binary is `opencode` (not
        // `deepseekv4pro`); the model pin rides OPENCODE_CONFIG_CONTENT behind --standalone.
        var prepared = await service.PrepareSessionAsync(LLM.DeepSeekV4Pro, envName: null, extraArgs: null);

        Assert.Equal("opencode --standalone", prepared.LaunchCommand);
        Assert.Contains(
            "\"model\":\"deepseek/deepseek-v4-pro\"",
            prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable]);
        Assert.Equal("opencode", prepared.Executable);
    }

    [Fact]
    public async Task PrepareSession_DeepSeekV4Pro_PassesPromptViaPromptFlag()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.DeepSeekV4Pro, envName: null, extraArgs: null, initialPrompt: "hello world");

        Assert.StartsWith("opencode --standalone --prompt=", prepared.LaunchCommand);
    }

    [Fact]
    public async Task PrepareSession_DeepSeekV4Pro_InjectsOpenCodeProxyConfigWithoutRemappingDeepseekProvider()
    {
        // DeepSeek V4 Pro is OpenCode-backed, so the OpenCode proxy config is injected — but it
        // only remaps the zai/xai providers. The pinned deepseek provider must NOT appear in the
        // injected config as a provider override: its traffic deliberately goes direct to
        // DeepSeek (no token saver). The model key naming deepseek/deepseek-v4-pro is the pin.
        var service = CreateService(openCodeLlmProxyEnabled: true);

        var prepared = await service.PrepareSessionAsync(LLM.DeepSeekV4Pro, envName: null, extraArgs: null);

        Assert.True(prepared.OpenCodeProxyActive);
        Assert.Equal(
            "test-session-token",
            prepared.Environment[LocalLlmProxyContext.SessionTokenVariable]);
        Assert.Equal(
            "test-tab-token",
            prepared.Environment[LocalLlmProxyContext.TabTokenVariable]);
        var config = prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable];
        Assert.Contains("http://127.0.0.1:4321/llm/zai/api/paas/v4", config);
        Assert.Contains("http://127.0.0.1:4321/llm/xai/v1", config);
        Assert.Contains("\"model\":\"deepseek/deepseek-v4-pro\"", config);
        Assert.DoesNotContain("\"deepseek\":", config);
    }

    [Fact]
    public async Task PrepareSession_DeepSeekV4Pro_DoesNotInjectModelWhenEnvIsSet()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.DeepSeekV4Pro,
            envName: "my-deepseek-env",
            extraArgs: ["--model=deepseek/deepseek-v4-pro", "--auto"]);

        Assert.Equal("opencode --standalone --auto", prepared.LaunchCommand);
        Assert.DoesNotContain("--model", prepared.LaunchCommand);
        Assert.Contains(
            "\"model\":\"deepseek/deepseek-v4-pro\"",
            prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable]);
    }

    [Fact]
    public async Task PrepareSession_DeepSeekV4Pro_SetsXdgConfigHomeForEnvIsolation()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.DeepSeekV4Pro, envName: "my-deepseek-env", extraArgs: null);

        Assert.True(
            prepared.Environment.ContainsKey("XDG_CONFIG_HOME"),
            "DeepSeek V4 Pro must share OpenCode's XDG_CONFIG_HOME env isolation.");
    }

    [Fact]
    public async Task PrepareSession_KimiK3_UsesOpencodeExecutableWithPinnedModel()
    {
        var service = CreateService();

        // Kimi K3 is a pseudo-CLI backed by OpenCode. The binary is `opencode` (not
        // `kimik3`); the model pin rides OPENCODE_CONFIG_CONTENT behind --standalone.
        var prepared = await service.PrepareSessionAsync(LLM.KimiK3, envName: null, extraArgs: null);

        Assert.Equal("opencode --standalone", prepared.LaunchCommand);
        Assert.Contains(
            "\"model\":\"moonshotai/kimi-k3\"",
            prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable]);
        Assert.Equal("opencode", prepared.Executable);
    }

    [Fact]
    public async Task PrepareSession_KimiK3_PassesPromptViaPromptFlag()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.KimiK3, envName: null, extraArgs: null, initialPrompt: "hello world");

        Assert.StartsWith("opencode --standalone --prompt=", prepared.LaunchCommand);
    }

    [Theory]
    [InlineData(LLM.Glm52, null, true)]
    [InlineData(LLM.Glm53, null, false)]
    [InlineData(LLM.Glm54, null, false)]
    [InlineData(LLM.KimiK3, null, false)]
    [InlineData(LLM.DeepSeekV4Pro, null, false)]
    [InlineData(LLM.OpenCode, null, false)]
    [InlineData(LLM.OpenCode, "xai/test", true)]
    [InlineData(LLM.KimiK3, "zai/test", true)]
    [InlineData(LLM.Glm52, "moonshotai/kimi-k3", false)]
    public async Task DecoyCoverageFollowsTheEffectiveModel(LLM llm, string? model, bool proxied)
    {
        var service = CreateService(openCodeLlmProxyEnabled: true);
        var prepared = await service.PrepareSessionAsync(llm, null, model is null ? null : ["--model", model]);
        Assert.True(prepared.OpenCodeStandalone);
        Assert.Equal(proxied, prepared.ModelProxied);
    }

    [Fact]
    public async Task DecoysSkipExternalOpenCodeServers()
    {
        var service = CreateService(openCodeLlmProxyEnabled: true);
        var prepared = await service.PrepareSessionAsync(LLM.Glm52, null, ["--server=http://localhost:1234"]);
        Assert.False(prepared.OpenCodeStandalone);
        Assert.False(prepared.ModelProxied);
    }

    [Fact]
    public async Task PrepareSession_KimiK3_InjectsOpenCodeProxyConfigWithoutRemappingMoonshotaiProvider()
    {
        // Kimi K3 is OpenCode-backed, so the OpenCode proxy config is injected — but it
        // only remaps the zai/xai providers. The pinned moonshotai provider must NOT appear in
        // the injected config as a provider override: its traffic deliberately goes direct to
        // Moonshot AI (no token saver). The model key naming moonshotai/kimi-k3 is the pin.
        var service = CreateService(openCodeLlmProxyEnabled: true);

        var prepared = await service.PrepareSessionAsync(LLM.KimiK3, envName: null, extraArgs: null);

        Assert.True(prepared.OpenCodeProxyActive);
        Assert.Equal(
            "test-session-token",
            prepared.Environment[LocalLlmProxyContext.SessionTokenVariable]);
        Assert.Equal(
            "test-tab-token",
            prepared.Environment[LocalLlmProxyContext.TabTokenVariable]);
        var config = prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable];
        Assert.Contains("http://127.0.0.1:4321/llm/zai/api/paas/v4", config);
        Assert.Contains("http://127.0.0.1:4321/llm/xai/v1", config);
        Assert.Contains("\"model\":\"moonshotai/kimi-k3\"", config);
        Assert.DoesNotContain("\"moonshotai\":", config);
    }

    [Fact]
    public async Task PrepareSession_KimiK3_DoesNotInjectModelWhenEnvIsSet()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.KimiK3,
            envName: "my-kimi-env",
            extraArgs: ["--model=moonshotai/kimi-k3", "--auto"]);

        Assert.Equal("opencode --standalone --auto", prepared.LaunchCommand);
        Assert.DoesNotContain("--model", prepared.LaunchCommand);
        Assert.Contains(
            "\"model\":\"moonshotai/kimi-k3\"",
            prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable]);
    }

    [Fact]
    public async Task PrepareSession_KimiK3_SetsXdgConfigHomeForEnvIsolation()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.KimiK3, envName: "my-kimi-env", extraArgs: null);

        Assert.True(
            prepared.Environment.ContainsKey("XDG_CONFIG_HOME"),
            "Kimi K3 must share OpenCode's XDG_CONFIG_HOME env isolation.");
    }

    [Fact]
    public async Task PrepareSession_OpenCode_ModelFlagMovesIntoConfigContent()
    {
        var service = CreateService();

        // The env form and Board options still write `--model provider/model` into CustomArgs,
        // but no released OpenCode v2 binary accepts a TUI --model flag, so the launch lifts it
        // out of argv (both the `--flag value` and `--flag=value` shapes) into
        // OPENCODE_CONFIG_CONTENT behind a private server.
        var prepared = await service.PrepareSessionAsync(
            LLM.OpenCode, envName: null, extraArgs: ["--model", "zai/glm-5.3"]);

        Assert.Equal("opencode --standalone", prepared.LaunchCommand);
        Assert.Contains(
            "\"model\":\"zai/glm-5.3\"",
            prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable]);
    }

    [Fact]
    public async Task PrepareSession_OpenCode_AgentStartupModeBecomesDefaultAgentConfig()
    {
        var service = CreateService();

        // Board startup modes arrive as `--agent build|plan`; OpenCode v2 has no TUI --agent
        // flag, and the config equivalent is the default_agent key in the same inline content.
        var prepared = await service.PrepareSessionAsync(
            LLM.OpenCode, envName: null, extraArgs: ["--agent", "build", "--auto"]);

        Assert.Equal("opencode --standalone --auto", prepared.LaunchCommand);
        var config = prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable];
        Assert.Contains("\"default_agent\":\"build\"", config);
        Assert.DoesNotContain("\"model\"", config);
    }

    [Fact]
    public async Task PrepareSession_OpenCode_PureFlagBecomesEnvVar()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.OpenCode, envName: null, extraArgs: ["--pure"]);

        Assert.Equal("opencode --standalone", prepared.LaunchCommand);
        Assert.Equal("true", prepared.Environment[OpenCodeSessionConfig.PureVariable]);
        Assert.False(prepared.Environment.ContainsKey(LlmProxyZaiConfig.ConfigContentVariable));
    }

    [Fact]
    public async Task PrepareSession_OpenCode_SessionOptionsMergeWithProxyContent()
    {
        var service = CreateService(openCodeLlmProxyEnabled: true);

        var prepared = await service.PrepareSessionAsync(
            LLM.OpenCode, envName: null, extraArgs: ["--model=zai/glm-5.3", "--pure"]);

        Assert.Equal("opencode --standalone", prepared.LaunchCommand);
        var config = prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable];
        Assert.Contains("http://127.0.0.1:4321/llm/zai/api/paas/v4", config);
        Assert.Contains("\"model\":\"zai/glm-5.3\"", config);
        Assert.Equal("true", prepared.Environment[OpenCodeSessionConfig.PureVariable]);
    }

    [Fact]
    public async Task PrepareSession_OpenCode_ExplicitServerFlagIsNotDuplicated()
    {
        var service = CreateService();

        var prepared = await service.PrepareSessionAsync(
            LLM.OpenCode, envName: null, extraArgs: ["--standalone", "--model=zai/glm-5.3"]);

        Assert.Equal("opencode --standalone", prepared.LaunchCommand);
        Assert.Equal(1, prepared.LaunchCommand.Split(' ').Count(tok => tok == "--standalone"));
        Assert.Contains(
            "\"model\":\"zai/glm-5.3\"",
            prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable]);
    }

    [Fact]
    public async Task PrepareSession_Glm53_MergesPinIntoInheritedConfigContent()
    {
        const string inherited = "{\"plugin\":[\"caller-plugin\"]}";
        Environment.SetEnvironmentVariable(LlmProxyZaiConfig.ConfigContentVariable, inherited);
        try
        {
            var service = CreateService();

            var prepared = await service.PrepareSessionAsync(LLM.Glm53, envName: null, extraArgs: null);

            var config = prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable];
            Assert.Contains("\"model\":\"zai-coding-plan/glm-5.3\"", config);
            Assert.Contains("caller-plugin", config);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LlmProxyZaiConfig.ConfigContentVariable, null);
        }
    }

    [Fact]
    public async Task PrepareSession_Glm53_ExplicitEmptyModelRestoresDefaultAndKeepsPrivateServer()
    {
        var service = CreateService();

        // An explicit `--model=` means "no model" and suppresses the pseudo-CLI pin, the same
        // way the argv form's last-value-wins did; the launch still owns its server.
        var prepared = await service.PrepareSessionAsync(
            LLM.Glm53, envName: null, extraArgs: ["--model="]);

        Assert.Equal("opencode --standalone", prepared.LaunchCommand);
        Assert.False(prepared.Environment.ContainsKey(LlmProxyZaiConfig.ConfigContentVariable));
    }

    [Fact]
    public void OpenCodeSessionConfig_MergesAndOverwritesSessionKeys()
    {
        Assert.Equal(
            "{\"model\":\"zai/glm-5.3\",\"default_agent\":\"build\"}",
            OpenCodeSessionConfig.ApplySessionKeys(null, "zai/glm-5.3", "build"));
        // An existing document keeps its unrelated keys and has its model key overwritten.
        Assert.Equal(
            "{\"provider\":{\"zai\":{}},\"model\":\"zai/glm-5.2\"}",
            OpenCodeSessionConfig.ApplySessionKeys("{\"provider\":{\"zai\":{}},\"model\":\"old\"}", "zai/glm-5.2", null));
        // A null agent leaves an existing default_agent untouched.
        Assert.Equal(
            "{\"default_agent\":\"plan\",\"model\":\"zai/glm-5.3\"}",
            OpenCodeSessionConfig.ApplySessionKeys("{\"default_agent\":\"plan\"}", "zai/glm-5.3", null));
    }

    [Fact]
    public void OpenCodeSessionConfig_RespectsExplicitContentAndSkipsEmptyValues()
    {
        Assert.Null(OpenCodeSessionConfig.ApplySessionKeys(null, null, null));
        // Content that does not parse as a JSON object is returned unchanged.
        Assert.Equal(
            "not json",
            OpenCodeSessionConfig.ApplySessionKeys("not json", "zai/glm-5.3", "build"));
        Assert.Equal(
            "[1,2]",
            OpenCodeSessionConfig.ApplySessionKeys("[1,2]", "zai/glm-5.3", null));
        // Empty/whitespace values are skipped — an explicit empty --model= keeps OpenCode's default.
        Assert.Null(OpenCodeSessionConfig.ApplySessionKeys(null, "  ", " "));
    }

    [Fact]
    public async Task PrepareSession_Shell_ReturnsEmptyCommandAndIgnoresEnvAndArgs()
    {
        var service = CreateService();

        // A plain shell must not type any agent command, and must ignore custom
        // environments / args / prompts entirely.
        var prepared = await service.PrepareSessionAsync(
            LLM.Shell,
            envName: "some-env",
            extraArgs: new[] { "--dangerous" },
            initialPrompt: "do something",
            handoff: new("a summary"));

        Assert.Equal(string.Empty, prepared.Command);
        Assert.Equal(string.Empty, prepared.LaunchCommand);
        Assert.Empty(prepared.SetupCommands);
        Assert.False(prepared.Environment.ContainsKey("CLAUDE_CODE_FORCE_SYNC_OUTPUT"));
    }

    private static CommandService CreateService(
        bool codexLlmProxyEnabled = false,
        bool claudeLlmProxyEnabled = false,
        bool openCodeLlmProxyEnabled = false,
        bool grokLlmProxyEnabled = false,
        string grokLlmProxyMode = CodexLlmProxySettings.ModeSubscription,
        string codexLlmProxyMode = CodexLlmProxySettings.ModeSubscription,
        ILlmProxySessionState? sessionState = null,
        Action<Mock<IFileService>>? configureFiles = null,
        Func<Settings>? storyTrackingSettings = null,
        string codexEnterpriseNetworkProxy = "",
        string claudeEnterpriseNetworkProxy = "",
        string codexGatewayBearerToken = "",
        string claudeGatewayBearerToken = "",
        bool claudeGatewaySupportsToolSearch = false)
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
        configureFiles?.Invoke(fileService);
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
            .Returns(new LlmProxySettings(
                CodexLlmProxyEnabled: codexLlmProxyEnabled,
                CodexLlmProxyMode: codexLlmProxyMode,
                ClaudeLlmProxyEnabled: claudeLlmProxyEnabled,
                OpenCodeLlmProxyEnabled: openCodeLlmProxyEnabled,
                GrokLlmProxyEnabled: grokLlmProxyEnabled,
                GrokLlmProxyMode: grokLlmProxyMode)
            {
                GrokLlmProxyLaunchEnabled = grokLlmProxyEnabled,
                CodexEnterpriseNetworkProxy = LlmProxySettingsService.ResolveGateway(codexEnterpriseNetworkProxy, Environment.GetEnvironmentVariable("OPENAI_BASE_URL")),
                ClaudeEnterpriseNetworkProxy = LlmProxySettingsService.ResolveGateway(claudeEnterpriseNetworkProxy, Environment.GetEnvironmentVariable(LlmProxyClaudeConfig.BaseUrlVariable), Environment.GetEnvironmentVariable(LlmProxyUpstream.ClaudeVariable)),
                CodexGatewayBearerToken = codexGatewayBearerToken,
                ClaudeGatewayBearerToken = claudeGatewayBearerToken,
                ClaudeGatewaySupportsToolSearch = claudeGatewaySupportsToolSearch
            });
        return new CommandService(
            envService,
            proxyContext.Object,
            proxySettings.Object,
            sessionState ?? new LlmProxySessionState(),
            fileService.Object,
            storyTrackingSettings ?? (() => new Settings { CreateVibeStoryTracking = false }));
    }

    private static string ExpectedQuietRedirect() =>
        OperatingSystem.IsWindows() ? "*> $null" : ">/dev/null 2>&1";

    /// <summary>
    /// The launch the shell is given: on Windows it resolves the CLI first and refuses a .cmd/.bat
    /// file (VIBE-319); elsewhere it is <see cref="PreparedTerminalSession.LaunchCommand"/> itself.
    /// </summary>
    internal static string TypedLaunch(PreparedTerminalSession prepared)
    {
        if (!OperatingSystem.IsWindows())
            return prepared.LaunchCommand;

        var cli = prepared.Executable!;
        var arguments = prepared.LaunchCommand.Length > cli.Length ? prepared.LaunchCommand[(cli.Length + 1)..] : "";
        return WindowsCliResolution.BuildInteractiveLaunch(cli, arguments);
    }
}
