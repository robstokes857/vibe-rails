# VibeRails MCP in VS Code

Install [VibeRails](https://marketplace.visualstudio.com/items?itemName=viberails.vscode-viberails)
from the VS Code Marketplace and open a trusted workspace. The extension registers
one local `vb mcp` server per workspace folder. Registration works with the
dashboard closed and requires no manual configuration.

## Verify the connection

Run **MCP: List Servers** in the VS Code Command Palette. A folder named `my-app`
appears as **VibeRails (my-app)**. VS Code controls server startup and tool approvals.

For a read-only check, ask your agent to use VibeRails to list the Board lanes
for `my-app`. The `list_board_columns` result includes the project directory,
so you can verify which folder the agent used.

## Local behavior

Each server keeps its folder as its working directory when you switch editors.
Repeated names get numeric suffixes. Empty, untrusted and virtual workspaces
do not publish servers.

The extension uses the stable VibeRails installation when available, otherwise its
bundled executable. It resolves those paths on the user's machine and updates
its definitions as the installation or workspace changes. It clears inherited
VibeRails terminal identity and credentials. No dashboard token is exported and
no background operating-system service is installed.

The MCP client owns its server process, separately from the dashboard backend.
Board and history tools use the local user's data; a project is context, not an
access-control boundary. Pass explicit card keys for writes and review tool
approvals. Some Board actions can trigger Automations or update connected trackers.
Queued launches need an open VibeRails root backend to execute. Managed-session
operations keep their existing context requirements. This connection does not
record VS Code chat or route its model traffic through TokenSaver.

The hosted VibeRails MCP service is a separate integration.
