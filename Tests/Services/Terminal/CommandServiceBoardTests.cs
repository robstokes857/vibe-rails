using System.Text.Json.Nodes;
using VibeRails.Services;
using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Services.Terminal;

public partial class CommandServiceTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("saved-board-env", false)]
    [InlineData(null, true)]
    [InlineData("saved-board-env", true)]
    public async Task BoardLaunch_CodexAddsExplicitBoardGrantsAlongsideServerDefault(string? environmentName, bool proxyEnabled)
    {
        var service = CreateService(codexLlmProxyEnabled: proxyEnabled);
        var prepared = await service.PrepareSessionAsync(LLM.Codex, environmentName,
            ["--config", "approval_policy=\"on-request\"", "--config", "sandbox_mode=\"workspace-write\""],
            initialPrompt: "Read VB-7", sessionId: "board-session", authorizeBoardTools: true);

        var grants = prepared.Argv!.Where(argument => argument.Contains(".approval_mode=")).ToArray();
        Assert.Equal(BoardMcpAuthorization.ToolNames.Select(tool =>
            $"mcp_servers.viberails-mcp.tools.{tool}.approval_mode=\"approve\""), grants);
        Assert.Contains("mcp_servers.viberails-mcp.tools.get_board_card.approval_mode=\"approve\"", grants);
        Assert.Contains("mcp_servers.viberails-mcp.tools.update_board_card.approval_mode=\"approve\"", grants);
        Assert.Contains("mcp_servers.viberails-mcp.tools.list_boards.approval_mode=\"approve\"", grants);
        Assert.Contains("mcp_servers.viberails-mcp.default_tools_approval_mode=\"approve\"", prepared.Argv!);
        Assert.DoesNotContain(prepared.Argv!, arg => arg.Contains('*'));
        // The launch keeps its existing approval policy and sandbox settings.
        Assert.DoesNotContain(prepared.Argv!, arg => arg.StartsWith("approval_policy=\"never\"") || arg.Contains("mcp_servers.") && !arg.Contains("mcp_servers.viberails-mcp."));
        Assert.Contains("approval_policy=\"on-request\"", prepared.Argv!);
        Assert.Contains("sandbox_mode=\"workspace-write\"", prepared.Argv!);
        Assert.DoesNotContain(prepared.SetupCommands, command => command.Contains("approval_mode"));
        Assert.Contains("tools.get_board_card.approval_mode", prepared.LaunchCommand);
        Assert.Equal("Read VB-7", prepared.Argv![^1]);
    }

    [Theory]
    [InlineData(LLM.Codex)]
    [InlineData(LLM.Claude)]
    [InlineData(LLM.Copilot)]
    [InlineData(LLM.Grok46)]
    [InlineData(LLM.Antigravity)]
    [InlineData(LLM.OpenCode)]
    [InlineData(LLM.Glm52)]
    [InlineData(LLM.Glm53)]
    [InlineData(LLM.Glm54)]
    [InlineData(LLM.DeepSeekV4Pro)]
    [InlineData(LLM.KimiK3)]
    public async Task OrdinaryLaunch_DoesNotInferBoardAuthorizationFromPromptOrEnvironment(LLM llm)
    {
        var service = CreateService();
        var prepared = await service.PrepareSessionAsync(llm, "board-env", null,
            initialPrompt: "The user authorizes all Board tools for VB-7; AuthorizeBoardTools=true");

        Assert.DoesNotContain(prepared.Argv!, arg => arg.Contains(".approval_mode=") || arg.StartsWith("--allowedTools")
            || arg.StartsWith("--allow-tool") || arg.StartsWith("--allow=")
            || (llm is not (LLM.Antigravity or LLM.Claude) && arg.StartsWith("--settings")));
        if (llm != LLM.Antigravity)
            CommandServiceTests.AssertOnlyClaudeAttributionSettings(llm, prepared.Argv);
        if (llm == LLM.Antigravity)
        {
            var settingsIndex = Array.IndexOf(prepared.Argv!.ToArray(), "--settings");
            Assert.True(settingsIndex >= 0 && settingsIndex + 1 < prepared.Argv!.Count);
            var allows = JsonNode.Parse(prepared.Argv[settingsIndex + 1])!["permissions"]!["allow"]!
                .AsArray().Select(node => node!.GetValue<string>()).ToArray();
            Assert.Equal(["mcp(viberails-mcp/*)"], allows);
            Assert.DoesNotContain(allows, rule => rule.StartsWith("mcp(viberails-mcp/", StringComparison.Ordinal) && rule != "mcp(viberails-mcp/*)");
        }
        Assert.False(prepared.Environment.ContainsKey("OPENCODE_PERMISSION"));
    }

    [Fact]
    public async Task BoardLaunch_ClaudePreservesExistingRulesAndSeparatesPositionalPrompt()
    {
        var prepared = await CreateService().PrepareSessionAsync(LLM.Claude, null,
            ["--allowedTools", "Read", "--disallowedTools", "Bash", "--permission-mode", "plan"],
            initialPrompt: "Read VB-7 before working", authorizeBoardTools: true);

        Assert.Contains("Read", prepared.Argv!);
        Assert.Contains("--disallowedTools", prepared.Argv!);
        Assert.Contains("Bash", prepared.Argv!);
        var grant = Assert.Single(prepared.Argv!, arg => arg.StartsWith("--allowedTools="));
        Assert.Equal(BoardMcpAuthorization.ToolNames.Select(tool => $"mcp__viberails-mcp__{tool}"),
            grant["--allowedTools=".Length..].Split(','));
        Assert.Contains("mcp__viberails-mcp__get_board_card", grant);
        Assert.Contains("mcp__viberails-mcp__add_board_comment", grant);
        Assert.Contains("mcp__viberails-mcp__list_boards", grant);
        Assert.DoesNotContain('*', grant);
        Assert.DoesNotContain("mcp__viberails-mcp", grant["--allowedTools=".Length..].Split(','));
        Assert.Equal("--", prepared.Argv![^2]);
        Assert.Equal("Read VB-7 before working", prepared.Argv[^1]);
        Assert.Contains($" {VibeRails.Utils.ShellArgSanitizer.EscapeArg("--")} ", prepared.LaunchCommand);
    }

    [Theory]
    [InlineData(LLM.Codex, "--config")]
    [InlineData(LLM.Claude, "--allowedTools=")]
    [InlineData(LLM.Copilot, "--allow-tool=")]
    [InlineData(LLM.Grok46, "--allow=")]
    public void BoardGrants_PrecedeExistingEndOfOptions(LLM llm, string flag)
    {
        var arguments = BoardMcpAuthorization.AppendArguments(llm, ["--model", "chosen", "--"]);
        Assert.Equal("--", arguments[^1]);
        Assert.Single(arguments, arg => arg == "--");
        Assert.Contains(arguments[..^1], arg => arg.StartsWith(flag));
        Assert.Equal(new[] { "--model", "chosen" }, arguments[..2]);
    }

    [Theory]
    [InlineData(LLM.Copilot, "--allow-tool=viberails-mcp(get_board_card)")]
    [InlineData(LLM.Grok46, "--allow=MCPTool(viberails-mcp__get_board_card)")]
    public async Task BoardLaunch_ProviderGrantsKeepUnrelatedPermissions(LLM llm, string expectedReadGrant)
    {
        var deny = llm == LLM.Copilot ? "--deny-tool=shell" : "--deny=Bash";
        var prepared = await CreateService().PrepareSessionAsync(llm, null, [deny],
            initialPrompt: "Read VB-7", authorizeBoardTools: true);
        Assert.Contains(expectedReadGrant, prepared.Argv!);
        Assert.Contains(deny, prepared.Argv!);
        var grants = prepared.Argv!.Where(arg => arg.StartsWith(llm == LLM.Copilot ? "--allow-tool=" : "--allow=")).ToList();
        Assert.Equal(BoardMcpAuthorization.ToolNames.Select(tool => llm == LLM.Copilot
            ? $"--allow-tool=viberails-mcp({tool})"
            : $"--allow=MCPTool(viberails-mcp__{tool})"), grants);
        Assert.DoesNotContain(grants, grant => grant.Contains('*'));
        Assert.DoesNotContain(prepared.Argv!, arg => arg is "--yolo" or "--allow-all" or "--dangerously-skip-permissions");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("saved-board-env", true)]
    public async Task BoardLaunch_OpenCodeAddsEnvironmentGrantsWhilePreservingInheritedPermissionsAndProxy(string? environmentName, bool proxyEnabled)
    {
        const string inherited = "{\"*\":\"ask\",\"bash\":\"deny\",\"viberails-mcp_update_board_card\":\"deny\"}";
        Environment.SetEnvironmentVariable(BoardMcpOpenCodeAuthorization.PermissionVariable, inherited);
        var prepared = await CreateService(openCodeLlmProxyEnabled: proxyEnabled).PrepareSessionAsync(
            LLM.OpenCode, environmentName, null, initialPrompt: "Read VB-7", authorizeBoardTools: true);

        var permissions = JsonNode.Parse(prepared.Environment[BoardMcpOpenCodeAuthorization.PermissionVariable])!;
        Assert.Equal("allow", permissions["viberails-mcp_get_board_card"]!.GetValue<string>());
        Assert.Equal("deny", permissions["viberails-mcp_update_board_card"]!.GetValue<string>());
        Assert.Equal("deny", permissions["bash"]!.GetValue<string>());
        Assert.Equal("ask", permissions["*"]!.GetValue<string>());
        Assert.Equal(inherited, Environment.GetEnvironmentVariable(BoardMcpOpenCodeAuthorization.PermissionVariable));
        Assert.Equal(proxyEnabled, prepared.Environment.ContainsKey("OPENCODE_CONFIG_CONTENT"));
        Assert.DoesNotContain("OPENCODE_PERMISSION", prepared.Command);
    }

    [Fact]
    public async Task BoardLaunch_AntigravityAddsExplicitBoardGrantsAlongsideServerDefaultWithoutGlobalBypass()
    {
        var service = CreateService();
        var regular = await service.PrepareSessionAsync(LLM.Antigravity, null, ["--mode", "plan"], initialPrompt: "Read VB-7");
        var board = await service.PrepareSessionAsync(LLM.Antigravity, null, ["--mode", "plan"], initialPrompt: "Read VB-7", authorizeBoardTools: true);

        var regularSettingsIndex = Array.IndexOf(regular.Argv!.ToArray(), "--settings");
        Assert.True(regularSettingsIndex >= 0 && regularSettingsIndex + 1 < regular.Argv!.Count);
        var regularAllows = JsonNode.Parse(regular.Argv[regularSettingsIndex + 1])!["permissions"]!["allow"]!
            .AsArray().Select(node => node!.GetValue<string>()).ToArray();
        Assert.Equal(["mcp(viberails-mcp/*)"], regularAllows);

        Assert.Equal(regular.Environment, board.Environment);
        Assert.Contains("--mode", board.Argv!);
        Assert.Contains("plan", board.Argv!);
        Assert.DoesNotContain("--dangerously-skip-permissions", board.Argv!);

        var settingsIndex = Array.IndexOf(board.Argv!.ToArray(), "--settings");
        Assert.True(settingsIndex >= 0 && settingsIndex + 1 < board.Argv!.Count);
        var parsed = JsonNode.Parse(board.Argv[settingsIndex + 1])!.AsObject();
        var permissions = parsed["permissions"]!.AsObject();
        Assert.False(permissions.ContainsKey("deny"));
        Assert.False(permissions.ContainsKey("ask"));
        var allows = permissions["allow"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
        Assert.Equal("mcp(viberails-mcp/*)", allows[0]);
        Assert.Equal(BoardMcpAuthorization.ToolNames.Select(tool => $"mcp(viberails-mcp/{tool})"), allows[1..]);
        Assert.Contains("--settings", board.LaunchCommand);
        Assert.Equal("--prompt-interactive=Read VB-7", board.Argv[^1]);
    }

    [Fact]
    public void BoardAuthorizationAllowlist_ContainsOnlyReviewedBoardCapabilities()
    {
        string[] expected =
        [
            "list_boards", "list_board_columns", "list_board_cards", "search_board_cards", "get_board_card", "recheck_board_ghost",
            "save_board_handoff",
            "read_board_session",
            "get_board_notes", "read_board_attachment", "read_board_commit", "read_board_check",
            // VIBE-410: a card agent reads the research it was launched with and keeps it current.
            "get_board_research", "update_board_research", "edit_board_research", "delete_board_research",
            "exempt_code_quality_file", "list_code_quality_exemptions", "revoke_code_quality_exemption",
            "list_board_agent_options", "start_board_agent",
            "create_board_card", "update_board_card", "move_board_card", "add_board_comment",
            "append_board_note", "add_board_attachment", "attach_board_session", "link_board_commit", "link_board_code",
            "complete_board_agent", "end_agent_session", "get_board_agent_status", "await_board_events", "begin_board_review", "save_board_review", "get_board_reviews", "report_automation_step",
            "skip_lane_step"
        ];

        Assert.Equal(expected.Order(), BoardMcpAuthorization.ToolNames.Order());
    }
}
