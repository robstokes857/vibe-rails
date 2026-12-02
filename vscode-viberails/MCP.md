# Use local VibeRails MCP in VS Code

In the browser dashboard, click **MCP Explorer → Add to VS Code** and install the
VibeRails extension when VS Code opens. The extension includes the server and
registers it automatically for your trusted workspace. You do not need the
VibeRails source code, a separate server install, paths, or a configuration file.

Inside the extension's dashboard, **Open VS Code Chat** opens Chat. Ask it to use
VibeRails, for example:

- “Show the lanes on this project's Board.”
- “Read card `VB-…` and summarize the remaining work.”
- “Search recorded history for how we fixed this error.”
- “Validate my staged changes against the VibeRails rules.”

VS Code controls server startup and tool approvals. For troubleshooting, find
**VibeRails (your project)** under **MCP: List Servers**. **MCP Servers – Installed**
is VS Code's list of saved server configurations; the extension provides its
server directly. No manual entry is needed.

## Local behavior

The server uses the workspace open on that machine. Each workspace folder has an
explicit server; changing the active editor does not retarget it. Repeated names
get numeric suffixes. Empty, untrusted and virtual workspaces do not publish servers.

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
