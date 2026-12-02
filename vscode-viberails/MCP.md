# Use VibeRails MCP from VS Code

VibeRails exposes its existing tools over standard input and output with `vb mcp`.
VS Code can launch this process to read and update Board cards, retrieve handoffs,
search recorded history, and validate staged repository rules.

The extension currently opens the dashboard and manages its backend; it does not
automatically register an MCP server with VS Code. Configure a server separately
using the installed VibeRails executable. A standalone MCP connection does not
record the VS Code chat or route its model traffic through TokenSaver.

## Configure the connection

Install VibeRails with the standalone installer if the stable executable is not
present. Use its absolute path:

| Host | Executable |
| --- | --- |
| Windows | Your home directory followed by `/.vibe_rails/vb.exe` |
| macOS or Linux | Your home directory followed by `/.vibe_rails/vb` |

Set the argument list to `["mcp"]` and the working directory to the project you
intend to use. Do not use a bare `vb` command or save a path inside a
version-numbered VS Code extension directory. Start VS Code outside a managed
VibeRails terminal so it does not inherit that terminal's session context.

For the current **Copilot** harness, open **Chat: Open Customizations → MCP Servers →
Add Server**, select **stdio**, and choose **Global → Copilot Global**. Enter the
absolute executable path, `mcp` argument, and project working directory. The native
user file is `~/.copilot/mcp-config.json` (or under `COPILOT_HOME` when configured).
Merge this entry into its `mcpServers` object; replace both placeholder paths:

```json
{
  "mcpServers": {
    "viberails-mcp": {
      "type": "stdio",
      "command": "/absolute/path/to/.vibe_rails/vb",
      "args": ["mcp"],
      "cwd": "/absolute/path/to/project",
      "tools": ["*"]
    }
  }
}
```

On Windows, use `vb.exe` and JSON paths with forward slashes or escaped backslashes.
A fixed `cwd` keeps this entry bound to that project even in another VS Code window;
change it deliberately before working on another project. Configure the executable
and paths on the host running the agent, including for SSH, WSL, or containers.

Older editor-managed connections use a `servers` object in `.vscode/mcp.json` or the
VS Code profile's `mcp.json`. That is a different format from native Copilot
configuration. See Microsoft's [MCP configuration reference](https://code.visualstudio.com/docs/agents/reference/mcp-configuration)
for compatibility and forwarding rules.

## Verify and use the tools

Open the intended chat session's MCP server controls, start VibeRails, and complete
any trust or tool approval prompts. Ask the agent to call `list_board_columns` and
check that the returned project is the intended one before allowing writes. A
server appearing in an installed list alone does not verify that chat can use it.

Examples:

- “Read card `VB-…`, its comments, and handoff, then summarize the remaining work.”
- “Search recorded history for how we fixed this error.”
- “Validate my staged changes against this repository's VibeRails rules.”

Pass the card key explicitly when updating a card from VS Code chat. Board writes
use the MCP client's identity; desktop activity is not a recorded terminal session.
Calling `validate_vca` runs a check; commit enforcement still depends on Git Guard
and the repository's installed hooks.

## Capabilities and limits

Board storage remains the normal local `~/.vibe_rails/board.db`. MCP runs with the
operating-system user's authority: the selected project is context, not an access
control boundary. Tools can discover other local boards and retrieve recorded
history. Their output becomes available to the chosen chat agent. Review tool
selection and approvals accordingly; some Board actions can trigger Automations
or send comments to connected issue trackers.

An MCP process can queue a saved launch with `run_launch`, but a VibeRails root
backend must be open for it to execute. `start_board_agent`, `request_review`,
session sharing, and terminal-specific controls require managed session context;
opening an ordinary VS Code MCP connection does not supply it. TokenSaver status
reports that no proxy is attached when that context is absent.

The MCP client owns the stdio process. Stopping the dashboard backend does not
itself stop a separately configured MCP server; stop or disable it in the MCP
client's controls. No background operating-system service is installed.

The HTTP `/mcp` endpoint requires both backend credentials and a live root backend.
Do not copy dashboard tokens into shared configuration or remove authentication
to connect VS Code. The stdio setup above needs no port or dashboard tokens.
