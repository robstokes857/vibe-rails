namespace VibeRails.Services.Terminal;

/// <summary>
/// Launch-local grants for the explicit Board tool allowlist. Unrelated tools on the same
/// server retain their normal approval policy.
/// CommandService applies these grants only when <c>AuthorizeBoardTools</c> is set.
/// </summary>
public static class BoardMcpAuthorization
{
    public const string ServerName = "viberails-mcp";

    public static IReadOnlyList<string> ToolNames { get; } = Array.AsReadOnly<string>(
    [
        // BoardTool
        "list_boards",
        "list_board_columns",
        "list_board_cards",
        "search_board_cards",
        "get_board_card",
        "recheck_board_ghost",
        "save_board_handoff",
        "read_board_session",
        "read_board_check",
        "exempt_code_quality_file",
        "list_code_quality_exemptions",
        "revoke_code_quality_exemption",
        "begin_board_review",
        "save_board_review",
        "get_board_reviews",
        "report_automation_step",
        "skip_lane_step",
        "get_board_notes",
        "get_board_research",
        "update_board_research",
        "edit_board_research",
        "delete_board_research",
        "get_board_agent_status",
        "await_board_events",
        "list_board_agent_options",
        "start_board_agent",
        "complete_board_agent",
        "end_agent_session",
        "read_board_attachment",
        "read_board_commit",
        "create_board_card",
        "update_board_card",
        "move_board_card",
        "add_board_comment",
        "append_board_note",
        "add_board_attachment",
        "attach_board_session",
        "link_board_commit",
        "link_board_code"
    ]);

    public static string[] AppendArguments(LLM llm, string[] arguments)
    {
        var grants = new List<string>();
        if (llm == LLM.Codex)
        {
            foreach (var tool in ToolNames)
            {
                grants.Add("--config");
                grants.Add($"mcp_servers.{ServerName}.tools.{tool}.approval_mode=\"approve\"");
            }
        }
        else if (llm == LLM.Claude)
        {
            // --allowedTools is variadic; the prompt builder's delimiter keeps the positional task
            // prompt from being swallowed as a rule. Always name each tool explicitly.
            grants.Add("--allowedTools=" + string.Join(',',
                ToolNames.Select(tool => $"mcp__{ServerName}__{tool}")));
        }
        else if (llm == LLM.Copilot)
        {
            // Copilot's launch grants are additive; configured denies still take precedence.
            foreach (var tool in ToolNames)
                grants.Add($"--allow-tool={ServerName}({tool})");
        }
        else if (llm == LLM.Grok46)
        {
            foreach (var tool in ToolNames)
                grants.Add($"--allow=MCPTool({ServerName}__{tool})");
        }
        // Antigravity (agy) uses session-only --settings permissions.allow merged with the user's
        // settings.json in BoardMcpAntigravityAuthorization (like OpenCode's companion helper).

        var result = new List<string>(arguments);
        var delimiter = result.IndexOf("--");
        result.InsertRange(delimiter < 0 ? result.Count : delimiter, grants);
        return result.ToArray();
    }
}
