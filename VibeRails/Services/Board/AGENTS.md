# Working on Vibe Board

Research runs automatically for new cards created by people or agents on every writable Board
with a linked account. It is free and has no Board switch. Hosted browser and MCP cards qualify
after sync. Creators can attach their own MCP session and edit the card before starting work.
Items pulled from Jira or Azure DevOps count from the first pull, and findings stay off the tracker.
The open root waits for at least 20 characters in the saved description and 15 seconds
without changes. A failed first attempt gets one retry after a minute. Attachment changes, a requested
refresh on project transfer or a change of more than half the description start a new round.
No attempt starts after agent work begins. **Send now** shortens only the displayed countdown.
The saved card's Research section can start a fresh round for one eligible card, including
an older card, an unchanged card with findings or a card whose automatic retry failed (VIBE-439).
Research never holds a launch. It uses bounded local tools and saves a separate Research
comment without replacing the description.
Read [the research contract](Research/README.md) before changing eligibility, provider calls,
file access, cancellation or launch coordination. Enterprise policy injection is not implemented.

A card's research is versioned (VIBE-410). A working agent receives the current version in its
launch prompt, whether it was started from the card, by a lane or by the card's Run (a reviewer
and a manager read the card instead), and keeps it current with `edit_board_research` (one passage) or
`update_board_research` (the whole text); `get_board_research` and `delete_board_research`
complete the set, and the card dialog's Research section shows a History of who changed what. Every version is an appended Card Log row: the Research comment, or a
`change` entry carrying `research`. **Never edit or delete one** (owner requirement): appended
rows are what Board sync uploads and the data backup captures. Research is the one thing read
back from the Card Log; card fields still are not. Contract:
[Research versions](Research/README.md#research-versions-agents-keep-it-current-vibe-410).

The top navigation's **Context** workspace edits five levels in order: **App**, **Project**,
**Board**, **Card** and **Card type**. The Board settings Context link opens that workspace with
its board selected. `Services/Terminal/Commands/ContextLevels.cs` renders the same labelled
block for card prompts, ordinary launches, context estimates and `get_board_card`. App and Board
follow the launch's Nudge switch. Project follows the repository, and the card levels apply to
card agents. Card launches set `ContextIncluded` after composing the prompt so the child adds
no duplicate context. App, Project, Board and the shared Card/Card type record save with
independent revisions behind `IBoardStore`.

Cards have a local pin toggle. Pins preserve their slots during automatic activity promotion,
including when another card is promoted; explicit dragging still moves a pinned card. Existing
attention grouping remains authoritative. Automatic promotion fills only unpinned slots in the
touched card's attention group, using the displayed order rather than raw Position values.
Pin writes are scoped and do not themselves promote cards.

## Agent workflow (VIBE-52)

Cards default to Manual. Agent mode has a separate manager picker/settings and keeps Assignee
as the default worker. `BoardLaunchService` starts the saved manager for ordinary work intent;
explicit worker launches accept a selection and bounded task without rewriting assignments.
Managers and direct workers/reviewers use `agent_manager` / `agent_worker` session origins.
Planning-only workers use `agent_worker_planning`, retaining their Worker role. Managers and
planning workers cannot be coding sources; reviewer workers are excluded by review metadata.
One manager may coexist with one direct worker; launch exclusion remains root-local. List,
detail, paging and activity responses focus the manager on Agent cards. Real worker recordings
stay in Sessions; desktop presence remains independent.

Launch prompts are role-specific: Manual launches retain their existing work/review/discussion
instructions; Agent managers start with orchestration instructions, must delegate execution to a
separate Board worker session, and never implement the task themselves. The saved Assignee is
the default worker. Agent workers start with their bounded assignment role.
The manager's prompt owns evidence-based lane movement and closure through existing tools.
Delegated workers and lane Automation prompts report their own step and hand off without moving
the card. A manager polls status/reviews, preserves handoffs, and stops after closure, Manual
selection or an owner blocker. No deterministic lane transitions, live TUI input or background
host are added. Restart a stopped manager using Start Agent workflow; it recovers saved work.
Nullable `board-agent-workflow/1` columns are additive with no backfill. Manager configuration
and its change history stay local, preserving the existing hosted sync protocol.

### AI board manager (VIBE-52 follow-up, VIBE-204)

One manager per board, above the per-card manager, behind the machine-wide **AI board manager**
switch (Settings > AI board manager, off by default; `BoardManagerFeature` in board.db,
`GET|PUT /api/v1/board/ai-board-manager`). While the switch is off the board manager does not
exist for any reader: `GET …/manager` returns `enabled: false` and nothing else, saving or starting
one is a 409 naming the switch, `await_board_events` answers that it is off, the card editor offers
no **Use the board manager**, Board settings has no **Manager** tab, the header chip is hidden, and
an Agent card needs its own manager exactly as before (the store's message is the old one). Saved
board managers and board-managed cards are kept; turning it off stops nothing that runs.

Board settings > **Manager** saves a selection, base options, **Workers at a time** (1–4, default
1) and **Manager instructions** (standing orders, 4,000 characters) in `BoardManagers`
(`board-agent-workflow/2` and `/3`, additive; `BoardManagerService`,
`GET|PUT /api/v1/board/boards/{boardId}/manager`, revision-checked; an empty selection clears the
row; omitted instructions or limit keep what is saved, and omitted options stay while the manager
is unchanged, as on cards). An Agent card **without** its own `ManagerSelection` belongs to the
board manager; a card that keeps its own manager is not, and is listed to it as such. The store
owns that rule inside the card write transaction (`ValidateAgentWorkflowAsync`): Agent mode needs
the card's manager, or the board's while the switch is on. Removing the board manager or turning
the switch off never blocks ordinary edits of a card that relied on it; only an actual workflow,
manager or board change re-checks (a resent unchanged value does not), the editor likewise checks
only a new Agent card or a changed assignment, and Start then fails with a message naming the fix. `BoardService` still
refuses a manager selection that is not a picker key.

`BoardLaunchService.LaunchBoardManagerAsync` (`POST …/manager/launch`, the chip's Start manager)
checks the switch and the shared-board guard, resolves the saved selection like a card launch,
refuses a code review environment, keeps one live manager per board (`BoardManagerSessions` ×
this root's live tabs, and another window's is refused, see below), composes `BoardPromptComposer.ComposeBoardManager`, records
the session and links it to every managed card with the `agent_manager` origin, so each card's Go
to manager reaches the same tab. A second launch returns the live one (`Reused`). Start Agent
workflow on a board-managed card (editor or tile) delegates to it and links the card; a manager that
`attach_board_session`s another Agent card keeps the manager origin there. `POST …/manager/stop`
(the chip's Stop, behind a confirm) closes only that manager's tab, also while the switch is off;
its workers keep running and a restart recovers from the cards.

The prompt carries the board's lanes and on-entry Automations, its managed cards (those with a live
worker marked, trimmed to the 30,000-character launch budget with a list_board_cards pointer, so a
large board still launches), the standing orders, the worker limit, and App and Board context under
the launch's nudge switch (`ContextIncluded`, so the tab child does not add them again). Card and
Card type context reach each worker through its own card.

**Worker limit.** A worker launch (`intent=worker`, not a review or planning worker) on a
board-managed card is refused with a 409 while the board's live implementation workers reach the
manager's **Workers at a time**: `agent_worker` sessions on board-managed cards with a live tab in
this root, without review or Automation sessions. The launch first reserves the board's worker slot
(`workers:<boardId>`, released only after its session is started and linked, or on failure) and
lists tabs again under it, so two launches on different cards cannot both see a free slot; the
second gets "Another implementation worker is starting on this board". The message names the
running cards and points at `await_board_events`; `start_board_agent` passes it through. Cards
with their own manager are outside it, and so is everything while the switch is off.

**Across windows (VIBE-262).** Every VibeRails window on the machine shares state.db, so a root
also sees the board manager and workers another window runs: a session that is not a tab in this
root, is still open in state.db (`IBoardStore.GetOpenSessionOwnersAsync`, read in batches of 200
ids, newest first, however old the link) and whose recorded `Sessions.OwnerPid` (its tab child) is
a live process that started before the session did (`SessionOwnerProcess`, so a reused PID does
not count; `StaleSessionCleanupJob` closes open rows by the same rule, so a recycled or unreadable
owner is only re-checked until its next ten-minute pass). Age never hides a live owner: a manager
can run for days. A second window's manager
launch, from the chip or Start Agent workflow, is a 409 (`BoardLaunchService.ManagerElsewhereMessage`);
the status carries `elsewhere` and the chip reads Running in another window, with no Go to, Stop
or Start. Another window's workers count toward the worker limit and the chip's busy count; the
409 says where they run, and its session id is a worker with a tab here, or none. This is a read,
not a lock: two windows launching in the same instant can both start, and a state.db that cannot
be read leaves the checks in this window. A crashed window stops counting once its tab children
are gone. The status also lists up to ten flagged board-managed cards (`flagged`, newest activity
first) for the chip's "needs you" list.

**`await_board_events`** is the manager's wait: a server-side long poll (default 25 s, max 45 s,
two-second reads) over `IBoardStore.GetBoardEventsAsync`: Card Log and discussion rows plus
completion reports (`BoardAgentCompletions` are not Card Log rows), scoped by default to the
board-managed cards plus any card's workflow or manager change, without the caller's own writes, and
never ending a full batch inside a group of entries that share a stamp. Its cursor is
`<timestamp>~<snapshot digest>`: the digest covers each Agent card's lane, priority, flag, block,
worker, owner and open worker sessions (recorded session ends from state.db, within 24 hours, which
the stdio host can read), so a worker that exits without writing anything still wakes the manager,
and a quiet wait says "unchanged" instead of repeating the snapshot. An empty wait keeps its cursor.
No daemon, automatic restart or deterministic moves: when its tab is gone the chip shows Stopped.

## MCP agent settings parity

MCP create/update accepts the UI's `assignee` and typed `baseLlmOptions`, including explicit
Codex `speed="ultrafast"` with `model="gpt-6-astra"`. Shared normalization and launch builders
remain authoritative. Options replace the object; omitted options stay intact when the
assignee is unchanged. Creating or changing a base assignment with omitted options snapshots
that CLI's saved **Make Default For LLM** settings, for both the worker and card manager.
Explicit objects (including empty ones) and clear flags win; unchanged assignments never reload
defaults. `IBoardStore.GetLaunchDefaultsJsonAsync` reads the existing state.db preference without
root-only services or schema changes, so stdio MCP and REST agree. Saved Agents and environments
keep their own settings. Base overrides on saved environments are rejected. Card reads show
saved launch settings and must not imply a running agent was reconfigured.
`list_board_agent_options` reads the root's ordinary picker; `start_board_agent` launches the
saved assignment through the existing project-scoped root route and returns a session to poll.
See the [MCP contract](../Mcp/AGENTS.md#board-agent-assignment-and-launch).

## Card field and read parity

What a person sets or reads on a card, an agent sets or reads over MCP, and the reverse. The
card editor has **Priority** and **Points** beside Type and **Tags** under Advanced; they are
part of `readCardForm`, so only a value the person changed is sent and an untouched one (an
agent's, a tracker import's) is never rewritten. `update_board_card` takes `pinned` (a scoped
write through `SetCardPinnedAsync`, never an edit or a promotion when it is the only argument)
and `displayId`; `create_board_card` takes `points` and `blocked`; `list_board_cards` and
`search_board_cards` take the toolbar's filters; `read_board_commit` reads a linked commit's
saved snapshot; `run_launch(card=…)` queues an Agent or Action against a card like the editor's
Run. Deletes, merges, links between cards and History stay in the dashboard. When a card field
or filter is added on one side, add it on the other in the same change, with a test in
`BoardToolTests.*Parity.cs` or `board-ux.spec.js`.

Lanes and boards (VIBE-342): `create_board_column`, `update_board_column` (rename, colour,
default lane for new cards, `position`), `create_board` and `update_board` (name, display ID
prefix) call the `IBoardService` methods behind + Lane, lane settings, lane drag, Create board
and the board rename, so validation and the shared-copy refusal are the same. A dedicated Jira
or Azure DevOps board also refuses lane changes and a rename over MCP (the dashboard still
allows them): its lanes and name came from its tracker connection. They never
delete, and a lane's on-entry Agents and Actions stay a dashboard setting. They are outside
`BoardMcpAuthorization.ToolNames`, so a Board launch does not pre-approve them. Lane names and
order carry meaning: a name containing done, complete or ship is a finished lane (it pages and
its cards leave the open totals), those names and closed end desktop-client activity on the
lane's cards, and the completion check follows the board's last lane. The reply says when a
rename, a new lane or a move changes any of these. `BoardTool.IsFinishedLaneName` and
`BoardTool.EndsDesktopActivity` repeat those conventions and must follow
`BoardStore.IsCompletedLane` and `DesktopClosedLaneSql`. The store records no author
for structure changes: each tool refuses an unnamed client and logs the caller's label.
`list_boards`, the lane line and lane runs of `get_board_card` and the `move_board_card`
report name a lane's Agents and Actions the way `list_board_columns` does. All of them, and the
launch prompt, read `BoardService.DescribeLaneAutomationsAsync`, which lists what the lane panel's
run order shows and nothing else. A Job id an older version saved for the lane stays stored and
is never listed, and its old queue is never reported: an agent told about a "Retired Automation"
step planned around a step that did not exist (VIBE-372).

The editor's two columns share one scroll region. The rail is usually the longer one, so each
column is sticky at an offset set by `card-editor-columns.js`: the shorter column stays in view
(a column taller than the dialog holds its last screenful) instead of leaving a blank half.
Under **Agent & Automation runs**, an ended recording that a Runs row already links is listed
once, on that row; a live recording keeps its own row because it opens the running terminal.

## Desktop MCP activity

Desktop activity is independent of terminal activity: `HasActiveDesktopAgent` is projected
onto list, page, detail and activity responses from leases behind `IBoardStore`. Never use
a fake tab or session to make the indicator appear, block Start work, or create a public replay.
Same-project MCP writes and explicit `attach_board_session` mark desktop work. A fresh lease
drives the purple marching border. `DesktopAppName` supplies the desktop icon and the label
shown when a card has no configured worker. The app name and icon stay visible after completion,
disconnect, lease expiry and closing the card. Deleting the card removes its desktop attribution.
See the [MCP lifetime contract](../Mcp/AGENTS.md#desktop-client-activity).

## Local Board search (VIBE-6)

The toolbar's **Remote push** origin (`origin=remote`) selects cards first received through
viberails.ai sync, including cards on later pages and in indexed search. `RemoteCreated` is
local creation provenance, set only when sync inserts a missing card; acknowledgements,
remote edits and baselines for existing local cards never set it. Human-made excludes this
origin as well as agents and tracker imports. Older unmarked cards keep their classification;
there is no historical inference or backfill.

`BoardSearchService` is shared by dashboard search, link candidates, `search_board_cards` and
no-key `search_history` discovery. Search all local boards, prefer the current repository, and
return explicit board/lane/project metadata. Full permanent keys and row IDs identify foreign
cards; short aliases keep their project meaning. Search includes current descriptions, titles,
Comments, retained notes and handoffs, excluding change history and deleted/hidden discussion.
Dashboard type, assignee, priority and origin filters remain available during search and apply
before ranking and the result limit. Creation/tracker provenance travels with the indexed card
metadata; searches do not fetch canonical cards to apply these filters.
The dashboard projects the ranked IDs into the same lane-card summaries from `IBoardStore`,
with their current board and lane names. This bounded read omits descriptions and stale deleted
hits. It leaves ranking, snippets and MCP/link discovery on the index. Live terminal and queued
launch indicators for the open board use the ordinary dashboard activity poll.
VIBE-55 derives complete sources through `IBoardStore` into the shared `search.db` component.
The existing root indexing jobs build token-aware BGE chunks and sqlite-vec vectors; searches
never index content or enrich results from state.db. Legacy JSON caches remain stored but unused.
See the [shared search contract](../BertV2/README.md) for reconciliation, claims and UI progress.
Merge and `!`/`#` reference pickers request `currentProjectOnly=true` on the existing draft
candidate route. Filter to the server-derived project before ranking and limiting results;
keep already-linked cards eligible for these unbound searches. Ordinary links retain all-local
search. `@` searches only files; `!` searches card titles/keywords and opens their sessions.
Only a complete GUID after `!` performs a session-history lookup (VIBE-59).

Cross-project related-card links are local relationships and are excluded from hosted sync
projection. Source operations remain scoped; foreign targets require immutable row IDs or full
permanent keys and both ends are checked in the transaction. `/local-cards/{identity}` is an
explicit authenticated edit/comment/link surface using stored ownership, with visible foreign
repository context. Lane-only moves, merges, launches and session links retain their project
scope. The explicit destination board ID on a transfer resolves to its stored project.
Never accept a client-selected project path to widen an operation.

## Epic cards (VIBE-443)

An epic card is an ordinary card whose description holds a list under `## Cards in this epic`:
`1. !KEY title` is in order, `- !KEY title` can happen any time. **That text is the only storage.** There
is no table, column or card type: a new epic is saved as `feature`, because the hosted contract accepts
five types, and descriptions already sync, share and back up. Where a listed card stands is read from its
lane, so nothing keeps an epic up to date and listed cards are never written.

- `BoardEpics` (Abstractions) is the one writer, and the reader `board-epics.js` mirrors. A list inside a
  fenced code block is an example. Never test for an epic with a string search: SQL may use
  `DescriptionLikePattern` to find descriptions worth parsing, and the parser decides.
- `BoardEpicProgress` and `BoardLaneNames` decide done, dropped and waiting from lane names. "Not done",
  "Incomplete" and "Ready to ship" are open: `IsFinished` reads whole words and is stricter than
  `IsCompleted`, the Board's older rule for which lanes load in pages. A waiting card is a hint, never a block.
- Every listed card keeps its place in the epic bar and the dialog count, including dropped and missing
  cards. The bar uses the lane color directly. Agent messages and `get_board_card` list the lanes
  without estimating a completion total.
- `BoardEpics.Write` closes a code block left open above the list, or the list would become part of it.
- Keys resolve through `BoardStore.Epics.cs`: a full stored key in any local project, a short key or
  display ID in the epic's own. A deleted card stays listed as not found and holds nobody up.
- An epic lists ordinary cards. Every structured change checks that in its write transaction: a new row
  can't be an epic, and a card that is in one can't become one. A list written into the text by hand is not checked.
- Text put under a description, by a merge or an agent's `descriptionAppend`, joins its list to the one that is
  there (`BoardEpics.Append`), because only the first list counts. An append goes on inside a code block that is
  still open; a merge joins two documents, so it closes that block first (`BoardEpics.Merge`). A merge leaves out rows for the two cards themselves under any of their names. No write leaves a card listing itself.
- The text can only name a card by its key, and a card from before permanent keys (`VB-12`) means another card, or
  none, in a different project. Pickers therefore send the picked card's ID with a new row and the store refuses a
  key that leads elsewhere. An epic that moves to another project gets permanent keys for its rows, or stays
  until the rows without one are taken out. The move's preview (`GetTransferredDescriptionAsync`), its report and
  its lane entry all go by the text the card arrives with.
- Every list the store writes must read back row for row (`WriteList`).
- Create one with `epicCards` beside the text (`NewBoardCard.EpicCards`). Change a list with `BoardCardPatch.Epic` (`PUT /api/v1/board/cards/{card}/epic`): adding never conflicts,
  replacing needs the list it replaces, as the card was shown: `ShownItems` leaves out a second spelling of
  one card and the epic itself on both sides of that comparison. A key already on the list is taken as
  written, even one no card can have, so any row can be removed. Change the text with `EpicText`. Both work inside the card's write
  transaction on the text as it is then, so neither loses the other, or an agent's edit.
- A listed card's title is written into the description only when it is on the same board. A description
  can be shared, so a card from another board or project is written as its key alone.
- An epic has no code of its own, so it skips **lane Automations** (on entry in the store, and in
  `BoardLaunchWorkflow.TickAsync` for an entry an older version queued), the **ghost check** and
  **automatic research**. A manual Run still works. Moving one reports that its Automations don't run.
- The launch prompt and `get_board_card` carry the list with its lanes (`BoardEpicText`), even below a
  long description. A worker is told to do the listed cards; a manager to delegate them.

## Attention requests (VIBE-40)

Agent `flagged=true` updates require `flagReason`: the important unresolved issue and the
specific user action needed. Validation precedes every write; the flag, ordinary `comment` row
with attention metadata, and local session request commit together. Reserve alerts for major
bugs, security/data-loss issues or missing information/decisions that block the task. Routine
progress, completion and review stay unflagged. Clear only when no unresolved reason remains.

`BoardStore.Attention.cs` owns persistence behind `IBoardStore`. Clearing Flagged resolves all
requests for that card, including when an older writer clears it. Historical comments stay red;
sync and merge preserve their marker. Terminal polling matches the requesting session, including
an Automation's Worker recording, and never colors every session attached to a flagged card.

## Card recall (VB-13)

Use `get_board_card` first for named-card questions. `save_board_handoff` records concise previous
work and curated entry points without editing the task; it also posts the handoff in Comments.
Keep recall persistence behind `IBoardStore`. `read_board_session` may read only linked sessions;
its previews and full-document reads are paged. `search_history` keeps explicit keys project-scoped
and labels broader-history fallback. Discussion sessions may coexist with work and never count as
working agents unless the user explicitly authorizes implementation and the agent declares it with
`attach_board_session(card=..., work=true)` (VIBE-291). This changes only that card's `chat` link to
`chat_work`, retaining its discussion provenance and original launch/context history. Ordinary
attachments and comments do not promote a discussion. The continuing session then counts as work
only while its exact terminal session is live; no second worker is launched. Preserve short bootstraps, input limits, lane state and the prohibition on injecting
generated input into a live TUI. See [the recall contract](ARCHITECTURE.md#card-recall-vb-13).

## Local MCP board discovery (VIBE-28)

`list_boards` shows current-project boards first, then other local projects with their paths.
Explicit board IDs and unambiguous names can select any local board; duplicate names require IDs.
Full stored permanent card keys and row IDs resolve across local projects. Short keys and display
IDs keep their current-project meaning. Resolve the target's project from `IBoardStore` metadata
before calling scoped services; ordinary REST and transactional membership checks stay project-scoped.
Omitted targets keep the launching card/current-project defaults. Cross-project writes never
auto-attach a session; an explicit `attach_board_session` can (VIBE-352, below).

## One session, several projects (VIBE-352)

An agent working in more than one repository attaches its session to each project's card with
`attach_board_session` (another project's card by full permanent key or row ID). The session's first
card stays its default for omitted arguments, so its project never moves; a session with no card
yet takes the attached card as its first, and the reply says so. Attaching keeps the purpose of the
session's own link (a discussion, planning or review stays one), as within a project.
`link_board_commit` reads the commit from the terminal's checkout and, only when that checkout does
not have it (`BoardCommitNotFoundException`; a git timeout or bad sha is reported as it is), from
the target card's stored project path (`BoardService.DescribeCommitAsync`). Both are server-derived;
no tool argument names a path. Fan-out stays per project: the target and the session's other cards
of that card's project. The post-commit hook, Git Guard's card exemptions and the signing popup's
card line pick the session's card of the committed repository's project
(`BoardSessionCommitLinker.FindLinkForRepositoryAsync`, `IBoardStore.FindSessionLinkInProjectAsync`),
else the default card when the repository is the session's recorded checkout. `begin_board_review`
refuses another project's card: a review captures this terminal's checkout, and review freshness
never follows a stored path. The dashboard's manual Link session still lists this project's sessions
only. No schema change: `BoardAdditionalCardSessions` already holds any card's extra links, and the
store's write transaction now refuses only a duplicate pair. If a person removes the original link,
the oldest remaining attachment becomes the default, even on another project's board.

## Default lane for new cards

Lane settings' **Newly created cards land here** switch (`#board-lane-default`, the shared
`card-editor-switch`, first in the dialog since VIBE-334) saves with **Save lane** (or
**Create lane**), which also saves the name and colour. The run order below saves on its own:
each Add, Remove or move writes it at once, and **Save lane** never touches it.
One lane per local board can be selected; choosing another replaces it.
The card editor and card creation through the service/MCP use that lane when no lane is
explicitly chosen, even when it is collapsed. Existing cards and explicit lane choices stay
where directed. Clearing the choice or deleting its lane restores the first-lane fallback.
The owner desktop includes the preference in hosted lane metadata as `isDefaultForNewCards`.
Hosted MCP creation uses it too; older desktop layouts that omit every flag preserve the last
synced selection. Explicit false flags clear it. Layout fingerprints include the selection or
explicit unset state, distinct from legacy receipts, so a settings-only change is pushed without
a card edit even after an older writer syncs. Deploy the hosted reader before the desktop writer.
`IsDefaultForNewCards` is projected onto lane records/responses; omitted updates preserve it.

## New-board review defaults (VIBE-23)

New local boards create only the Backlog / Ready / Build / Review / Done lanes. They do not
seed a Switch reviewer Agent, Automation or pending installation intent. Board access and the
scheduler never recover old pending starter installations. Keep existing Agents, Automations,
lane selections, intents and recipe receipts intact; this removal does not authorize cleanup
or historical conversion. Existing reviewer routing and card review controls remain supported.
See [the starter contract](ARCHITECTURE.md#new-board-review-defaults-vibe-23).

## Ordered and waiting lane Automations

Current lane Agents and Actions run in selected order, with no continuation-result setting.
`BoardLaunchWorkflow` waits for the previous process to end, then continues after any terminal
outcome, even with a failed or missing report. Queued, claimed, running and uncertain processes
hold the next entry. Preserve explicit LLM pass/fail via `report_automation_step`, per-entry user
skips and stop-before-continue behavior. Keep workflow snapshots and append-only receipts behind
`IBoardStore`; process completion permits the next run but does not approve a review.
See the [current launch contract](../Launches/README.md). The Job details below describe the
retained legacy path.
The lane panel's Move up/down controls save the complete ordered selection with its revision.
Pure reorders may retain paused or unavailable selections while omitting soft-deleted hidden Jobs;
membership changes still validate every
selected Automation as enabled and project-local. Reorders cancel pending entries through the
existing settings-save path without changing Jobs or committed run snapshots.
See [the ordered workflow contract](ARCHITECTURE.md#ordered-lane-workflows).

### Agent skips and session commits (VIBE-338)

An agent can skip one lane step that does not apply to its card with `skip_lane_step` and a
stated reason. The lane carries on at once; the card's tile shows **Skipped by agent** and its
Automations rail shows the step, reason and agent until a person presses **Dismiss** (owner
decision 2026-11-16). The `BoardAgentSkips` class holds the rules; the board.db table of the same
name holds the marker (`board-agent-skips/1`), and every write touches the card so the Board poll
sees it. A commit made
from a card terminal is recorded and linked by the post-commit hook (`BoardSessionCommitLinker`),
and a card-scoped Code quality check fails naming any recorded commit that is still not linked:
see [CHECKS.md](CHECKS.md#commits-a-cards-sessions-made-vibe-338).

### Waiting lane Automations (VIBE-21)

VIBE-42 adds a waiting tile badge and an exact-entry skip action in the card's Automations rail.
Keep the card visible in its selected lane; only its Automation entry waits. Bulk activity must
exclude committed runs even before acknowledgment. A skip must not affect a newer entry. Running-step skips request cancellation and hold successors
until the run stops. Scripts added in the lane picker use ordinary Jobs and existing script approvals.

Busy lane demand stays in the existing Board queues. Evaluate every due entry each cycle,
oldest first; a blocked card must not hide another card using the same Job. Keep one pending
entry per card/Job and a fresh 60-second delay after reentry. Moves and
settings edits cancel uncommitted entries; committed runs keep their own lifecycle. The additive
dispatch ledger retains reasons, while actual Job run status wins after acknowledgment failures.
UI, get_board_card, get_board_agent_status and review discovery share that state. Manual card
runs still reject overlap; do not apply lane waiting to other trigger policies. See
[the waiting contract](ARCHITECTURE.md#waiting-lane-automations-vibe-21).

## Code reviews (VIBE-20)

Purpose is explicit on the Worker/Environment and snapshotted onto each queued Job run.
`BoardReviewService` and `BoardStore.Reviews.cs` own direct attempts and canonical reports;
UI and MCP share that contract. Keep process outcome separate from report result. Never infer
review purpose from names, retag history, or turn a successful exit into approval. See
[the review contract](ARCHITECTURE.md#explicit-code-reviews-vibe-20) for scope, freshness and storage.
Calling `begin_board_review` is an explicit reviewer declaration for the current linked terminal,
including ordinary terminals that were not launched from the Board for review. Reuse the session's
existing attempt, preserve launch origins and old comments, and require attachment to the target
card before registration. Desktop presence does not grant ownership of a terminal's review.
Ordinary card prompts omit the blanket polling, severity and completion block. Reviewer prompts
still require a scoped, durable report; Automation and delegated roles keep their specific
completion instructions. `get_board_agent_status` and `get_board_reviews` describe polling about
once a minute while waiting, as does the card manager prompt. The board manager continues to use
`await_board_events`. High (including critical) and medium-high findings block completion of reviewed
work. Medium-low and low findings are non-blocking notes; they alone do not require another
review. Judge severity by
concrete impact and keep optional refactors and style preferences non-blocking. Save evidence/handoff
before any human/LLM-chosen movement; keep existing lane execution.

### Reviewers an agent starts (VIBE-386)

A code review an agent starts with `start_board_agent(card, intent="code_review")` is treated like
a lane review agent (owner decision 2026-12-03). On VIBE-369 a coding agent asked for five reviews
this way; each opened an ordinary tab that stayed open after its report was saved.

- **Who asked** is decided by the launch route from the caller's credentials: a tool contact is an
  agent (`BoardRoutes`, `agentRequested`). The request body cannot say so.
- **Where it runs.** A base CLI reviewer gets a host from `CreateAgentReviewTabAsync`, listed in
  the Automation (robot) menu as `Code review · <display ID>` under its review id. A saved Agent is
  queued with `LaunchExecutionContext.Unattended`, so `LaunchDispatcher` creates its host with
  `CreateLaunchTabAsync`, like a lane Agent's. Both hosts carry their menu identity from the
  moment they are listed, so neither is ever a chip in the tab strip.
- **How it ends.** The prompt ends with `BoardPromptComposer.UnattendedReviewGuidance`:
  `complete_board_agent`, then `end_agent_session`. The PTY also closes after two minutes without
  output (`StartTerminalRequest.CloseWhenIdle`, the rule lane Agents have), and the scheduler's
  pass closes a host whose session has ended and whose recording is flushed.
- **Which reviewer runs does not change.** It is the card's assignee, or the `selection` the agent
  passed. Do not make this path look for a saved review Agent or the lane's reviewer: a machine
  may have none.
- **A review a person starts** from the card stays an ordinary tab that stays open, as does work
  an agent starts. A delegated reviewer on an Agent-workflow card is unattended too and keeps its
  worker role and prompt.

Tests: `BoardLaunchConcurrencyTests` (the four "Unattended" cases), `BoardRoutesTests`
(`CodeReviewLaunch_IsUnattendedOnlyForAToolContact`), `AutomationTabStateTests` and
`AutomationTabCapacityTests` (the "AgentReview" cases), `NativeLaunchTests`
(`AnAutomationMenuHostIsCreatedWithItsIdentityAndABoardLaunchIsOneOnlyWhenUnattended`).

VIBE-49 adds optional testing/building/deploying/documentation/other purposes alongside work and
code_review. New comments and handoff receipts snapshot purpose in existing `Changes.agentPurpose`
metadata; review receipts use code_review. Queued Automations use their immutable run purpose;
direct saved-environment sessions use the current Environment purpose when posting. Existing
comments are never reclassified. The DTO and sync portable-field allowlist carry the metadata.
Filters preserve attention comments regardless of purpose. No schema change or historical backfill.

Automation and delegated Agent workflow completion instructions explicitly order report → handoff
→ intended movement (when owned by that role) → complete_board_agent → end_agent_session → final
response. Wait for any required work, review or approval before ending your own session. Ordinary
interactive card work/review sessions still report completion, but self-close remains optional;
a pending user answer is not task completion. A reviewer an agent starts is not interactive: it
is told to close and closes when idle (VIBE-386, above). Standalone Automation Workers and native Agent runs
get self-exit guidance without requiring Board tools or a card; native Quick Launches do not.
See the [terminal contract](../Terminal/AGENTS.md#agent-self-completion-and-terminal-menu-vibe-49).

The lane add form has a separate body and type/Automation selectors. Lane VCA/Code quality additions
ask for their scope, defaulting to the card's linked commits for both (VIBE-271; see CHECKS.md).
`GET /api/v1/jobs/scripts` discovers bounded repository script candidates
through the existing file index and validates them using `AutomationScriptService`. Saved content
hashes identify approved scripts; discovery never approves a file. The normal save route still
approves current contents. Catalog limits (200 candidates, 32 MiB total inspection) are explicit.
Optional `q` searches the cached script path index before either limit (256 characters maximum),
so a valid script beyond the initial prefix can still be found without entering its whole path.

## Switch reviewer (VIBE-22)

Keep coding attribution explicit per card. Never derive it from assignment, latest linked session
or a review/chat session. `ReviewRoutingService` owns resolution for direct reviews and existing
Workers/Jobs; retries retain the queued routing and scope. Preserve the stated project checkout,
surface unavailable targets, and never substitute providers or permission flags. See
[the routing contract](ARCHITECTURE.md#switch-reviewer-vibe-22) for snapshots, steps and recipe limits.

## Card checks (VIBE-24)

Read [CHECKS.md](CHECKS.md) for scope, immutable evidence and UI lifecycle.
Keep deterministic checks outside the Git preflight pipeline and all evidence behind IBoardStore.
Results never move cards. Existing review recipes retain their ordered check actions.

## Card post-processing and the ghost (VIBE-185)

A card gets exactly one post-processing pass once it has settled in its board's last lane: no card
activity for 10 minutes, on a board with at least two lanes. `BoardCardPostProcessingJob` (root
backends only, every 5 minutes, never in the fake-CLI test host) runs
`BoardCardPostProcessingService`, which hands each candidate to every registered
`IBoardCardPostProcessor` and commits all outcomes with `PostProcessed = 1` in one conditional store
write. The write applies only while the card is unprocessed, live, in the same lane and untouched
since the read, and the lane and board keep their names and the lane is still last, so concurrent
roots apply it once and a lane renamed or reordered mid-pass never takes a stale outcome. A processor that defers (git timed out)
holds the card until 24 hours after its last activity, then the card is processed without that
outcome. To add a rule, implement the interface, register it beside `GhostCardPostProcessor` in
`MapRegisterServices` and extend `BoardPostProcessingResult` and the store write with its effect.
No existing card is ever processed (no backfill): see `board-post-processing/1` below.

The first rule, `GhostCardPostProcessor`, sets `GhostReason` when an agent worked on a finished card
but no code landed. Owner rules (updated 2026-10-27):
- **Never a ghost:** Research Spikes; a last lane or board whose name means "not done" (Canceled,
  Not Doing, Won't Do and similar; letters-only match); no linked session; verified landed code.
- **Ghost:** `no-code` when nothing is linked at all. `not-landed` when commits are linked but none
  is on the project's default branch, or a linked PR has not merged into the owning repository's default branch.

`GitDefaultBranchCheck` reads local refs only: the branch `origin/HEAD` names, else `main`, else
`master`, both the local branch and `origin/<name>`. It never fetches, so it makes no network call
and raises no credential prompt. A commit counts when it is an ancestor of either ref, or when
`git cherry` finds an equivalent patch there (a rebase or the PR bot's amend). A squash of several
commits is not detected; a verified merged GitHub PR covers that case. Local unpushed default-branch
commits count as landed. `GitHubCodeLinkLandingCheck` matches URLs to the checkout's origin,
checks commit URLs through the local checker, and reads linked PRs in one noninteractive `gh`
query (20-second timeout). A URL alone or a PR merged into another branch/repository does not count.
Unavailable verification finishes the initial pass without a new marker and preserves the marker
during an explicit check. Existing transient Git failures retain their bounded initial retries;
missing GitHub access never schedules PR polling. No automatic fetch is added.

The tile animates the ghost. The editor's header carries the Display ID and permanent ID, each
with a copy button, and a More actions menu with **Clone card** (VIBE-409); the sidebar starts
with maker/session provenance, shown only for an agent-made card. A compact **Recheck code**
button with a refresh icon appears there only while the card has a ghost, and hides when a
refresh clears it. The button and
`recheck_board_ghost` call `BoardGhostService` for exactly one card. Commit/PR link writes recheck
only affected cards already carrying a ghost, after the link transaction; commit fan-out carries
the exact affected IDs from that transaction. A failed follow-up cannot undo or report failure
for a committed link. Checks condition their annotation write on the snapshot, preserve drafts,
and never reset `PostProcessed`, move the card or start monitoring. A later merge is discovered
by an explicit recheck or link event, not a scan of completed cards.
Advanced's "Ghost" checkbox and `update_board_card(clearGhost=true)` explicitly dismiss it.
The toolbar and `list_board_cards(ghost=true|false)` filter by ghost; paging counts and indexed
search apply the filter before limits. Tool descriptions and ghost replies explain the meaning
and resolution without requiring consuming projects to read this repository. The ghost and its
History entries are local-only and never synced. No schema or historical-data conversion is needed.

## Agent-made cards are assigned to their maker (VIBE-185)

`create_board_card` without `assignee` assigns a card made from a VibeRails terminal to that
terminal's LLM (`IBoardStore.FindSessionLlmAsync`). It uses the Board launch's exact picker key,
else the terminal's recorded CLI and saved environment. A Worker or hidden environment, which the
picker does not offer, falls back to `base:<cli>`. Desktop clients and CLIs VibeRails did not
launch stay unassigned. `assignee: ""` keeps a card unassigned, and a bare provider name
(`claude`, `codex`) is shorthand for its base key on create and update.

## Workflow intent (VIBE-17)

Keep the existing automatic lane-entry execution and settling delay. Humans and LLM agents
decide card movement through the UI or Board MCP tools. Give agents the lane context, purpose,
expected output and workflow instructions so they can choose the appropriate next action.
Do not add deterministic application rules that move cards based on review or Automation outcomes,
or impose a stay-in-lane default. Lane names, order and the meaning of Done remain user-defined.
The former built-in Switch reviewer is no longer seeded. Existing user-selected workflows keep
their saved behavior; new Agents use the ordinary editor without a special switching preset.

## Public card sharing

The **GitHub links** rail saves PR and commit URLs independently of local commit snapshots.
`link_board_code` provides the same operation to agents; `get_board_card` returns the references.
The rail stores references; ghost landing checks may read PR merge status from GitHub.
`board-code-links/1` is additive. Card publication includes
these references; session archive export captures links from all currently attached live cards.
Previously frozen/uploaded session archives are not rewritten when card links change later.
Board sync activity does not yet transfer this local rail between collaborators.

The independent read-only card publication contract is in [Sharing/README.md](Sharing/README.md).
Preserve saved-content capture, project/account binding, complete-payload rejection and draft-safe
CRUD. This does not enable ordinary Board sync or create collaborator/terminal-control access.

## Board sharing (VB-52)

For locally owned viberails.ai boards, local state wins a hosted-history fork (owner direction,
2026-10-20). Recovery must prove the fork from validated hosted history, preserve content and
local-only/rejected delivery policy, and queue current local snapshots after missing events.
Keep reconciliation atomic behind `IBoardStore`; imported collaborator boards are never
authoritative over their owner's copy. See [the recovery contract](SYNC.md#ordering-retry-and-identity).

See [SYNC.md](SYNC.md#vb-52-shared-boards) for the contract. Publishing is one-way and owner-only
(VIBE-235): collaborators read shared boards on viberails.ai, the desktop has no import route or
UI, and Remote boards cannot create a board with no local copy. Copies older versions imported
stay in place, read-only, and never push, pull or publish activity; `SyncLinkAsync` returns an
imported link untouched and the board list marks them `shared`. Do not delete or rewrite them.
Store write paths enforce this inside card/board transactions; REST and MCP cannot edit cards,
discussion, lanes, settings or links on these copies. Launch and Automation queues reject them
before starting work, and pending lane entries stay stored but are excluded from dispatch.
The owner's own published boards still accept phone-created cards and remote Start work.
Persistence stays behind `IBoardStore`. Imported boards retain their remote/destination identity
and never fall back to owner publication. The hosted API enforces owner-only collaborator management.
Keep recipient-private declines/blocks and the response that does not disclose email registration.

## Unified discussion and card organization (VIBE-1)

Comments is the one discussion stream, including retained legacy `note` rows. New
`append_board_note` calls are compatibility aliases for comments; `get_board_notes` reads the
whole discussion. The old `notes[]` response remains empty for older clients. Checkpoints and
handoffs both use `add_board_comment`. History stays separate and absent from agent context.

The card editor's **Move or merge** section can move to a writable local project, board and lane
(VIBE-434). Merges stay in the current project. A move across projects requires an explicit board
ID and an owned lane, checked in the transaction. It keeps the permanent key, row ID, history,
attachments, sessions and commits, allocates the destination number and display ID and queues
the destination's normal lane Automations. Only an eligible card can refresh research when
requested. Tracker-linked cards stay in the tracker connection's project. Merge keeps the
destination fields, appends the source description, copies discussion/files/sessions/commits/links,
adds the source's research to the destination's as one new version (VIBE-410; never a copied
Research comment), then soft deletes the source and clears its pending lane events. Duplicate sessions/commits/links
are deduplicated; attachment IDs are copied and references rewritten. Over-limit merges fail
before writing. Source rows remain retained. New destructive MCP tools are not exposed.

Only the human REST/UI path can delete discussion entries, including agent entries; the store
rejects agent authors. `board/25` adds comment tombstones plus `SyncBoardId`, `TransferRemoteSeq`
and `DiscussionHidden` on log rows. No startup backfill or historical rewrite. Older binaries can
still show deleted discussion. See SYNC.md for transfer delivery and hosted comment deletion.
Board settings has a per-board viberails.ai choice. New boards start local, existing boards stay
enabled through additive `board/31`, and disabling preserves the hosted copy and sync ledger.

Read [ARCHITECTURE.md](ARCHITECTURE.md) for the component map, wire contracts, data model,
security boundaries and open VB-18 findings. This file is the contributor guide for Board work
across UI, REST, MCP and storage. The root [AGENTS.md](../../../AGENTS.md),
[API_SEC.md](../../../API_SEC.md), and relevant directory instructions still apply.

## First board name (VIBE-16)

A project's first board takes the custom project name — the latest `Sessions.ProjectDisplayName`
for that working directory — and otherwise the repository folder name. The retired `"Main"`
default is never written; a folder that is itself called Main gets `Board`. Boards that already
exist keep their names, and a board the user creates still uses the name they type.
`BoardStore.ChooseDefaultBoardName` is the one rule. Lane adoption during schema setup uses the
folder name only, because that pass has no custom-name lookup.

## Find the right layer

| Change | Start here |
| --- | --- |
| Lanes, filters, editor and launches | `VibeRails/wwwroot/js/modules/board-controller.js`; read [frontend instructions](../../wwwroot/AGENTS.md) |
| Text, uploads/previews, card links, base options | Adjacent `board-text`, `board-attachments`, `board-card-links`, `board-launch-options` modules |
| `@path` file references (typeahead, rendering, prompt line) | `board-file-refs.js`, the `@` token in `board-text.js`, `BoardFileReferences.cs`, `BoardFileIndexService.cs` |
| Browser requests / REST shape | `board-api.js`, `VibeRails/Routes/BoardRoutes.cs`, Board DTOs in `ResponseRecords.cs` |
| Validation and orchestration | `BoardService.cs` and its partials in this directory |
| SQL and migration | `VibeRails.Data.Sqlite/Board/BoardStore*.cs`, `BoardStore.Options.cs`; contracts in `VibeRails.Data.Abstractions/Board` |
| Start work / prompt | `BoardLaunchService.cs`, `BoardPromptComposer.cs`, `BoardSelection.cs` |
| AI board manager (switch, settings, chip, launch, worker limit, cross-window checks, `await_board_events`) | `BoardManagerService.cs`, `BoardLaunchService.LaunchBoardManagerAsync` / `RequireManagedWorkerSlotAsync` / `RunningElsewhereAsync`, `SessionOwnerProcess.cs`, `BoardPromptComposer.ComposeBoardManager`, `Mcp/Tools/BoardTool.Events.cs`, `BoardStore.BoardManager.cs`, `wwwroot/js/modules/board-manager.js`, the Manager tab in `board-settings.js`, `settings-ai-board-manager.js` |
| Agent tools and project context | `Services/Mcp/Tools/BoardTool.cs`, `BoardProjectResolver.cs`; read [MCP instructions](../Mcp/AGENTS.md) |
| Agent context size (VB-63): the editor's "Agent context" section, launch samples, `get_board_card` activity budget | `BoardContextEstimator.cs`, `ContextTokenEstimator.cs`, `BoardStore.ContextSamples.cs`, `BoardTool.FormatCard`, `wwwroot/js/modules/board-card-context.js`; plan in `vibe-books/vibe_board_context_rot/about.md` |
| Provider grants / child context | `Services/Terminal/Commands/BoardMcpAuthorization.cs`, OpenCode companion; read [terminal instructions](../Terminal/AGENTS.md) |

Do not add SQL to routes/tools. Board persistence lives in `~/.vibe_rails/board.db`; legacy Board
tables in `state.db` stay untouched and unused, without migration or synchronization. Keep every
Board read/write behind `IBoardStore`, including pending Automation events, to preserve a single
boundary for a future shared API-backed Board. Keep validation in the shared
service and atomic persistence in the store so REST and MCP agree. Preserve source-generated
JSON metadata in both host and storage contexts when DTOs change; do not introduce reflection
serialization or tool discovery into the Native AOT path.

## Invariants to preserve

- Derive project identity server-side (MCP explicit targets use the local discovery contract above). Scope **both ends** of a move, link, lookup, attachment or
  commit operation. A board/lane/card ID is not proof of access. A card key (`VB-n`, `VR-n`) is
  unique per project, across boards; its high-water sequence must survive card/board deletion.
  The prefix is the project's, fixed by its first card (`BoardProjectKeys`, see
  [ARCHITECTURE.md](ARCHITECTURE.md#identity-ownership-and-state)) and never rewritten; existing
  projects keep `VB`. Since VB-51 a new card stores its key once, at creation, in
  `BoardCards.CardKey`: `{PREFIX}-{10 crypto-random [A-Z0-9]}-{Number}` by default, upper-case, immutable and
  unique in `board.db`, so the same key can name the card on viberails.ai. A NULL `CardKey` is a
  card an older binary created; its key is still computed from the prefix and `Number`. Lookups
  try the stored key (case-insensitive), then prefix + number (so `VB-12` still finds
  `VB-7K2QZ-12`), then the id. Never build a key from a literal `'VB-'` in SQL or JS — use
  `card.key`/`Key`. Readers retain 5–10-character middles and legacy keys independently of
  generation. The local environment flag `VIBERAILS_USE_LEGACY_CARD_KEYS=true` restores
  five-character generation for new cards only; restart processes after changing it.
- A card's board comes from its lane. Names are display values and can be duplicated. Prefer IDs
  for mutations; when resolving names, reject ambiguity. Current lane resolution still needs F5.
- Keep number allocation, lane renumbering, card writes, attachment membership,
  and commit link/snapshot atomic. Perform slow Git/process work outside write transactions.
- A session may attach to multiple cards, on any local project's boards (VIBE-352; the manual
  dashboard link stays project-scoped, below). Reads never attach; ordinary writes
  only auto-link an entirely unlinked session. `attach_board_session(card)` explicitly adds another
  attachment. Keep the original link as the omitted-card default, falling back to the oldest
  remaining attachment if removed. Rename/unlink acts on one card/session pair. Unknown session
  status is not ended (F6); live indicators still depend on the root-local probe. In particular,
  stdio MCP has no live-tab probe and reports status unknown unless an end time is confirmed.
  Manual links require an existing local session whose normalized working directory matches
  the Board project (`IBoardStore.IsSessionVisibleInProjectAsync`). Missing or foreign sessions
  are rejected before any link or replay-delivery write. Launch/MCP attachments keep their
  existing project-scoped handshake because a new recording may not yet exist.
- Cards keep one current state. Replacements accept the last write; no description revision,
  expected-description token or launch/read revision events. Description append runs against the
  current text inside the same write transaction as the other fields, with length validation
  before any writes.
- **Card Log (VB-51).** Every card write also appends a `BoardComments` row in the same
  transaction: `Kind` `created` / `change` / `deleted` (`restored` is reserved for VB-54), the
  author, a readable `Body` summary (at most 2,000 characters) and a `Changes` JSON of
  `{field: {from, to}}` for sync. It is a log of what changed, not a revision store: nothing is
  restored from it. A description change records the full new description (up to 100,000
  characters) in `Changes` by design, so the log grows with description size on every edit and
  every `descriptionAppend`. Reordering within a lane and launch options are not logged. Older binaries
  read `comment`/`note` rows only, and `CommentCount` counts `comment` rows only. The card
  response contains only Comments and Agent notes. History is a separate, explicit settings
  view for both cards and boards, loaded on demand. Never expose History through MCP or agent
  launch context. See [SYNC.md](SYNC.md) for the portable sync and sharing contract.
- **Agent context is measured, recorded and budgeted (VB-63).** `GET /api/v1/board/cards/{card}/context`
  (`BoardContextEstimator`) renders the real launch prompt (`BoardLaunchService.ComposePromptAsync`)
  and the real `get_board_card` / `list_board_columns` output (`BoardTool.RenderCardAsync`,
  `RenderLanesAsync`) and counts them with `ContextTokenEstimator` (characters ÷ 4, always shown
  as ≈); the **Agent context** block in the card editor's collapsed **Advanced** section shows the result. Every Start work / Chat
  launch records a `BoardContextSamples` row (board/19) and, in the same transaction, a Card Log
  `change` entry whose `Changes` is `{"context":{"to":{…}}}`, so the number syncs (the `context`
  field is in `PortableChanges`; the hosted contract keeps unknown fields verbatim) and shows in
  History. A failed measurement never fails a launch. `get_board_card` lists comments and notes
  newest first: when comments + notes fit `BoardTool.ActivityBudgetCharacters` (24,000) nothing is
  hidden; otherwise comments fill first, notes keep `NotesReservedCharacters` (8,000), the newest
  entry is always shown (cut with a marker if it alone exceeds the allowance), and older entries
  become one-line previews with ids. `before=<comment/note id>` (the reply names it; an ISO-8601
  timestamp also works, time-only) pages a window back without skipping entries that share an
  instant, `activity=all` lifts the budget, `get_board_notes` lists every note; sessions/commits
  list the newest 10/30. The card editor measures when Advanced is opened and re-measures after every rail mutation
  (comment, commit, session, attachment, linked card) while it stays open; a closed section only
  marks the numbers stale.
  Change the numbers in one place and update the plan in `vibe-books/vibe_board_context_rot`.
- **Confirmed local card deletion is permanent (VIBE-282).** The shared service/store path
  removes the selected live card and its owned content in one transaction. Minimal identity,
  tracker-import and hosted-deletion receipts prevent reuse/recreation; they contain no card
  text or attachments. Recordings, shared records and independent backups survive. The UI's
  single/bulk confirmation shares this contract. Existing soft-deleted cards are not swept;
  remote history and merge retain their separate soft-delete protocols. No age-based purge.
- Attachment removal deletes its row and cascades its bytes. Only current attachments are
  readable. Database backups can retain older data; removal is not secure erasure.
- **Agent-made (VIBE-11).** `BoardCards.AgentMade` is set once, inside the create transaction, and
  only when `create_board_card` runs with an agent author. The board UI, a Jira pull, a synced
  card and every card that already exists stay human-made (`0`). No update path changes it, so an
  agent editing a human card cannot relabel it, and the field is absent from `update_board_card`
  and from the sync change set. The lane tile shows a robot mark beside the key; the toolbar's
  origin filter (`agent` / `human`, query `origin`) applies to the whole board, including cards
  the browser has not loaded. `get_board_card` says `Agent-made` or `Human-made`.
- **Who made it (VIBE-96).** `create_board_card` asks for optional `agentName` (the agent and
  model, e.g. Claude Opus 5.5) and `sessionId` (the agent's `VIBERAILS_TOOL_CURRENT_SESSION_ID`).
  `BoardCards.AgentMadeBy` / `AgentMadeSessionId` are written in the same insert as `AgentMade`
  and only beside it; the store drops them on a human card. The name is cleaned like a handshake
  label (one line, 60 characters) and falls back to the resolved author unless that is the generic
  "Agent". The launching session (this process's environment) always wins; a supplied id is kept
  only when it is a GUID VibeRails has recorded, and the reply says why one was dropped. The time
  is the card's `CreatedUTC`. Same contract as the mark: never edited, absent from
  `update_board_card` and from sync. The editor shows maker, date and a session button that
  replays the session seeked to the creation moment; the robot tooltip names maker and time
  (`board-agent-provenance.js`). Cards made earlier keep only the mark ("Made by an agent").
- `Flagged` means **Needs your attention**, independently of `Blocked`. The editor saves it;
  the tile paints red with a flag icon. Agents set/clear `flagged` through `update_board_card`
  following the root [attention policy](../../../AGENTS.md#board-attention-flags). Reserve it for
  important unresolved owner decisions or intervention, such as an unauthorized breaking database
  change or a confirmed security/data-loss problem; explain the issue and requested action in a
  comment. Routine PR review, completion and compatible additive schema changes do not warrant
  a flag. Clear an agent-set flag when its reason is resolved and no other reason remains.
  Omitted patch fields leave the flag unchanged.
- Commit viewing reads durable snapshots, never the current checkout. Capture from the caller's
  actual checkout first; the card's project directory is only a fallback for a commit that
  checkout does not have (VIBE-352). Reject capture failure before
  creating a link; preserve bounds, truncation markers and unique-prefix handling.
  A session's `link_board_commit` call shares that captured snapshot with the explicit target
  and all attached cards in the target's project. Resolve membership and write all pairs atomically;
  repeat calls preserve existing links and snapshots. No new unlink/edit MCP tool is exposed.
- Explicit Save/Create never starts an agent. Start work saves first, retains normal workspace
  resolution, grants only Board tools, links the session, and stays on the Board. Opening a
  terminal is a Sessions action or **Chat with agent**, whose independent shared LLM/environment
  picker defaults to the assignee. Chat saves first, sends the selected launch override without
  reassigning the card, and launches with discussion intent, then focuses the returned terminal.
  Lane Automations are existing Jobs, dispatched in selected order per card after a 60-second settling period;
  automatic assignee launch is still a TODO. Agents are told about them (VB-34): every lane list
  annotates on-entry Automations from the Job definition, `move_board_card` appends what the
  entry queued or skipped and why (never silent), and `skipAutomations` deletes the entries a
  move recorded in that same transaction, recording the skip as a comment by the caller.
- Current launch exclusion is root-local (F3). Do not assert cross-process mutual exclusion from
  a static dictionary or confuse a removable session-display link with execution ownership.
- Saving a card never sends terminal input. Do not reintroduce the removed notification/TUI
  handshake. Compose the launch prompt from the card read for that launch.
- The card's **Run automation** action runs an enabled project Automation against the saved
  card, preserving editor drafts. Its immutable manual trigger is `board-card:<key>:<event>`;
  `JobBoardContext` carries the card context into its terminal tab and recording link. Queued
  and failed-before-launch runs remain visible through the card Automations endpoint. Ordinary
  manual runs/retries retain their own context and native-terminal behavior.
- Flagged cards always precede unflagged cards in a lane, including paged reads. New cards and
  ordinary card updates go to the top of their flag group. Comments, notes, session,
  attachment, commit and linked-card changes promote the affected cards in the same transaction;
  dense position rewrites do not count as activity on the other cards. Explicit drag positions
  remain authoritative within each flag group. A lane move without a position goes to the top
  of its destination flag group. Read ordering also covers positions written by older versions;
  no migration or historical backfill is needed.
- With a live working agent, Start work becomes **Go to agent** and focuses its existing terminal.
  The working agent (`activeSessionId`/`activeTabId`) is the first live linked session that is not
  an Automation's. A lane Automation and the CLI it spawned stay linked to the originating card but
  never count, and never block a launch, so once the launched agent's tab is gone the card returns
  to Start work instead of opening the review terminal (VB-6Q8ZS-68 follow-up). Start work may
  therefore launch an agent while the card's Automation is still running beside it; that is
  intended (86527e0). The card list, card detail, activity poll and launch gate all decide what an
  Automation's session is through `BoardService.IsAutomationSession`; change the rule there.
  Lane-triggered Automations link their full workflow recording to the originating card's
  Automations rail, directly below Sessions. Board runs always open terminal tabs; other triggers
  (including manual retries) open native terminals. Older native recordings remain visible.
  The run's immutable Board trigger and project scope determine the card. Code review retries
  retain it through `board-review-retry:` independently of routing, preserving prompts, grants,
  linking and canonical reports. Work retries do not inherit the original Board context.

## Card text syntax: `@path` file references

Card descriptions and comments can name a repository file as `@relative/path/from/repo/root` or
`@"path with spaces"` (VB-35). The text is the only storage: no link table, no unlink UI, no
existence check, and agents already receive the description verbatim through `get_board_card`
and the launch prompt. A reference counts only at the start of the text or after whitespace, never
inside inline code or a fence, and a bare reference must contain a `/` or a `.` so an email or
`@claude` in prose stays prose. Three places implement that rule and must stay in step:
`board-text.js` renders the token as an inert `<code class="board-file-ref">` built from escaped
text only (no href in v1); `BoardFileReferences.cs` extracts distinct references for the launch
prompt's `Referenced files (relative to repo root):` line (inside the fence, cap 20, `SanitizeLine`
each, `+N more`); and `formatFileReference` in `board-file-refs.js` decides whether the popup
inserts the bare or the quoted form. `GET /api/v1/board/files?q=` (root-only, both credentials)
backs the composer typeahead through `BoardFileIndexService`. It uses `git ls-files --cached --others
--exclude-standard` filtered to files that still exist. When Git is unavailable or the entire
listing is empty (for example, a local workspace whose `.gitignore` contains `*`), the picker
uses a bounded directory walk that skips `.git`/`bin`/`obj`/`node_modules` and reparse points.
A query with no matches in a populated index never triggers that walk. Automation script
discovery keeps a successful empty Git listing even after the picker has cached local files.
The in-memory cache lasts ten seconds. File-name hits precede directory hits, with 50 results
and `q` at most 256 characters. Only names under the dashboard's root path are returned.

## Security and resource policy

Read API_SEC before changing exposure/authentication/listeners. Board HTTP routes stay under
`/api/v1/board`, behind session **and** tab credentials, active-root only. HTTP MCP stays behind
the same credential pair; stdio stays a local child with no listener. Distinguish confirmed
violations from speculative risks and accepted policy.

Board tool authorization is an explicit, default-false launch field. Keep HTTP/stdio registrations
and the exact per-tool grant allowlist in sync. No server wildcard, unrelated-tool approval,
or rewrite of shared provider settings. The separate, default-off card YOLO option may add the
selected base provider's documented global bypass/auto-approve launch flag; do not conflate that
user choice with the narrow Board-tool grants. Check provider-specific behavior without assuming
one CLI's switches apply to another.

Treat all card fields, comments, notes, commit messages and attachment contents as untrusted data.
Preserve prompt caps, control/bidi handling and placeholder neutralization, including generated
metadata. Card and delegated-task fences use a fresh cryptographic nonce per composition in both
markers; marker-like card text stays data. Prompt fences are not access control. Preserve escape-first
rendering and inert file previews: no arbitrary HTML, SVG document, iframe execution, or external image URL from card text.
Keep authenticated octet-stream downloads with `nosniff`, restrictive CSP and `no-store`.
Unexpected `InvalidOperationException` details stay in the application log; Board REST returns
fixed error text, while explicit validation and conflict exceptions retain their user guidance.

Current limits include title 300, description 100,000, comment/note 50,000, 20 tags of 40 characters,
40 current attachments, and 500,000 characters for an MCP-written TXT/Markdown attachment.
`read_board_attachment` returns raster images through MCP only up to 5 MiB; larger images stay
available through the Board viewer. Text attachments use content detection and paged reads up
to a 16 MiB source limit, including JSON. The metadata preflight must happen before reading the attachment BLOB.
The UI's 12-file limit is a known bug (F7), not the contract. Human file uploads deliberately have
no byte quota. Do not restore the removed byte-budget policy as an incidental “security fix”;
design streaming/concurrency/retention improvements explicitly. MCP text reads are chunked, but
the current implementation still loads/decodes the full file before returning a chunk.

## UI lifecycle

Use shared `app.apiCall`, `showModal`, `showToast`, `confirmDialog` and LLM picker. Preserve the
single editor scroll region and right rail; do not reintroduce editor tabs. Keep DOM state on the
specific editor instance, not a shared mutable card ID. Dispose Sortable, picker, link-search,
Monaco, nested preview, object URLs and pending requests on close/replacement/unload. Ignore stale
responses through request generations and cancellation.

Protect drafts across all close/navigation paths (F8); guard only linked-card navigation is
insufficient. Do not let background rail mutations overwrite the surrounding form. Account for
hidden cards when converting a drag target to a full-lane position (F4). Lanes have no WIP limits;
the header displays the full card count. Tests should use realistic asynchronous races, not only markup assertions.

## Complete activity content (VB-ZXF0B-18)

Schema-2 Board sync stores full attachment bytes and complete saved commit snapshots in verified
account-owned parts, separately from bounded display metadata. Do not restore the 1 MiB attachment
or 256 Ki-character code preview limit as a backup omission. Reads stay behind `IBoardStore`;
missing/corrupt original attachment content must not become a successful incomplete ACK. Front
must support schema 2 before desktop rollout. Existing archives and retired full-backup staging
remain stored; automatic full-snapshot scheduling is removed. See [SYNC.md](SYNC.md).

## Independent PostgreSQL data backup (VB-BSS1H-294)

The root-only `BoardDataBackupJob` archives every retained Board table through
`IBoardStore.ReadDataBackupAsync`, including unpublished boards, deleted cards and full
original content. It is separate from hosted UI sync and writes to independent PostgreSQL
backup tables, not Azure. Keep those tables free of UI board/card foreign keys and deletion
or expiry paths. A snapshot is complete only after every referenced row and content part is
verified. Preserve original values and never apply preview limits. See
[the data-backup contract](DataBackup/README.md). No new SQLite schema is required.

## Storage changes

Read [database migration instructions](../../../VibeRails.Data.Sqlite/DB/AGENTS.md).
`board-post-processing/1` (VIBE-185, additive) adds `BoardCards.PostProcessed` (default 1, so
existing cards and an older binary's inserts are already processed; only current inserts write 0),
nullable `BoardCards.GhostReason` and a partial pending index. No backfill.
`board/1`–`board/27` already exist. `board/27` (VIBE-96, additive) adds nullable
`BoardCards.AgentMadeBy` / `AgentMadeSessionId`, written only beside `AgentMade`, no backfill.
`board/24` (VIBE-11, additive) adds `BoardCards.AgentMade`
(default 0, no backfill): set only when `create_board_card` runs as an agent, left alone by every
later edit, and ignored by an older binary. `board/23` adds the activity schema version and durable rotation
cursor on `BoardSyncLinks`. The scheduler automatically publishes new local boards and syncs
unpaused publications when an eligible account is configured. There is no per-board opt-in UI;
`Boards.SyncEnabled` remains the pause state for retained publications. **Sync now** resumes them.
The old switch columns remain in place, with no historical backfill. The scheduler-only
`GetBoardsForSyncAsync` reads board identity metadata across projects through `IBoardStore`.
See [SYNC.md](SYNC.md) for the bounded activity transfer and automatic recovery.
`board/22` (additive) adds `BoardSyncSkippedEntries.Version`, so
a newer version retries what an earlier one skipped; `board/21` (additive) adds `BoardSyncSkippedEntries` (see
[SYNC.md](SYNC.md)); `board/20` (VB-69) adds display IDs. `board/19` (VB-63, additive) adds `BoardContextSamples`. `board/12` adds the Jira connection and issue-link tables; `board/13` adds the trigger that deletes a board's Jira connection with the board. `board/28` (VIBE-102, additive) adds the nullable board-link columns to `BoardJiraConnections`, and `board/29` adds `BoardJiraLinks.Mapping`. `board/8` is a breaking retirement (generation 3)
that drops history tables, WIP limits and removed-file retention through an automatic, backed-up upgrade;
`board/9` adds the current-state attention flag. `board/10` adds `BoardAdditionalCardSessions`,
leaving primary links in `BoardCardSessions` and reading both through the store without a backfill.
`board/11` adds `BoardProjectKeys` (per-project card key prefix), seeded with `VB` for every
project that already numbers cards so that no existing key changes. `board/14` (VB-51, additive)
adds `BoardCards.CardKey` / `DeletedUTC`, `BoardComments.Changes` / `RemoteSeq` (NULL unsent,
0 local-only, >0 the viberails.ai sequence; -1 is a retained rejection since board/17) and `BoardSyncLinks` (one row per published board),
with no backfill.
Historical migration SQL stays immutable. Add the next numbered migration rather than editing applied SQL.
Honor generation checks, automatic backups and transactional migration coordination. Users must
never need a special command or manual preparation to use a new version. Prefer additive changes
for concurrently running versions; retire a feature by stopping reads/writes, retaining its tables.
Do not add historical-data conversion or backfills unless explicitly requested. Update schema
snapshots and relevant compatibility tests when the schema changes. Do not create a writer transaction
merely to read; use a deferred read snapshot if coherence requires a transaction. Connection
policy belongs in the shared SQLite factory, not a Board-specific timeout/WAL workaround.

Automated regression tests use temporary database fixtures and fake tab hosts, not the user's
stored data. Running/debugging uses the normal `state.db` and `board.db`; do not introduce a
separate development database to conceal unsafe code. Live-provider launches and other real
application actions are not required setup for unit tests.

Board context and lane Automation settings still use their own expected revisions. Settings writes must remain project-scoped and reject stale revisions.
Lane-entry triggers write one pending row per selected Automation and card in the move transaction;
a caller-requested skip deletes those rows before that transaction commits.
Deleting an Automation unlinks it from every lane: `JobStore.SoftDeleteJobAsync` calls
`IBoardStore.RemoveJobFromLanesAsync` after its own commit (a locked, damaged or newer board.db is
logged, not reported as a failed delete). The unlink rewrites the lane like a settings save, so its
revision advances and its pending entries are cancelled. The dashboard's lane settings read hides
deleted selections that call, an older binary or a Board-less host left behind, but never writes:
every board render reads lane settings, so the next lane save drops them instead, and the scheduler
already skips deleted Jobs. A selection that merely belongs to another repository, or has no
definition, stays listed as unavailable.
`DescribeLaneAutomationsAsync` reads Job definitions from `state.db` for wording only and must keep
tolerating absent tables, because a stdio MCP host can open a state.db without Automations.
The first selection uses the board/6 tables; additional selections use the additive board/7 tables.
The existing leased root scheduler reads pending events through `IBoardStore`, commits normal
Job run/action snapshots in `state.db`, then acknowledges each exact event in `board.db`. The
run TriggerKey deduplicates retries; acknowledgement must not delete a subsequent lane entry.
The two commits are deliberately independent, with best-effort behavior for concurrent moves.
Never replace the durable queue with a browser timer or an in-memory queue.

## Validation by change

| Change | Relevant coverage |
| --- | --- |
| Store/service/current state | `Tests/Services/Board/BoardStoreTests.cs`, `BoardServiceTests.cs`, `BoardCurrentStateTests.cs`, `BoardSimplificationMigrationTests.cs`, attachment and commit tests |
| Routes/scope/auth | `Tests/Routes/BoardRoutesTests.cs`, `CookieAuthMiddlewareTests` |
| MCP / grants | `BoardToolTests`, `McpServerHttpTests`, `McpStdioHostTests`, `BoardToolAuthorizationTests`, OpenCode/command Board tests |
| Launch concurrency/prompt | `BoardLaunchConcurrencyTests`, `BoardPromptComposerTests`, launch cases in `BoardServiceTests` |
| AI board manager | `BoardManagerStoreTests`, `BoardManagerLaunchTests` (cross-window cases too), `SessionOwnerProcessTests`, `BoardManagerPromptTests`, `BoardToolTests.BoardEvents`, `BoardRoutesTests.BoardManager`, `BoardAgentLaunchToolTests`, `board-manager.test.mjs`, `UITests/tests/board-manager.spec.js` |
| UI behavior | `Tests/wwwroot/js/board-*.test.mjs`; `UITests/tests/board-ux.spec.js` and `board-attachment-security.spec.js` |
| `@path` references / file index | `BoardFileIndexServiceTests`, the referenced-files cases in `BoardPromptComposerTests`, the files route case in `BoardRoutesTests`, `board-text.test.mjs`, `board-file-refs.test.mjs`, the typeahead case in `board-ux.spec.js` |
| Schema changes | `Tests/DB/SchemaSnapshotTests.cs`, `PreviousReleaseCompatibilityTests.cs`, migration/Board adoption tests |
| Post-processing / ghost / maker assignment | `BoardPostProcessingTests`, `GhostCardPostProcessorTests` (real temp Git repositories), `BoardToolClientAuthorTests.CreatorAssignee`, `board-ghost.test.mjs` |
| Database separation / host composition | `Tests/DB/BoardDatabaseIsolationTests.cs`, split-file `BoardSettingsTests`, route and MCP Board tests |

Common focused commands from repository root:

```powershell
dotnet test Tests/Tests.csproj --no-restore --filter "FullyQualifiedName~Board|FullyQualifiedName~CookieAuthMiddlewareTests|FullyQualifiedName~McpServerHttpTests|FullyQualifiedName~McpStdioHostTests" -p:OutputPath=bin/BoardChecks/ --verbosity quiet
node --test Tests/wwwroot/js/board-*.test.mjs
```

From `UITests`: `npx playwright test --config playwright.board.config.js`. That browser suite uses
mock APIs and no user database or real CLI. Passing it does not verify the production launch
handshake. Report the actual validation scope and unresolved findings, not just “tests pass.”

For Board-card sessions, read the full card and earlier activity before resuming. Checkpoint findings in notes
and inspect the comments explaining any attention flag, including review findings and later resolutions.
Launch prompts explicitly report flag status and require this check even when activity counts are zero.
Record user-facing decisions in comments, and link commits after capture succeeds. Move work to
Review when it is ready for human review; do not treat open implementation findings in a research
spike as fixed. Component documentation belongs here; runbooks and diagnostic history belong in
the private `vibe-books` repository or the active card's notes.

## Display IDs and draft links (VB-69)

Display IDs remain mutable for synchronization and explicitly requested API/MCP corrections,
but the card editor presents Display ID and Permanent ID as read-only values with copy buttons.
**Clone card** opens a blank draft on the parent's board with only its saved assignee and a
staged parent link. It uses the board's default lane and normal new-card defaults; no title,
description, flags, launch overrides, attachments or activity are copied. Creation saves the
link atomically. Shared read-only and tracker cards do not expose the clone action.

`CardKey` / `Key` and the card row `Id` stay immutable. `DisplayId` is the mutable label shown
in the UI and accepted by project-scoped lookup/search. Prefer row IDs for mutations. Board
settings supply a display prefix (1–8 ASCII letters/digits, letter first); the default is the
first four usable repository-name characters, padded with X for short names. Prefix changes
apply to future cards. Sequences are persistent per project/prefix, shared across its boards.
Existing cards retain their old visible key; older writers' NULL display IDs fall back to Key.
`board/20` is additive and performs only the expressly requested display-ID backfill.

Display IDs and the board prefix sync. The server's first accepted label wins; a collision
creates a separate correction event without changing the received event or immutable identity.
Incoming labels can rename a local occupant and queue its correction atomically. The sibling
Front change must ship for hosted label projection and server collision resolution.

The new-card link picker searches through `GET /api/v1/board/cards/link-candidates`; selected
`linkedCardIds` are saved in the creation transaction, with the source project and each live local target validated.
Canceling the draft writes nothing. Existing-card links still save immediately. Discussion has
its own section with the shared agent picker followed by a text-style Chat button; its intent,
independent assignment, save-before-launch and active-session guard remain unchanged.


## Dedicated Jira boards (VIBE-103)

Rules every tracker pull must share live in `Tracker/` (VIBE-166): the token file store
(`TrackerTokenStore`, one file per tracker), the cross-process pull lock (`TrackerPullLock`, one
file per tracker), the column map with `DecideLane`/`MatchLane`, points snapping and labels
(`TrackerColumnMap`, `TrackerFieldMapping`), the import rule and report counts (`TrackerImport`,
`TrackerPullCounts`; VIBE-236), and the link `Mapping` writer (`TrackerLinkMapping`).
Jira and Azure DevOps are parallel stacks over them; keep tracker-specific mapping in each stack.
Azure DevOps storage is described in the Board persistence guide (`board-ado/1`).

Board settings can unlink Jira through the root/project-scoped DELETE connection route. This
removes only that connection and its local token; preserve the board, cards, discussion and
historical issue links. Unlink and connection tests share the cross-process save/pull lock so a
late write cannot recreate the connection. No schema change or data backfill is involved.

`board/30` adds nullable `BoardJiraConnections.DedicatedBoard` with no schema-time backfill.
Connect and writing pulls call `IBoardStore.EnsureDedicatedJiraBoardAsync`: one transaction creates
a separate local board, clones lanes without Automations, remaps lane choices, moves only that
connection's live imports still on the source board using the ordinary log-transfer path, and
moves the connection. IDs, comments, attachments, sessions and commits survive; local cards stay.
Repeated calls use the existing dedicated board. Old writers preserve the new column. Card reads
project the Jira issue key from retained `BoardJiraLinks`; no card-origin backfill is required.
A source board nothing else uses becomes the dedicated board itself instead, keeping its name,
lanes and lane choices (`CanTakeOverBoardAsync` in `BoardStore.TrackerBoards.cs`, shared with Azure
DevOps): no live card but the connection's own imports, no lane Automation, no other tracker
connection, never published, shared or opted in to viberails.ai sync, and another local board
remains. Otherwise a board made only to connect a tracker was left behind empty. The save's
`NewBoard` flag (the New board dialog) always clones.

Board identity follows the current connection's `DedicatedBoard=true`, not connection history,
board names or retained issue links. Legacy non-dedicated connections leave their source Vibe
board local and eligible for hosted sync. Pausing pulls or expired authentication does not change
a dedicated board's identity; unlinking makes the retained board local again. Keep list/detail,
foreign-card metadata and sync/settings projections consistent with this rule.

Pull reports count `created`, `alreadyImported` (linked to a live card), `skipped` (linked to a
card deleted in VibeRails) and `failed`, worded by `TrackerPullCounts`. Deleted imports stay
deleted on dry runs and writing pulls; never relabel them or recreate them to populate an empty
board.

**A pull only adds new items; it never changes a card after import** (VIBE-236). The tracker is
the source of truth for its items: a pull copies each one into the board once, one way, and then
stops caring about the tracker's state. `TrackerImport.Classify` decides from the link alone,
before the item is validated or mapped: an item with no link becomes a card, and a linked card is
never touched again, whatever changes in Jira or on the card. No field update, status comment,
description repair, points re-apply or link refresh. The 15-minute schedule and the Connect-time
pull still run; they only find new items. The column map and the "Jira" overflow lane place a card
once, when it is created. The overflow lane is made on demand as the board's first lane
(`CreateColumnAsync(first: true)`); one that already exists stays where the user put it. The lane
and board are the local workflow for doing the work, so a card moved to another lane or another
local board stays there. The only ongoing link is outbound: comments and session links delivered
to the issue by its numeric id (see Jira activity delivery), so a card keeps the issue key it was
imported with. `BoardJiraLinks.IssueUpdated` and `Mapping` (`TrackerLinkMapping`) are still
written at import, because an older VibeRails on the same machine skips an unchanged issue only
when they match; this version never reads them. Do not reintroduce field updates, status notes,
lane moves, drag-backs or "lane mapping changed" moves.

Import classification is batched behind `IBoardStore`: Jira checks each search page together;
Azure DevOps checks queried IDs before downloading work-item detail batches. Live and deleted
links remain distinct in pull counts, and neither is fetched or mapped again by ADO.

Connection rules both trackers share (VIBE-423):
- One connection per tracker source in a project. Links belong to a connection id, so a Save that
  sets a source refuses a second connection to the same Jira board (or JQL) or Azure DevOps board
  (or query), naming the board that has it; otherwise Connect from the board a connection moved
  away from, or from New board, imported everything again. Editing a connection in place is never
  refused, even where an older version left two on one source.
- Unlink keeps the id: `RetireTrackerConnectionAsync` deletes the connection and records its source
  (`board-tracker-reconnect/1`). Connecting that source again in the project reuses the id, and the
  first writing pull after it (`ReplaceUntouchedImportsAfterReconnectAsync`, once) deletes the cards
  nobody touched since import, with no tombstone, and imports them fresh; a card with anything new
  (comment, edit, move, flag, pin, session, commit, link, research...) is kept as already imported,
  and a card deleted in VibeRails stays deleted. Jira replaces at its first page; Azure DevOps reads
  every batch (the live cards' items included) first, so a stopped pull still writes nothing.
- The 15-minute switch is saved as sent, token or not; `PullDueAsync` skips a tokenless connection.
- Save makes a dedicated board before Connect reads the source's name. Connect then replaces only
  the provisional label ("Jira · {board id}", "Azure DevOps · {project}") in the same transaction as
  the name check, so a user's rename is kept.
- A person's Save, Test, Unlink, Pull now or explicit comment waits up to three seconds for the
  tracker lock (`AcquireInteractiveAsync`); the drain and the scheduled pull only `TryAcquire`. A
  writing Pull now reads its connection and token only once it holds the lock.
- A scheduled pull that throws records a `failed` LastReport instead of leaving the last good one.
- A pull reads at most 2,000 items (40 Jira pages, 10 Azure DevOps batches) and says so in its
  report when it stops there (with the issues it read), since every pull starts from the first page.
- Oversized answers never stop every pull. A Jira page over 4 MiB is read again without
  descriptions and each new issue's description alone (at most 100 per pull). An Azure DevOps batch
  over it is split as described below. Either way an item too large alone is imported with a note,
  and what a pull's budget does not reach waits, unlinked, for the next pull. A malformed Jira issue
  is counted as failed; the rest of its page is read.
- Delivery: a 429 backs off only its connection, for its Retry-After (`TrackerDeliveryBackoff`, a
  minute when none, at most fifteen), and a refused or missing token holds that connection's
  updates pending (a refusal also marks it Expired) until a token is saved. Held connections are
  left out of the queue read, so they never crowd out another's updates.
- Comment text a connection queues is "{AuthorLabel}: {Body}"; a person's comment is posted as
  written (`BoardJiraCommentPolicy.OutboundBody`). A move that skips lane Automations, an attention
  flag (`BoardAttention.CommentChanges`) and a merge note are local-only, like `skip_lane_step`.
- A rejected JQL keeps the fixed wording and links the query in the site's issue search (API_SEC:
  Jira's own text is never shown). Narrowing JQL with unbalanced parentheses or quotes is refused.

## Dedicated Azure DevOps boards (VIBE-167)

`Services/AzureDevOps/` mirrors the Jira pull class for class (client, pull service, scheduler,
field mapping), over the shared `Tracker/` helpers, with its own `.ado-pull.lock` and
`ado-tokens.json`. Only Azure DevOps Services is accepted (`AdoBoardLink`): a team board or
backlog link, or a saved query, on `https://dev.azure.com` or an organization's older
`{org}.visualstudio.com` address, which is saved and called as its dev.azure.com form. Everything above under "Dedicated Jira boards" holds here too,
including **a pull only adds new items; it never changes a card after import** (an overflow
comment names the work item `#id`), the report counts and deleted imports staying deleted.
`BoardAdoLinks.Rev`, `ChangedDate` and `Mapping` are written at import for older versions and
never read.

Rules specific to Azure DevOps:
- The client sends Basic auth with an empty user plus `X-TFS-FedAuthRedirect: Suppress`, with
  redirects and cookies off. A refused token can come back as 203, 302 or a non-JSON 2xx sign-in
  page; all of them are `Unauthorized`. Keep it that way, or an expired token reads as a parse failure.
- A board pull re-reads the board configuration and the team's field values every time. Its WIQL
  builds literals only from server values, with `'` doubled. The user's narrowing goes in
  parentheses after `AdoWiql.ValidateNarrowing`, which refuses ORDER BY and unbalanced
  parentheses. A 400 from WIQL is `BadQuery` and disables the connection; a 400 from
  `workitemsbatch` does not.
- Field discovery is required before every batch, and only fields the organization has are
  requested: an unknown field fails the whole batch. A field discovery failure stops the pull
  rather than dropping fields, so descriptions and points never flap.
- A new card is placed by `System.BoardColumn` only when the linked board has that column and it
  maps the item's type to its current state; otherwise by the first column mapping that (type,
  state), then by state name, then the "Azure DevOps" lane. A team sharing an area path may see
  another team's column value, and this check is what keeps it out.
- A refused board configuration (403/404) matches lanes by state name and limits WIQL to the
  backlog level's category (`IN GROUP`), so a pull never fills the board with tasks or test cases.
- A saved query is pulled as written: no narrowing, no skip-old-done.
- Connect needs both PAT scopes: **Work Items: Read & write** and **Project and Team: Read**
  (the initial project-access check). Once Connect discovers a saved query's name, it replaces
  the dedicated board's provisional project label, preserving any custom board name.
- Points: a field named under Advanced wins (`BoardAdoConnections.PointsField` holds only that
  override). Without one, a board's types name the process field (User Story: Story Points;
  Product Backlog Item or Issue: Effort; Requirement: Size). Where they don't, as on a saved query
  that can span processes, each work item gets its own: its type's field, else the estimate field
  it has a value in. An item with neither is imported without points.
- Every batch (at most 10 × 200) is read before anything is applied. A pull that stops part way
  writes nothing. A batch over the 4 MiB response cap (`AdoCallOutcome.TooLarge`: HTML fields
  holding pasted logs or images) is read again in halves; a lone item still over it is read
  without `AdoFields.LongText` and imported with a note, so it never stops a later pull.
- Basic's Issue, like User Story, Product Backlog Item and Requirement, is a feature card.
- A batch is read within a budget (`MaxDetailRequests`, `MaxRetainedChars`); each item becomes its
  card description as it arrives (`AdoWorkItem.DescriptionText`), so no raw HTML is kept.
- A saved query refused with a 400 is run once more in the project's default team context, which a
  query using `@CurrentIteration` without naming a team needs, before the connection is disabled.
- A new organization or project mints a new connection id. An organization change needs the PAT
  again; a project change in the same organization carries the saved PAT over.

The entry point is the **Azure DevOps** tab in Board Settings (`wwwroot/js/modules/board-ado.js`,
VIBE-169), a copy of the Jira tab. Connect saves (PUT, which moves the connection to its dedicated
board), tests on the board id that PUT returned, and follows the id the test returns as well.
Settings follow the board's `RemoteProvider`: a dedicated Azure DevOps board shows its connection
under General and hides both tracker tabs, a Jira board hides the Azure DevOps tab, and a local
board offers both. The settings form says it too: a pull only adds new items; it never changes a
card after import.
**New board** offers the same Jira and Azure DevOps forms beside a local board. They connect the
open (or first) local board with `newBoard: true`, so the save always creates the dedicated board
from that board's lanes, even when that board could have become it. From that dialog only, a
successful Connect also pulls once.

## Jira activity delivery

New linked-card comments default to Jira delivery; `syncToJira=false` retains a note without
posting it to Jira. The stored `Changes.syncToJira.to` key is the generic per-comment tracker
flag: the Azure DevOps ledger (`board-ado-delivery/1`) honours it too, so a `false` written by
any binary keeps the note off both trackers. New local session links queue public replay sharing. Keep the UI, MCP
parameters and launch guidance aligned. Read [the delivery contract](../Jira/Comments.md) before
changing comment copying, session linking or Jira scheduling. Copied/imported discussion and
Jira receipts must not echo; Board moves rebind existing delivery IDs. Uncertain sends never
retry automatically. The additive ledger stays behind `IBoardStore` in board.db.

## Azure DevOps activity delivery (VIBE-168)

The same contract for work items: `AdoDeliveryService` drains `BoardAdoDeliveries` every 5 seconds
from `AdoPullScheduler`, under `.ado-pull.lock`, and `add_ado_comment` posts explicitly. The MCP
comment tools take `syncToRemote` (resolved `syncToRemote ?? syncToJira ?? true`); storage keeps
the `syncToJira` key. Card DTOs carry `RemoteProvider` (`jira`, `ado` or null), `RemoteIssueKey`,
`RemoteIssueUrl` and `RemoteDeliveries` beside the unchanged Jira fields, and board DTOs carry the
dedicated tracker's `RemoteProvider` beside `IsJiraBoard`. List and page summaries carry
`RemoteIssueUrl` too (VIBE-171), so lane tile badges link; only the detail has `JiraIssueUrl` and
the deliveries. The URL always comes from the saved connection of the link the key came from,
with each tracker's connections read once per response, never per card. Decide "is this a dedicated tracker
board" only through `TrackerBoards.DedicatedProviderAsync`/`DedicatedProvidersAsync`. Read
[the delivery contract](../AzureDevOps/Comments.md) before changing it.

The web UI reads only the provider-neutral fields, falling back to the Jira ones for older
responses (`cardTracker`/`boardTracker` in `board-brand.js`). The card editor's **Post this
comment to Azure DevOps** checkbox and the cross-project editor send `syncToRemote`; "Not sent to
Azure DevOps" marks a `syncToJira=false` entry on a dedicated Azure DevOps board only; failed,
uncertain and waiting `RemoteDeliveries` show above the discussion and refresh with the ten-second
card poll.
