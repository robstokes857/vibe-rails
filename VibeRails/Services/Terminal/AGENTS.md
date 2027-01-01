# Terminal Service

Current implementation reference for `VibeRails/Services/Terminal`.
Verified against source on 2026-08-01.

## Terminal change review

The repository's terminal signing rules have been removed; adding a narrower signing
policy is deferred. Read the [terminal review checklist](../../../docs/terminal-change-review.md)
before changing behavior. Existing nested `vc.rules.md` checks still apply.

## Scope
This folder owns PTY lifecycle, session tracking hooks, local WebSocket viewer handling, and remote relay integration.

Board discussion continuation (VIBE-291) does not alter PTY ownership or launch a second CLI.
After explicit implementation authorization, `attach_board_session(work=true)` records `chat_work`
on that card's existing session link. Board running indicators still require the exact session ID
from the root's live tab probe; an attachment or a stale tab ID is not evidence of liveness.
Stdio MCP has no such probe, so an unconfirmed end is reported as unknown, not ended.

Primary files (reorg'd into subdirectories):
- `Services/Terminal/Pty/Terminal.cs`, `KeyTranslator.cs`, `ShellCommandBuilder.cs`
- `Services/Terminal/Core/TerminalRunner.cs`, `TerminalSessionService.cs`, `TerminalStateService.cs`, `TerminalTabHostService.cs`, `ChildParentWatchdogService.cs`, `NativeConsoleGeometry.cs`, `UnixConsoleInput.cs`
- `Services/Terminal/Protocol/TerminalIoRouter.cs`, `CodexWindowsInputRewriter.cs`, `TerminalControlProtocol.cs`, `TerminalGridSerializer.cs`, `TerminalTextSanitizer.cs`, `TerminalTextWithControlPart.cs`
- `Services/Terminal/Remote/RemoteTerminalConnection.cs`
- `Services/Terminal/Consumers/*.cs`
- `Services/Terminal/Observers/*.cs`
- `Services/Terminal/Sessions/*.cs` (session activity state, output writer, resize coordinator)
- `Services/Terminal/Commands/CommandService.cs`
- `Services/Terminal/Interfaces/*.cs` (interface contracts, namespace stays flat)

Related routes/UI:
- `Routes/TerminalRoutes.cs`
- `wwwroot/js/modules/terminal-multitab.js`

Remote relay server: the application directory in the sibling `VibeRails-Front`
repository. Its local checkout location is developer-specific.

## Core Architecture

### CLI update notices

A CLI that announces its own update on screen is offered as a popup, the same way for every CLI.
The code is in `Services/Terminal/Updates/`:

- Every eligible managed tab watches for updates automatically. `TerminalRunner.AttachCliUpdateObserver`
  checks the CLI and platform independently of App settings. The installer only starts when the
  user clicks the update button.
- `CliUpdateObserver` does the watching, once for all CLIs. `TerminalRunner` attaches it to a
  managed tab's existing backend emulator before the read loop starts (not to a native console).
  It reads the rows a write changed and never touches the PTY stream: no byte is read, changed or
  added. It watches the first two minutes of a session (`StartupWindow`) and stops at the first
  notice or on any failure. A notice a CLI first shows later is found the next time that CLI is
  launched; a running session is not watched for its whole life (owner decision, 2026-12-04).
- A `CliUpdateRecognizer` says what one CLI's notice looks like. `CliUpdateRecognizer.For(llm)`
  lists them; a CLI without one is not watched.
  - `CodexUpdateBanner`: the seven-row box Codex draws when its TUI starts. Checked against
    Codex 0.172.0. Its version row is read from the words `Update available!` on: what comes
    before them (✨ and a hair space) is not compared, so an emoji measured differently or a
    stale cell beside it cannot hide the box (VIBE-391).
  - `ClaudeUpdateNotice`: the line `Update available · run <command>` that Claude Code
    right-aligns beside its prompt for a Homebrew or winget install, with an optional
    ` (auto-update failed)`. It names no versions. As for Codex, nothing left of the words is
    read (a cell Claude Code did not repaint can hold anything). Claude Code also checks every 30 minutes
    while it runs; that is not a reason to watch longer. Checked against Claude Code 2.1.336.
- A session is not watched at all when no copy of its CLI can announce an update VibeRails
  offers (`CliUpdateRecognizer.ForNewSession`, `SetupToolCatalog.MayAnnounceUpdate`). Claude Code
  shows its notice only from a Homebrew or winget copy; its native and npm builds update
  themselves, so a machine with only those gets no watch. The copies are found with file checks
  (`SetupToolProbe.FindInstalls`), never by running the CLI. When no copy is found, or a link
  cannot be read, the session is watched: the tab's shell may know a PATH this process does not.
  Codex announces from any copy and is always watched.
- The command in the notice must be an update route in `SetupToolCatalog` for this platform
  (`MatchUpdateCommand`, compared exactly). The notice then carries the catalog's tool ID, method
  ID and command text, never text read from the terminal.
- The live session keeps the notice for status reads (`cliUpdate` on the status and tab-list
  responses). `cli_update_available` carries the same `CliUpdateNotice` through the app event
  relay. The popup (`wwwroot/js/modules/cli-update-offer.js`) stays outside the terminal stream
  and opens the private Setup window on a click.

To cover another CLI: add a recognizer, list it in `For`, and add its commands to the catalog's
update routes (with `InstalledUnder` when the CLI announces only from a package manager's copy).
The notice, status field, event and popup need no change.

Three rules that are easy to break:

- The observer runs inside the emulator's write, on the PTY read loop. On the bundled console
  host the rest of the PTY chunk and its device queries are fed after that event, so an exception
  there must not escape. `CliUpdateObserver` catches everything and stops watching.
- Read rows with the emulator's `GetRowText` (`TerminalEmulator.Terminal`), which reads the live
  grid. Do not take a snapshot of the whole grid on each render: the watch covers startup,
  when a CLI repaints the most.
- A recognizer needs the complete notice in its place on the screen (the whole box; a
  right-aligned line), because a reply or a file listing can contain the same words.

`SessionStartedUtc` on the notice is when the watch began. A session that started before an
update still runs the old version and keeps announcing it, so the popup ignores notices from
sessions older than the last update it installed.

Tests: `CliUpdateObserverTests`, `AppSettingsCliUpdateOffersTests`, `SetupToolCatalogTests`,
`SetupToolProbeTests`, `cli-update-offer.test.mjs`, `settings-controller.test.mjs`,
`UITests/tests/terminal-cli-update.spec.js` (static config `playwright.terminal-input.config.js`).

### Agent self-completion and terminal menu (VIBE-49)

`end_agent_session` schedules only the calling CLI's current PTY for closure after 30 seconds.
It remains available to every managed terminal session. Ordinary card work/review prompts and
`complete_board_agent` do not tell the agent to close after reporting completion; a pending user
answer or approval should leave the conversation open. Lane Automation and standalone native
Agent prompts explicitly request closure after all assigned work and handoffs are finished.
Native Quick Launches do not receive that instruction. A code review an agent starts with
`start_board_agent` is not an ordinary review session: nobody watches it, so its prompt requests
closure as a lane Agent's does (VIBE-386, below). The initial Board nudge only asks for a
ready-to-help reply. These prompt distinctions do not restrict the MCP capability or change the
existing inactivity cleanup below.
Reports, handoffs, card moves and `complete_board_agent` must precede it; it is the last tool
call before the final response. `AgentSessionEndScheduler` is process-local, repeats retain the
first deadline, and `CompleteAgentSessionAsync` rechecks the exact session under the lifecycle
gate. It also handles native Worker PTYs. `Terminal.CompleteByAgent` uses normal exit/drain
bookkeeping and logical exit code zero so later workflow actions can proceed; this is never a
review approval. An already exited/failed PTY keeps its original outcome. Disposal cancels timers.

VIBE-78 appends `Terminal closed because the agent called end_agent_session` to raw logs and
replay only after PTY disposal has quiesced the final output dispatch. Reader waits before and
after provider disposal are each bounded to one second. If a provider leaves a read pending,
the subscriber lock joins any dispatch in progress and bars late output/close callbacks before
recording finalization; disposal never waits indefinitely for pipe EOF. `SessionOutputWriter` writes
this footer after all buffered frames; no live PTY, emulator or viewer receives synthetic bytes.
Web sessions announce `agent_session_closed` after recording completion and environment post-exit
steps. The parent serializes exact-session validation/removal with tab starts, then emits
`agent_terminal_closed`. Transient status failures retain the one-shot close request and retry
outside the gate, with a delay that doubles from one second to a 30-second cap; every retry
rechecks the original child object and session.
Replacement/uncertain starts invalidate it, and service disposal cancels retries.
Only that host/tab is removed; recordings and Board links remain.
Ordinary exits keep their tabs. Native Workers record the footer without closing a containing
Automation workflow. Tests: `CompletedTerminalOutputTests`, `SessionOutputWriterTests`,
`AutomationTabCapacityTests`, `terminal-automation-menu.test.mjs`.

Prompt-bearing launch presets also close after two minutes without PTY output, except
manual terminal-picker launches (`LaunchSnapshot.IsInteractiveTerminal`). Those use
ordinary interactive tabs and stay open while idle, like base CLI and Quick Launch tabs.
`AgentIdleConsumer` attaches in `TerminalRunner.CreateSessionAsync` for both tab and native
launches, after startup output and before the read loop. Every nonempty output chunk resets
the deadline; Quick Launches, plain CLI sessions and Actions have no such monitor. The timer
captures only that PTY, is disposed with it, and never cancels another run or the root host.
Idle completion uses the same process-tree kill, bounded drain, recording finalization and
tab-close event as explicit completion, with its own recording footer. Natural failures keep
their exit code, and neither kind of completion supplies a review verdict.
Tests: `AgentIdleConsumerTests`, `CompletedTerminalOutputTests`, `TerminalProcessExitTests`.

**Reviewers an agent starts (VIBE-386).** A code review started through `start_board_agent` runs
unattended, like a lane review agent. Its host is an Automation entry in the robot menu and never
a tab chip, and it owns the same two-minute idle deadline, with or without a preset:
- A base CLI reviewer has no Job or launch run. `CreateAgentReviewTabAsync(reviewId, name)` gives
  its host a session-only `AutomationTabState`: the tab list reports the review id as `jobRunId`,
  the menu marks it finished when its own session is no longer active
  (`HasEndedSession`), and the scheduler's close pass removes the host once that session has ended
  and its recording is flushed (`CheckReclamationAsync(ISessionStore, …)`). An unavailable child,
  a start in flight and an unconfirmed start keep the host, as for every Automation host.
- The idle deadline for that session is `StartTerminalRequest.CloseWhenIdle`. Like `Start`, it is
  server-only: the root sends it in the private `X-VibeRails-Close-When-Idle` header, only a
  terminal tab's process honours it, and the JSON body cannot set it.
  `AgentIdleConsumer.Attach(…, unattended: true)` attaches the monitor.
- A saved Agent reviewer is a launch run with `LaunchExecutionContext.Unattended`; the dispatcher
  creates its host with `CreateLaunchTabAsync` although its trigger is `board`.
- **A menu host gets its identity when it is created, never afterwards.** `CreateTabCoreAsync`
  attaches the `AutomationTabState` before the host enters the tab list. The dispatcher used to
  create an ordinary tab and mark it in a second call; a Terminals page that loaded in between
  drew a tab chip for a lane Agent or reviewer until the next menu refresh. Do not add a method
  that marks an existing tab.
- `end_agent_session` and the idle deadline close the host through the agent-close path above.
  The scheduler pass covers a session that ended any other way.
See [the Board guide](../Board/AGENTS.md#reviewers-an-agent-starts-vibe-386) for who counts as an
agent and what does not change.

CommandService supplies process-local `VIBERAILS_AGENT_CONTROL_*` contact credentials after
custom Environment fields, independently of proxy settings and inherited root tool API routing.
Codex forwards their names to its MCP subprocess; credential values never enter launch argv.
The tool uses the existing backend listener at `POST /llm/control/agent/end-session`, behind
the normal session/tab gate plus exact current-session validation. No background host is added.

The tab list exposes `automationCompleted` only for the matching run/outer session, protected
against concurrent and uncertain starts. The robot menu hides completed workflows even while
their wrapper shell remains alive; the existing guarded cleanup below owns actual teardown.
Child status reads have a two-second deadline, so one stalled host cannot freeze every row at
Running. Unknown hosts remain Unavailable; ordinary tabs and recordings are retained.

### Completed Automation output (VB-60)

VIBE-34 supersedes the retained-host policy: each root scheduler closes completed Automation
hosts on its normal ten-second pass. `CloseCompletedAutomationTabsAsync` shares the existing
reservation/validation with capacity reclamation: the run must be terminal, its exact outer
session inactive, and the recording ended (including final output flush). Starting, unavailable,
racing session starts and ordinary interactive tabs remain untouched. Completion emits the
existing `automation_terminal_closed` event, disposing any open viewer and removing its tab.
The close pass does not take the tab-creation gate (`TryReserveForReclamation` already makes each
close exclusive), stops confirmed hosts concurrently, and logs a failed close instead of throwing;
the scheduler also isolates the pass, so a stuck child never delays new tabs or skips reaping,
enqueueing and launching.
VIBE-45 adds the lingering-wrapper rule to the same check: when the run row is final but the child
still reports the run's *own* outer session as active more than `AutomationTabState.LingeringSessionGrace`
(60 s) after `EndedUtc`, the pass closes the host anyway. A `pwsh … vb --job-run …; exit` wrapper whose
workflow has returned has nothing left to say, yet while its PTY lived the robot menu truthfully showed
the finished agent as Running until someone dismissed it or the root exited. The close goes through
`DeleteTabAsync`, so the session is stopped first (recording finalized) and then the child's whole
process tree is torn down; a run that ended moments ago is left to exit by itself, and a Running run
or any session other than the run's own is never touched. Tests: `AutomationTabStateTests`,
`AutomationTabCapacityTests`.
Recordings and Board links remain available through Replay. Automation-launched Workers alone
receive instructions to put progress logs and final results in Comments on every target card.

The existing authenticated snapshot route returns the snapshot when inactive, and a new session clears it.
The finished snapshot renders as a read-only main screen without mouse/input reporting modes.
Live PTY bytes and live snapshot semantics remain intact. CLI-private full-screen history that
never entered terminal scrollback cannot be reconstructed from this snapshot; Replay remains
the durable recording path after a host is dismissed or the app restarts.

Snapshot serialization must move every retained history row out of the viewport before using
absolute cursor positions to paint the final screen. Verify the rendered history and screen
row by row; finding the text in the raw ANSI bytes does not prove xterm retained it. The same
serializer serves live reconnects, so preserve its mode restoration and cursor behavior.
Check how each cell is drawn too, not only where it sits. A row is written cell by cell, and an
attribute that ends is written as a reset followed by that cell's own colours, because no SGR
code ends exactly one attribute (`BuildSgr`). Before that an attribute was switched on and never
off, so it ran to the end of its row: text inside Codex's dim box border came back dim, and
plain text after a bold word bold. Not carried: blink (the emulator records SGR 5 and 6 as one
flag and xterm.js acts on 5 only) and OSC 8 hyperlinks, which the emulator does not keep, so a
link loses its underline and its target.
`UITests/tests/terminal-snapshot-fixtures.cjs` generates synthetic snapshots through production
capture code for the headless xterm and browser tests; it requires the .NET SDK.

Completed-viewer disposal invalidates its pending snapshot request even during `writeAsync`.
Each activation owns its request; an older write/fetch/finally must not complete or clear a
newer activation. Check session identity and liveness after both asynchronous boundaries.

### Native script Automation recordings (VB-29)

`JobScriptSessionRecorder` creates a normal Shell session for a native script-only workflow;
terminal-tab workflows already have an outer PTY recording and do not create another one.
Script output uses `SessionOutputWriter.EnqueueLine` to preserve each stdout/stderr line's
arrival timestamp in raw logs and replay frames. It uses the existing coalesced batch/retry
policy, so scripts do not introduce one SQLite transaction per output line. The Jobs runner
flushes and closes the recording with the actual outcome, including cancellation and timeout.
The run and lane-triggering Board card reference the same session ID. No history backfill runs.

### Board launch options and input sequences (2026-09-14)

`StartTerminalRequest.BaseLlmOptions` carries typed model/effort/start-mode/YOLO/speed choices only for
base CLIs. `BaseLlmOptionsBuilder` validates these at both board save/launch and the terminal
child, producing discrete argv without changing physical CLI config. Saved environments
keep their own arguments. Every startup mode the UI offers becomes a real CLI argument at spawn
(`--permission-mode`, `--mode`, `--agent`). **Codex has no
startup mode**: `/plan` is a TUI command with no launch flag, and the handshake that used to type
it — wait for the composer, send `/plan`, paste the task, press Enter — was removed 2026-09-15.
**OpenCode and its fixed-model variants** (2026-11-03): the stored `--agent build|plan` — and the
model `--model provider/model`, plus `--pure` — are lifted out of argv by
`CommandService.PrepareSessionAsync` and re-expressed through the `OPENCODE_CONFIG_CONTENT` env
var (`default_agent` / `model` keys) and `OPENCODE_PURE`, because no released OpenCode v2 binary
accepts those TUI flags; such launches also get `--standalone` so a shared v2 background service
cannot keep a stale config.
Session options are set at spawn time or not at all; nothing types into a running TUI. A mode
stored on an older Codex card is dropped by `BaseLlmOptionsBuilder`, not rejected, so those cards
still launch. YOLO is a separate, explicit card toggle translated into the provider's native
launch flag (`--dangerously-bypass-approvals-and-sandbox`, `--dangerously-skip-permissions`,
`--yolo`, or `--auto`); it defaults off and never rewrites a provider configuration file.

Codex Board speed is Default (inherit CLI settings), Fast or Ultrafast. An explicit supported
model is required for a speed override; `CodexModelCapabilities` validates it and
`BaseLlmOptionsBuilder` emits `-c service_tier=fast|ultrafast -c features.fast_mode=true`.
`CodexSpeedConfig` shares the configuration keys with saved Environments. Both backend validation
and `llm-model-catalog.js` read `wwwroot/js/modules/codex-model-capabilities.json` (embedded in the
backend assembly). Update that file using the model-update checklist in
`vibe-books/custom_envs/CLI_OPTIONS.md`. Speed is optional JSON in existing Board options;
older cards need no migration. Account eligibility remains enforced by Codex.

The App settings Context tab's **Vibe Board Nudge** defaults on for built-in LLM launches and
Agent presets, including Quick Launches. `CreateVibeStoryTracking` stores that choice. Legacy
custom environment launches always have the Nudge off. The retired
`CreateVibeStoryTrackingCustomEnvs` value is retained in settings files for older versions.
When a managed LLM launch has no nonblank initial message or continuation summary,
`CommandService` uses optional story-tracking guidance as its default prompt if that launch's
Nudge is on. **App context** and **Board context** follow the Nudge, including for explicit tasks,
Agents, Automations and continuations. **Project context** follows the Git repository regardless
of the Nudge. `ContextLevels` composes applicable instructions as App, Project, Board,
Card and Card type in a single block. These settings live behind `IBoardStore` in board.db.
Browser launches carry the currently selected board; native launches without a board selection use
the project's first existing board; App context applies with no project or board at all. A card
launch already carries its context block in its prompt and sets
`ContextIncluded`, so the child adds nothing. A card-triggered Automation Worker gets the same block
from `CliLoop` (`ComposeAutomationPrompt`'s `userContext`) and passes `contextIncluded` through
`RunCliWithWebAsync`. Empty levels send nothing. Task/summary precedence is
preserved. The default tracking guidance
tells the agent to reply only that it is ready to help (no tools, work, or invented request) and
then wait for a user task. Story creation stays discretionary. For subsequent work on a Manual
card, the nudge shares the [Board handoff instructions](../Board/ARCHITECTURE.md#launch-prompt-activity-and-automation-discovery-2026-09-24).
The agent moves the card when ready and verifies the lane and Automation result before reporting
review status. The manager owns moves on Agent cards.

The nudge also tells agents to call `validate_vca` before committing, request human approval for
intentional STOP exceptions with `request_stop_bypass(reason, commitMessage)`, and check
`get_stop_bypass_status` before retrying the unchanged staged snapshot. Never substitute
`--no-verify`; missing tools indicate a runtime/version mismatch to report. This guidance does
not turn the initial ready-to-help message into a task or grant approval for a STOP exception.
This uses the normal provider prompt argv, never TUI input or rewritten provider
config. Disabling it affects new sessions. It does not set `AuthorizeBoardTools`, grant tool
permissions, remove explicit Board instructions, or apply to plain shell sessions.

Start work also sets `StartTerminalRequest.AuthorizeBoardTools` for base and saved-environment
launches. It is excluded from JSON in both directions; the authenticated root-to-child request
carries the decision in a server-set header. It defaults to false elsewhere and travels through TerminalRoutes,
TerminalSessionService, TerminalRunner and CommandService. The launch prompt explicitly
authorizes the Board workflow for every provider. `Commands/BoardMcpAuthorization.cs` grants
only the reviewed Board tools and own-session completion tool in `ToolNames`, using exact per-tool rules. Unrelated
MCP tools retain their normal approval policy. Never add a server-wide grant: future tools must
be reviewed individually before they enter this allowlist.

CLI descendants receive scoped credentials, never the dashboard's process pair.
`AgentCredentialService` rotates root tool contacts per launch and binds them to a confirmed,
active tab session. Proxy/control contacts rotate per PTY session and are revoked on exit.
The root-to-child launch carries the fresh root contact in authenticated headers, and
`TerminalRunner` overwrites inherited/custom Environment values before spawning descendants.
The allowlist and ownership rules live in `API_SEC.md`; do not add broad terminal, Settings,
shutdown or HTTP MCP access to an agent contact.

Board cards may select the Agent workflow with an independent saved manager. Starting work
launches that manager with its own base options or saved environment. It delegates through the
existing `start_board_agent` tool using `intent=worker`, optional worker `selection`, and bounded
`task` text; no assignment is rewritten. Linked `agent_manager` and `agent_worker` origins allow
one live manager and one live worker together. Worker prompts hand results back without moving
the card; the manager stays active through required workers, lane Automations and review reports
until it closes the card or records a blocker requiring the user. The manager uses ordinary Board
tools and its existing PTY; it has no background host or restart watchdog. Saved code review
environments can be workers and cannot silently become the selected manager. All launches retain
argv-only prompts and the existing narrow tool grants.

With Settings > AI board manager on (VIBE-204), a board can also have one manager for all of its
Agent cards: Board settings > Manager, started from the board header or by Start Agent workflow on
a card without its own manager. It is an ordinary Board-tool-granted PTY whose session is attached
to every card it manages with the `agent_manager` origin; its prompt carries App and Board context
under the nudge switch with `ContextIncluded`, and it waits with the `await_board_events` tool
(server-side long poll, 45 s ceiling under every CLI's MCP tool timeout) instead of polling. Stop
closes its tab like closing it here. The grant allowlist gains that one read-only tool.

| Provider | Session-only Board grants and evidence |
|---|---|
| Codex | `--config mcp_servers.viberails-mcp.tools.<tool>.approval_mode="approve"` per listed Board tool; [official MCP reference](https://developers.openai.com/codex/mcp/). |
| Claude | One comma-separated `--allowedTools=mcp__viberails-mcp__<tool>,…` naming each Board tool, then `--` before the positional prompt so it is not parsed as another grant; 2.1.271 help. |
| Copilot | Repeated `--allow-tool=viberails-mcp(<tool>)`; 1.0.71 permissions help. |
| Grok | Repeated `--allow=MCPTool(viberails-mcp__<tool>)` per Board tool; 1.0.30 guide. |
| OpenCode and GLM/DeepSeek/Kimi variants | `OPENCODE_PERMISSION` entries mapping exact `viberails-mcp_<tool>` names to `allow`; OpenCode 1.18.30. |
| Antigravity | Session-only `--settings '{"permissions":{"allow":[...]}}'` naming each `mcp(viberails-mcp/<tool>)` (merged read-only with the user's `~/.gemini/antigravity-cli/settings.json` `permissions.allow`, omitting `deny`/`ask` so native rules stay intact, and skipped when the caller passed `--settings` or the file cannot be safely parsed); verified on `agy` 1.5.14 (2026-11-21). |

The OpenCode helper preserves unrelated inherited rules and proxy configuration, and
conservatively skips grants covered by inherited `OPENCODE_PERMISSION` deny rules. Native
configuration precedence still applies. Selected modes and managed provider
policies can still restrict calls. Independently of the Board marker, every app-managed Codex
launch receives `--config mcp_servers.viberails-mcp.default_tools_approval_mode="approve"`
(VIBE-237), and every app-managed Antigravity launch receives session-only
`--settings '{"permissions":{"allow":[...]}}'` including `mcp(viberails-mcp/*)` (merged read-only
with `~/.gemini/antigravity-cli/settings.json` `permissions.allow`, omitting `deny`/`ask` so
Antigravity's `Deny > Ask > Allow` precedence keeps user restrictions intact, and skipped when
explicit `--settings` is passed or `settings.json` cannot be safely parsed), so fresh installs
approve VibeRails MCP calls in ordinary terminals too. Codex's default is prepended before custom
arguments; explicit CLI defaults, per-tool policies, disabled tools and Antigravity's `deny`/`ask`
or explicit `--settings` overrides still take precedence. Both are session-local and do not change
other MCP servers, global approvals, sandbox settings or config files. A separate,
default-off card YOLO checkbox explicitly selects the base provider's global bypass/auto-approve
launch flag; saved environments keep their own arguments. Neither path is a granular permission
editor or physical CLI configuration write. Validation used help, documentation and regression
tests; no live provider session or deployment was performed.

**Nothing writes into the terminal screen except the server's own bytes.** This cuts both ways and
both halves are hard rules: never *strip or rewrite* the PTY byte stream (fix rendering at the
source), and never *inject* anything into it either — not a status line, not a disconnect notice,
not a colour. A TUI owns the whole screen and draws with absolute cursor positioning, so a
client-side write scrolls the viewport, clobbers the SGR state the app was part-way through
setting, and creates an artifact the server's emulator does not have — which the next snapshot
replay then paints over, leaving client and server disagreeing. `terminal-tab.js` used to print
`[reason] (reconnecting in 2s)` on socket close; that was removed 2026-09-15 along with its
`writeData()` helper, so the only client→screen write left is the server stream itself
(`flushPendingChunks`) plus `vibe-terminal.js`'s documented shrink-resize `ED2`+`CUP`. Session and
retry state belong in the tab chrome (`state.status`, `statusController`).

`TerminalInputRequest` supports bounded `EscapeCount` (0–2), `Paste`, and `ExpectedSessionId`.
Semantic Escape goes through `TerminalIoRouter.RouteEscapeKeyAsync`, preserving Windows Codex
physical-key encoding. **`EscapeCount` has no caller today, and no reachable one**: the board's
description notification was its only caller and was removed 2026-09-15 — two Escapes on an *idle*
Claude Code prompt open the rewind menu instead of clearing a draft, so the pasted text and Enter
landed in that menu and could restore a checkpoint. Note that removing the caller was not by itself
enough: `POST /api/v1/agent-tools/terminal/{tabId}/input` bound `TerminalInputRequest` straight from
JSON, so any authenticated caller could still send `escapeCount: 2` and reproduce the sequence. That
route now pins `EscapeCount: 0`, the way its sibling `/api/v1/agent-tools/terminal/input` already
narrowed its body. The knob, its validation and its tests stay for a future caller that has verified
the sequence against a live CLI of each provider; the Escape routing itself is still used by the
interactive key path.

```
Terminal (PTY owner, single read loop)
  - TerminalEmulator (20k-line scrollback, drives grid replay/snapshot attach)
  - Subscribe(ITerminalConsumer) / SubscribeWithSnapshot(ITerminalConsumer)
      - ConsoleOutputConsumer
      - DbLoggingConsumer
      - WebSocketConsumer (local viewer)
      - RemoteOutputConsumer (relay path)
      - TerminalEmulatorConsumer (internal, feeds the headless emulator)
  - WriteAsync / WriteBytesAsync
  - Resize
```

Design invariants:
1. One PTY read loop per session.
2. Output fan-out is synchronous dispatch to consumers.
3. Consumers must be non-blocking.
4. Replay buffer is always maintained by `Terminal`.
5. All input and output routing should pass through `TerminalIoRouter`.
6. Attach/reconnect currently uses atomic emulator snapshots as an active experiment and is not yet a permanent guardrail for all AI CLIs.

## Control Protocol
Defined in `TerminalControlProtocol.cs`.

Commands:
- `__replay__`
- `__browser_disconnected__`
- `__disconnect_browser__[:reason]`
- `__resize__:{cols},{rows}`
- `__cmd__:{command}[:payload]` — structured command prefix framework (e.g. `__cmd__:replay`)
- `__cmd__:escape` — physical, unmodified Escape key; no payload (including an empty payload) is accepted. Added 2026-09-14; see the semantic key route below.
- `__cmd__:resize-snapshots` — sent by a remote viewer that takes its grid from snapshots, after each one it adopts; no payload. Until the next replay request, unlock, viewer disconnect or relay reconnect, every resize that did not come from that viewer is followed by a screen-only snapshot. It is viewer protocol and never recorded as a remote command (VIBE-172, `TerminalRunner.cs` below).
- PIN challenge protocol (sent as plain text, not `__cmd__:`):
  - `__PIN__:{credential}` — password or legacy PIN challenge response from the viewer;
    the prefix remains unchanged for protocol compatibility, and the exact text is never PTY input
  - `__LOCKED__` / `__UNLOCKED__` — lock-state frames

Validation:
- max inbound message size: `256 * 1024` bytes
- resize range: cols `10..1000`, rows `5..500`
- disconnect reasons are sanitized and truncated to 120 chars before sending

Authorization:
- Every remote-triggered handler in `TerminalRunner` — input, replay, resize, `__cmd__` — is gated
  behind the shared `IsRemoteViewerAuthorized()` check (held under `takeoverGate`). While a PIN is
  configured and unverified, inbound frames are dropped and the viewer only receives `__LOCKED__`.
  Output fan-out is separately gated by `RemoteOutputConsumer`'s `canForward`.
- Any NEW handler wired to a `RemoteTerminalConnection` event MUST take `takeoverGate` and consult
  `IsRemoteViewerAuthorized()` before acting. A locked remote viewer must not be able to cause any
  effect on the session: this is a web-facing terminal, so every capability leak here is at best a
  stepping stone to RCE.
- A relay socket is bound to the key it authenticated with. Any change of the process's
  viberails.ai key raises `ParserConfigs.ApiKeyChanged`:
  - linking an account, which mints a key every time
  - switching accounts
  - removing the key

  On that event `TerminalStateService.DropRemoteConnectionsForAccountChange` drops every tracked
  socket. A connection reconnects only under the hosted account it first connected as
  (`RemoteSafetyStatus.AccountId`). Without a key, or for another account, it stays local. The
  previous account's viewer therefore cannot keep watching or typing after an unlink or a switch,
  and a running terminal never moves to another account (VIBE-88).
- Every tab is its own process, and Remote Access is changed in one root, so nothing here may
  trust a process's copy of the settings (VIBE-316):
  - `IsRemoteViewerAuthorized()` asks `RemoteConfig.IsEnabled` on every frame. It reads the saved
    settings file (a stat per call, a parse only after a change), so Remote Access turned off, the
    key removed or the PIN cleared in any process locks the viewer on its next frame.
  - `SavedAccountFollower` (every process, every two seconds) applies the saved switch and, when
    the saved settings no longer allow remote terminals, raises `RemoteConfig.RemoteAccessEnded`.
    `TerminalStateService.EndRemoteConnections` then calls `EndRemoteAccess` on every tracked
    socket. The terminal keeps running locally. The first connection and every reconnect check
    the settings before the account lookup and again before the WebSocket handshake. Register
    the connection for settings events before attaching a viewer, then recheck access and the
    connected key in case the change preceded registration. Unreadable settings disable access.
  - The password budget is `RemotePinLockout.Shared`, one file beside state.db for the whole
    machine: three wrong guesses lock remote unlocking for 15 minutes, doubling to 24 hours. A
    guess is charged before it is checked. A spent budget disconnects the viewer and never stops
    the tab host (the old per-session counter did, and each new session refilled it).
- The supervisor raises `OnDisconnected` once per opened socket before discarding queued frames
  or reconnecting, even when remote access ends before the supervisor starts.
  Socket loss, browser disconnect and reconnect each call `ForgetViewer()` before waiting for
  the async gate. This locks the viewer and advances `viewerEpoch`. Input from an earlier epoch
  is dropped before verification. A successful check rechecks Remote Access and publishes the
  unlock under the same short lock as `ForgetViewer()`, only if the epoch still matches.
  Keep password checks, settings reads and network operations outside this lock.
- Locked frames are not logged one by one: replay and resize are logged once authorized, and a
  locked viewer once, when its lock prompt is sent.
- The relay sockets handshake through `CredentialWebSocketTransport`: `ClientWebSocket`'s own
  transport follows a 3xx and sends `X-Api-Key` (or the HTTP relay's credential subprotocol) to
  the new location. Root-to-tab hops (`TerminalTabHostService.ChildHttpClientName`, the
  proxied WebSockets, the bootstrap request) never use a proxy.

## Component Responsibilities

### `Terminal.cs`
- Spawns PTY (`pwsh.exe` on Windows, `/bin/zsh` on macOS, `bash` on Linux — resolved via `ShellDefaults`).
- Feeds all output into a headless `TerminalEmulator` (20k-line scrollback) via an internal `TerminalEmulatorConsumer`.
  The emulator counts a character as two columns exactly where the viewer's xterm.js does
  (`TerminalEmulator/CharWidth.cs`, generated from the Unicode 15 grapheme addon;
  `terminal-emulator-char-width.test.mjs` fails and prints the new table when they differ).
  Grapheme clusters are not joined: an emoji variation selector after a wide character takes no
  column, but ZWJ sequences, skin-tone modifiers, flags and combining marks still take one each.
  A two-column character is one character in two cells. Writing over, erasing, inserting at or
  deleting one of them blanks the other, as xterm.js does (`TerminalBuffer.IsSecondCell`): Codex
  redraws over the first cell and never writes the second, and the snapshot leaves second cells
  out, so a half left behind moved the rest of that row by a column on reconnect. One difference
  remains: a wide character that does not fit at the right edge stays in the last column here and
  wraps in the viewer. The hosted viewers (VibeRails-Front) load the same provider. A hosted site
  from before that measures with xterm.js's built-in table, where every emoji is one column, and
  draws a snapshot row holding one a column short; a desktop from before VIBE-391 seen on a newer
  site gets such a row a column long, which wraps. Release the desktop first, then the site.
- Dispatches every PTY read chunk to current consumer snapshot.
- Exposes `GetGridReplay()` (ANSI byte stream from emulator grid) and `Resize(cols, rows, source)`.
  Every resize raises `Resized` with the surface that asked for it (`TerminalResizeCoordinator` passes it).
- `SubscribeWithSnapshot(...)` / `PushSnapshotTo(...)` provide atomic snapshot + live attach for reconnect.
  `PushScreenSnapshotTo(...)` is the same push without the scrollback rows (VIBE-172). `PushSnapshotTo(consumer, maxBytes)`
  leaves out the oldest scrollback rows until the snapshot fits (VIBE-177, below). All of them return the grid they paint.
- `CreateAsync(..., title)` sets PTY name; supports `app`/`argv` to spawn a specific program instead of an interactive shell.
- Implements `IAsyncDisposable` and kills PTY on dispose.
- Ends the session on the PTY process's **own exit**, not only on output-pipe EOF: `IPtyConnection.ProcessExited`
  gives the read loop `DefaultExitDrainWindow` (2 s) to drain trailing output and reach EOF by itself, then
  `Exited` fires exactly once (`RaiseExitedOnce`, shared with the read loop's finally). The event is one-shot and
  Pty.Net arms it before handing the connection over, so the constructor also probes `WaitForExit(0)` right after
  subscribing and sends an already-exited PTY down the same path. ConPTY keeps its output
  pipe open while *any* client is still attached to the console, so a shell that exited after its Worker's
  `dotnet test` left a Roslyn compiler server behind never produced EOF, and the Automation tab's session stayed
  "active" for hours with a dead shell (VIBE-45). Disposal still closes the pseudoconsole, which is what finally
  releases a read that EOF never did. Tests: `TerminalProcessExitTests` (fake PTY), `ConPtyOrphanedClientExitTests`
  (real ConPTY with an attached orphan, Windows only).

### Windows process containment (VIBE-302)

Each Windows tab has a root-owned, non-inheritable `WindowsProcessJob`. Before application
startup, `WindowsJobBootstrap` reads a temporary duplicated job handle from redirected stdin,
assigns the tab host, closes the duplicate, and acknowledges enrollment. The environment marker
is removed before any descendants start. Failed enrollment aborts launch; never continue with
an uncontained workload. The root holds the only long-lived handle, so root death or tab-host
exit closes the group, including orphaned descendants. The existing parent watchdog remains.

Each ConPTY owns a nested job: create the process suspended, assign it, install its exit watcher,
then resume it. Stopping/completing/disposal terminates only this inner group, preserving the
reusable tab host. Closing a tab keeps the existing graceful session-stop/recording sequence
before terminating the outer group. Neither job permits breakaway. Use `DllImport` and
`SafeHandle`; do not replace this with `Process.Kill(true)` on Windows.

The exceptional fallback is `WindowsProcessCleanup`: at most three Toolhelp process snapshots,
4096 pinned candidate identities, creation/exit-time validation, native return-code handling.
It opens only candidates selected by parent relationships. Snapshot cleanup is best-effort and
must be reported as such; it cannot prove no descendant escaped a snapshot boundary. Never use
PID-only taskkill as a supposedly equivalent fallback. First-chance logging excludes error 5
only in the runtime's known tree-inspection frames; launch/termination failures still surface.

Regressions: `WindowsProcessJobTests`, `FirstChanceExceptionPolicyTests`, plus the existing
PTY launch, process-exit, final-output, and Automation-capacity suites. The standalone disposable
fixture is `Tests/headless/WindowsProcessTree`; it never starts the app or opens its databases.
Changes still require Windows Native AOT validation and live provider/VS Code checks.

### Windows console host (VIBE-354)

**Never use the built-in Windows ConPTY again, including as a fallback (VIBE-438).**
It re-renders output and can expose a transient Codex cursor on the spinner row outside
synchronized updates. This affects Shell tabs and recordings even when a dedicated Codex
tab hides the cursor. Require the bundled host for every new Windows PTY, including native
CLI, direct launches, Automations, scripts and Setup. Keep the existing host of a running session.

- **Fail fast and loud.** `Pty.Net/Pty.Net.csproj` ships the Windows x64 pair from
  `Microsoft.Windows.Console.ConPTY` together in `conpty/`. Keep `IsRidAgnostic` false so
  publishing for Linux on Windows omits both files. Windows installers and local deployment
  check the pair before copying the payload. The default library path is
  relative to `AppContext.BaseDirectory`, never the working directory. Load by absolute path
  with `NativeLibrary`. Require both files on every launch, even when the DLL is cached.
  Without its adjacent `OpenConsole.exe`, the DLL can launch `conhost.exe` and report success.
  Hold the executable open through creation. A missing or unloadable pair, missing export,
  failed HRESULT or invalid handle stops the launch before the child runs. Surface the repair
  message, log the cause locally and never retry through kernel32.
- **No preference can select the old host.** Ignore legacy client writes and keep stored
  `BuiltInConsoleHost` and `ModernConsoleHost` values for older versions. The settings API
  reports `builtInConsoleHost: false` and omits the availability switch.
- **The server is the only responder to terminal queries.** This host passes output through and
  forwards every query to the terminal. It also asks on its own account: device attributes at
  startup, and the cursor position after a resize once the program next touches the console. It
  keeps the first device-attributes answer it ever receives; any further answer, and any report
  nobody asked for, is typed into the program (a cursor report arrives as F3).
  `Protocol/TerminalQueryScanner.cs` finds queries in the output,
  `Consumers/QueryAnsweringEmulatorConsumer.cs` feeds the emulator up to each one, and
  `Pty/TerminalQueryResponder.cs` writes the reply from emulator state without blocking the read
  loop. Answered: DA1, DA2, DSR 5, CPR, DECXCPR and DECRQM (private and ANSI). Everything else
  goes unanswered, as colour queries do on the built-in host.
- **Cursor visibility** (DECTCEM, private mode 25) starts on and is independent of cursor
  saves and screen switches. Report it from the emulator. Both DECSTR and RIS return the
  cursor shape to the viewer's preference. DECSTR preserves an explicit hide and RIS shows
  the cursor. A live snapshot taken inside a synchronized redraw reopens mode 2026 before
  drawing cells so the viewer waits for the rest of the frame. Completed snapshots and
  previews have no continuation and must paint immediately.
- **The viewer answers nothing** for such a session. `terminal-device-queries.js` registers
  xterm.js parser handlers that consume those queries; no byte is removed from the stream. The
  host travels as `consoleHost: "bundled"` in start, status and tab-list responses, and
  `TerminalTab` applies it before it attaches, and does not attach while the host of a session
  that may be running is unknown (it retries like a dropped socket). Never add a second
  responder. Private script and Setup sockets send `ready:bundled` before the first byte.
  The native console mirror filters queries the server answers so the outer console cannot
  answer them twice. The recording and web consumers keep the full byte stream.
- **The hosted viewer is told through the relay registration** (VIBE-171). The remote viewer
  needs to know the host before it reads any output.
  `TerminalStateService` sends `ConsoleHost: "bundled"` with that registration and with every
  re-registration (`RemoteStateService.RegisterTerminalRequest`); the relay replaces the whole
  row each time, so a registration without it would bring the answers back. For every other
  terminal the member is left out and the request is byte for byte what it was.
  VibeRails-Front stores the value and both of
  its viewers (the HTML screen and the xterm.js one) answer nothing for such a terminal.
- **The host does not repaint after a resize**, so the viewer and emulator lay the screen out
  alike without help. The emulator never re-wraps a line: cells stay where they are and the cursor
  is clamped. The viewer therefore turns xterm.js re-wrapping off (`BUNDLED_HOST_WINDOWS_PTY`) and
  does not clear its screen before a shrink, and `Terminal.KeepCursorLineOnScreen` scrolls the
  emulator before a shorter screen would cut off the line the cursor is on, through the
  emulator's input and therefore only between two sequences. The host is told the
  emulator's cursor. Code that relies on a repaint after a resize must check the host first.
- **The native Windows console can reflow independently.** The bundled relay drops XTWINOPS
  restore and minimize (1 and 2) so a launch stays minimized. For an interactive console,
  `ConsoleOutputConsumer` clears and homes the viewport before the first output. After a
  local console resize it repaints only the visible grid and restores the cursor position
  and active pen. It waits for complete characters, escape sequences and synchronized
  frames. Keep these writes out of redirections, recordings and web viewers. Preserve
  history, input modes and the active buffer. Never type Ctrl+L for this repaint.

VB-G9STX-427 records these known limits of the bundled host.

- A remote viewer is silent only on a hosted site that has VIBE-171 (VibeRails-Front, with its
  `ActiveTerminalConsoleHost` migration). An older site ignores the member and its viewer still
  types its answers into the program, so the site is released before a desktop that sends it.
- Neither remote viewer learns the PTY's size after this desktop resizes it, on any console
  host. The HTML viewer keeps the grid of its last snapshot until the next attach or unlock, and
  a larger desktop grid then wraps there. A snapshot pushed to the remote consumer after a
  resize would carry the new grid; not built (part F).
- Lines are not re-wrapped when the width changes: text beyond the right edge is hidden until the
  terminal is that wide again. The viewer keeps that text; the emulator drops it, so a snapshot
  taken after a terminal was made narrower and wider again has less on those lines than the live
  viewer. The screen behind an alternate-screen program, and such a program that does not
  repaint after a resize, can differ from the viewer in a snapshot too. A resize that arrives
  while a read has ended inside an escape sequence resizes the emulator without the scroll that
  keeps the cursor's line (`EmulatorParseBoundary`). All three end when the emulator's own
  resize does this work (part B).
- Real CLI sessions have had a first manual check only: a Codex and a Claude tab from a browser
  on 2026-11-22, nothing wrong seen. No agy session has run on this host.
  `WaitingForUserInputObserver` and the Codex cursor handling were tuned to re-rendered output
  and have not been checked against it; replies start with the read loop, so a slow relay
  connect delays the first one; Windows 10 is untested (part C).
- Check real native consoles for duplicate replies, input and resize whenever updating the package.
- The script installer waits for `vb.exe` to be free before an update, not for
  `OpenConsole.exe` (part E).

Tests: `BundledConsoleHostTests` (the real host and a throwaway child), `BundledHostResizeTests`,
`NativeConsoleRelayTests`, `NativeConsoleOutputFilterTests`, `TerminalGridSerializerTests`,
`EmulatorParseBoundaryTests`, `TerminalQueryScannerTests`, `TerminalQueryResponderTests`, `AppSettingsConsoleHostTests`,
`RemoteTerminalRegistrationConsoleHostTests` (the registration's bytes with and without the host),
`ConsoleHostPackagingTests`, `terminal-device-queries.test.mjs`,
`settings-console-host.test.mjs` and `UITests/tests/xterm-device-queries.spec.js` (the real
xterm.js; `npm run test:node`). The resize tables in that spec and in
`TerminalQueryResponderTests` state one rule: change them together.

### `ITerminalConsumer.cs`
- Contract: `void OnOutput(ReadOnlyMemory<byte> data)`.
- Called synchronously from `Terminal.ReadLoopAsync()`.

### Consumers

`ConsoleOutputConsumer.cs`
- Decodes UTF-8 and writes to host console.

`DbLoggingConsumer.cs`
- Routes PTY output through `TerminalIoRouter.RouteOutput(...)`.

`WebSocketConsumer.cs`
- Local viewer output consumer.
- Uses channel-backed send loop to serialize WebSocket `SendAsync` calls.
- Copies frame bytes (`ToArray`) before enqueueing.

`RemoteOutputConsumer.cs`
- Relay output consumer.
- Calls `IRemoteTerminalConnection.SendOutputAsync(...)`.
- Safe because remote connection copies payload before queueing.

`TerminalEmulatorConsumer.cs`
- Internal consumer that feeds all PTY output bytes into the headless `TerminalEmulator` so `GetGridReplay()` always reflects the current screen state.
- Thread-safe via the shared emulator lock.

`QueryAnsweringEmulatorConsumer.cs`
- Takes the place of `TerminalEmulatorConsumer` for a terminal on the bundled console host
  (VIBE-354): it feeds the emulator in pieces that end at each terminal query, so the reply is
  built from the state the program saw when it asked. See "Windows console host" above.

`NativeConsoleOutputFilter.cs`
- Filters XTWINOPS window geometry on the way to the **real OS console**. For bundled sessions it also drops restore, minimize and queries the server answers. `DbLoggingConsumer`, `WebSocketConsumer` and `RemoteOutputConsumer` receive the unmodified stream.

`AutomationConsumer.cs`
- Singleton that tracks raw PTY output for Automation (Job) terminals and requests Job host shutdown when a registered session produces no bytes for two minutes (`IdleTimeout`). Owns one timer shared by every registered session (`ScanInterval` = 1s); ordinary interactive terminals never register, so the timer never starts for them. `RegisterSession(sessionId)` returns a lightweight inner `SessionOutputConsumer` (`ITerminalConsumer`) that must be attached before the PTY read loop starts. Implements `IAutomationConsumer`, `IDisposable`.

### `TerminalRunner.cs`
Session orchestrator.

`TerminalRunner` does **not** own session preparation — it delegates to
`CommandService.PrepareSessionAsync` (see the `Commands/CommandService.cs` section below) to
build the launch command, setup commands, env vars, and proxy context. `TerminalRunner` itself
injects `ILocalToolApiContext` (root tool routing) and `ILlmProxySessionState` (per-tab proxy
gate state); the Claude/Codex proxy URL/auth env vars are built inside `CommandService` via
`ILocalLlmProxyContext`.

`CreateSessionAsync(...)`
1. Creates DB/logging session via `ITerminalStateService.CreateSessionAsync`.
1b. **Runs the environment's pre-launch Environment Steps** (see below).
2. Spawns PTY via `Terminal.CreateAsync`.
3. Subscribes `DbLoggingConsumer`.
4. If remote access is enabled, an API key exists and the caller did not keep the session local
   (`keepLocal`: an Automation tab sends `StartTerminalRequest.MakeRemote` false; null shares as
   before). Only then is the session registered with the relay as well (VIBE-316); an Automation
   tab and a native console used to be registered without a socket. Then it:
   - opens relay socket via `RemoteTerminalConnection.ConnectAsync`
   - subscribes `RemoteOutputConsumer`
   - wires remote input -> `TerminalIoRouter.RouteInputAsync(..., RemoteWebUi)`
   - wires remote resize -> PTY resize
   - wires remote replay request -> send replay buffer
   - after any other resize, sends a viewer that asked (`__cmd__:resize-snapshots`) the screen at the new size (see below)
   - tracks remote connection in `TerminalStateService`

#### Agent discovery lifetime

For [local agent discovery](../Mcp/AGENTS.md#list_active_agents-vibe-425), the runner registers an
agent after pre-launch steps and before spawning a CLI that might immediately start stdio. Plain
shells never register. A Send to launch omits the source title because it can contain a first-message
preview. Discovery ignores terminal output and viewer connections.

The terminal holds a user-only named handle and a delete-on-close file named
`agent-<session GUID>.live` beside `state.db`. Closure and startup rollback release both.
A leftover file cannot establish presence by itself. Only its length matters.

- Zero bytes means the launched CLI can run without stdio, even when idle.
- Stdio writes at offset zero before starting its transport. Once connected, at least one live
  stdio handle is required. The last disconnect is independent of SQLite. VIBE-429 retired
  the `McpSeen` hint. An idle agent with zero tool invocations can be live.
- On CLI exit the interactive shell extends the file to at least two bytes. This takes precedence
  over a lingering stdio child. Setup runs before the tracked CLI so a missing setup command
  cannot skip the launch. PowerShell uses `finally`, bash uses a subshell exit trap, and
  the macOS login shell signals before returning to an interactive prompt. Direct launches
  already exit with their CLI.

For [agent messaging](../Mcp/AGENTS.md#agent-messaging-vibe-426), the same lifetime owns a
separate user-only handle derived from both launch credentials and the session ID. Only
a matching stdio child can mark the inbox ready. The terminal subscribes to structured
idle, busy, waiting and submit events and queues their status changes in order. The
output and exit callbacks never wait on the message database. A root reconciles lifetime
signals even if no agent is polling. An inaccessible or missing terminal handle alone
leaves the journal unchanged. A terminal close, an explicit CLI exit or a missing owner
process confirmed against discovery metadata can publish a permanent stop.

#### Remote viewers

**Remote viewer after a desktop resize (VIBE-172).** VibeRails-Front's HTML viewer takes its grid only
from snapshots, so a resize made here (the local web viewer, the native console) used to reach it only
at the next replay or unlock, and lines drawn for a wider grid wrapped there until then.
`AttachRemoteViewer` now handles it with no change to the PTY stream:
- `Terminal.Resized` from any source but `RemoteWebUi` re-arms a 250 ms trailing timer
  (`RemoteResizeSnapshotDelay`), so a dragged window sends one screen once it settles.
- When it fires, the push waits out a synchronized-output frame (`WaitForSyncOutputToEndAsync`, the
  deferred resize's bounded wait), then takes `takeoverGate`. It sends only when the viewer asked, is
  unlocked, and the PTY grid differs from the grid of the last snapshot it was sent. A deferred
  resize raises `Resized` only once it is applied, so the push always follows it.
- The push is `PushScreenSnapshotTo`: the usual prologue and the screen, no scrollback rows. A full
  snapshot grows with the history and would be repeated on every settled resize.
- The request is forgotten on every replay request (a new viewer or an overflow resync), unlock,
  browser disconnect and relay reconnect. A request that arrives after a resize the viewer has
  not seen schedules a push. A viewer that never asks (the hosted xterm viewer, which keeps its
  own scrollback and size) is sent nothing new, because the prologue clears scrollback.
- Tests: `RemoteViewerResizeSnapshotTests` (both console hosts, local web and native sources,
  bursts, remote-origin resizes, no request, locked viewer, takeover/disconnect/reconnect,
  deferred and in-progress synchronized frames).

**Remote snapshot size (VIBE-177).** The relay closes a desktop socket with 1007 "Message too large"
once one message passes 256 KiB (`TerminalControlProtocol.MaxMessageBytes`, the same limit on both
sides), and a snapshot is one binary message. A full 20k-row history is several MB, so before this
fix a long session could not be opened remotely. Each PIN unlock sent `__UNLOCKED__`, then the
oversized snapshot. The relay dropped the socket, the desktop reconnected and locked the viewer
again. The viewer showed a blank screen, then the PIN prompt.
- The unlock and replay paths (replay also serves the overflow resync) call
  `PushSnapshotTo(remoteOutputConsumer, TerminalControlProtocol.MaxMessageBytes)`.
  `TerminalGridSerializer.Serialize(..., maxBytes)` measures the rest of the snapshot, then keeps
  the newest whole rows whose serialized bytes fit. A cut never splits an escape sequence.
  At 120 columns that is about 1,900 plain rows. Rows with many color changes are larger, so fewer fit.
- The screen is always sent whole. A screen that alone passes the limit is still sent, and is logged
  as a warning. The local viewer and recordings are unchanged.
- `SuperviseAsync` logs the relay's close status and reason before it reconnects. The relay does not
  log the reason itself.
- Tests: `TerminalGridSerializerTests` (newest rows that fit, no change under the limit, screen kept
  when the limit is too small) and `RemoteViewerResizeSnapshotTests` (unlock and replay with long history).
5. On macOS, managed CLI launches pass executable + argv to a login zsh wrapper at PTY
   creation; nothing types a startup command or Enter into the shell. The wrapper runs MCP
   setup, invokes `"$@"`, reports a nonzero CLI exit, and leaves an interactive shell after it.
   Windows/Linux interactive launches retain their existing command-submission path. Jobs keep
   their separate exit-with-CLI wrapper. Never send long bootstrap commands into macOS's initial
   canonical tty: input can arrive before zsh's line editor is ready.

Codex preserves a custom provider or profile selected in its effective `CODEX_HOME/config.toml`
(including saved environments), just as it preserves an explicit launch override. These launches
do not replace the user's provider, gateway, credentials or websocket settings with the local
proxy. Config inspection is read-only; failures defer to Codex's own configuration handling.
MCP registration remains non-blocking, with a distinct failure warning before startup continues.
`MacCliLaunchTests` checks literal argv and the macOS PTY with slow profile loading, plus separate
registration/CLI failures. `.github/workflows/macos-launch-tests.yml` runs those on real zsh.

`RunCliAsync(...)`
- Creates session, subscribes `ConsoleOutputConsumer`, starts read loop, runs console input loop through `TerminalIoRouter`.

`RunCliWithWebAsync(...)`
- Same as `RunCliAsync` plus external registration for local web viewer access.
- If remote connection exists, remote takeover disconnects local viewer on replay or remote input activity.

#### Environment Steps hook points

All three launch paths (browser tab, native launch, Job/Worker run) converge on
`CreateSessionAsync`, so both hooks live in this one file. The runner itself is
`IEnvironmentStepRunner` (`Services/Environments/Steps/`), which is thin on top of `ICliWrapper`
(`Services/Cli/AGENTS.md`).

**Pre-launch** — between `PublishSessionStart` and `Terminal.CreateAsync`. It has to be *before*
`CreateAsync`, not after: on the Job path `spawnCliDirectly` makes the PTY process **be** the CLI,
so there is no "PTY exists, LLM hasn't started yet" window to slot the steps into. A non-zero exit
throws `EnvironmentStepFailedException`, which lands in this method's existing startup-rollback
`catch` — that already disposes the remote connection and the terminal and closes the DB session,
so there is nothing new to unwind. The environment id is resolved from `envName` here, exact
`(name, LLM)` first with a name-only fallback; a lookup failure means "no steps", never a failed
launch.

**Post-exit** — deliberately **not** `terminal.Exited`. That is a synchronous
`EventHandler<int>`, and on the Job path `JobRunner` finishes and the process exits immediately
after it fires, so async work started there would be killed mid-flight. Instead
`CreateSessionAsync` stashes `(environmentId, envName, workDir)` in a **static**
`ConcurrentDictionary` keyed by session id — static because the TerminalRunner instance that ends
a session is frequently not the one that created it (it is scoped, and the browser-tab path
finalizes from a background task after its request scope is gone). `RunPostStepsAsync(sessionId,
exitCode, ct)` consumes the entry with `TryRemove`, so the steps run once, and records the run per
session under a lock: a caller that arrives while the run is in flight awaits that run instead of
returning at once (VB-PRTTC-153 R1). It is awaited from the places that own a session's end:

- `TerminalRunner.CompleteSessionAsync` — the CLI and Job paths. Runs **before** the session is
  stamped complete, so a Worker's "the agent finished" steps land before the run is marked done.
- `TerminalSessionService.ScheduleExitCleanup` — the browser-tab path. Called from that method's
  existing background `Task.Run`, **after** `ShutdownActiveSessionAsync` returns, because that
  method holds `s_lifecycleGate` and a post-exit step can legitimately run for minutes.
- `TerminalSessionService.ShutdownActiveSessionAsync` itself, for a session the agent ended, after
  releasing the gate and **before** publishing `agent_session_closed`, because the parent kills the
  host's process tree on that event. Exit cleanup races this call for the context; whichever wins,
  the event waits for the steps. Tests: `PostExitStepsConcurrencyTests` and
  `CompletedTerminalOutputTests.AgentClosureWaitsForAPostExitRunTheOtherEndOwnerStarted`.

The entry is also removed in the rollback `catch`, so a launch that never started cannot fire its
post-exit steps when the DB session is closed.

Two things that will bite if you change them:

- `TerminalTabHostService.StartSessionAsync` proxies to the tab child over
  `IHttpClientFactory.CreateClient()`, whose default timeout is 100 s. That call now passes
  `Timeout.InfiniteTimeSpan`: a pre-step chain longer than 100 s would otherwise fail the tab
  start even though the steps succeeded. The real bound is each step's own `TimeoutSeconds`, plus
  the browser's `RequestAborted`.
- The user can see each step's window, but not *why the tab never started*. That is what the
  `environment_step_failed` `AppEvent` is for; `RelayChildAppEventsAsync` already carries it from
  a tab child to the parent and on to the browser, where `terminal-multitab.js` raises the toast.

### `TerminalSessionService.cs`
Owns active local terminal session state for `/api/v1/terminal/*`.

Shared static fields (single active session model):
- `s_terminal`
- `s_sessionId`
- `s_activeWebSocket` (current local viewer)
- `s_sessionOwnerId` (lifecycle owner while session is active)
- `s_externallyOwned` (CLI-owned session flag)

Key behavior:
- `StartSessionAsync` starts a web-owned terminal session.
- `RegisterExternalTerminal` / `UnregisterTerminalAsync` allow CLI-owned sessions to be exposed to local web UI.
- `HandleWebSocketAsync` (local viewer):
  1. validates active terminal
  2. local takeover: closes previous local viewer socket
  3. requests remote viewer disconnect (`RequestRemoteViewerDisconnectAsync`)
  4. reconnect bootstrap:
     - current branch uses `SubscribeWithSnapshot(...)` for atomic snapshot + live attach
     - this is an intentional trial replacement for the previous redraw-first reconnect path
     - if AI CLIs regress, fall back to redraw-first attach and re-test before keeping snapshot attach enabled
  5. subscribes `WebSocketConsumer`
  6. runs input loop (supports fragmentation, size guard, resize control) and routes user input through `TerminalIoRouter`
- `DisconnectLocalViewerAsync(reason)` closes local viewer with provided reason.
- `StopSessionAsync` is blocked for externally owned sessions.
- `SendInputAsync` writes tool/API input through `TerminalIoRouter` without attaching a viewer
  WebSocket or changing local/remote takeover state.

Important current behavior:
- Local and remote attach currently use atomic emulator snapshots instead of the previous redraw-first reconnect path.
- This is a trial change intended to eliminate snapshot/live interleaving races and must be re-validated against the managed AI CLIs.
- Local reconnect/takeover does not dispose PTY.
- Session activity acquires a lifecycle owner so idle local-browser watchdog does not terminate active remote sessions.

### `TerminalStateService.cs`
DB/session state + remote connection bookkeeping.

Interface:
- `CreateSessionAsync`
- `LogOutput`
- `RecordInput`
- `TrackRemoteConnection`
- `RequestRemoteViewerDisconnectAsync`
- `CompleteSessionAsync`

Notes:
- Uses static dictionaries for session accumulators and remote connections (shared across scoped instances).
- Uses `InputAccumulator` for input recording. Codex and Antigravity sessions opt into its
  LF-as-literal mode because VibeRails records modified Enter as LF and plain
  Enter/submit as CR. On Windows the router rewrites Codex's PTY-bound LF to a real
  ConPTY Shift+Enter record; Antigravity takes the raw LF directly (no Win32 rewrite);
  other CLIs retain the default LF-or-CR completion behavior.
- On complete: closes remote connection and deregisters remote active terminal.
- Accepts source metadata in `RecordInput`/`LogOutput`.
- Publishes terminal I/O events through `ITerminalIoObserverService`.

#### Where a session started (VIBE-51)

`CreateSessionAsync` takes a `SessionStart` and the row keeps it (`StartSource`, `StartIntent`);
the session backup carries it from schema 3. Who sets what:

- A saved launch: `TerminalRunner.CreateSessionAsync` reads it from the run snapshot
  (`SessionStart.ForLaunch`): trigger `board` is a Board start with the snapshot's `StartIntent`;
  a preset opened from the terminal tab's picker (`IsInteractiveTerminal`) is `terminal_launch`;
  anything else is `automation`. Tab runs, native runs and retries therefore agree.
- An Action step: `LaunchDispatcher.ExecuteActionAsync` inserts its own row as `automation`.
- A tab started without a saved launch: the root sets the server-only
  `StartTerminalRequest.Start` and `TerminalTabHostService` sends it in the private
  `X-VibeRails-Start-Source` / `X-VibeRails-Start-Intent` headers. The tab's process honours them
  only as a terminal-tab child and only for fixed values (`SessionStart.Parse`); the JSON body never
  sets it. `TerminalTabsRoutes` tab start is `terminal_cli` (built-in CLI or shell, resume, Send to,
  Multi Run); `BoardLaunchService` sets `board` with the intent it decided after its own
  adjustments (a review delegated on an Agent-workflow card is `code_review`).
- `vb --env` typed by hand, or opened by a sandbox launch (`CliLoop`): `command_line`.
- Routes with no caller in the app (agent-tools terminal open, the interactive Python script tab,
  terminal start on the root) record none.

### `TerminalIoRouter.cs`
Single I/O funnel and hook point.

Native macOS and Linux input uses `Core/UnixConsoleInput.cs`: a nonblocking raw `read` of
the outer TTY forwards bytes through `TerminalIoRouter`, preserving mouse/focus reports,
bracketed paste, UTF-8 and modified-key sequences. Configure it before starting the
PTY output loop; restore the original termios on disposal without flushing input.
Do not use `Console.ReadKey`/`KeyAvailable` on that path: unrecognized CSI mouse reports
can become a standalone Escape (interrupting the CLI) followed by literal composer text.
Output processing is preserved; the reader does not own stdin or change the native
output filter. termios goes to libc as an opaque buffer; `TermiosLayout` names the few
offsets touched for Darwin (8-byte flags, `c_cc` at 32) and Linux glibc (4-byte flags,
`c_line`, `c_cc` at 17). Bindings are `libSystem.B.dylib` and `libc.so.6`, as in Pty.Net.
If the console mode cannot be read or set, or libc cannot be bound, `OpenConsole` logs a
warning and returns null (the `ReadKey` reader) instead of throwing: it runs after the PTY
and recorded session exist, outside the cleanup that completes them. .NET rewrites termios
only after it configured the console itself (a `ReadKey`/`KeyAvailable` in this process) or
on `SIGCONT`, so do not add either to the native process. `UnixConsoleInputTests` checks
the layout against a fresh PTY's cooked defaults, then exercises the reader on it; they run
in `macos-launch-tests.yml` and the release workflow's Ubuntu test job. Live native Agent
verification on macOS and Linux is still needed for the reported incident (VB-RXHKP-417).

Windows native `Console.ReadKey` input is translated by `Pty/KeyTranslator.cs`. As of
2026-09-14, Shift-only Tab emits `ESC[Z` (backtab), matching xterm's physical
Shift+Tab. Plain Tab remains `\t`; previously the native path discarded Shift.
`KeyTranslatorTests` and real `ConPtyEscapeKeyTests` cover this before and after
modified Enter/Escape.

Responsibilities:
- `RouteEscapeKeyAsync(...)` (2026-09-14): records logical ESC, then uses the
  terminal's serialized semantic key write. On Codex/Windows, after this terminal
  has emitted its first rewritten LF (Win32 Shift+Enter), Escape is encoded as
  Win32 Escape down/up. Before that trigger and for other platforms/CLIs it stays
  raw ESC. The first Win32 record changes ConPTY's persistent input parsing, so a
  later bare ESC can remain pending and combine with the next character as Alt.
  Only known physical keyboard events use this route (`__cmd__:escape` or native
  `ConsoleKey.Escape`); generic input chunks retain their byte-stream contract,
  including one-byte ESC fragments of CSI/paste. Remote commands remain behind
  the existing authorization and takeover gate. Real ConPTY regression coverage:
  `Tests/Services/Terminal/ConPtyEscapeKeyTests.cs`.
- `RouteInputAsync(...)`:
  - decodes a semantic copy for `ITerminalStateService.RecordInput(...)`, so Codex history still records LF
  - forwards the caller's original byte memory to `Terminal.WriteInputBytesAsync(...)`; PTY-bound input is never decoded and re-encoded
  - when `Terminal.EncodeBareLineFeedAsWin32ShiftEnter` is set (Codex on Windows), the terminal's per-session `CodexWindowsInputRewriter` rewrites bare LFs before the PTY write
  - preserves CRLF and bracketed-paste boundaries split across WebSocket/console chunks; rewrite state and the physical PTY write share the same gate so concurrent input cannot reorder them
  - raw `Terminal.WriteBytesAsync(...)` calls share that gate and break partial CR/CSI adjacency without ending an already-active paste
- `RouteOutput(...)`:
  - decodes output text
  - calls `ITerminalStateService.LogOutput(...)`

### `TerminalIoObserverService.cs`
DI-based observer dispatch.

Hook surface:
- Implement `ITerminalIoObserver`.
- Register in DI (for example: `AddScoped<ITerminalIoObserver, MyObserver>()`).
- Events are delivered as `TerminalIoEvent` with source values such as `LocalCli`, `LocalWebUi`, `RemoteWebUi`, and `Pty`.

### `RemoteTerminalConnection.cs`
Client WebSocket from CLI app -> relay server `/ws/v1/terminal`.

Behavior:
- Sends binary PTY output and text control messages using queued send loop.
- Receives text/binary with fragmentation support and size guard.
- Reconnects after a drop, classifying each failed handshake by HTTP status (VIBE-157):
  - **404**: the relay has no row for this session. It reaps rows whose CLI has been gone a while,
    and a server restart used to reap live ones. Retrying can never succeed, so the session is
    registered again through `ITerminalStateService.ReregisterRemoteSessionAsync` and one more
    handshake is made. That method answers false, without contacting the relay, for any session
    that was not registered at creation: Job sessions stay off the relay.
  - **400/401/403**: refused. Reconnecting stops for this terminal; a new terminal tries again.
  - **No response, 429, 5xx**: the host is down. `RemoteRelayBackoff` (a small file beside
    state.db shared by every VibeRails process) lets one process at a time probe while the outage
    lasts, waiting 5 s to 5 min according to the outage's age and honoring Retry-After up to an hour.
    Any HTTP answer clears it, and waiters re-read it every 10 s. Before this, every tab child
    retried on its own 30 s cap: four terminals reached attempts 32 to 65 against a 404.
  - Only failures that belong to the session (404 even after re-registering) grow its own
    backoff, which is capped at 5 min.
- Remote terminals are a Pro feature of the hosted relay
  ([Pro plan denials](../Integrations/VibeCodeRemote/ProPlan.md)). A 403 handshake carrying
  `X-VibeRails-Denial: pro_required`, a 1008 close whose reason is `Vibe Rails Pro required`, and
  a re-registration the plan refused are each noted on `IAccountEntitlements` and end reconnecting
  for that terminal, logged at Information. This adds no handler to the connection's events, so
  the `takeoverGate` rules above are unchanged, and nothing is written into the PTY: the local
  terminal keeps running.
- Raises events:
  - `OnInputReceived`
  - `OnReplayRequested`
  - `OnBrowserDisconnected`
  - `OnDisconnected` (synchronously, as soon as a socket ends; VIBE-316)
  - `OnReconnected`
  - `OnResizeRequested`
  - `OnCommandReceived`
- `EndRemoteAccess()` (VIBE-316): Remote Access is off, the key gone or the PIN cleared. Closes
  the socket and ends the supervisor; nothing reconnects.

### `RemoteStateService.cs` (moved to `Services/Integrations/VibeCodeRemote/`)
HTTP registration with relay server:
- `POST /api/v1/terminal` on session create
- `DELETE /api/v1/terminal` on session complete

> **Note:** `RemoteStateService` now lives at `Services/Integrations/VibeCodeRemote/RemoteStateService.cs`, not inside the Terminal folder. It is consumed by `TerminalStateService` via `IRemoteStateService`.

While the account's plan is known not to include `remote_terminals`, `TerminalRunner` opens no
relay socket and `TerminalStateService` sends no registration. Both ask `IAccountEntitlements`
(one cached read per process): the registration inside its existing fire-and-forget task, and
`TerminalRunner` at the relay-connect step, after the PTY exists, so creating the local terminal
never waits on the plan. An unknown plan (offline, older server) changes nothing. A registration
answered `pro_required` is noted and logged once at Information. De-registration is always sent.

### `Sessions/` subdirectory
- `SessionActivityState.cs` — tracks per-session input/output/activity timestamps and idle notification state; owns a `CancellationToken` for the session.
- `SessionOutputWriter.cs` — channel-backed writer that buffers and persists session output to the DB via `IRepository`; tracks alt-screen state and flushes at 5 MB threshold.
- `TerminalResizeCoordinator.cs` — centralizes PTY resize handling so resize hooks and optional debounced redraw (`Ctrl+L`) are consistent across local and remote viewer paths.

### `Commands/CommandService.cs`
Owns session preparation (`PrepareSessionAsync`) — builds the `PreparedTerminalSession` record
(launch command, setup commands, environment, optional executable/argv) for terminal sessions.
- Adds the VibeRails MCP stdio registration setup command for managed CLIs
  (Claude, Codex, Antigravity, Copilot, native Grok, and OpenCode-backed CLIs incl. GLM 5.2 / GLM 5.3 / GLM 5.4 / DeepSeek V4 Pro / Kimi K3).
- Builds base env vars (`LANG`, `LC_ALL`, `PYTHONIOENCODING`).
- Merges CLI-specific env vars via `LlmCliEnvironmentService` when an environment name is provided.
- Resolves the MCP stdio server command path through `InstalledVibeRails.ExecutableForCallbacks`: the per-user install (`~/.vibe_rails/vb[.exe]`, what install.ps1/install.sh overlay) whenever it exists, so the registration tracks whatever the user has installed and survives extension upgrades; otherwise the running `vb.exe mcp`, or `dotnet <dll> mcp` for a framework-dependent build. A version difference between install and running backend is logged, not a reason to fall back (VB-K5SCD-210).
- Runs CLI MCP auto-registration commands (remove + add) via the platform shell.
- Builds Claude/Codex proxy env vars via `ILocalLlmProxyContext` (the current process's proxy URL
  and auth), so each terminal-tab child can apply its own process-local token-saver gate without
  breaking root tool routing, and records the proxied launch via `ILlmProxySessionState`.
  (`TerminalRunner` separately injects `ILocalToolApiContext` for root tool routing and also holds
  `ILlmProxySessionState` for per-tab proxy gate state.)

### `Pty/` additional files
- `KeyTranslator.cs` — translates `Console.ReadKey` results to ANSI escape sequences for the CLI terminal path. Its optional modified-Enter mode maps Shift/Ctrl+Enter to LF and is enabled by `TerminalRunner` for Codex and Antigravity; all other CLIs keep CR. On Windows, `TerminalIoRouter` additionally rewrites Codex's bare LF to a ConPTY win32-input Shift+Enter (`CSI 13;28;0;1;16;1_`) so Codex sees `KeyCode::Enter + SHIFT` instead of ConPTY's Ctrl+Enter translation of raw LF; Antigravity consumes bare LF directly as insert-newline on both ConPTY hosts.
- `ShellCommandBuilder.cs` — builds a chain of setup commands joined with `;` followed by the CLI launch command.

### `Protocol/` additional files
- `CodexWindowsInputRewriter.cs` — byte-safe, stateful rewrite for Codex on Windows. It maps only bare LF outside bracketed paste to ConPTY's win32-input Shift+Enter record, leaves CRLF/paste/invalid UTF-8 bytes exact, and returns the caller's original memory when no rewrite is needed.
- `TerminalGridSerializer.cs` — converts a `TerminalEmulator` snapshot (scrollback + current screen) into an ANSI byte stream that xterm.js renders instantly on reconnect.
- `TerminalTextSanitizer.cs` — strips ANSI escape/control sequences and non-printable characters from raw terminal text to produce plain text.
- `TerminalTextWithControlPart.cs` — enum and helpers classifying common ANSI/control sequence types in PTY streams.

### `Core/` additional files
- `ChildParentWatchdogService.cs` — `BackgroundService` registered only in tab child processes (`--parent-pid`); exits the child when the root backend dies ungracefully so children don't become orphans.
- `NativeConsoleGeometry.cs` — reads the visible cell grid of the real console hosting a native session so the inner PTY uses matching dimensions.

### Observer implementations (`Observers/`)
- `GitDiffIdleCaptureObserver.cs` — forwards terminal idle + session-complete events to `IGitDiffCaptureService` for git diff capture.
- `WaitingForUserInputObserver.cs` — detects when Codex is sitting at a prompt waiting for user input by analyzing PTY chunk repetition patterns, then vetoes a candidate when its per-session terminal model still visibly renders `Working (... esc to interrupt)`.
- `SessionStateEventObserver.cs` — publishes session lifecycle state changes to `IAppEventBus` so browser clients receive real-time updates (metadata only, no raw I/O).
- `MyTerminalObserver.cs` — debugging/development observer.

`Observers/` also holds `TerminalIoObserverService.cs`, the dispatcher described in its own section above (not an observer implementation itself).

## Session Modes

### 1) Web-owned session
Entry:
- `POST /api/v1/terminal/start` in `Routes/TerminalRoutes.cs`

Flow:
1. route validates CLI and optional environment
2. `TerminalSessionService.StartSessionAsync(...)`
3. runner creates PTY session and starts read loop
4. local viewer connects to `/api/v1/terminal/ws`

Stop:
- `POST /api/v1/terminal/stop`
- allowed when web-owned; CLI-owned sessions reject it

### 2) CLI-owned session with web viewer
Entry:
- `Program.cs` + `CliLoop.RunTerminalWithWebAsync(...)` (when `--env`/bootstrap mode is active)

Flow:
1. runner starts PTY + console I/O
2. `RegisterExternalTerminal(...)` exposes same PTY to local web viewer endpoint
3. on CLI exit: `UnregisterTerminalAsync()` closes local viewer socket if connected

### 3) Automation (Job) run — native terminal or terminal tab
Entry:
- `POST /api/v1/jobs/{id}/run` (manual), `POST /api/v1/jobs/runs/{runId}/retry`, or a due trigger

Flow:
1. `JobService` enqueues the run and calls `IJobScheduler.Kick()`. It never claims the row itself.
2. `JobSchedulerHostedService` drains the queue through `JobLaunchService`, which claims each run
   (`LaunchedUTC`). The lease owner enqueues, reaps and opens native-terminal runs. A Board run
   (lane entry or card "Run") opens in the root whose project it belongs to: every open root, lease
   or not, claims its own project's queued Board runs each cycle, because a tab lives in the
   process that spawned it and must be listed in the window the card is in (VIBE-2). The lease
   owner opens another project's Board run in its own window only after it has sat queued for
   `JobLaunchService.ForeignProjectBoardRunGrace` (30 s) and no root of that project is alive:
   every root records its presence in `JobProjectRoots` each cycle, and a row not refreshed for a
   minute counts as a closed window. Because roots launch concurrently, the three-terminal cap is
   counted inside the row claim (`IJobStore.TryClaimLaunchAsync`, one BEGIN IMMEDIATE transaction),
   and a claimed run whose terminal has not started yet already holds its slot.
3. Native runs use `EnvironmentLaunchService` for a Worker or `IJobProcessLauncher` for a script-only
   workflow. Terminal-tab runs use `JobTerminalTabLauncher` and a recorded shell wrapper around the
   same `vb --job-run` process. Worker workspace resolution and argument quoting apply to both paths.
4. `JobRunner` owns ordering, timeout, cancellation, idle completion, session links, and final
   history status. The wrapper exits with the workflow; its recording covers the whole workflow.

The root supports 100 terminal hosts. Automation hosts carry server-owned run/name metadata and
appear in the robot/count menu, outside the ordinary tab strip. The browser restores metadata
without attaching an xterm or WebSocket for each Automation; opening a running entry attaches it,
and opening a finished entry renders its retained read-only snapshot with scrollback.

Finished Automation hosts stay available until dismissal, root exit or capacity reclamation.
Capacity reclamation requires a terminal
JobRun state, a successful inactive child-status response, and a finalized recording, or (VIBE-45) a
terminal run whose own outer session the child still reports active more than 60 s after the run
ended. Starting sessions, ordinary tabs, unavailable status, and unfinished recordings cannot be reclaimed.
Closure removes only the host; saved sessions, Job history, and Board links remain intact.
The root emits `automation_terminal_closed` after removal (including child exit); the browser
disposes its viewer and removes its menu entry. A WebSocket disconnect alone is not completion.

### 4) Private signed script terminal

The Scripts UI uses `GET /api/v1/python-scripts/run/terminal/ws` on the authenticated root host.
`PythonScriptTerminalSession` starts a verified `.py`, `.ps1` or `.sh` interpreter directly in a
socket-owned PTY. It subscribes only a WebSocket output consumer and writes binary input straight
to `Terminal.WriteBytesAsync`, deliberately bypassing the recording/observer input router. There
is no main terminal tab, recorded session, replay or remote sharing. The launch request is bounded
and verifies the signature and required PIN. Stop, disconnect and shutdown kill the process tree;
minimizing only hides the frontend window. There is no script run timeout.

The legacy `POST /api/v1/python-scripts/run/interactive` still creates a normal shell tab through
`TerminalTabHostService.CreatePythonScriptTabAsync`. Its helper runs the verified cache copy and
leaves the shell usable after completion. The Scripts UI no longer selects this recorded path.

### 5) Owned tabs: the script workbench's agent (VIBE-159)

`POST /api/v1/terminal/tabs?owner=<label>` creates an ordinary tab host that one view draws
itself. `TerminalTabHostService.CreateTabAsync(owner, …)` keeps the label on the child record
(`NormalizeOwner`: trimmed, at most 200 characters, no control characters; a bad label is a 400)
and `ListTabsAsync` reports it as `owner`. **One host per owner:** asking again for an owner that
has a live host returns that host (running session included) instead of spawning a second one,
so two windows or a Start that races its own discovery cannot start a second agent. An exited
host is replaced. Otherwise the server never interprets the label. The session is a normal
one in every other way: same launch, TokenSaver proxy, MCP registration, recording, Board links
and 100-host capacity. The browser's Terminals page skips owned tabs in restore and adoption, and
`TerminalController.registerOwnedTab` routes their session events to the owning view. The script
workbench uses `script-agent:{script id}` (`wwwroot/js/modules/script-agent-pane.js`): it
reattaches to a running agent on its next visit. It never deletes its host: a browser-side delete
could rest on a stale or unavailable status, race a Start still landing, or hit a host another
window is using, and `DeleteTabAsync` stops the session and kills the tree. A script therefore
keeps at most one idle host, reused by its next Start, until the root exits or tab capacity is
needed (VIBE-161). After checking completed Automations, creation at capacity probes owned hosts
concurrently with a one-second deadline per host and reclaims at most one confirmed inactive host.
The child's SessionGate covers status validation through removal; busy gates, active sessions and
unavailable status are retained. Hosts with any unconfirmed Start are retained because child startup
can outlive the parent's cancelled HTTP request. A previously started session also requires its
ended recording row, which is written after final output flush. Scheduler cleanup remains
Automation-only. The child's status must explicitly report `canReclaim`: its lifecycle gate is
idle, it has no active terminal, and the registered/in-flight environment post-exit step queues
are empty. Missing readiness is retained. No recordings are deleted.
`ITerminalTabHostService.CreateTabAsync(string?, …)` has a default implementation that ignores
the owner, so test fakes need no change. Tests: `TerminalTabsRoutesTests`, `script-agent-pane.test.mjs`.

### Replacement by another dashboard (VB-0JWK0-467)

The Open a project dialog starts a dashboard in another folder, and a browser page then asks
this root to stop (`OpenProjectRoutes`, `POST /api/v1/git/open-directory` with
`replaceThisWindow`). Stopping the root ends every tab and the session the root can run itself,
so both owners decide whether that is allowed (`OpenProjectRoutes.TerminalOwners` asks the root
session first, then the tab host, and releases the first when the second says no). The answer
has to stay true while the new dashboard starts, which takes seconds:

- `TerminalSessionService.TryBeginReplacement` covers the root's own session
  (`POST /api/v1/terminal/start`, which nothing in the app calls on a dashboard). It needs
  `s_lifecycleGate` free (a start or a stop holds it), no terminal and no pending post-exit
  step, and sets `s_replacementAdmitted`; `StartCoreAsync` then returns false as it does for a
  slot that is taken.
- `TryBeginReplacementAsync` takes `_createGate`, sets `_replacementAdmitted` under `_lock`, then
  looks at every host: its `SessionGate` must be free (a start holds it until the child
  answered), it has no unconfirmed start, it is not an Automation host that has not started yet
  (a launch between creating its host and starting its session), and its child reports no
  active session and `canReclaim`. "No active session" alone is not enough: after a session
  ends the child still finalizes its recording and runs post-exit steps, and says `canReclaim`
  false until both are done. A child that has exited has nothing left. Anything else it cannot
  confirm is a no. A no clears the flag again.
- While the flag is set, `CreateTabCoreAsync` and `StartSessionAsync` throw
  ("This dashboard is closing because another one replaced it."). The flag is set before the
  look, so a start either already holds a gate, and the replacement is refused, or takes the
  gate later and refuses itself. A session and the stop never both go ahead.
- `CancelReplacement` on both clears the flags when the new dashboard did not start. After a
  successful replacement they stay set until the process exits.

An ordinary host that a launcher created a moment ago cannot be told from an unused placeholder
tab, so in that gap the replacement is admitted and the launcher's start is the one refused.
Tests: `TabHostReplacementTests`, `TerminalSessionReplacementTests`, `OpenProjectRoutesTests`.

### Closing a VibeStudio window (VIBE-455)

The desktop owner sends `prepare-close <uuid>` over its backend's stdin. The root's
`DesktopClose` singleton holds new starts before checking the root lifecycle gate
(`CanReclaim`), tab creation and the entire tab registry with the same per-child check as
browser replacement. Every start must observe the hold inside its gate. A start already
past it holds the gate or has published its session. Missing readiness, startup,
unconfirmed starts and unfinished post-exit work require confirmation. The sole reply
is `studio-close <uuid> idle` or `studio-close <uuid> busy` on stdout.

Unlike a refused browser replacement, a busy Studio check retains the hold. Cancel and
an unsaved-changes veto send `cancel-close <uuid>` on the same ordered pipe. Closing
keeps the hold through authenticated shutdown. No renderer credential is needed to
release it. Tests in `TabHostReplacementTests` and `vibestudio/test` exercise both
race orders, canceled checks and the Electron unload veto.

## Local API Surface
Automatic placeholder cleanup uses `POST /api/v1/terminal/tabs/{tabId}/prune`.
`PruneUnusedTabAsync` holds the same per-child gate as Start and removes only an ordinary,
never-started host whose child status confirms it is inactive, sessionless and reclaimable.
Unavailable status, a pending or earlier Start, and owned/Automation hosts refuse cleanup
with 409. The frontend retains the tab and viewer on refusal or request failure.
Explicit user closes continue to use `DELETE /api/v1/terminal/tabs/{tabId}`; automatic
cleanup must never fall back to that destructive endpoint, including with older backends.

From `Routes/TerminalRoutes.cs`:
- `GET /api/v1/terminal/status`
- `POST /api/v1/terminal/start`
- `POST /api/v1/terminal/stop`
- `POST /api/v1/terminal/input`
- `GET /api/v1/terminal/snapshot`
- `WS /api/v1/terminal/ws`

Agent/tool control surface (from `Routes/AgentToolRoutes.cs`):
- `GET /api/v1/agent-tools/terminal`
- `POST /api/v1/agent-tools/terminal/open`
- `POST /api/v1/agent-tools/terminal/input`
- `POST /api/v1/agent-tools/terminal/{tabId}/input`
- `POST /api/v1/agent-tools/terminal/snapshot`
- `GET /api/v1/agent-tools/terminal/{tabId}/snapshot`
- `WS /api/v1/agent-tools/ws` with JSON actions `list_terminals`, `open_terminal`,
  `send_terminal_input`, and `get_terminal_snapshot`.

These tool endpoints are non-viewer control paths. They must not call `HandleWebSocketAsync`
or connect to `/api/v1/terminal/ws`, because that route enforces viewer takeover semantics.

Terminal snapshot responses include plain `screenText` and reserved renderer hints. `xterm_ui_bytes`
contains base64 ANSI replay bytes generated from the backend `TerminalEmulator` grid serializer, so
xterm.js consumers can render the current TUI state without taking over the terminal WebSocket.
`xterm_png_string` is nullable on the backend and is intended to be filled by browser consumers after
they render/capture the xterm canvas.

## Takeover Rules (Current)

1. Local viewer A -> local viewer B:
- old local WebSocket is closed with reason `Session taken over`.

2. Local viewer connects while remote viewer is active:
- local side sends `__disconnect_browser__:{reason}` via relay socket.
- relay closes remote browser WebSocket.

3. Remote viewer connects while local viewer is active:
- relay may send `__replay__` OR input activity (for example Codex attach path using `Ctrl+L`).
- local side disconnects local viewer on first remote takeover signal with reason `Session taken over by remote viewer`.

4. Remote viewer A -> remote viewer B:
- relay service enforces one browser per session and closes old browser.

## Frontend Notes (local web UI)
`wwwroot/js/modules/terminal-multitab.js`:
- xterm.js with FitAddon
- WebSocket binary mode (`arraybuffer`)
- sends resize control `__resize__:{cols},{rows}` after fit and on resize
- de-dupes identical resize frames to reduce redraw churn/cursor jitter
- displays takeover notices through the shared application toast with `requireDismiss: true`,
  outside the xterm byte stream; remote takeover identifies the host and offers manual Connect

## Known Constraints
1. Single active terminal session (`TerminalSessionService` static state).
2. One active local web viewer at a time.
3. Grid replay is generated from the headless `TerminalEmulator` (20k-line scrollback), not a fixed byte ring buffer.
4. Input/output are raw terminal bytes; rendering correctness depends on xterm configuration and PTY dimensions.
5. `ITerminalIoObserverService` dispatch is in-process only.

## Common Failure Points
1. Concurrent `SendAsync` on same WebSocket (avoided by channel-backed send loops).
2. Shared buffer reuse corruption (avoided by copying before async send queueing).
3. Reconnect duplication from replaying partial AI CLI terminal history (previously mitigated by redraw-first reconnect policy for all current managed AI CLIs; the current branch is intentionally trialing atomic snapshot attach instead).
4. Oversized control/input payloads (guarded at 256KB).

## Regression Notes (2026-03)
These issues regressed in production-like usage and should be treated as guardrails:

1. **Remote session looked random/disconnected**
- Symptom: remote terminal would drop after a while, often around idle periods.
- Root cause: local-owner lifecycle watchdog could stop the parent process when no local browser owners existed; tab child processes then exited when the parent went away.
- Fixes:
  - `TerminalTabHostService` acquires a lifecycle owner while at least one tab child exists.
  - `TerminalSessionService` acquires a lifecycle owner while an active terminal session exists.
- Log signature:
  - `[Lifecycle] No active local browser/terminal owner for 120s. Stopping process ...`

2. **LLM terminals showed doubled/duplicated UI blocks**
- Symptom: repeated welcome cards/prompts after reconnect/takeover sequences.
- Root cause: replaying partial full-screen TUI state can conflict with redraw-based attach behavior.
- Fix:
  - local reconnect path skips replay for all current managed AI CLIs and requests redraw (`Ctrl+L`) after WebSocket consumer subscription.
- Guardrail:
  - if replay is ever reintroduced, limit it to plain shell / line-oriented sessions and re-test every AI CLI separately.
- Current experiment:
  - this branch is intentionally trying atomic snapshot attach (`SubscribeWithSnapshot` / `PushSnapshotTo`) to see whether removing snapshot/live interleaving fixes the duplication without redraw pokes.
  - treat that behavior as experimental until Claude/Codex/Antigravity/Copilot reconnect and takeover flows are re-tested.

3. **Font size / font family changes duplicated full-screen UI blocks**
- Symptom: changing terminal text size or font could leave several historical full-screen redraws visible in the browser.
- Root cause: local xterm display kept old screen content while the PTY redrew into the resized geometry.
- Fix:
  - display-metric changes reset the local xterm view first, then perform one geometry sync to the PTY.
- Guardrail:
  - re-test active Claude/Codex/Antigravity/Copilot sessions while changing font size and font family.

## If You Modify This Area
1. Update both control protocol helpers if command names or parsing rules change:
   - `VibeRails/Services/Terminal/Protocol/TerminalControlProtocol.cs`
   - `VibeRails-Front/Services/WebSockets/TerminalControlProtocol.cs`
2. Keep takeover and replay semantics consistent between local and remote paths.
3. Re-test these scenarios:
   - local reconnect
   - remote reconnect
   - local takeover from remote
   - remote takeover from local
   - resize sync in both viewers
   - remote-only session survives beyond 120s with no local browser connected
   - Claude/Codex/Antigravity/Copilot local reconnect do not show duplicated welcome/prompt blocks
    - Claude/Codex/Antigravity/Copilot font size and font family changes do not leave duplicated full-screen UI blocks

---

*Last checked: 2026-08-11T00:00:00Z by claude (opus-5)*
