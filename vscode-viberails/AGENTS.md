# VibeRails VS Code Extension - Agent Integration

This VS Code extension provides seamless integration with VibeRails, a dashboard for managing AI agents, environments, and CLI configurations.

## Features

- **Embedded Dashboard**: Opens the VibeRails dashboard directly inside VS Code as a webview panel
- **Backend Management**: Starts the VibeRails .NET backend quietly after VS Code opens a trusted workspace (disable with `viberails.autoStart`). The root backend belongs to that VS Code window; closing the dashboard tab leaves it running, while Stop, the dashboard Exit button, and extension shutdown stop it
- **Status Bar Integration**: A `$(terminal) VibeRails` button in the bottom left opens the dashboard; a `$(close)` Stop item appears beside it while the backend is running
- **Activity Bar launcher**: The VibeRails play icon in the Activity Bar (`media/viberails-activitybar.svg`: the alpaca's silhouette with a play triangle for a face, one colour; VS Code draws it as a mask in the theme's colour) opens the **Launch** view, the side-bar twin of the dashboard's nav Play button. It groups the project's entries under **Agents and Quick Launches** and **Scripts** (the signed script library, VIBE-311), with counts and runtime labels; clicking a row runs it, and the view title offers Refresh, Customize list… and Manage automations. Deleted definitions are never listed. It works without an open dashboard tab once the backend is ready. When the backend is stopped the view shows an Open Dashboard button
- **Reviews requested of you**: a second view in the same container (VB-50 slice D) lists the review requests viberails.ai holds for the signed-in account, from the backend's cache (`GET /api/v1/review-inbox`). A row opens the dashboard's page; the inline Approve asks the backend to open the signing popup on its machine (the popup shows the request, rebuilds the tree from the repository and signs it there); the inline Reject asks for a comment here and posts it; the row's context menu offers Read on viberails.ai. Nothing in the extension signs or sees a key
- **Local Context**: Runs in the context of your current workspace folder for project-specific configurations

## Usage

1. Click the **"VibeRails"** button in the status bar (bottom left), or press `Ctrl+Alt+V` (`Cmd+Alt+V` on macOS)
2. The dashboard will open in a new VS Code panel
3. Manage your agents, environments, and rules directly from VS Code
4. Closing the dashboard tab keeps the sidebar and scheduled Automations available. Stop the backend with the `$(close)` status bar item, `VibeRails: Stop`, the dashboard's **Exit** button, or by closing the VS Code window

## Commands

- `VibeRails: Open Dashboard` (`viberails.open`) — starts the backend if needed and opens the dashboard panel
- `VibeRails: Stop` (`viberails.stop`) — closes the panel and stops the backend
- `Add to VibeRails Scripts…` (`viberails.addScript`) — Explorer and editor-tab context menu
  for local `.ps1`, `.sh` and `.py` files; the command palette uses the active editor.
  Opens the existing registration form with that path. A cold backend launch uses the selected file's
  workspace folder (or its containing folder outside a workspace). An already running backend
  stays in its current project; external files offer Global scope and explain how to use Repo.
  Existing visible registrations open by ID. Adding never signs or runs a script.
- `VibeRails: Run now` (`viberails.launcher.run`) — tree-row click and inline play icon in the
  Launch view; hidden from the palette because it needs the row as its argument. Actions are
  queued straight from the extension host (`POST /api/v1/runs` with the definition's stable ID; a
  status-bar message confirms "Queued." and the dashboard, when open, shows its usual toast).
  Agents and Quick Launches go to the dashboard (`launchDefinition`) for its template prompt, with
  an empty user message: the play icon and row click never ask for one (VIBE-334).
- `Run with message…` (`viberails.launcher.runWithMessage`) — runnable Agent and Quick Launch rows
  only (`contextValue` `launcherPresetItem`): an inline `$(comment)` icon left of play, and the
  row's context menu. Asks for the optional user message, then takes the same dashboard path.
  Hidden from the palette.
  Library scripts are handed to the dashboard too (`runScript` with the registration ID), because
  it owns the private script terminal and any run PIN prompt; the panel is revealed for that.
- `VibeRails: Refresh Launcher` (`viberails.launcher.refresh`), `VibeRails: Manage Quick Actions…`
  (`viberails.launcher.customize`) and `VibeRails: Manage Automations` (`viberails.launcher.manage`) —
  Launch view title actions. Customize and Manage open the dashboard when needed and hand it the
  flyout footer's actions (`openLauncherCustomize`, `manageAutomations`).
- `VibeRails: Refresh Reviews Requested of You` (`viberails.reviewInbox.refresh`) — the review inbox
  view's title action. `viberails.reviewInbox.open` (row click; posts `openReviewInbox` to the
  dashboard), `viberails.reviewInbox.approve` / `viberails.reviewInbox.reject` (inline on rows that can
  still be answered; `POST /api/v1/review-inbox/{reference}/approve` and `/reject` with the typed
  comment) are hidden from the palette because they need the row. Approve compares the request's
  repository name with the backend project's folder name
  (case-insensitive), shows a modal warning when they differ, and sends the confirmed project path
  to the backend; cancellation opens no popup. `viberails.reviewInbox.read` (context menu; opens the
  request's vetted viberails.ai page) is also hidden from the palette.

## Settings

- `viberails.autoStart` (default `true`) — start quietly in a trusted workspace, without opening the dashboard. Disabling affects future automatic starts; it does not stop a running backend. Explicit Stop remains stopped until the user opens the dashboard, enables auto-start again, changes workspace folders, or reloads the window.
- `viberails.startupTimeoutMs` (default `30000`) — how long to wait for the backend to start before giving up

## Architecture

The play icon and a row click launch a preset at once with an empty message. The
row's **Run with message…** action (VIBE-334) asks for **User message (optional)**
with a native input box first. Enter with no text launches normally; Escape cancels
before opening the dashboard. `launchDefinition` carries the bounded `userMessage`
string into the shared browser flow and immutable run snapshot. Custom template
variables still use the dashboard dialog; the message is never a preset edit.
Actions and signed library scripts do not ask for a message.

The Launch view reads the launch catalog, script library and shared Quick actions preferences.
`GET /api/v1/quick-actions/preferences` hides matching stable keys (`preset:<id>`,
`action:<id>`, `script:<registration-id>`) without disabling definitions. The title action
**Manage Quick Actions…** opens the dashboard's native visibility dialog via
`openLauncherCustomize`; every saved switch sends `launcherChanged` to refresh the tree.
Preferences also apply to the dashboard Play menu. Hidden items can always be restored in
that dialog, even when the tree is empty.

The Launch view keeps both catalog sources (VIBE-311). Saved definitions
come from `GET /api/v1/launch-catalog`. Scripts added with **Add to VibeRails Scripts…** live in
the separate signed script library, `GET /api/v1/python-scripts`; a view that reads only the
catalog shows none of them. Only signed scripts are listed, as in the dashboard's Quick
actions; an unsigned one is signed from the AI Agents page or its workbench first. A library
that cannot be read leaves the definitions listed. The catalog also returns deleted (retired)
definitions for their history: `visibleLauncherItems` drops them, as the browser does.
Saved Actions are also omitted from the Launch view and shared customization dialog;
they remain available in AI Agents and Board pickers.

The extension consists of these components plus a shared constants module:

1. **Extension** (`extension.ts`) - Main activation logic, command registration, bootstrap/health handshake, the Launch view's wiring (`registerLauncherView`)
2. **Backend Manager** (`backend-manager.ts`) - Manages the .NET backend server lifecycle
3. **Webview Panel Manager** (`webview-panel.ts`) - Handles the VS Code webview panel and content; `postWhenReady` holds host → dashboard messages until the page's bridge is installed
4. **Launcher view** (`launcher-view.ts`) - `LauncherTreeDataProvider` plus the pure catalog rules (`normalizeLauncherItems`, `normalizeLibraryScripts`, `visibleLauncherItems`, `isLauncherItemRunnable`, `launcherEmptyMessage`: they mirror `launch-menu.js` and `libraryScripts` in `wwwroot/js/modules/launch-presentation.js`, keep them in step) and `runLauncherItem`, all driven through injected dependencies so they are unit-tested without a backend
4b. **Review inbox view** (`review-inbox-view.ts`) - `ReviewInboxTreeDataProvider`, the pure rules (`normalizeReviewInbox`, `reviewInboxMessage`, `canAnswerReviewRequest`, `isReviewRequestPageUrl`; wording kept in step with `wwwroot/js/modules/review-inbox-view.js`) and the `approveReviewRequest` / `rejectReviewRequest` / `readReviewRequest` actions, all through injected dependencies and unit-tested in `review-inbox-view.test.ts`
5. **Backend API** (`backend-api.ts`) - `requestJson` for authenticated host → backend calls (session + tab headers, `ErrorResponse { error }` surfaced as `BackendRequestError`). Must not import `vscode`. The shutdown ladder keeps its own never-throwing `postShutdown`
6. **Constants** (`constants.ts`) - Command ids, token header names, backend paths, timeouts. Must not import `vscode`.

The Launch and review views depend on `viberails.backendReady`, independent of the dashboard panel. `startBackend` coalesces automatic and manual starts through the entire bootstrap/health handshake and immediately exchanges the expiring bootstrap code for process-lifetime tokens. Stop cancels startup, closes the panel and immediately begins backend shutdown. Cancellation releases in-flight callers and guards late startup continuations, including launches deferred past the extension host's five-second deactivation deadline. Backend exit clears readiness and sidebar data; opening the dashboard retries with a new process. Closing only the editor tab preserves the backend. Trees refresh on backend readiness, visibility, Refresh, and their existing dashboard notifications. No OS service or startup registration is involved. In a multi-folder workspace, automatic startup chooses the active editor's folder, falling back to the first workspace folder; the running backend retains that project until stopped.

`sidebar-tree-view.ts` binds trees only when the workbench's command registry contains
the contributed `<viewId>.focus` command. An extension update can restart its host with
new code while the window retains the previous manifest's views. Calling `createTreeView`
for a new view then produces an asynchronous VS Code error notification, even though the
new manifest on disk is correct. Keep providers and commands available, skip that tree's
binding until the next window reload, and do not replace this check with a try/catch or
an arbitrary startup delay.

### MCP provider

`mcp-provider.ts` registers the manifest's `viberails.mcp` definition provider. It
supplies one stdio `vb mcp` server per trusted filesystem workspace folder with an
explicit `cwd`; editor focus never changes a server's project. Empty, virtual and
untrusted workspaces have no definitions. Executable selection mirrors
`InstalledVibeRails`: prefer the absolute fixed per-user install, otherwise the
current bundle. Never persist a bundle path in client configuration. File and
workspace changes refresh discovery; the binary's size/mtime supplies its version
token. The MCP client owns startup, approvals and shutdown independently of the
dashboard backend. Do not add an OS service or auto-start a server from discovery.
Labels are unique case-insensitively, matching VS Code's collision policy; repeated
names get numeric suffixes, not full machine paths.

Definitions blank known tool/proxy context variables and every inherited
`VIBERAILS_*` variable. Empty strings survive Copilot forwarding; a null removal
may not. Do not pass the launching terminal's identity or credentials into VS Code
MCP. Normal desktop tools remain available; managed-session tools require their
existing context. See [MCP.md](MCP.md) for supported setup and capabilities.

The dashboard's `__viberails_openMcpChat__` sends only `openMcpChat`. Its host handler
executes the fixed `workbench.action.chat.open` command without arguments or a
prompt. The browser dashboard links to this packaged extension's native install
page; neither flow exports paths or asks for manual server configuration. Extension
definitions are discoverable through **MCP: List Servers**, independently of saved
entries in **MCP Servers – Installed**.

### Webview bridge

Backend startup logs only whether `OPENAI_API_KEY` exists in the extension host environment;
never log its value. The backend inherits that environment. The embedded terminal's login
shell can additionally load shell-profile variables, so this diagnostic alone does not prove
whether the eventual CLI has a credential or whether it can authenticate.

The dashboard and the extension talk through injected globals, not DOM structure:
`__viberails_VSCODE__`, `__viberails_close__`, `__viberails_setTitle__`, and
`__viberails_openFile__` (opens a path in an editor tab beside the panel — the Python
scripts section uses it instead of its in-app Monaco editor), and `__viberails_openExternal__`
(opens the account sign-in page in the user's browser). The dashboard
feature-detects each one, so an older extension host degrades instead of breaking.

Script import uses `__viberails_scriptImportReady__` and
`__viberails_scriptImportReceived__` for the dashboard-to-extension handshake. The extension
sends `{ command: 'importScript', requestId, path }` only after the dashboard installs its
handler. Receipt is acknowledged before user input, so the startup timeout never times out
an open form. Concurrent requests preserve the first dialog; closing rejects pending delivery.
The dashboard calls the existing root-only authenticated import API through its shared controller.

The Launch view reuses that readiness signal: `WebviewPanelManager.postWhenReady` queues
`{ command: 'runScript', name }`, `{ command: 'openLauncherCustomize' }`,
`{ command: 'manageAutomations' }` and `{ command: 'automationQueued', jobId, message }` until the
page has posted `scriptImportReady`, which is why `app.js` installs `setupVSCodeLauncherBridge`
(`wwwroot/js/modules/vscode-launcher-bridge.js`) before `setupVSCodeScriptImport`. The dashboard
answers with `__viberails_launcherChanged__` (posts `{ command: 'launcherChanged' }`) after it saved
or reset the launcher list, reloaded its Automation catalog, or saw a script's id, display name,
file name or approval change (the bridge follows `PythonScriptsController.onStateChange`), and the
view re-reads the catalog.

The host sends `{ command: 'hostVisibility', visible }` on panel visibility changes and
when `scriptImportReady` arrives. A retained webview behind an editor still reports
`document.hidden === false`, so the dashboard combines both states through `app.isUiHidden()`.
Board, Jobs, card-check, lane and script-workbench pollers subscribe to `app.onUiVisible`
for a refresh on return. This does not change terminal transport or lifecycle behavior.

A tree row's command is delivered once for a click and again for a double-click, up to the OS
double-click time later. `runLauncherItem` keeps the row in its guard set for
`LAUNCHER_CLICK_COOLDOWN_MS` (1 s) after the run settles, not only while it is in flight, so a
quick run cannot be queued twice; the backend rejects the overlapping run otherwise.

`external-sign-in.ts` accepts only `https://viberails.ai/link`, optionally followed by the strict
public user-code fragment `#code=ABCD-EFGH`, (VB-50 slice D) a review request's own page
`https://viberails.ai/Reviews/requests/rvw_<32 lowercase hex>`, and the Billing page
`https://viberails.ai/Billing`, optionally naming the Pro feature that asked
(`?feature=remote-boards`: lowercase words joined by hyphens, never an identifier), before calling
`vscode.env.openExternal`. The review inbox view also posts `{ command: 'openReviewInbox' }` through
`postWhenReady`, which the dashboard answers by opening its `review-inbox` page. Reject other schemes, hosts, paths, explicit ports, credentials,
queries and any other fragments. The dashboard stays in its webview; account authentication runs in
the external browser. The website clears the fragment before login and automatically POSTs the
public code with its antiforgery token. Users still approve the request; API keys and device secrets
remain in the backend and never enter bridge messages. No URI callback handler is needed.

### Backend Server

- Automatically finds and starts the VibeRails backend
- Uses dynamic port allocation to avoid conflicts
- Announces itself on stdout with a single `vs-code-v1=<bootstrapUrl>` line
- Runs in the context of your workspace folder
- Shutdown ladder: `POST /api/v1/shutdown` → close stdin → `taskkill /T /F` (Windows) or `SIGTERM`/`SIGKILL`

### Authentication

- The bootstrap code in the URL is **single-use with a two-minute expiry**. Retry only `ECONNREFUSED`, which proves the request was not accepted; timeouts, resets, and HTTP responses may all occur after the code was consumed.
- The resulting session and tab tokens are instance-wide and valid for the whole backend process lifetime. They are sent as the `viberails_session` and `viberails_tab` headers; every `/api/*` route requires both.

### Security

- Content Security Policy (CSP) enforced for webview
- Session credential variables and the VS Code API object stay inside the injected IIFE.
  Fetch headers and WebSocket credential subprotocols are added only for the exact backend
  origin (including its scheme and port); requests to resource or external origins pass through.
- CORS configured for localhost and vscode-webview origins
- No inline scripts - all event handlers use proper addEventListener
- Every notification goes through `notifications.ts` (`showInfo`, `showWarning`, `showError`,
  `confirmWarning`), which shows the message as plain text. VS Code renders `[label](command:…)`
  in a notification as a link that runs the command, and messages here carry reviewer comments,
  repository and definition names and backend errors. Never call `vscode.window.show…Message`
  directly; `notification-text.test.ts` fails on it (VIBE-310)
- The `fonts.googleapis.com` / `fonts.gstatic.com` CSP entries are load-bearing: `assets/bootstrap.min.css` `@import`s the Lato family, which HTML `<link>` stripping does not remove

Session replay needs `frame-src 'self'` to load VS Code's empty same-origin frame shell
before writing its template. A `srcdoc` frame cannot resolve local resources through
VS Code's service worker. The replay frame explicitly retains the parent CSP; keep the
real-webview regression in `src/test/suite/session-replay-webview.test.ts` when changing it.

Board spelling is opt-in through Settings > General > **VS Code Spell Check** (default false).
It is owned by the shared frontend (`board-spelling.js`), with a lazy offline
English dictionary ES module in `assets/spellcheck`. VS Code disables native Electron spell
checking; do not rely on a field's `spellcheck` attribute or loosen the content policy.
`src/test/suite/board-spelling-webview.test.ts` verifies dictionary loading under the production
CSP, native correction/undo and disposal in a real webview. Keep the assets in packaged wwwroot.

Markdown attachments use the shared, read-only Preview/Source viewer and a locally bundled
markdown-it ES module. HTML stays disabled and images stay inert; never relax the webview
CSP for uploaded content. `src/test/suite/board-attachment-webview.test.ts` covers renderer
and stylesheet loading under the production policy, safety, source preservation and focus.

### Load-bearing manifest entries

The `shift+enter` and `escape` keybinding entries in `package.json` (including the one whose `command` is the empty string) exist to stop VS Code from swallowing those keys inside the webview terminal. **Do not remove or "clean up" any of them.**

## Development

To build and test the extension, from the repository root:

```powershell
.\Scripts\test-vscode-extension-smoke.ps1
```

This builds the .NET backend, stages the bundled binaries, compiles the TypeScript extension, and runs the Electron smoke test against a real backend. It does not package or install a `.vsix`.

For an interactive loop, open `vscode-viberails/` in VS Code and press **F5** to launch an Extension Development Host.

After compiling TypeScript, `node vscode-viberails/out/test/runMcpTest.js` from the
repository root runs the provider and webview suites in a fresh VS Code profile
with a separate `COPILOT_HOME`, an empty customer workspace outside this repository,
and dashboard auto-start disabled. It makes a real
read-only Board call through VS Code's MCP client using the installed/bundled
binary, then stops that server. Set `VIBERAILS_VSCODE_CLI` to an absolute editor
executable outside the runner's default Windows install location. This does not
install a VSIX or validate an LLM conversation. The normal smoke suite skips that
live MCP call unless `VIBERAILS_MCP_SMOKE=1`.

`npm run test:board-drag` runs the production Board in an isolated VS Code Development Host
with synthetic API data and no backend. Install `UITests` dependencies first; the harness uses
its Playwright CDP connection but sends raw mouse events, without native-drag interception.
It checks a pointer-mode drag, a lane repaint during dragging, the next drag, and that no
native `dragstart` fires in the webview. The original
bug destroyed Sortable's active element during repaint, then threw from `_onDrop` without
saving the move. Artifacts go to `.vscode-test/board-drag-*.json` and `.png`.
`VIBERAILS_VSCODE_CLI` may select a standalone VS Code executable when the installed editor is
updating. Optional `VIBERAILS_DRAG_BASELINE` points to an exported original `board-controller.js`
for the before/after comparison; it is loaded only as test code in that synthetic webview.

### Dependency overrides

The `minimatch` `^11.0.8` and `glob` `^14.0.6` overrides keep the dev-only tooling on patched versions. The overrides originally addressed GHSA-g3hv-75wg-m249 (Dependabot #47): `@vscode/vsce` and `mocha` still declare `minimatch ^10`, and `mocha` declares `glob` 13. glob 14 is the first glob line built on minimatch 11, so the two move together. VIBE-387 raises the minimum versions for GHSA-cf2h-pxjq-68xw, GHSA-c859-jr93-m5j4, GHSA-hqmv-qgp3-jx75 and GHSA-qxr8-q827-836c (Dependabot #50–52).

vsce matches `.vscodeignore` with minimatch, and the per-target `!bin/<target>/**` re-include goes through the same negation path. The original `win32-x64` VSIX comparison with and without the overrides was byte-identical apart from `package.json`; recheck package contents when updating them. The test runner adds files with `mocha.addFile`, so it never calls minimatch. Drop both overrides once the installed `@vscode/vsce` and `mocha` dependency ranges allow patched minimatch 11 and glob 14 versions without them.

`@vscode/vsce` 4 no longer installs cheerio, which pulled in `css-what` 6 (GHSA-4x64-245j-54h4, Dependabot #55); the fix is in `css-what` 8.1.0, an ESM-only major release that `cheerio-select` 2.1.0 (`css-what ^6`) does not allow, so an override was not the safer route. vsce 4 also lists files with tinyglobby instead of glob. A `win32-x64` VSIX packaged with 3.9.2 and 4.1.1 was byte-identical apart from `package.json`.

## Agent Management

The extension integrates with VibeRails agent system:

- **Agents**: Custom AI configurations with specific instructions and rules
- **Environments**: Isolated CLI environments (Claude, Codex, Antigravity, Copilot, OpenCode, etc.) with unique settings
- **Rules**: Per-agent behavioral rules and constraints
- **History**: Session tracking and management

Rule files (`vc.rules.md`) live in the **project (git repository)**, not under `~/.vibe_rails/`. Environments, session history (`state.db`), and sandboxes are stored under `~/.vibe_rails/`.

---

*Last checked: 2026-08-06T17:54:34Z by opencode (glm-5.2)*
