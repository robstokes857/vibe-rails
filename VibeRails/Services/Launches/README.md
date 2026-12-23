# Launch definitions and runs

`LaunchService` is the shared admission boundary for HTTP, MCP, Board launches,
Git events and schedules. `ILaunchStore` owns the global catalog in
`~/.vibe_rails/launches.db` in every build configuration. Startup creates the
component automatically, with WAL, the shared SQLite busy timeout and additive,
versioned schema setup. It starts empty; no environment or Job is imported.
Connections come from the pool like state.db and board.db (VIBE-322); nothing relies
on a close-time checkpoint, because backups take an online snapshot (below). Tests
pass `Pooling=False` so their temporary files can be deleted.

A preset owns an ID, revision, name, description, provider, typed options,
additional argv, optional prompt, enabled state, purpose, timeout and timestamps.
A nonblank prompt derives `agent`; a blank prompt derives `quick-launch`.
Quick Launches can be started manually, but cannot be assigned to automatic
bindings or Board agents. Attachments belong to the preset ID. Presets never
own or copy a CLI installation, home, configuration directory or workspace.

An Action contains exactly one `script`, `vca` or `code-quality` payload. Scripts
use the established containment, interpreter and content-hash validation.
Saving a script Action approves those bytes for the current project, in the
same transaction as its revision. Another project must explicitly save and
approve its own script content. Check findings remain separate from a configured
minimum-grade failure. Check evidence and terminal session references are saved;
terminal transcripts stay in the existing recording store.

## Project scope (VIBE-307)

Agents, Quick Launches and Actions have optional `projectPaths`. An empty array
means **All projects**. New definitions default to that behavior; omission or null
on an update preserves the existing selection. A scope change uses the same
`expectedRevision` as every other definition edit. `ILaunchStore` saves the definition,
scope and any script approval in one transaction, so stale edits cannot partially apply.

Membership uses `LaunchProjectScope.Key`: a full local root path without its trailing
separator, upper-cased on Windows/macOS as with existing launch project keys. Editable
display names and Git remotes never identify projects. Independently opened clones
and worktrees are separate scopes. A Board-launched session retains its owning
project through the existing project resolver, even when working in a managed worktree.
Path aliases/symlinks are not resolved into a shared identity;
use the known root offered by VibeRails. Case-sensitive volumes on Windows/macOS retain
the existing platform-level path-comparison limitation.

`GET /launch-projects` and MCP `list_launch_projects` return known cached roots,
session projects and sandboxes, plus the current project, with `{id,name,path,isCurrent}`.
Closed windows and temporarily absent directories are included; no repository scan
is performed. Names use the same saved display-name reader as Settings. The editor
keeps previously selected IDs even when discovery no longer returns them.

The default catalog contains this project's definitions. `GET /launch-catalog?includeAll=true`
(MCP `includeAll:true`) provides all definitions for management, with `inProject`,
`canLaunch` and an ineligibility reason. Individual definition reads and list routes
remain global. **Manage all projects** on AI Agents deliberately exposes this view.
The terminal/Board preferences catalog retains all entries and their saved order,
annotating `inProject`; launch pickers exclude out-of-project entries even when hidden
items are otherwise included. Saved selections remain visible as unavailable.
Quick actions and the VS Code launch tree use the same project catalog and eligibility.

Scope is enforced for every new admission, including HTTP/MCP, Board, schedule and Git
events. The store rechecks it under the enqueue writer transaction, including retries
of original snapshots. Repeated delivery of an already-admitted occurrence still
returns that run. Narrowing scope does not cancel or rewrite admitted runs or running
processes, bindings, Board selections or history. Existing disable/retire and script
content checks still apply at execution. Retrying a completed run requires current
scope eligibility even though its original execution inputs remain immutable.

All projects means availability, never new schedules, fan-out or script approval.
An unchanged script definition can be managed from outside its scope, or when its
file is unavailable here, without approving its bytes in that project; changed script payloads still require normal
validation. A newly allowed project must explicitly approve its own script content.

`launches/4` automatically creates the additive `DefinitionProjects` mapping table;
zero mappings means global. Reads overlay it on the definition JSON. Older writers
that omit unknown JSON fields cannot erase mappings. Older executables **do not enforce
project scope**; additive storage compatibility cannot change their launch behavior.
No schema generation bump, backfill, data conversion or manual migration is required.

## Frontend contract (VIBE-292 / VB-4OG9T-366)

Manual preset runs accept an optional `userMessage` (up to 8,000 characters).
Quick actions provides an inline field. The VS Code Launch view's **Run with message…**
row action asks before opening the dashboard (blank continues; Escape cancels).
All manual preset launches through the shared UI controller, including native
terminals and the VS Code bridge, require a nonblank answer when the saved prompt
contains `{{user_message}}`. If no message was supplied, the prompt-values dialog
collects it alongside custom variables; Cancel or Escape queues nothing.
The immutable run context
keeps the message separately from the template, including on retry; it never edits
the preset. `PromptPlaceholderService` substitutes `{{user_message}}` once, or
appends the message when no such token exists. Message text is never interpreted
as placeholder syntax. Missing/blank messages resolve to empty text, including on
scheduled and Board launches. Unattended launches never open input dialogs.
Custom `{{name}}` variables retain their existing
required-value dialog. The final prompt still has the 30,000-character limit.
This is an additive JSON field in existing run snapshots, with no schema change;
older executables do not resolve this new placeholder or use the message field.

Code quality Actions are offered in every UI catalog, Quick actions, Board add/run choices
and the definition editor. VIBE-309 briefly hid them with a presentation filter; VIBE-311
removed it. No stored data was changed by either.

The source contracts are `LaunchContract.cs` and
`VibeRails.Data.Abstractions/Launches/LaunchRecords.cs`. Property names are camelCase
on HTTP. All routes below are under `/api/v1`, on the existing authenticated root
listener. Both credentials are required. The server derives the project; a body
cannot select an arbitrary project. MCP `LaunchTool` uses the same services and
the existing local-user project resolver.

| Route | Contract |
| --- | --- |
| `GET /launch-catalog` | `{items}` with stable ID, definition type, derived kind, revision, capabilities, project eligibility/reason and a check Action's saved `check` scope; `includeAll=true` for management |
| `GET /launch-projects` | Known local project IDs, saved display names and paths, including the current project |
| `GET /presets`, `GET /presets/{id}` | Global preset records |
| `POST /presets`, `PUT /presets/{id}` | `SavePresetRequest`; returns `{preset,affectedBindings}` |
| `GET /actions`, `GET /actions/{id}` | Global single Action records |
| `POST /actions`, `PUT /actions/{id}` | `SaveActionRequest`; returns the saved Action |
| `POST /presets/{id}/retire`, `POST /actions/{id}/retire` | `{expectedRevision}`; retains history and attachments |
| `GET /trigger-bindings` | Current-project bindings; optional `definitionId` |
| `POST /trigger-bindings`, `PUT /trigger-bindings/{id}` | `SaveBindingRequest`; `enabled:false` disables |
| `POST /runs` | `{definitionId,definitionType,occurrenceId?,nativeTerminal?,terminalTab?}`; queues latest revision; presets use native terminals outside Board unless the terminal picker requests an ordinary interactive tab; Actions retain the requested presentation (default false) |
| `GET /runs` | Optional `definitionId`, `before` and `limit` (1–100); `{runs,nextCursor}` |
| `GET /runs/{id}` | Project-scoped immutable inputs and current process state |
| `POST /runs/{id}/resolve` | `{confirmedStopped:true}` after inspecting an uncertain launch and stopping surviving descendants; rejects live/unverifiable recorded owners, ends as interrupted, never retries |
| `POST /runs/{id}/cancel`, `POST /runs/{id}/retry` | Cooperative cancellation; retry returns a new original-snapshot run |
| `GET /runs/{id}/evidence` | Saved deterministic check evidence |
| `GET, POST /presets/{id}/attachments` | Owner metadata; POST `{name,dataUrl}` |
| `GET /presets/{id}/attachments/{attachmentId}/content` | Owner-scoped download |
| `DELETE /presets/{id}/attachments/{attachmentId}` | Removes from editor, retaining snapshot bytes |
| `GET /runs/{id}/attachments/{attachmentId}/content` | Project- and snapshot-scoped retained attachment |
| `GET, PUT /board/columns/{column}/launches` | `{selections:[{definitionId,definitionType,gate,cardTypes}],revision}` |
| `GET /board/cards/{card}/launches` | Ordered lane entries, process state, verdict and run reference |
| `GET /board/cards/{card}/launches/runs` | `{runs,nextCursor:null}`: that card's runs newest first, 50 per page; `offset` (0–1,000,000) pages back. The card dialog uses it instead of filtering project-wide `/runs` |
| `POST /board/cards/{card}/launches/{entry}/skip` | User skip, scoped to the current entry |

Creates use `expectedRevision:0`; updates must use the positive revision returned
by the server. Definition conflicts return HTTP 409 with
`{error,code:"revision_conflict",currentRevision}`. Validation returns 400 with
`{error,code:"invalid_launch"}`. Missing scoped resources return 404. Board lane
conflicts use the existing `{error}` response. Do not silently resend a stale edit.
Clearing a prompt returns affected schedule/event bindings; these stay visible
and become ineligible. Existing queued Agent snapshots retain their own prompt.

The picker key for a preset is `preset:<stable-id>:<cli>`; `base:<cli>` remains
available. Start saved definitions through `/runs`; observe the run's `tabId`
and `sessionId` to navigate to its terminal. A successful enqueue is not a
successful process. Native runs have no tab ID. The terminal picker sends `terminalTab:true`
for a saved Agent or Quick Launch. This additive snapshot field applies only to manual
non-Board presets, including retries. It opens a normal tab outside the robot menu, retains
the saved prompt/options and run history, and exempts interactive sessions from agent idle
cleanup. The opposite additive field is `unattended` (VIBE-386): a Board launch (`board`
trigger) is an ordinary tab unless it is a code review an agent started, and then the
dispatcher creates its host for the robot menu as it does for a lane Agent's
(`CreateLaunchTabAsync`, identity attached at creation). Retries keep it. The UI remembers its preset selection and name and focuses the tab after its
session starts without opening the definition editor. Leaving the terminal cancels only
the UI's launch polling, not an already queued run. Each picker launch is its own tab:
the same definition can be started again while an earlier tab is open or still starting
(see the claim rule under Execution and recovery). The root that receives the request
opens the tab before it answers (`LaunchDispatcher.DispatchRequestedTabAsync`, also on
`/runs/{id}/retry`), so the response already carries `tabId` and `sessionId`, or the
failure and its `error`. If a run is still queued after 30 seconds the UI cancels it, so
a tab cannot open later unasked; a claimed run is followed for two minutes. A launch
that does not open reports the run's own `error`.

`LaunchExecution.BeforeSpawnAsync` reserves a session before the PTY starts. A startup
rollback records exit code `-1` and a safe `error` on the preset run before closing the
recording, so the scheduler cannot lose the reason when it reconciles the session. The
reserved IDs stay in history. The picker skips adoption for that combination, and a
synchronous Board launch reports the failure before looking for a session link.
If the required Windows console host fails, the user sees the repair instructions.
Installation paths and other diagnostics stay in the local log.

Other non-Board preset launches, including the catalog, Quick actions, VS Code,
Quality/Rules fixes, schedules and Git events, use native terminals. UI callers leave the
current view open and poll for startup or failure. `LaunchService` enforces this default
even for callers that request `nativeTerminal:false` alone. Board managers, card runs
(including the manual trigger) and lane
agents use in-app terminals, even if a caller requests native presentation. Scripts and
checks retain their existing presentation; signed library scripts use their private window.
Synchronous Board launches return a conflict and cancel
their queue entry when capacity is unavailable, so manager registration cannot
be deferred past the caller's launch transaction.

Attachment rules reuse Board's filename normalization and byte sniffing: 40
current attachments per owner, the same supported content and no added per-file
size limit. HTTP content is a sandboxed, nosniff download. MCP returns bounded
UTF-8 Markdown/TXT (default 40,000, maximum 250,000 characters), or images up to
5 MiB. Other content stays available in the editor. Removed attachment IDs in
older run snapshots remain readable through the run route. No fake Board card,
relationship or comment is created.

## VCA rule responses (VB-46)

In **AI Agents**, edit a saved AI Agent or script Action, choose **Create schedule or event**,
then **Rule violation** and a repository rule. Save to associate that target with the rule;
turn off the binding's **Enabled** switch to disable it. This is a project-scoped association
in `launches.db`, not new `vc.rules.md` syntax. Rules remain in their declaring files.
The existing revision-checked `/trigger-bindings` contract accepts `trigger:{kind:6}` and
`rule:{sourcePath,ruleText}`. The source is stored as a repository-relative Git path; the
exact parsed rule text and declaring file identify it together. Enforcement changes do not
change identity. Moving a rule or editing its text requires updating the selection. Duplicate
declarations of the same text in one file represent the same rule response.

The shared rule reader validates new/enabled selections. Disabled bindings can retain a
missing rule. The editor retains unavailable selections and reports rule-list failures.
Only prompt-bearing Agents and approved script Actions qualify; check Actions and Quick
Launches do not. Normal project scope, revision, disable/retire and script-byte approval
checks still apply. Admission rechecks the binding within the run's writer transaction.

Only installed pre-commit and commit-msg hooks pass `--enqueue-automations`. The latter
evaluates deferred message rules. The non-blocking automated-workflows step consumes explicit
`VcaRuleViolation` records before the generic before-commit STOP skip. Passing, deferred,
unrecognized, SKIP and DISABLED rules never produce those records. Recognized but unevaluable
rules retain their normal violation policy. Ordinary validation, check Actions and previews
have no admission side effects. WARN/COMMIT/STOP behavior is unchanged: STOP still blocks,
COMMIT still needs its message acknowledgment, and either can queue a response. An explicit
[signed STOP exception](../VCA/STOP_BYPASS.md) can allow its covered violations while preserving
rule-response admission. Queue/storage
or eligibility failures appear in the hook transcript without changing enforcement.

`LaunchEventService` snapshots `RuleLaunchContext` in the normal immutable run. It contains
rule identity/text, declaring file, enforcement, reason, scoped changed paths (including both
sides of renames), repository, base commit when one exists, base tree, staged tree and hook stage.
No future commit hash is required. The occurrence key hashes the rule identity, target type/ID
and base-commit/base-tree/staged-tree tuple, scoped by project. Repeated hooks, concurrent delivery,
duplicate bindings and evaluation in both hook stages converge on one run. Changed staged
content or a changed base makes a new occurrence. Unstaged edits and message-only edits against
the same snapshot do not. A different target is an independent response; failed eligibility
does not consume an occurrence. Explicit run retries retain original evidence.

At execution, `RuleLaunchDelivery` materializes the captured JSON under the install's
`launch-context` directory. Both scripts and Agents receive `VIBERAILS_RULE_CONTEXT_PATH`;
Agents also receive a prompt pointing to it after normal placeholder resolution. Rule text
never becomes shell source or a placeholder template. Run history shows the rule and reason,
with the full context in Run configuration. Context files are derived evidence; the queued
snapshot remains authoritative and recreates them on execution.

Response processes receive `VIBERAILS_RULE_RESPONSE`, inherited by their child Git hooks.
Those hooks suppress rule responses for all rules/targets and explain why, while still applying
the commit gate. This prevents automatic response chains within the process tree; it is loop
prevention, not a security boundary against a process deliberately removing its environment.
No backend-global environment is changed. Hook admission opens only `launches.db`, not
`board.db`. Durable runs wait for an open root's existing scheduler; no daemon is introduced.

Regressions: `RuleLaunchTests`, `rule-launch-bindings.test.mjs` and
`UITests/playwright.rule-launches.config.js` (real editor, mocked API, 320/375/768/1024px).

## Execution and recovery

For a native run, the root claims capacity and uses the existing OS-terminal launcher
to invoke `--launch-run <id> --workdir <dir>` as separate argv. That execution child
starts no root scheduler. It validates the immutable snapshot again and owns normal
session recording, cancellation and deadlines. Presets use the native console/PTY
path; prompt-bearing Agents receive explicit instructions to save their results and call
`end_agent_session` after completing their assignment. `NativeLaunchRunner` adds this guidance
before placeholder resolution and recording the final prompt, preserving the snapshot's
composed prompt/override precedence. Native Quick Launches receive no auto-close instruction.
Actions stream their captured output to the console and the recording. No
legacy Job or Environment is created. Native mode is an additive snapshot JSON
field, with no schema change. A native claim unacknowledged after 30 seconds is
atomically sealed only if execution has not started; a late child then cannot spawn.
Run history retains cancellation and outcomes even when the native window closes.

The opt-in Windows fixture at `Tests/headless/NativeLaunchSmoke` exercises real
native windows, preset PTYs, script execution, output, cancellation and process exit
using disposable data and fixed PowerShell commands; see its README.

Admission snapshots definition revision, options, composed prompt template,
attachment IDs, trigger occurrence, project and Board context. Editing changes
future admissions only. Retry copies the source execution inputs and links `sourceRunId`,
applying the current Board/native presentation policy to the new preset run without
changing the original record. The store applies that policy after loading the authoritative
retry source. Run now reads the latest definition. Both reject retired/disabled definitions and
unsupported inputs. `{{step:...}}` is rejected on save, admission, retry and
execution, including old queued payloads. Supported ordinary substitutions run
once in the executing child; its exact final prompt is recorded before spawn.

Claims atomically reserve one of three machine-wide slots, with at most one
active run of a definition per project. An interactive terminal-picker tab
(`LaunchSnapshot.IsInteractiveTerminal`) is exempt from both and counts toward neither:
its run stays active for as long as the user keeps the tab, so under the limits one open
tab blocked every later start of its definition in that project, and three open tabs
blocked all launches on the machine. The limits bound work VibeRails starts by itself;
the tab strip's own limit bounds these. `LaunchStore.ClaimSql` mirrors that property
with `json_extract`, and `OnlyAnInteractiveTerminalTabIsExemptFromTheAgentLimits`
keeps the two in step. Root-only scheduling uses a renewable
SQLite lease. Dispatch prefers a root open on the run's project; another root
may take over after 30 seconds only when no root for that project remains open.
Two roots can be open on one project (a VS Code window and the browser, or two
versions). A terminal-picker tab belongs in the root whose page asked for it: that
root inserts new picker requests and retries already claimed in the admission transaction.
A private per-request token binds dispatch to that request; duplicate occurrences cannot
redispatch another request's claim. Other roots, including older schedulers, never see the
new run queued. A delay between separate enqueue and claim operations previously let an
older root take the run, opening a tab the requesting page could not reach.
For legacy or external queued picker runs, schedulers retain
`LaunchScheduler.RequestedTabGrace` (6 seconds) before fallback dispatch. The grace is a
delay, not a ban, because an older root queues the run and claims it on its own next tick,
and a retry queued from outside a root has no root of its own.
Before/after-commit hooks only enqueue; VCA preflight blocking
remains independent. No daemon or OS registration is added.

Hooks never open `board.db` (`LaunchEventService.Create` builds a `LaunchService`
without a Board store), so a busy, newer or damaged Board database cannot fail a
commit. Their preset snapshots leave `ContextIncluded` off; the root's terminal
start then adds the nudge and App/Board context for the run's project, as the
retired Jobs hook path did. Every other admission composes them up front.

`ProjectKey` (upper-cased on Windows and macOS) is only the comparison and lease
key in `Runs.ProjectPath`, bindings and `project:<key>` leases. It is never a
working directory or a path shown to the user. Each snapshot context records
`projectRoot`, the project as the queuing root spelled it, and `Root` falls back
to the key for runs queued before VIBE-296. Bindings record their root the same
way. Nested Board launches, Action scripts and checks, Board links and context
resolution use it. `launches/3` adds `ProjectRootPaths(ProjectKey, ProjectRoot)`,
which the scheduler writes alongside its project lease. Open-root readers, such as
the review inbox clone list, return those paths. A lease from an older build still
answers with its key. The table is separate, not a `RuntimeLeases` column, because
older builds insert into that table positionally.

A Board launch passes `sessionTitle` (`{DisplayId} · {Title}`). The dispatcher
uses it for the tab title and for the card's one session link. When the CLI's MCP
connection attached the session first, the dispatcher refines that attachment's
origin instead of linking it again. Agent comments take their purpose from a saved
review or review origin first, then from the preset snapshotted on the session's
launch run (`BoardService.FindAgentPurposeAsync`). Lane entries are written only
when their process status changes, and entries whose run has ended are not ticked.

Run states are `queued`, `claimed`, `running`, `uncertain`, and terminal
`succeeded`, `failed`, `cancelled`, `timed-out`, `interrupted`. Cancellation does
not release running capacity before termination. An Action cancelled between claim
and durable start acknowledges its owned claim immediately, releasing unused capacity
without creating or finalizing a session. Dispatch validation failures and request
cancellation before handoff also release the owned claim, using cleanup independent
of the cancelled request. Once handed off, the execution owner retains responsibility
for termination and capacity release. CLI deadlines are watched by
the owning child; script deadlines use the script runner. Prompt-bearing Agent presets
also finish after two minutes without PTY output, for native and Board runs. Interactive
terminal-picker runs stay open while idle. Automatic idle completion closes
the specific CLI process tree, finalizes its recording and removes its agent tab; Quick
Launches and ordinary interactive terminals remain open. Every nonempty PTY chunk restarts
the idle window. Inactivity is recorded distinctly from an explicit `end_agent_session`
call, and a successful idle close never supplies a missing review/check verdict.
Root recovery compares
session outcomes and PID creation times. Scripts also record child identity so
a dead root cannot make a live script appear finished. A crash before durable
spawn acknowledgment remains uncertain and reserves capacity until the user confirms recovery through `/resolve`. Unstarted sealed CLI claims are reconciled safely because spawn must follow the durable start. There is no blind
automatic retry and no exactly-once guarantee for external side effects.

Board assignments and pending entries remain behind `IBoardStore` in `board.db`.
An entry commits a run first, then acknowledges it separately. Repeated delivery
finds the same occurrence even after a definition edit. Ordered entries wait for
predecessor processes to end, then continue after success, failure, cancellation,
timeout or interruption, regardless of the reported result. Queued, claimed,
running and uncertain processes still hold their successors. The lane editor
offers ordering only, with no continuation-result selector. Existing `gate`
fields remain compatible storage/wire metadata and preserve legacy review
attribution and validation, but never decide whether the next entry runs. New
UI selections omit the field; no stored selections or history are converted.
Review passes still require the reporting session's complete, current saved
review when review validation applies. A process exit alone does not approve a
review. User skips cancel active work before releasing successors. Lane
configuration edits affect future entries. Each step selects which card types trigger it.
Existing and new steps default to all types. An empty list disables automatic entry for that
step. Omitting `cardTypes` on save preserves an existing step’s filter. Creation and moves
snapshot only matching steps in run order. Manual card runs stay available for every type.

## Cutover and compatibility

Environment, environment-settings, Step, Job and old Board Automation HTTP
surfaces return retirement responses. `--env-id`, `--job-run` and `--env` with a
custom environment name are retired: `Program.cs` exits with code 2 through
`RetiredLaunchArguments.IsRetired`. `vb --env <base-cli> --workdir <dir>` remains,
because native-terminal base CLI launches (the sandbox launch route) spawn exactly
that. Base CLI launches, Board managers and script/check engines remain.
Legacy rows, schema, folders and recordings are retained without conversion or
cleanup. An old saved selection is unavailable until explicitly replaced; names
are never matched to new IDs. An old lane selection (a Job id in the Board's
board/6 and board/7 tables) is not in the lane panel's run order, so agents are
not shown it either: `list_board_columns`, `list_boards`, the lane line of
`get_board_card`, the `move_board_card` report and preview, and the launch prompt
list a lane's current Agents and Actions only (VIBE-372). An older application version can still run its own
old schedules independently. New capacity claims coordinate new-version roots;
they do not coordinate the retired scheduler in older binaries.

Configuration backups include an online snapshot of `launches.db` and scripts
referenced by current Action bindings. They retain the legacy installation folder
without interpreting retired Environment/Job rows or traversing external retired
homes. Existing state snapshots preserve those old records for recovery.

Provider parity uses `BaseLlmOptionsBuilder` plus process-local controls:
Claude model/effort/YOLO, inline `fastMode` settings, no-session-persistence,
system prompt, bare and debug; Codex model/effort/speed/YOLO and alternate-screen
configuration; OpenCode-family plugin disablement through existing `--pure`
preparation. Additional argv retains other supported flags. Existing command
preparation owns TokenSaver, MCP registration, credentials and sanitization.

## Browser and VS Code integration

The AI Agents view and native VS Code launch tree use the same global catalog.
VS Code preset launches enter the dashboard prompt resolver so custom template values
use the same UI; Actions can be queued directly by the extension.

The catalog returns retired definitions (`retired: true`, never launchable) so saved
selections and history can still name them. Every launch list hides them: the AI Agents
page, Quick actions (through `canLaunch`) and the VS Code launch tree. A list that shows
them presents deleted definitions as "Unavailable" (VIBE-311).

The signed script library is not part of this catalog or of `launches.db`. Scripts
registered there (VS Code's **Add to VibeRails Scripts…**) are listed beside the catalog by
the AI Agents page, and their signed entries by Quick actions and the VS Code launch tree,
from `GET /api/v1/python-scripts`. They run in the library's private script terminal with
its own signing rules, never through `/runs`; see the
[script library guide](../PythonScripts/AGENTS.md). A script Action is the definition to
use for run history, project scope, schedules or Board lanes.
`POST /runs` optionally accepts `promptPrefix` (for a Quality/Rules task), `initialPrompt`
(filled template values) and `expectedRevision`. The immutable context retains the
one-run override; the saved preset is unchanged. Both prompt fields reject retired step
syntax. Project and execution directory still come only from the authenticated root.

`POST /board/cards/{card}/launches` queues a definition using the saved project-owned
card context and normal Board grants. A card's lane entries and runs are read per card
(`GET /board/cards/{card}/launches` and `.../launches/runs`) and shown on that card's
Automations rail, with the existing retry and per-card skip endpoints. The lane panel
lists no runs: `GET /board/columns/{column}/launches/activity`, which returned every
card's current entries for a lane, was removed with its "Card runs" list (VIBE-372).
These routes use normal root authentication and no schema migration or legacy-data
conversion.
