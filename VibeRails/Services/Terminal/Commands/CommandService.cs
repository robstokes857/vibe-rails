using CliWrap.Builders;
using Serilog;
using TokenSaver;
using VibeRails.Interfaces;
using VibeRails.Services.AgentTools;
using VibeRails.Services.Environments;
using VibeRails.Services.LlmClis;
using VibeRails.Services.LlmProxy;
using VibeRails.Services.Mcp.Tools;
using VibeRails.Utils;
using static VibeRails.Utils.ShellArgSanitizer;

namespace VibeRails.Services.Terminal;

/// <param name="Command">
/// The full shell program (setup commands + launch) to type into an interactive PTY shell.
/// </param>
/// <param name="Executable">
/// The CLI's bare executable name, for callers that spawn it as the PTY's own process instead of
/// typing <paramref name="Command"/> into a shell. Null when there is no CLI to spawn — a plain
/// Shell session, or the fake-CLI test harness, both of which are shell programs rather than a
/// program plus arguments. Callers must fall back to the shell path when this is null.
/// </param>
/// <param name="Argv">
/// <paramref name="Executable"/>'s arguments as real argv, with the initial prompt appended by the
/// same per-CLI convention every other launch path uses. Unlike <paramref name="Command"/> this
/// carries no shell quoting, so it survives prompts containing quotes and metacharacters.
/// </param>
/// <param name="ShellLaunchCommand">
/// The launch part of <paramref name="Command"/> exactly as typed, without the setup commands,
/// so agent tracking can wrap only the CLI. Null for the fake-CLI harness and plain shells.
/// </param>
public sealed record PreparedTerminalSession(
    string Command,
    string LaunchCommand,
    IReadOnlyList<string> SetupCommands,
    Dictionary<string, string> Environment,
    bool OpenCodeProxyActive = false,
    string? Executable = null,
    IReadOnlyList<string>? Argv = null,
    string? InitialPrompt = null,
    bool ModelProxied = false,
    bool OpenCodeStandalone = false,
    string? ShellLaunchCommand = null);

public class CommandService : ICommandService
{
    private readonly LlmCliEnvironmentService _envService;
    private readonly ILocalLlmProxyContext _llmProxyContext;
    private readonly ILlmProxySettingsService _llmProxySettings;
    private readonly ILlmProxySessionState _llmProxySessionState;
    private readonly IFileService _fileService;
    private readonly Func<Settings> _storyTrackingSettings;
    private const string VibeRailsMcpServerName = BoardMcpAuthorization.ServerName;

    /// <summary>
    /// Ceiling on the assembled launch command on Windows. CreateProcess rejects a command line
    /// over 32,767 chars, and the shell this gets typed into hits that limit when it execs the
    /// CLI — surfacing as "The filename or extension is too long", which points at nothing the
    /// user can act on. The margin leaves room for the shell's own wrapping.
    /// </summary>
    private const int MaxWindowsCommandChars = 32_000;

    private static int _fakeCliWarningEmitted;

    /// <summary>
    /// CLIs into which VibeRails registers its MCP server.
    /// </summary>
    public static readonly IReadOnlyList<LLM> McpClis = new[]
    {
        LLM.Claude,
        LLM.Codex,
        LLM.Antigravity,
        LLM.Copilot,
        LLM.OpenCode,
        LLM.Glm52,
        LLM.Grok46,
        LLM.Glm53,
        LLM.DeepSeekV4Pro,
        LLM.KimiK3,
        LLM.Glm54
    };

    public CommandService(
        LlmCliEnvironmentService envService,
        ILocalLlmProxyContext llmProxyContext,
        ILlmProxySettingsService llmProxySettings,
        ILlmProxySessionState llmProxySessionState,
        IFileService fileService)
        : this(envService, llmProxyContext, llmProxySettings, llmProxySessionState, fileService,
            Config.LoadFresh)
    {
    }

    // Tests supply isolated settings; production always reads the normal shared settings file.
    internal CommandService(
        LlmCliEnvironmentService envService,
        ILocalLlmProxyContext llmProxyContext,
        ILlmProxySettingsService llmProxySettings,
        ILlmProxySessionState llmProxySessionState,
        IFileService fileService,
        Func<Settings> storyTrackingSettings)
    {
        _envService = envService;
        _llmProxyContext = llmProxyContext;
        _llmProxySettings = llmProxySettings;
        _llmProxySessionState = llmProxySessionState;
        _fileService = fileService;
        _storyTrackingSettings = storyTrackingSettings;
    }

    public Task<PreparedTerminalSession> PrepareSessionAsync(LLM llm, string? envName, string[]? extraArgs,
        string? initialPrompt = null, SessionHandoff? handoff = null, string? sessionId = null, bool authorizeBoardTools = false,
        Func<bool, Task<IReadOnlyList<ContextLevels.Level>>>? resolveContext = null) =>
        PrepareLaunchSessionAsync(llm, envName, extraArgs, initialPrompt, handoff, sessionId, authorizeBoardTools, resolveContext);

    public async Task<PreparedTerminalSession> PrepareLaunchSessionAsync(
        LLM llm, string? envName, string[]? extraArgs, string? initialPrompt = null, SessionHandoff? handoff = null,
        string? sessionId = null, bool authorizeBoardTools = false, Func<bool, Task<IReadOnlyList<ContextLevels.Level>>>? resolveContext = null, bool contextIncluded = false)
    {
        if (Environment.GetEnvironmentVariable("VIBERAILS_TEST_FAKE_CLI") == "1")
        {
            if (System.Threading.Interlocked.Exchange(ref _fakeCliWarningEmitted, 1) == 0)
            {
                Log.Warning(
                    "[Test] VIBERAILS_TEST_FAKE_CLI is active — every CLI session will be a portable echo+sleep fake. This MUST NOT be set in production.");
            }

            // `echo` + `sleep N` are valid in pwsh (aliases of Write-Output / Start-Sleep)
            // and the Unix-like shells we spawn, so the same command runs the
            // PTY+WS+xterm path without needing a real LLM CLI installed in CI.
            var fakeCmd = $"echo VIBERAILS_FAKE_CLI_READY:{llm}; sleep 600";
            var fakeEnv = new Dictionary<string, string>
            {
                ["LANG"] = "en_US.UTF-8",
                ["LC_ALL"] = "en_US.UTF-8",
                ["PYTHONIOENCODING"] = "utf-8"
            };
            return new PreparedTerminalSession(fakeCmd, fakeCmd, Array.Empty<string>(), fakeEnv);
        }

        // Plain shell: no agent, no custom environment, no prompt/args. The PTY already
        // spawns the OS default shell, so we hand back an empty command — TerminalRunner
        // skips SendCommandAsync and the shell simply sits at its prompt. Only the base
        // locale env vars apply.
        if (llm == LLM.Shell)
        {
            var shellEnv = new Dictionary<string, string>
            {
                ["LANG"] = "en_US.UTF-8",
                ["LC_ALL"] = "en_US.UTF-8",
                ["PYTHONIOENCODING"] = "utf-8"
            };
            return new PreparedTerminalSession(string.Empty, string.Empty, Array.Empty<string>(), shellEnv);
        }

        var cli = ResolveCliExecutable(llm);
        // OpenCode v2 has no TUI flags for model, agent or plugins: no released v2 binary accepts
        // --model / --agent / --pure on the root command (only `run` and `mini` kept them), and an
        // unrecognized flag aborts the launch. VibeRails keeps its --model/--agent/--pure contract
        // in CustomArgs and Board options, then adapts it here: the flags are pulled out of argv
        // and re-expressed through OPENCODE_CONFIG_CONTENT (inline JSON config, OpenCode's
        // highest-precedence config document) as the `model` and `default_agent` keys, with
        // OPENCODE_PURE for the plugins-off toggle. See OpenCodeSessionConfig.
        var isOpenCodeBacked = llm is LLM.OpenCode or LLM.Glm52 or LLM.Glm53 or LLM.Glm54 or LLM.DeepSeekV4Pro or LLM.KimiK3;
        string? openCodeSessionModel = null;
        string? openCodeDefaultAgent = null;
        var openCodePure = false;
        if (isOpenCodeBacked)
        {
            string? callerModel;
            (extraArgs, callerModel, openCodeDefaultAgent, openCodePure) = ExtractOpenCodeSessionOptions(extraArgs);
            // Base CLI launches (no envName) pin the pseudo-CLI's model. Custom environments
            // already carry --model in their CustomArgs (built by the env settings form), and a
            // caller-supplied value — even an explicit empty --model= — keeps precedence over
            // the pin, preserving the argv form's last-value-wins behaviour.
            openCodeSessionModel = callerModel
                ?? (string.IsNullOrEmpty(envName) ? BaseLlmOptionsBuilder.PinnedModel(llm) : null);
        }
        // One fresh snapshot for the whole prepare so the enabled/mode fields can't tear across a
        // concurrent settings save and the launch hits the disk once, not once per field.
        var proxySettings = _llmProxySettings.GetSettings();
        // OPENCODE_CONFIG_CONTENT and OPENCODE_PERMISSION are resolved by the *server* process an
        // OpenCode TUI connects to, and v2's shared background service keeps the environment it
        // was started with: a launch attaching to an already-running service would silently keep
        // that service's config — wrong pinned model, missing proxy route or missing Board tool
        // grants. --standalone gives this launch its own private server whenever it carries
        // session config, so what this launch set is what the session gets. Bare OpenCode
        // launches with no options keep the shared service (and its cross-launch session list).
        // An explicit --standalone/--server in Additional Arguments is never overridden.
        if (isOpenCodeBacked
            && (openCodeSessionModel is not null || openCodeDefaultAgent is not null || openCodePure
                || proxySettings.OpenCodeLlmProxyLaunchEnabled || authorizeBoardTools)
            && !HasOpenCodeServerOverride(extraArgs))
        {
            extraArgs = ["--standalone", .. (extraArgs ?? [])];
        }
        var useCodexProxy = await ShouldUseCodexProxyAsync(llm, envName, extraArgs, proxySettings);
        var launchArgs = BuildLaunchArgs(extraArgs, proxySettings, useCodexProxy, sessionId);
        // No "Generated with Claude Code" in PR bodies and no co-author trailer: a git hook cannot
        // reach a PR description, so Claude Code is told not to write either one.
        launchArgs = ClaudeAttributionSettings.Apply(llm, launchArgs);
        if (llm == LLM.Codex)
        {
            // Trust our MCP server for app-managed sessions, including first-run installs.
            // Keep this launch-local and before custom args so explicit CLI overrides win;
            // Codex also preserves per-tool overrides over this server default.
            launchArgs = ["--config", $"mcp_servers.{VibeRailsMcpServerName}.default_tools_approval_mode=\"approve\"", .. launchArgs];
        }
        if (llm == LLM.Codex && !string.IsNullOrEmpty(envName))
            launchArgs = await SkipMissingCodexDesktopBridgeAsync(envName, launchArgs);
        if (llm == LLM.Codex && !string.IsNullOrWhiteSpace(sessionId))
        {
            // Codex filters its stdio server environment. Forward identity by NAME
            // at launch time so parallel sessions never persist each other's ids in
            // a shared config.toml. The same argv serves shell and direct launches.
            var identityArgs = new List<string>(launchArgs);
            var delimiter = identityArgs.IndexOf("--");
            identityArgs.InsertRange(delimiter < 0 ? identityArgs.Count : delimiter,
                ["--config", $"mcp_servers.{VibeRailsMcpServerName}.env_vars=[\"{LocalToolApiContext.CurrentSessionIdVariable}\",\"{LocalToolApiContext.CurrentTabIdVariable}\",\"{LocalToolApiContext.ApiBaseUrlVariable}\",\"{LocalToolApiContext.SessionTokenVariable}\",\"{LocalToolApiContext.TabTokenVariable}\",\"{AgentSessionTool.BaseUrlVariable}\",\"{AgentSessionTool.SessionTokenVariable}\",\"{AgentSessionTool.TabTokenVariable}\"]"]);
            launchArgs = identityArgs.ToArray();
        }
        var settings = _storyTrackingSettings();
        var antigravityApiKey = llm == LLM.Antigravity ? ResolveSavedAntigravityApiKey(settings.AntigravityApiKey) : string.Empty;
        // The Board sets this explicitly on Start work. Never infer permission from
        // the prompt, title, environment name, or the mere presence of an MCP server.
        if (authorizeBoardTools)
            launchArgs = BoardMcpAuthorization.AppendArguments(llm, launchArgs);
        if (llm == LLM.Antigravity)
        {
            // Trust our MCP server for app-managed Antigravity sessions, including first-run installs,
            // matching Codex's session-local default approval (VIBE-237). Merges read-only with user
            // permissions.allow, omits deny/ask so native rules stay intact, and respects explicit --settings.
            launchArgs = await BoardMcpAntigravityAuthorization.AppendSessionSettingsAsync(
                llm,
                launchArgs,
                _fileService,
                authorizeBoardTools: authorizeBoardTools,
                useGeminiApiKey: !string.IsNullOrEmpty(antigravityApiKey),
                approveVibeRailsMcp: true);
        }

        var cliArguments = BuildSafeArgString(launchArgs);

        var prompt = initialPrompt;
        var nudgeEnabled = !contextIncluded && ContextLevels.NudgeEnabled(settings, !string.IsNullOrEmpty(envName));
        var levels = !contextIncluded && resolveContext is not null ? await resolveContext(nudgeEnabled) : null;
        if (handoff is not null && (!string.IsNullOrWhiteSpace(handoff.Text) || handoff.CardReferences.Length > 0))
        {
            var context = levels is null ? "" : ContextLevels.Format(levels);
            prompt = FitHandoff(handoff, context, llm, cli, launchArgs, cliArguments);
        }
        else if (!contextIncluded)
        {
            if (nudgeEnabled && string.IsNullOrWhiteSpace(prompt))
                prompt = VibeStoryTrackingPrompt.Guidance;
            if (levels is not null)
                prompt = ContextLevels.PrependToPrompt(levels, prompt);
        }

        if (!string.IsNullOrWhiteSpace(prompt))
        {
            LlmPromptArgvBuilder.ValidatePrompt(llm, prompt);
            var promptArgument = TypedPromptArgument(llm, PrepareShellPrompt(prompt).Quoted);
            cliArguments = cliArguments.Length > 0 ? $"{cliArguments} {promptArgument}" : promptArgument;
        }

        var cliCommand = cliArguments.Length > 0 ? $"{cli} {cliArguments}" : cli;
        // What the shell is given on Windows resolves the CLI first and never runs a .cmd/.bat
        // file (VIBE-319). LaunchCommand keeps the readable form for the session record.
        var typedLaunchCommand = OperatingSystem.IsWindows()
            ? WindowsCliResolution.BuildInteractiveLaunch(cli, cliArguments)
            : cliCommand;

        // Checked after escaping, not before: every ` " $ in the prompt doubles on Windows and
        // every ' quadruples on POSIX, so a message that passed the resolver's char limit can
        // still assemble into a command the OS refuses. The resolution text around it is not
        // part of the CLI's own command line, so it is not counted.
        if (OperatingSystem.IsWindows() && cliCommand.Length > MaxWindowsCommandChars)
            throw PromptTooLongException.ForCommandLine(cliCommand.Length, MaxWindowsCommandChars);

        var builder = new ShellCommandBuilder()
            .SetLaunchCommand(typedLaunchCommand);
        var setupCommands = new List<string>();

        // MCP tools are exposed two ways (see Services/Mcp/AGENTS.md): in-process HTTP at /mcp
        // (for the dashboard Explorer) and a spawnable stdio server, `vb mcp` (for CLIs — no port,
        // no auth). Register it before launching managed CLIs; setup failures remain non-blocking.
        // This keeps custom environments isolated because the setup command runs inside the same
        // PTY environment as the agent launch (CLAUDE_CONFIG_DIR / CODEX_HOME already set below).
        var mcpSetupCommands = BuildMcpSetupCommands(llm);
        foreach (var setupCommand in mcpSetupCommands)
        {
            setupCommands.Add(setupCommand);
            builder.AddSetup(setupCommand);
        }

        var environment = new Dictionary<string, string>
        {
            ["LANG"] = "en_US.UTF-8",
            ["LC_ALL"] = "en_US.UTF-8",
            ["PYTHONIOENCODING"] = "utf-8"
        };

        // LLM-specific env vars (e.g. Claude's CLAUDE_CODE_FORCE_SYNC_OUTPUT) live in the
        // env service so all per-LLM injection has one home. These apply with or without a
        // custom environment.
        foreach (var kvp in _envService.GetBaseEnvironmentVariables(llm))
            environment[kvp.Key] = kvp.Value;

        if (!string.IsNullOrEmpty(envName))
        {
            var envVars = _envService.GetEnvironmentVariables(envName, llm);
            foreach (var kvp in envVars)
                environment[kvp.Key] = kvp.Value;
        }

        if (llm == LLM.Antigravity && !string.IsNullOrEmpty(antigravityApiKey))
            environment[BoardMcpAntigravityAuthorization.GeminiApiKeyVariable] = antigravityApiKey;

        // Every managed agent can finish its own PTY, including providers with no LLM proxy.
        // Pin this process's control contact after custom environment fields, independently of
        // the inherited root tool API contact. Never let an inherited contact target a parent.
        environment[AgentSessionTool.BaseUrlVariable] = _llmProxyContext.ApiBaseUrl;
        environment[AgentSessionTool.SessionTokenVariable] = _llmProxyContext.SessionToken;
        environment[AgentSessionTool.TabTokenVariable] = _llmProxyContext.TabToken;

        // Codex reads proxy auth headers from environment variables named in its generated
        // provider config. Use process-local credentials here; the VIBERAILS_TOOL_* variables
        // added by TerminalRunner intentionally continue to target the root agent-tool API.
        if (useCodexProxy)
        {
            // No upstream capture here: Codex is routed through --config model_providers, so its
            // OPENAI_BASE_URL is never a relay URL that a nested backend would need to see behind.
            AddProxyContactDetails(environment, LlmProxyProvider.Codex, sessionId);
            if (UsesGatewayCredential(proxySettings.CodexEnterpriseNetworkProxy, proxySettings.CodexGatewayBearerToken))
                environment[LlmProxyCodexConfig.GatewayAuthVariable] = LlmProxyCodexConfig.GatewayAuthPlaceholder;
        }

        // If Claude proxying is enabled separately, route Claude Code's Anthropic API traffic
        // through the local LLM proxy. Keep it independent from Codex's subscription/API setting:
        // Claude may use API tokens while Codex uses a ChatGPT subscription.
        // Preserve custom routing unless Settings supplies a complete gateway+credential choice.
        // With that choice, route through TokenSaver and retain the other custom headers.
        // The settings snapshot routes inherited ANTHROPIC_BASE_URL through the relay too.
        // The same bundle carries ENABLE_TOOL_SEARCH=true: a custom base URL otherwise makes
        // Claude Code load every MCP tool schema up front. Behind a gateway it needs the
        // ClaudeGatewaySupportsToolSearch opt-in, except for api.anthropic.com
        // (LlmProxyClaudeConfig.KeepsToolSearch).
        var claudeProxyActive = proxySettings.ClaudeLlmProxyEnabled
            && llm == LLM.Claude
            && !KeepsUnroutableInheritedBase(proxySettings.ClaudeEnterpriseNetworkProxy, LlmProxyClaudeConfig.BaseUrlVariable)
            && (UsesGatewayCredential(proxySettings.ClaudeEnterpriseNetworkProxy, proxySettings.ClaudeGatewayBearerToken)
                || (!environment.ContainsKey(LlmProxyClaudeConfig.BaseUrlVariable)
                    && !environment.ContainsKey(LlmProxyClaudeConfig.CustomHeadersVariable)));
        if (claudeProxyActive)
        {
            environment[LlmProxyUpstream.ClaudeVariable] = LlmProxyUpstream.Capture(proxySettings.ClaudeEnterpriseNetworkProxy);
            var claudeProxyEnv = LlmProxyClaudeConfig.BuildClaudeProxyEnvironment(
                _llmProxyContext.ApiBaseUrl,
                _llmProxyContext.SessionToken,
                _llmProxyContext.TabToken,
                sessionId,
                toolSearch: LlmProxyClaudeConfig.KeepsToolSearch(
                    proxySettings.ClaudeEnterpriseNetworkProxy, proxySettings.ClaudeGatewaySupportsToolSearch),
                additionalHeaders: environment.GetValueOrDefault(LlmProxyClaudeConfig.CustomHeadersVariable)
                    ?? Environment.GetEnvironmentVariable(LlmProxyClaudeConfig.CustomHeadersVariable));
            foreach (var kvp in claudeProxyEnv)
                environment[kvp.Key] = kvp.Value;
            if (UsesGatewayCredential(proxySettings.ClaudeEnterpriseNetworkProxy, proxySettings.ClaudeGatewayBearerToken))
            {
                environment["ANTHROPIC_AUTH_TOKEN"] = LlmProxyCodexConfig.GatewayAuthPlaceholder;
                environment["ANTHROPIC_API_KEY"] = "";
            }
            AddProxyContactDetails(environment, LlmProxyProvider.Claude, sessionId);
        }

        // If OpenCode proxying is enabled, route OpenCode's zai (Z.AI/GLM) and xai
        // provider traffic through the local LLM proxy. Like the Claude path this is
        // env-var-only — no opencode.json is written: OPENCODE_CONFIG_CONTENT carries an inline
        // JSON override of both providers' baseURL + auth headers (see LlmProxyZaiConfig).
        // Skip if the caller already set OPENCODE_CONFIG_CONTENT, so an explicit value is
        // respected rather than clobbered. Glm52, Glm53, Glm54, DeepSeekV4Pro, and KimiK3 are included
        // because they are OpenCode-backed pseudo-CLIs. Note the injected config only remaps the
        // zai/xai providers, so Glm53's and Glm54's pinned zai-coding-plan models, DeepSeekV4Pro's pinned
        // deepseek model, and KimiK3's pinned moonshotai model are NOT proxied — they talk to
        // their providers directly (deliberate).
        var inheritedOpenCodeConfig = Environment.GetEnvironmentVariable(
            LlmProxyZaiConfig.ConfigContentVariable);
        var openCodeProxyActive = proxySettings.OpenCodeLlmProxyLaunchEnabled
            && (llm == LLM.OpenCode || llm == LLM.Glm52 || llm == LLM.Glm53 || llm == LLM.Glm54 || llm == LLM.DeepSeekV4Pro || llm == LLM.KimiK3)
            && !environment.ContainsKey(LlmProxyZaiConfig.ConfigContentVariable)
            && string.IsNullOrEmpty(inheritedOpenCodeConfig);
        if (openCodeProxyActive)
        {
            AddProxyContactDetails(environment, LlmProxyProvider.OpenCode, sessionId);
            environment[LlmProxyZaiConfig.ConfigContentVariable] = LlmProxyZaiConfig.BuildOpencodeConfigContent(
                _llmProxyContext.ApiBaseUrl,
                _llmProxyContext.SessionToken,
                _llmProxyContext.TabToken,
                sessionId);
        }

        // Re-express the extracted OpenCode session options (see the extraction near the top of
        // this method) through the same env var the proxy just used, merging into whatever
        // content is already set — the proxy payload above, or a custom environment's explicit
        // OPENCODE_CONFIG_CONTENT — so provider overrides and the model/default_agent keys share
        // one document instead of clobbering each other. --pure has no config key; OPENCODE_PURE
        // is its v2 form.
        if (isOpenCodeBacked)
        {
            var existingOpenCodeContent = environment.TryGetValue(LlmProxyZaiConfig.ConfigContentVariable, out var setOpenCodeContent)
                ? setOpenCodeContent
                : inheritedOpenCodeConfig;
            var mergedOpenCodeContent = OpenCodeSessionConfig.ApplySessionKeys(
                existingOpenCodeContent, openCodeSessionModel, openCodeDefaultAgent);
            if (!string.IsNullOrEmpty(mergedOpenCodeContent)
                && !string.Equals(mergedOpenCodeContent, existingOpenCodeContent, StringComparison.Ordinal))
                environment[LlmProxyZaiConfig.ConfigContentVariable] = mergedOpenCodeContent;
            if (openCodePure)
                environment[OpenCodeSessionConfig.PureVariable] = "true";
        }

        // Native Grok uses /llm/cli-chat. Subscription keeps grok login (no GROK_MODELS_BASE_URL);
        // API mode also sets GROK_MODELS_BASE_URL so the upstream is api.x.ai. Skip if the
        // chat-proxy URL is already set. Do not overwrite Grok's Authorization / login headers.
        // Note grok's credential order (verified 1.0.5): a signed-in grok login session still
        // outranks XAI_API_KEY even in API mode, and session tokens are minted for the
        // cli-chat-proxy — so API mode only authenticates upstream after `grok logout`.
        var inheritedGrokProxy = Environment.GetEnvironmentVariable(
            LlmProxyGrokConfig.ChatProxyBaseUrlVariable);
        var grokProxyActive = proxySettings.GrokLlmProxyLaunchEnabled
            && llm == LLM.Grok46
            && !environment.ContainsKey(LlmProxyGrokConfig.ChatProxyBaseUrlVariable)
            && string.IsNullOrEmpty(inheritedGrokProxy);
        if (grokProxyActive)
        {
            var grokProxyEnv = LlmProxyGrokConfig.BuildGrokProxyEnvironment(
                _llmProxyContext.ApiBaseUrl,
                proxySettings.GrokLlmProxyMode);
            foreach (var kvp in grokProxyEnv)
                environment[kvp.Key] = kvp.Value;
            AddProxyContactDetails(environment, LlmProxyProvider.Grok, sessionId);
            await EnsureGrokProxyHeadersAsync();
        }

        if (authorizeBoardTools)
            BoardMcpOpenCodeAuthorization.Apply(llm, environment);

        LogMcpSetup(llm, envName, setupCommands);

        // The same launch expressed as argv rather than a shell string. Built unconditionally
        // because it is cheap and side-effect free; whether it gets used is the caller's call.
        var directArgv = new List<string>(launchArgs);
        LlmPromptArgvBuilder.AppendInitialPrompt(directArgv, llm, prompt);

        // Contact variables also exist for direct providers. Only the selected model and a
        // session-private server establish that this launch will actually use the relay.
        var standalone = isOpenCodeBacked && launchArgs.Contains("--standalone")
            && !launchArgs.Any(arg => arg == "--server" || arg.StartsWith("--server=", StringComparison.Ordinal));
        var openCodeRouted = standalone && openCodeProxyActive && openCodeSessionModel is { } model
            && (model.StartsWith("zai/", StringComparison.Ordinal) || model.StartsWith("xai/", StringComparison.Ordinal));
        return new PreparedTerminalSession(
            builder.Build(),
            cliCommand,
            setupCommands.AsReadOnly(),
            environment,
            // Grok rides /llm/cli-chat; the OpenCode lease also keeps that route up.
            OpenCodeProxyActive: openCodeProxyActive || grokProxyActive,
            Executable: cli,
            Argv: directArgv,
            InitialPrompt: prompt,
            ModelProxied: useCodexProxy || claudeProxyActive || grokProxyActive || openCodeRouted,
            OpenCodeStandalone: standalone,
            ShellLaunchCommand: typedLaunchCommand);
    }

    // Only the handoff can shrink. Budget the actual CLI args, prompt syntax and escaping
    // before preparing the shell prompt can clip the card references at the end.
    private static string FitHandoff(SessionHandoff handoff, string context, LLM llm, string cli,
        string[] launchArgs, string cliArguments)
    {
        const int maxCopy = 18_000;
        const int maxPrompt = PromptPlaceholderService.MaxResolvedPromptChars;
        const string notice = "\n\n[VibeRails shortened this handoff because it was too long. " +
            "Call get_session_handoff on viberails-mcp to read the full text.]";
        var prefix = context.Length == 0 ? "" : context + "\n\n";
        // Summaries often start with a Markdown list. Give the launch copy a heading before
        // measuring it so named-prompt CLIs receive data that passes the ordinary option guard.
        if (prefix.Length == 0 && LlmPromptArgvBuilder.LooksLikeOption(llm, handoff.Text))
            prefix = "VibeRails handoff\n\n";
        var shellPrefix = cli.Length + 1 + (cliArguments.Length == 0 ? 0 : cliArguments.Length + 1);
        // PowerShell consumes its own escapes, then serializes argv for CreateProcess. Runs
        // of backslashes before a quote or a closing delimiter can double in that second step.
        static int NativeArgLength(string arg) => 1 + ArgumentsBuilder.Escape(arg).Length;
        var nativePrefix = OperatingSystem.IsWindows() ? cli.Length + launchArgs.Sum(NativeArgLength) : 0;

        int NativeLength(string prompt)
        {
            var args = new List<string>(2);
            LlmPromptArgvBuilder.AppendInitialPrompt(args, llm, prompt);
            return nativePrefix + args.Sum(NativeArgLength);
        }

        int WindowsLength(string prompt)
        {
            var (normalized, quoted) = PrepareShellPrompt(prompt);
            var shellLength = shellPrefix + TypedPromptArgument(llm, quoted).Length;
            // The typed launch normalizes smart quotes and newlines. Direct argv keeps both.
            var nativeLength = NativeLength(normalized);
            if (normalized != prompt) nativeLength = Math.Max(nativeLength, NativeLength(prompt));
            return Math.Max(shellLength, nativeLength);
        }

        bool Fits(string prompt) => prompt.Length <= maxPrompt &&
            (!OperatingSystem.IsWindows() || WindowsLength(prompt) <= MaxWindowsCommandChars);

        if (handoff.Text.Length <= maxCopy)
        {
            var full = prefix + handoff.Text + handoff.CardReferences;
            if (Fits(full)) return full;
        }

        var suffix = notice + handoff.CardReferences;
        var required = prefix + suffix;
        if (!Fits(required))
        {
            var overPrompt = required.Length > maxPrompt;
            throw new PromptTooLongException(
                "Launch context and Board references are too long even without the handoff. " +
                "Shorten the context or detach cards from the source session.",
                overPrompt ? required.Length : WindowsLength(required), overPrompt ? maxPrompt : MaxWindowsCommandChars);
        }

        string Copy(int count) => prefix + TextTruncation.Truncate(handoff.Text, count) + suffix;
        // The notice can itself make trailing backslashes cheaper to quote. Only include it
        // on a genuinely shortened copy.
        var high = Math.Min(Math.Min(maxCopy, Math.Max(0, handoff.Text.Length - 1)), maxPrompt - required.Length);
        var candidate = Copy(high);
        if (Fits(candidate)) return candidate;
        // Quote-heavy Windows launches can have less space. Search with the same escaping
        // as the final command, including normalized smart quotes and the CLI-specific marker.
        var low = 0;
        while (high - low > 1)
        {
            var middle = (low + high) / 2;
            if (Fits(Copy(middle))) low = middle;
            else high = middle;
        }
        return Copy(low);
    }

    /// <summary>
    /// The initial prompt as the typed command line carries it; <see cref="LlmPromptArgvBuilder"/>
    /// is the same convention for argv launches. <paramref name="quoted"/> is already shell-quoted.
    /// </summary>
    private static string TypedPromptArgument(LLM llm, string quoted) => llm switch
    {
        LLM.Copilot => $"--interactive={quoted}",
        LLM.Antigravity => $"--prompt-interactive={quoted}",
        // OpenCode's TUI treats a positional arg as the [project] path, not a prompt,
        // so the initial prompt must ride on --prompt (never the default branch).
        // Glm52 / Glm53 / Glm54 / DeepSeekV4Pro / KimiK3 are OpenCode under the hood and share the --prompt convention.
        // Native Grok takes a trailing positional as the first TUI turn; -p is headless.
        LLM.OpenCode or LLM.Glm52 or LLM.Glm53 or LLM.Glm54 or LLM.DeepSeekV4Pro or LLM.KimiK3 => $"--prompt={quoted}",
        // EscapeArg quotes the marker on Windows: PowerShell consumes a bare -- before a
        // .ps1 shim runs, and a prompt starting with --config= became an option (VIBE-319).
        _ => $"{EscapeArg("--")} {quoted}"
    };

    private async Task<string[]> SkipMissingCodexDesktopBridgeAsync(string envName, string[] launchArgs)
    {
        // A selected profile or explicit server override may replace the copied command.
        // Let Codex resolve those instead of guessing the effective configuration here.
        if (HasCodexDesktopBridgeOverride(launchArgs))
            return launchArgs;

        var codexHome = _envService.GetEnvironmentVariables(envName, LLM.Codex)["CODEX_HOME"];
        var path = Path.Combine(codexHome, "config.toml");
        try
        {
            if (!_fileService.FileExists(path))
                return launchArgs;

            var content = await _fileService.ReadAllTextAsync(path, CancellationToken.None);
            var command = CodexLlmCliEnvironment.GetOptionalDesktopNodeReplCommand(content);
            if (command is null || _fileService.FileExists(command))
                return launchArgs;

            Log.Information("[Codex] Skipping the missing desktop node_repl runtime for environment {EnvironmentName}", envName);
            // Launch-local, shared by shell and direct argv (Automation) launches. Do not
            // rewrite the copied config or interfere with the desktop app's global config.
            return ["--config", "mcp_servers.node_repl.enabled=false", .. launchArgs];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "[Codex] Could not inspect the copied desktop MCP config for {EnvironmentName}", envName);
            return launchArgs;
        }
    }

    private static bool HasCodexDesktopBridgeOverride(string[] args)
    {
        for (var i = 0; i < args.Length && args[i] != "--"; i++)
        {
            var arg = args[i];
            if (arg == "--profile" || arg.StartsWith("--profile=", StringComparison.Ordinal)
                || arg.StartsWith("-p", StringComparison.Ordinal))
                return true;

            string? config = null;
            if ((arg == "-c" || arg == "--config") && i + 1 < args.Length)
                config = args[++i];
            else if (arg.StartsWith("--config=", StringComparison.Ordinal))
                config = arg[9..];
            else if (arg.StartsWith("-c", StringComparison.Ordinal) && arg.Length > 2)
                config = arg[2..].TrimStart('=');

            if (config?.TrimStart().StartsWith("mcp_servers.node_repl", StringComparison.Ordinal) == true)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Stamps the session environment with everything needed to <b>call</b> this process's LLM
    /// proxy: where it is, and the two tokens it demands. Set identically by all three provider
    /// blocks, because the consumer is not the CLI — it is whatever the CLI spawns and hands its
    /// environment to (today, the <c>vb mcp</c> server behind the token-saver pause tools). Those
    /// children can't read Codex's <c>--config</c> args or parse OpenCode's config JSON, so the
    /// contact details have to be stated the same way regardless of which CLI is launching.
    ///
    /// Tokens ride environment variables rather than arguments precisely so they never appear in a
    /// process command line. The base URL is this process's own loopback address, and consumers
    /// re-check that before attaching the tokens to a request
    /// (<see cref="LlmProxyBaseUrl.TryNormalizeLoopback"/>) rather than trusting the variable to
    /// still say what was written here.
    ///
    /// <paramref name="provider"/> is recorded rather than derived later because this is the only
    /// place that knows it: the proxy child hosts one tab's relay, and questions like "is the saver
    /// on for this session" have no answer without knowing which provider's toggle to read.
    /// </summary>
    private void AddProxyContactDetails(
        Dictionary<string, string> environment,
        LlmProxyProvider provider,
        string? sessionId = null)
    {
        environment[LocalLlmProxyContext.BaseUrlVariable] = _llmProxyContext.ApiBaseUrl;
        environment[LocalLlmProxyContext.SessionTokenVariable] = _llmProxyContext.SessionToken;
        environment[LocalLlmProxyContext.TabTokenVariable] = _llmProxyContext.TabToken;
        // The CLI's first hop is loopback even when the upstream gateway needs HTTP_PROXY.
        // Preserve the caller's exclusions and keep that local hop out of the corporate proxy.
        var noProxy = MergeLoopbackNoProxy(environment.GetValueOrDefault("NO_PROXY"),
            environment.GetValueOrDefault("no_proxy"), Environment.GetEnvironmentVariable("NO_PROXY"),
            Environment.GetEnvironmentVariable("no_proxy"));
        environment["NO_PROXY"] = environment["no_proxy"] = noProxy;
        // The terminal-session correlation value: Codex and Grok resolve it by name at request time
        // (env_http_headers), so one variable serves both. Omitted when there is no session — those
        // exchanges intentionally record a NULL session id rather than a guessed one.
        if (!string.IsNullOrWhiteSpace(sessionId))
            environment[LocalLlmProxyContext.SessionIdVariable] = sessionId.Trim();
        _llmProxySessionState.RecordProxiedLaunch(provider);
    }

    internal static string MergeLoopbackNoProxy(params string?[] values)
    {
        var entries = values.SelectMany(value => (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToList();
        // curl, libcurl (git) and Python read "*" as "bypass every proxy" only when it is the whole
        // value; "*,localhost" would silently send git fetch, pip and curl back through the proxy.
        if (entries.Contains("*")) return "*";
        return string.Join(",", entries.Concat(["localhost", "127.0.0.1", "::1", "[::1]"])
            .Distinct(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// One-time merge of <c>env_http_headers</c> into the user's <c>~/.grok/config.toml</c>
    /// (or <c>$GROK_HOME/config.toml</c>). Header <i>names</i> and env-var <i>names</i> only —
    /// token values stay out of the file. Best-effort: a failed write must not abort the launch.
    /// </summary>
    private async Task EnsureGrokProxyHeadersAsync()
    {
        try
        {
            var path = LlmProxyGrokConfig.ResolveUserConfigPath(
                _fileService.GetUserProfilePath(),
                Environment.GetEnvironmentVariable("GROK_HOME"));
            if (path is null)
                return;

            var existing = _fileService.FileExists(path)
                ? await _fileService.ReadAllTextAsync(path, CancellationToken.None)
                : string.Empty;
            var merged = LlmProxyGrokConfig.MergeEnvHttpHeaders(existing);
            if (string.Equals(merged, existing, StringComparison.Ordinal))
                return;

            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory) && !_fileService.DirectoryExists(directory))
                _fileService.CreateDirectory(directory);

            await _fileService.WriteAllTextAsync(
                path,
                merged,
                FileMode.Create,
                FileShare.Read,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Grok] Failed to merge env_http_headers into user config.toml");
        }
    }

    /// <summary>
    /// Every CLI's enum name lowercased is its executable — except Antigravity (binary <c>agy</c>),
    /// native Grok (binary <c>grok</c>, not <c>grok46</c>), and the OpenCode-backed
    /// pseudo-CLIs Glm52 / Glm53 / Glm54 / DeepSeekV4Pro / KimiK3 (binary <c>opencode</c>).
    ///
    /// Must stay in step with <c>IBaseLlmCliLauncher.CliExecutable</c>, which is the same mapping
    /// expressed per-launcher for the native-terminal path. The two agree today; Antigravity is the
    /// one that bites, because its enum, its env name, and its binary are all different.
    /// </summary>
    public static string ResolveCliExecutable(LLM llm) => llm switch
    {
        LLM.Antigravity => "agy",
        LLM.Grok46 => "grok",
        LLM.Glm52 or LLM.Glm53 or LLM.Glm54 or LLM.DeepSeekV4Pro or LLM.KimiK3 => "opencode",
        _ => llm.ToString().ToLower()
    };

    private string[] BuildLaunchArgs(
        string[]? extraArgs, LlmProxySettings proxySettings, bool useCodexProxy, string? sessionId = null)
    {
        if (!useCodexProxy)
            return extraArgs ?? [];

        var proxyArgs = LlmProxyCodexConfig.BuildCodexProxyArgs(
            _llmProxyContext.ApiBaseUrl,
            proxySettings.CodexLlmProxyMode,
            LocalLlmProxyContext.SessionTokenVariable,
            LocalLlmProxyContext.TabTokenVariable,
            string.IsNullOrWhiteSpace(sessionId) ? null : LocalLlmProxyContext.SessionIdVariable,
            gatewayBearerAuth: UsesGatewayCredential(proxySettings.CodexEnterpriseNetworkProxy, proxySettings.CodexGatewayBearerToken));
        if (extraArgs is not { Length: > 0 })
            return proxyArgs;

        var merged = new string[proxyArgs.Length + extraArgs.Length];
        proxyArgs.CopyTo(merged, 0);
        extraArgs.CopyTo(merged, proxyArgs.Length);
        return merged;
    }

    /// <summary>
    /// Removes OpenCode's v1-era TUI session flags from <paramref name="args"/> so
    /// <see cref="PrepareSessionAsync"/> can re-express them through env/config (see
    /// <see cref="OpenCodeSessionConfig"/>). Handles both the <c>--flag=value</c> and
    /// <c>--flag value</c> forms of <c>--model</c> (short <c>-m</c>) and <c>--agent</c>, plus
    /// the valueless <c>--pure</c>. A separate-form value is only consumed when the next token
    /// does not start with <c>--</c> — model IDs and agent names never do; a dangling flag
    /// without a value stays in place so the CLI reports it, exactly as before. Everything else,
    /// including the <c>--</c> separator and anything after it, passes through untouched.
    /// Repeated flags keep the argv form's last-value-wins behaviour.
    /// </summary>
    private static (string[] Remaining, string? Model, string? Agent, bool Pure) ExtractOpenCodeSessionOptions(
        string[]? args)
    {
        if (args is not { Length: > 0 })
            return ([], null, null, false);

        var remaining = new List<string>(args.Length);
        string? model = null;
        string? agent = null;
        var pure = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--pure")
            {
                pure = true;
                continue;
            }
            if (arg == "--")
            {
                // Everything after the separator is positional passthrough, never a flag.
                remaining.AddRange(args[i..]);
                break;
            }

            var isModel = arg is "--model" or "-m"
                || arg.StartsWith("--model=", StringComparison.Ordinal)
                || arg.StartsWith("-m=", StringComparison.Ordinal);
            var isAgent = arg is "--agent" || arg.StartsWith("--agent=", StringComparison.Ordinal);
            if (!isModel && !isAgent)
            {
                remaining.Add(arg);
                continue;
            }

            string value;
            var separator = arg.IndexOf('=');
            if (separator >= 0)
            {
                value = arg[(separator + 1)..];
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[++i];
            }
            else
            {
                // Dangling flag without a value: leave it for the CLI to report.
                remaining.Add(arg);
                continue;
            }

            if (isModel)
                model = value;
            else
                agent = value;
        }

        return (remaining.ToArray(), model, agent, pure);
    }

    /// <summary>
    /// True when the caller already chose OpenCode's server topology (<c>--standalone</c> or
    /// <c>--server[=url]</c> in Additional Arguments), so VibeRails must not add its own
    /// <c>--standalone</c> on top.
    /// </summary>
    private static bool HasOpenCodeServerOverride(string[]? args) =>
        args is not null && args.Any(arg =>
            arg is "--standalone" or "--server"
            || arg.StartsWith("--server=", StringComparison.Ordinal));

    private async Task<bool> ShouldUseCodexProxyAsync(
        LLM llm,
        string? envName,
        string[]? extraArgs,
        LlmProxySettings proxySettings)
    {
        if (!proxySettings.CodexLlmProxyEnabled || llm != LLM.Codex
            || ShouldSkipCodexProxy(extraArgs))
            return false;

        // A gateway plus credential entered in Settings is a complete routing choice. It must
        // not silently bypass TokenSaver because an older custom provider remains in config.toml.
        if (UsesGatewayCredential(proxySettings.CodexEnterpriseNetworkProxy, proxySettings.CodexGatewayBearerToken))
            return true;

        if (KeepsUnroutableInheritedBase(proxySettings.CodexEnterpriseNetworkProxy, OpenAiBaseUrlVariable))
            return false;

        // A provider selected in config.toml is as intentional as a -c model_provider override.
        // Replacing it loses the gateway, env_key and transport options (e.g. websockets=false).
        // Inspect only the effective config home; never copy, edit or log its contents.
        var home = !string.IsNullOrEmpty(envName)
            ? _envService.GetEnvironmentVariables(envName, LLM.Codex)["CODEX_HOME"]
            : Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(_fileService.GetUserProfilePath(), ".codex");
        try
        {
            var path = Path.Combine(home, "config.toml");
            if (_fileService.FileExists(path)
                && CodexLlmCliEnvironment.HasOwnProviderConfiguration(await _fileService.ReadAllTextAsync(path, CancellationToken.None)))
                return false;
        }
        catch (Exception)
        {
            // Let Codex report its own config error. Guessing a replacement provider here could
            // send a corporate session to an unintended endpoint. Do not log exception contents.
            Log.Warning("[Codex] Could not inspect provider selection; preserving the CLI configuration");
            return false;
        }
        return true;
    }

    private static bool UsesGatewayCredential(string gateway, string token) =>
        !string.IsNullOrWhiteSpace(gateway) && !string.IsNullOrWhiteSpace(token);

    private static string ResolveSavedAntigravityApiKey(string? saved)
    {
        if (string.IsNullOrWhiteSpace(saved))
            return string.Empty;

        var trimmed = saved.Trim();
        if (trimmed.Length > 16384 || trimmed.Any(c => c <= ' ' || c > '~'))
        {
            Log.Warning("[Antigravity] Ignoring invalid saved AntigravityApiKey in settings.json");
            return string.Empty;
        }

        return trimmed;
    }

    private const string OpenAiBaseUrlVariable = "OPENAI_BASE_URL";

    /// <summary>
    /// True when the destination is the backend's own inherited base URL (nothing saved in
    /// Settings) and the relay cannot represent it: a query such as <c>?api-version=</c>, a
    /// fragment or embedded credentials. The CLI then keeps that base and talks to it directly,
    /// as it did before inherited bases were routed, without TokenSaver. Routing it would fail every request with a
    /// 502 the user cannot fix in Settings, since a gateway URL may not carry a query either.
    /// A saved gateway never reaches this: settings saves validate it.
    /// </summary>
    private static bool KeepsUnroutableInheritedBase(string resolvedGateway, string variable)
    {
        var inherited = Environment.GetEnvironmentVariable(variable)?.Trim();
        return !string.IsNullOrEmpty(inherited)
            && string.Equals(resolvedGateway, inherited, StringComparison.Ordinal)
            && !EnterpriseNetworkProxy.TryNormalize(inherited, out _);
    }

    private static bool ShouldSkipCodexProxy(string[]? extraArgs)
    {
        if (extraArgs is not { Length: > 0 })
            return false;

        for (var i = 0; i < extraArgs.Length; i++)
        {
            var arg = extraArgs[i];
            if (arg.Equals("--oss", StringComparison.Ordinal)
                || arg.Equals("--local-provider", StringComparison.Ordinal)
                || arg.StartsWith("--local-provider=", StringComparison.Ordinal))
            {
                return true;
            }

            // A Codex profile can set its own model_provider, and profile config outranks a
            // prepended -c, so never force the proxy when the user selected one. Covers spaced,
            // =-form, and glued short options (--profile, --profile=x, -p, -p x, -px).
            if (arg.Equals("--profile", StringComparison.Ordinal)
                || arg.StartsWith("--profile=", StringComparison.Ordinal)
                || arg.Equals("-p", StringComparison.Ordinal)
                || (arg.StartsWith("-p", StringComparison.Ordinal) && arg.Length > 2))
            {
                return true;
            }

            if ((arg.Equals("-c", StringComparison.Ordinal) || arg.Equals("--config", StringComparison.Ordinal))
                && i + 1 < extraArgs.Length
                && IsCodexProviderOverride(extraArgs[i + 1]))
            {
                return true;
            }

            if ((arg.StartsWith("-c=", StringComparison.Ordinal) || arg.StartsWith("--config=", StringComparison.Ordinal))
                && IsCodexProviderOverride(arg[(arg.IndexOf('=') + 1)..]))
            {
                return true;
            }

            // Glued short form: -c<key>=<value> (e.g. -cmodel_provider="x").
            if (arg.StartsWith("-c", StringComparison.Ordinal)
                && arg.Length > 2
                && arg[2] != '='
                && IsCodexProviderOverride(arg[2..]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCodexProviderOverride(string configArg)
    {
        var trimmed = configArg.AsSpan().TrimStart();
        return trimmed.StartsWith("model_provider", StringComparison.Ordinal)
            || trimmed.StartsWith("model_providers.", StringComparison.Ordinal)
            || trimmed.StartsWith("openai_base_url", StringComparison.Ordinal)
            || trimmed.StartsWith("chatgpt_base_url", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns the MCP setup commands for this launch. Registration is always on for supported
    /// CLIs. Codex and OpenCode replace the named entry directly; other CLIs use remove-first repair.
    /// </summary>
    private static IReadOnlyList<string> BuildMcpSetupCommands(LLM llm)
    {
        var (removeCommand, addCommand) = GetMcpCommands(llm);
        if (addCommand is null)
        {
            // This CLI doesn't support MCP registration — nothing to add or clean up.
            return [];
        }

        if (llm == LLM.Codex)
        {
            // Keep the existing non-blocking setup policy, but distinguish registration errors
            // from the subsequent CLI's authentication/model errors. No argument or env values.
            addCommand = ReportCodexMcpFailure(addCommand, OperatingSystem.IsWindows());
        }
        return removeCommand is null ? [addCommand] : [removeCommand, addCommand];
    }

    internal static string ReportCodexMcpFailure(string command, bool isWindows) => command + (isWindows
        ? "; if (-not $?) { Write-Warning '[VibeRails] Codex MCP registration failed; continuing to Codex.' }"
        : " || { _viberails_mcp_exit=$?; printf '[VibeRails] Codex MCP registration failed (exit %s); continuing to Codex.\\n' \"$_viberails_mcp_exit\" >&2; }");

    // Returns the optional remove command and required add command for a supported CLI, or
    // (null, null) when unsupported. Keep the supported set in sync with <see cref="McpClis"/>.
    private static (string? remove, string? add) GetMcpCommands(LLM llm)
    {
        var serverCommand = BuildSafeArgString(ResolveMcpServerCommandParts());
        var openCodeExecutable = ResolveOpenCodeMcpExecutable();
        return llm switch
        {
            LLM.Claude => (
                SuppressCommandOutput($"claude mcp remove {VibeRailsMcpServerName}"),
                $"claude mcp add --scope user {VibeRailsMcpServerName} -- {serverCommand}"),
            LLM.Codex => (
                // Codex watches config.toml in already-running sessions. Removing the server
                // leaves their session-only env_vars/Board grants without a command, so reload
                // fails with "invalid transport" (also surfaced as a skill-loading warning).
                // `mcp add` replaces an existing registration, including stale command paths.
                null,
                $"codex mcp add {VibeRailsMcpServerName} -- {serverCommand}"),
            LLM.Antigravity => (
                SuppressCommandOutput($"agy mcp remove {VibeRailsMcpServerName}"),
                $"agy mcp add {VibeRailsMcpServerName} -- {serverCommand}"),
            LLM.Copilot => (
                SuppressCommandOutput($"copilot mcp remove {VibeRailsMcpServerName}"),
                $"copilot mcp add {VibeRailsMcpServerName} -- {serverCommand}"),
            LLM.Grok46 => (
                SuppressCommandOutput($"grok mcp remove {VibeRailsMcpServerName}"),
                $"grok mcp add --scope user {VibeRailsMcpServerName} -- {serverCommand}"),
            LLM.OpenCode or LLM.Glm52 or LLM.Glm53 or LLM.Glm54 or LLM.DeepSeekV4Pro or LLM.KimiK3 => (
                null,
                $"{openCodeExecutable} mcp add {VibeRailsMcpServerName} -- {serverCommand}"),
            _ => (null, null)
        };
    }

    private static string ResolveOpenCodeMcpExecutable()
    {
        // PowerShell consumes the `--` separator when it invokes npm's opencode.ps1 shim, so the
        // local-command form silently falls back to help. The .cmd shim preserves argv exactly.
        return OperatingSystem.IsWindows() ? "opencode.cmd" : "opencode";
    }

    private static string SuppressCommandOutput(string command)
    {
        return OperatingSystem.IsWindows()
            ? $"{command} *> $null"
            : $"{command} >/dev/null 2>&1";
    }

    /// <summary>
    /// The stdio server command every CLI is registered with. A running <c>vb</c> binary is
    /// recorded through <see cref="InstalledVibeRails.ExecutableForCallbacks"/>, so the per-user
    /// install wins whenever it exists and the registration tracks whatever the user has installed
    /// instead of a version-numbered extension directory (VB-K5SCD-210). A framework-dependent
    /// build still registers <c>dotnet vb.dll mcp</c>.
    /// </summary>
    private static string[] ResolveMcpServerCommandParts()
        => ResolveMcpServerCommandParts(Environment.ProcessPath, InstalledVibeRails.InstallExecutablePath());

    internal static string[] ResolveMcpServerCommandParts(string? processPath, string? installPath)
    {
        if (IsVibeRailsExecutable(processPath))
        {
            return [InstalledVibeRails.ExecutableForCallbacks(processPath, installPath)!, "mcp"];
        }

        var appBaseDll = Path.Combine(AppContext.BaseDirectory, "vb.dll");
        if (File.Exists(appBaseDll))
        {
            return [ResolveDotNetHost(processPath), appBaseDll, "mcp"];
        }

        return ["vb", "mcp"];
    }

    private static bool IsVibeRailsExecutable(string? processPath)
    {
        if (string.IsNullOrWhiteSpace(processPath) || !File.Exists(processPath))
        {
            return false;
        }

        var fileName = Path.GetFileNameWithoutExtension(processPath);
        return fileName.Equals("vb", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveDotNetHost(string? processPath)
    {
        if (!string.IsNullOrWhiteSpace(processPath)
            && File.Exists(processPath)
            && Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        return "dotnet";
    }

    private static void LogMcpSetup(LLM llm, string? envName, IReadOnlyList<string> setupCommands)
    {
        if (!McpClis.Contains(llm))
        {
            Log.Information("[MCP] Registration skipped for unsupported terminal type {Cli}", llm);
            return;
        }

        Log.Information(
            "[MCP] Registration setup prepared. cli={Cli} env={Env} commandCount={CommandCount} commands={Commands}",
            llm,
            string.IsNullOrWhiteSpace(envName) ? "(base)" : envName,
            setupCommands.Count,
            string.Join(" | ", setupCommands));
    }

    /// <summary>
    /// Sanitizes and shell-quotes text so it can be safely embedded as a
    /// literal argument in a shell command. Strips control characters,
    /// collapses to one line, enforces a length limit, then wraps in
    /// platform-appropriate quotes.
    ///
    /// <para>The cap matches <see cref="PromptPlaceholderService.MaxResolvedPromptChars"/>, so for
    /// an Initial Message — which the resolver has already refused above that length — truncation
    /// here can never fire. It still guards the paths that skip the resolver (a pasted job summary
    /// most of all), and those are exactly the ones where a silent cut would be invisible, hence
    /// the warning.</para>
    /// </summary>
    private static (string Normalized, string Quoted) PrepareShellPrompt(string text, int maxLength = PromptPlaceholderService.MaxResolvedPromptChars)
    {
        if (string.IsNullOrWhiteSpace(text))
            return ("", "\"\"");

        var clean = text
            .Replace("\r\n", " ")
            .Replace("\r", " ")
            .Replace("\n", " ")
            // Normalize Unicode smart/curly quotes to ASCII equivalents
            .Replace("\u201c", "\"")  // "
            .Replace("\u201d", "\"")  // "
            .Replace("\u201e", "\"")  // „
            .Replace("\u2018", "'")   // '
            .Replace("\u2019", "'")   // '
            .Replace("\u201a", "'");  // ‚
        clean = new string(clean.Where(c => !char.IsControl(c) || c == ' ').ToArray()).Trim();

        if (clean.Length > maxLength)
        {
            Log.Warning(
                "[Terminal] Launch text truncated from {ActualChars} to {MaxChars} chars before quoting",
                clean.Length, maxLength);
            // Slicing by code unit would leave a lone surrogate at the cut, which the PTY writes
            // out as a replacement character.
            clean = TextTruncation.Truncate(clean, maxLength);
        }

        if (OperatingSystem.IsWindows())
        {
            var escaped = clean
                .Replace("`", "``")
                .Replace("\"", "`\"")
                .Replace("$", "`$");
            return (clean, "\"" + escaped + "\"");
        }

        return (clean, "'" + clean.Replace("'", "'\\''") + "'");
    }
}
