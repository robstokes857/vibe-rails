# Web UI Frontend

`board-research.js` supplies the source disclosure only in the new-card editor and mounts
the saved card's Research section. Keep research out of Board settings. Every eligible card, including an
import, can use uncommitted files, other projects and personal folders. Research skips files
ignored by Git and protected paths. Keep the disclosure clear about selected text, attachments,
project and Board context, retention at viberails.ai and who sees synced findings. There is
no local-file switch in App settings.
It uses the shared request helper, preserves editor drafts and aborts its polling on disposal.
The desktop owns the status; the same final Research comment syncs to the hosted Board.
`board-research-progress.js` renders the badge in the tile's key row and the saved card's
header extras. Count down locally to the server's `dueUtc` (15 seconds after a saved change
or the later retry deadline), then wait for an actual `running` state before spinning.
The normal activity batch discovers new attempts. When a snapshot adds cards after that batch,
read their progress immediately so the countdown is visible. Between polls only pending tiles refresh
every two seconds in batches of up to 100. The dialog uses its existing status request.
Keep the ticking seconds out of the section's live region and the Board snapshot.
Show **Send now** on hover and keyboard focus during a countdown, and directly on touch
screens. Pass the original `dueUtc` string unchanged, including fractional seconds. Send the
saved card only. Tick elapsed time from `startedUtc` and keep focus and the spinner intact
between updates. The section highlights running research, announces changes to the actual step
and source count, and confirms completion alongside the automatic findings.

The saved card's Research section offers **Research now** for a first request and **Retry
research** after a final failure (VIBE-439). **Research again**, for a card with findings, is in
More actions only; without popover support the section offers it instead. The status
response includes `requestToken` only when a fresh round is available. Send it unchanged to
`POST …/research/request`. During a countdown use the existing Send now route with
`dueUtc`, including for **Retry now**. The section, badge and More actions menu share a submission guard. Recheck
status after a request, a saved edit, a research version change or a change in agent
activity. Preserve drafts and earlier findings through queued, running and failed attempts.

Research is shown once (VIBE-409), in a section directly under the description. The card response
carries it as `card.research` (`latest`: the newest version with its author, time, text and
one-line summary; `versions`: how many there are), and never as a comment (VIBE-410).
`researchView(card)` says what to draw: `findings`, `removed` (an agent removed it) or nothing
(none, or the owner deleted it). `board-research-view.js` (`ResearchSection`) draws it: the
current version with the controller's ordinary comment renderer, so it has a comment's look,
clamp and session link. Delete sends `DELETE …/research?expectedLatestId=…` with the displayed
version and reloads the discussion on a conflict. An owner removal hides the findings and
History. An available action or a pending attempt keeps the section visible. The change summary sits under
the header. The controller hands the section a small `host` object
(the card id, the comment renderer, author and time formatting, the editor's busy state) and
calls `renderResearch` whenever it reads the card. `researchStamp(card)` (the newest version's id
and the version count) is part of `cardActivitySnapshot`, and the editor's refresh copies
`research` into the cached card, so an agent's change or removal reaches a dialog that is already
open. The section records what it drew in `data-research-view`, which the status line reads. Do not bring back a second copy behind a
disclosure, and never insert provider HTML directly.
`mountCardResearch` listens for activity and detail changes until disposal. `onFindings` tells the controller to read the
card again when an attempt saves findings while the editor is open. A card with research shows
the section even when the card is ineligible for automatic research.

**History** appears under the entry once there are two versions. It is a closed `<details>` whose
label counts the changes; `ResearchSection` reads `GET …/research/versions` when it is first
opened, again after the version or count changes, and on reopening after a failed read.
`board-research-history.js` lists up to 30 changes. `historyRows` pairs each version with the
one before it (newest first; when the API held older versions back, its first is only a base),
`diffLines` is a line diff that marks the changed words of an edited line, `foldUnchanged` folds
long unchanged runs, and `historyHtml` / `diffHtml` build escaped markup. A row's diff is built
when the row is opened. Research text is card data: it reaches the page only through `escapeHtml`
or the comment renderer. Added and removed lines keep their `+` / `−` sign and `ins` / `del`
element, so the tint is never the only signal (DESIGN_SYSTEM.md "Automatic card research").

## Card dialog chrome and description tools (VIBE-409)

The rules are in DESIGN_SYSTEM.md ("Card identity and cloning", "Card description tools").

- **Header.** `board-card-header.js` mounts a saved card's Display ID and Permanent ID (code
  values with their own copy buttons), a slot for another feature's badge or link
  (`cardHeaderSlot`: the review-request badge, **Open on Board**) and **More actions** into the
  dialog header, before Close. `style.css` makes that header one compact row for every dialog
  that uses `board-card-modal-dialog`, the AI Agents editor included: 8px vertical padding, the
  name at 18px, Close a 44px target in the corner. Below 860px the IDs wrap beneath the name.
  `Tests/wwwroot/js/board-card-header.test.mjs` pins the row.
- **More actions.** `action-menu.js` is the app's button-triggered menu: a popover of ordinary
  buttons in the top layer, so the editor's `overflow: hidden` never clips it. Escape closes the
  menu and not the dialog (its listener runs in the capture phase and prevents the default, which
  `app.js` checks before closing a modal). A panel taller than the room beside its trigger is
  capped and scrolls inside itself. `place()` runs again when the page scrolls or the window is
  resized, lifts that cap to measure and puts the panel's scroll position back; it must never run
  for the panel's own scroll events, or the panel returns to its first row on every wheel tick
  and its end cannot be reached (VIBE-409 review). A menu opens at its first row. **Clone card**
  comes first where available. The Research section supplies **Research** for an eligible card
  that never queued, **Research again** for one with findings or **Retry research** after a failure, including during the automatic retry
  countdown. Tracker cards can offer research alone. Shared cards and drafts have no menu.
- **Rail order.** Maker and ghost recheck (only when they apply), the fields, **Linked cards**,
  Discuss this card, the two switches, then the rest.
- **Description toolbar.** One row: Code, Attach, **Variables** (`composerMarkup({ variables:
  true })`), then the reference hint, which gives way first and is hidden under 560px.
- **Spelling.** No Check spelling button. Alt+Down checks the field and opens the issue at the
  caret, or the first one; the status line under a field is hidden while it is empty. A plain
  click opens suggestions without taking focus, so the word stays editable; only right-click and
  Alt+Down focus them. `topSuggestions` puts swapped-letter and apostrophe fixes first, because
  the dictionary lists `do` 27th for `od` and only five are shown.
- **Comment text.** `board-markdown.js` drops the line breaks and blank lines that touch a
  heading, list, quote, rule or fenced code block: the body is `white-space: pre-wrap`, so they
  drew as blank lines on top of the block's own margin. Text keeps every break. `board-text.js`
  parks a fenced code block with its own marker so the Markdown pass can tell it from inline code.

## Unified AI Agents and shared editor (VIBE-294)

VIBE-307: the shared editor's Projects multi-select uses `launch-project-picker.js` and
known local roots from `/launch-projects`. Empty means All projects; missing selected
IDs must survive discovery failures/removal. AI Agents defaults to this project and
offers **Manage all projects** for editing definitions scoped elsewhere. Catalogs and
LLM picker preferences expose `inProject`; exclude false entries from launch choices,
including Board's `includeHidden` lists, while retaining an unavailable saved selection.
Scope edits refresh preferences, Quick actions and the VS Code launch tree. Shared
admission enforces scope for direct requests and retries as well as picker launches.

`ai-agents-controller.js` owns the one **AI Agents** view: global Agents, Quick Launches
and individual Actions. `automations`/`jobs` URLs redirect to that controller; they do not
mount the retired Environment or multi-step Job editors. The terminal picker includes
all presets and retains Quick Launch management. The VS Code native launch tree uses
`launch-catalog` and `runs` with stable definition IDs and server eligibility. Preset
launches pass through the dashboard prompt resolver; Action runs can queue in the host.

**Run** in the catalog and top-bar Quick actions requests `nativeTerminal:true` and
opens a native OS terminal without opening the editor or navigating. Report actual
startup/failure from the run status; enqueue alone is not successful execution.
The terminal picker (including **Manage quick launches**) requests `terminalTab:true` for saved Agents and Quick Launches:
they open and focus ordinary tabs with normal controls, outside the robot menu, and
remain open while idle. This explicit mode preserves the saved prompt/options and
run history; it does not open the definition editor. `openLaunchTerminal` adopts the tab
only once `/terminal/tabs/{tabId}/status` reports the run's own session as active (or the run
has ended): the run records `sessionId` in `BeforeSpawnAsync`, before the child spawns and
publishes it, and a tab adopted in that window had no session, showed "Select a LLM to
continue" and never connected. A startup rollback (exit `-1` with an `error`) is an
exception to adoption on exit. The reserved IDs remain in history, and the picker shows
the error. The ordinary tab's Start request also asks for the server's error message so
Windows users see the console host repair instructions (VIBE-438).
Each picker launch is its own tab: `launch()` holds its
per-definition guard only until the request returns, so the same Agent or Quick Launch can
be started again while an earlier tab is open, and the server claims picker
tabs outside the agent limits ([Launches README](../Services/Launches/README.md)).
The backend opens the tab before it answers `POST /runs`, so `launch()` shows "Opening
<name>…" before the request, not after. While the selected launch's request is pending,
Start is disabled with `aria-busy` and a small adjacent spinner (`terminal-start-progress`). The spinner's
space stays reserved to avoid layout shifts. `updateStartButtonState` reads the existing
per-definition launch guard and only updates control chrome: no fit, resize or reconnect.
Changing the selection updates the indicator; success, failure and prompt cancellation release it.
The tab the launch was picked in is not the tab that runs it. Until the run's tab is live,
the placeholder is labelled with the launch's name (`LlmPickerController.savedLaunchName`),
never the generic "Saved launch". Cleanup considers a sessionless tab holding a `preset:`
selection only after a successful status read reports no session ID
(`selectBlankPlaceholderTabIds`, `startsHere`).
Automatic cleanup uses `POST /terminal/tabs/{id}/prune`, never the user-close DELETE.
The backend serializes it with Start and removes only a confirmed idle, never-started,
ordinary host. Unknown status, earlier startup, a pending Start, owned/Automation hosts,
refusal, or an older backend without the guarded endpoint retain the tab and viewer.
`followLaunchTerminal` returns `{ opened, run }`; `openLaunchTerminal` is its boolean form.
It gives up on a run still `queued` after 30 one-second polls, and `followTerminalTab` then
cancels that run so no tab opens later unasked. A claimed run is followed for 120 polls.
When no tab opens, the toast names the launch and gives the run's own `error`; do not go
back to a generic "has not opened". Other non-Board preset launches,
including VS Code and Quality/Rules, use native terminals. Legacy `focusTerminal:true`
and `nativeTerminal:false` alone do not change that default. Board launches stay in-app;
script/check presentation and signed library script windows retain their existing flow.

The catalog presents Agents, Quick Launches and Scripts with the shared surface and
empty-state styles. **Create script** opens the script-only Action editor; existing checks
remain editable under Board checks. Saved Actions remain available in the catalog and Board
pickers, but the Play menu, VS Code Launch view and shared customization dialog list only
Agents, Quick Launches and signed library scripts. Each catalog row exposes **Edit** and a confirmed **Delete**
action. Delete uses revision-checked retirement, hides the definition from the catalog and retains
its history and attachments. The editor footer offers the same **Delete**, with the same
confirmation wording (`DELETE_DEFINITION_MESSAGE`); do not call it Retire in the UI. The Agent editor hides Purpose, defaults new records to `work`,
and preserves an existing record's purpose when saving. Initial prompts stay directly editable
without a duplicate live message preview.

**Signed library scripts (VIBE-311).** The signed script library
([guide](../Services/PythonScripts/AGENTS.md)) is a separate store from the launch catalog:
`GET /api/v1/python-scripts`, read through the one `PythonScriptsController`
(`app.aiAgentsController.pythonScripts`, also `app.jobController.pythonScripts`). VS Code's
**Add to VibeRails Scripts…** registers a file there, so every surface that lists launches also
lists the library, or an added script is invisible:

- The **Scripts** section appends library rows (`[data-library-script]`) after script Actions,
  counted together. A signed row offers **Run** (the private script terminal); an unsigned or
  changed one says so and offers **Sign** (the PIN prompt) instead. **Edit** and the name open
  the workbench; **Remove** is the library's confirmed removal, which leaves the file on disk.
- **Quick actions** lists signed scripts after the saved launches. Unsigned scripts are omitted.
- `libraryScripts(state)` in `launch-presentation.js` is the shared shape (registration ID,
  label, `canRun`, the `code` icon, "{runtime} script" subtitle). The VS Code Launch view ports
  the signed filter in `normalizeLibraryScripts`; keep the two in step.

Both lists call `pythonScripts.refresh({ quiet: true })` beside the catalog request. That call
reports a failed read as an empty list, so an unreadable library never hides agents. The AI
Agents view follows `onStateChange`, so signing, renaming or removing a script repaints the
section without another catalog request. Library scripts are not launch definitions: they have
no run history, project scope or Board lane binding, and are never posted to `/runs`.
`prompt-reference-highlights.js` paints file, variable, card/session and commit references
inside the native prompt with the same font metrics. Its non-interactive mirror preserves
literal source, selection, Undo and caret suggestions; composition and forced colors use
native text. Mount highlighting before spelling, and dispose the wrappers in reverse order.
The composer renders nothing beneath its field: no live preview and no thumbnail strip.
Attached images appear only in the Attachments section, which shows thumbnails for inline
image data (pending uploads included) and opens saved files in the attachment viewer.

Board cards and definitions call `card-editor.js` for the two-column shell, one scroller
and persistent footer, `card-editor-composer.js` for the native composer, and
`card-editor-attachments.js` for attachment presentation and mutation. Owner adapters
supply persistence, previews and relationship callbacks: Agent references never create
Board relationships. `board-launch-options.js` remains the provider/model/defaults
control source. Comments and Run history occupy the same activity slot below attachments.
Attention and blocked are draft switches below the Board discussion; plain definitions
have no Board workflow controls.

In the Board card editor (`[data-board-card-editor]`, above 860px) both columns are
`position: sticky` and `card-editor-columns.js` sets each one's offset from a ResizeObserver,
so the shorter column stays in view while the longer one scrolls (a column taller than the
dialog holds its last screenful). It is still the one `.board-editor-scroll` scrollbar: do not
give either column its own overflow, and scroll that element rather than calling
`scrollIntoView({ block: 'start' })`, which also moves the dialog's clipped body. The column
divider is the scroller's `::before`, not a border on a column. Priority and Points sit in a
`.board-side-pair` row under Type and Tags under Advanced; all three are in `readCardForm`, so
only a changed value is saved.

`launch-api.js` wraps the authenticated typed API documented in
[the launch contract](../Services/Launches/README.md).
Definition and trigger saves retain expected revisions, including partial attachment
uploads. Provider drafts and editor text are independent of `launch-history.js` polling;
close and navigation guards retain unsaved work. Typed references use the shared caret
popup, including built-ins and existing custom variables; step syntax is rejected.
Manual template values become a revision-checked run prompt override, never a preset edit.
`prompt-variable-help.js` offers the supported launch placeholders from one **Variables**
button in the composer toolbar of Agent prompts and Board card descriptions (VIBE-409); nothing
sits under the field. `mountPromptVariables(composer, input, { id })` builds the menu with
`action-menu.js`: a row per placeholder (the token, then a few words on what it becomes) above a
short informational note (`PROMPT_VARIABLE_NOTES`). A row inserts at the caret or replaces the
selection through the native field, closes the menu, restores prompt focus and notifies the
composer so dirty tracking and Agent/Quick Launch status update. Rows are 32px, 44px on touch.
Keep `PROMPT_VARIABLES` aligned with launch placeholder support and with the hosted Board's
`board-card-composer.js`; retired step tokens stay absent. Keep the note to facts a row cannot
carry (when `{{user_message}}` is asked for, that an expired worktree is deleted with its
uncommitted files, and the worktree options), one sentence or two each and about 40 words in
all; `prompt-variable-help.test.mjs` holds that budget. It replaced three paragraphs nobody read.
Card text is escaped for `{{` before it reaches a launch prompt (`BoardPromptComposer.Sanitize`),
so a placeholder typed into a card description is sent as written; they resolve in Agent prompts.

`launch-lane-editor.js` keeps ordered definition IDs with no continuation-result
selector. Each run waits for the previous process to finish, regardless of its
outcome or reported verdict. Existing gate metadata round-trips for compatibility;
new selections omit it. Run activity still shows process outcomes and reports.
Its add picker uses the shared Tom Select helper, including search, viewport positioning,
Escape and disposal. Menu options and the selected value reuse provider logos for agents,
the code icon for scripts and the VibeRails mark for saved/new VCA and code-quality checks.
VCA and code-quality checks can be created from this picker; creating a definition never runs it.
The run order saves on every change: **Save** adds the selected entry; **Remove** and Up/Down each `PUT` the
whole order with its revision at once (`saveOrder`). There is no separate order-wide Save, no unsaved state and
no discard prompt; only a write in flight holds a close (`beforeClose`). A refused write, a conflict
included, keeps the last saved order and shows the error with **Reload latest**. After a save only
the rows (and, after Add or Remove, the picker) re-render, so the `role="status"` line below the run
order announces it. After Add the picker keeps focus with its menu closed (`focusTomSelectClosed`
in `utils.js`): Tom Select opens on focus, which looked like a prompt to add a second entry.
The bordered secondary **Create Agent** button with a robot icon below the picker opens the AI Agents page
through guarded app navigation and cleanup.
A new VCA or code-quality check asks for its scope below the picker (VIBE-271): linked commits
(default for both), unpushed, working tree or repository. A new Code quality scan also asks for
its **Minimum passing grade** (VIBE-335; labelled "Findings" until VIBE-274, when nobody could find
it): `CHECK_MINIMUM_LABEL` / `checkMinimumOptions` / `CHECK_MINIMUM_HELP` from `job-checks.js`,
sent as `check.failGrade` only when a grade is chosen, and named with it (`laneCheckName`). The
options are **None: findings are feedback only**, then **A**, **B** and **C: the step fails below
grade C**; each leads with its value so a narrow select still shows it. `checkMinimumOptions` is
their one source: this picker, a run order row, the AI Agents editor's **Minimum passing grade**
select (`grade` in `actionFields`, shown for Code quality only) and the older `checkFields`. An
existing check with the same kind, scope and grade is reused rather than copied (`findLaneCheck`),
and existing checks are labelled with their scope and grade from the catalog's `check` field.
A Code quality scan already in the run order sets the grade on its own row (VIBE-274): a labelled
select under the row's text (`data-lane-row-grade`, named "Minimum passing grade for <entry>"),
shown when `laneRowGradeEditable` is true (a lane picker scope and no pinned commit; pinned checks
stay in AI Agents). A change saves at once (`changeGrade`): the row switches to the check with that
grade, found with `findLaneCheck` or created exactly as Add creates it, in the same position with
its saved row data, through `saveOrder`. The check the row stops using is never edited, renamed or
deleted, because other lanes may run it. If the lane already runs the target check, nothing is
saved and the inline error names it; that or a refused save puts the select back and returns
focus to it. A saved change re-renders the rows and picker, announces `laneGradeSavedText` on the
status line and focuses the row's new select.
The picker and Manage list leave out the saved check that `findLaneCheck` would reuse for its own
settings (`laneCheckReused`): choosing the built-in entry adds it, so it is never offered twice
under two names (a saved "Code quality check · Linked commits" beside **Code quality scan**).
Pinned commits or ranges, settings the built-in entry cannot make and later copies keep entries.
VIBE-337: the picker says what each choice does. Menu options render a muted second line from
`laneChoiceDetail` (an agent's description or "Starts <CLI> with its saved prompt", a script's
path and interpreter from the catalog's `script` field, or `LANE_CHECKS[kind].about`); the selected
value stays one line. The check kinds read as **Rules check** (`vca`) and **Code quality scan**,
here and in `launch-presentation.js`; checks saved under the older names keep them, and
`laneChoiceLabel` does not repeat the kind after them. After a choice, **What this does** shows
the full text, a guarded link to the Rules (`dashboard`) or Quality page for checks, and the scope
field; a full-width **Save** button with a floppy-disk icon follows, without a helper paragraph.
Run order rows have a trash-can icon on **Remove** and show
`laneRowDetail` (kind, then what it runs or its scope).
**Manage list** is an inline panel, not a dialog: the Board lane panel closes on outside pointer
events. Its switches save `PUT /api/v1/lane-picker/preferences { key, hidden }` at once; keys are
`laneChoiceKey` (`preset:<id>`, `action:<id>`, `check:vca`, `check:code-quality`). Hidden entries
leave the picker (so they are not searchable) and nothing else: lanes, definitions, Quick actions
and AI Agents are untouched. A preference load failure shows every entry. A switch save only
rebuilds the picker (`renderPicker`), so focus and the run order survive.
`board-lane-agent-body.js` mounts the lane's run order and nothing else. The lane panel
lists no runs (VIBE-372): a run belongs to the card it ran for. Its former "Card runs"
list repeated every card's steps and grew with each card that stayed in the lane; do not
bring it back, in the panel or elsewhere on the board. `board-card-automations.js` shows a
card's own lane steps on its Automations rail, each with its state, report, Skip or Stop
and skip, and Retry once its run has finished without a pass (`board-step-runs.js`), and
queues definitions with the
saved card context. Managers and ordinary Start work use their existing Board contracts.
Retired selections remain visibly unavailable; do not resolve them by label.

Run `playwright.ai-agents.config.js` and the Board harness for editor, attachment, history,
manual run, ordering, conflict, keyboard and 320/375/768/1024px coverage. Earlier sections
below describing active Environment/Job management are historical; the typed launch
contract and these modules supersede that retired surface.


## Attention comments and terminal alerts (VIBE-40)

Comments with `isAttention=true` get a red border, background and text plus a flag label. Render
their body through the existing escape-first renderer. Terminal list `needsAttention` is separate
from Thinking/Ready/Waiting: `terminal-tab-status.js` colors the tab and adds a flag without
changing those statuses. The existing ten-second list poll updates mounted tabs and the robot
menu; null means unavailable and preserves the same session's alert. Reload/adoption restore it;
starting a different session clears local state. Clearing the card flag clears its terminal alerts.

## VIBE-1 card actions

`board-card-organize.js` renders the saved card's **Move or merge** section. Its
`board-move-picker.js` loads the writable local Project, Board and Lane selectors on demand.
Confirm the destination, publication implications and lane Automation count, offer research
refresh for cross-project moves and keep drafts intact. A creator's automatic MCP link can
still qualify for research. The store checks for subsequent work. The server resolves the project from
the selected board and lane IDs. After a transfer, refresh the open project and display the card
in the local cross-project editor. Dispose the pickers on close/replacement/unload. The existing
navbar **Sign in** opens the device approval flow when signed out. The top navigation is the
only application navigation. Quality is third and Rules fourth; they are separate destinations.
AI Agents follows Rules. The account menu opens **Review requests**, the
separate pre-commit inbox. The standalone play button opens
Quick actions for eligible Agents, Quick Launches and signed library scripts. Settings are two pages
(DESIGN_SYSTEM.md, Top bar account). The gear beside Exit opens **App settings** (`settings`:
General, LLMs, Context, Setup, AI board manager), signed in or out. **Account settings** in the
account dropdown opens `account-settings` (Account, with the remote access password and API key,
then Keys). Each page's header links to the other, so a signed-out user reaches Account settings
from App settings. In-app navigation is a `<button>`, never an anchor with a `?view=` href: the VS
Code webview opens every clicked anchor as a URI even after `preventDefault()`
(`in-app-navigation-links.test.mjs`).
Its footer opens **Manage AI Agents**.
`launch-menu.js` renders each eligible item with the same provider logo or fallback icon,
name and saved description as the AI Agents catalog, plus a matching secondary **Run** button.
Both use `launch-presentation.js`: Quick actions omits redundant known-provider labels,
retains unknown-provider labels, and gives descriptions precedence.
Scripts retain the catalog's distinct code icon. The popover uses ordinary buttons and dialog semantics, with Tab navigation
and Escape returning focus to the top-bar trigger. Keep launch dispatch keyed by definition ID.
Rules runs validation only; Quality restores or starts its own cached scan when opened.

Comments includes agent checkpoints and legacy note rows. Attention entries appear first; the
remaining entries stay chronological. All / Hide agent comments / Agent comments filters keep
attention entries visible, and background refresh preserves the selected filter and drafts.
Each entry has a confirmed human Delete action; deletion refreshes only discussion and preserves
drafts. Agent notes no longer has a separate rail. `append_board_note` is a compatibility alias.
Board settings General has a per-board viberails.ai switch and Sync now action. New boards start
local; an enabled board syncs while a root backend and account are available.
These rules supersede the older separate-notes and no-cross-board-transfer descriptions below.

Vanilla JavaScript SPA using Bootstrap 5 and xterm.js. No build step required.

**Vendored xterm addon patch (2026-11-18).** `assets/xterm/addon-webgl.js` and `addon-canvas.js`
are patched so no canvas font string starts with whitespace: upstream builds
`${italic} ${weight} …`, which is `" normal 26px Menlo, …"` for upright text. Chromium 156
(Electron 45, VS Code webviews) rejects that and keeps 10px sans-serif, so glyphs were drawn tiny
inside full-size cells; browsers on older Chromium still accepted it (xterm.js #6297, fix PR
#6312). Reapply the same four edits when re-vendoring until upstream ships the fix.
`Tests/wwwroot/js/xterm-canvas-font.test.mjs` fails on an unpatched bundle, and
`terminal-automations.spec.js` emulates the strict parser for both renderers.

**Vendored Canvas addon dispose guard (2026-11-19, VIBE-351).** `addon-canvas.js` skips putting
xterm's DOM renderer back when the terminal itself is being disposed, as upstream's WebGL addon
already does (`if (this._terminal._core._store._isDisposed) return`). Without it, disposing any
Canvas-rendered terminal threw `Cannot read properties of undefined (reading 'onShowLinkUnderline')`
out of `Terminal.dispose()`. With Canvas selected, leaving Terminals (including **Open on Board**)
stopped before the next view mounted, left the remaining tabs' sockets open, and the next connect
showed a false "taken over" warning. Keep the guard when re-vendoring;
`xterm-canvas-dispose.test.mjs` fails without it. `TerminalManager.destroy()` also disposes each tab
in its own `try`, logging `[TerminalTeardown]`, so one xterm failure never keeps another tab
connected. `terminal-board-card.spec.js` covers both.

**Vendored Canvas addon cursor shape (2026-12-22, VIBE-436).** `addon-canvas.js` reads the shape a
program asked for (`_coreService.decPrivateModes.cursorStyle`) before the `cursorStyle` option, in the
four places it reads that option, as the WebGL addon and the DOM renderer do. The Canvas addon
predates that field, so a shape saved in Terminal settings replaced the one a program had asked for.
Reapply the edit when re-vendoring; `xterm-canvas-cursor.test.mjs` fails without it.

**Terminal Ctrl+C (VIBE-431).** `VibeTerminal` handles copy first. With no selection,
`TerminalTab` lets xterm send Ctrl+C immediately in a shell. In an LLM tab the first press
shows a hint outside xterm and starts a fixed one-second window. Only the third distinct
press in that window, in the same focused tab and session, reaches xterm's normal input
path. Holding the key never counts as another press. Copy, blur, deactivation and
disconnect cancel the pending interrupt. Keep this check on keyboard events so pasted and
programmatic input stay unchanged. See `UITests/tests/terminal-input-focus.spec.js`.

**Terminal find and links (VB-767KV-466).** Find is an in-pane bar (`terminal-find.js`).

- **Placement.** The bar is a sibling of `.vb-terminal-element` in the tab panel, like the toast
  layer, so the fit addon never measures it and opening it never resizes the PTY. A VibeTerminal
  has a bar only when it is given a `findHost`. TerminalTab passes its panel; the script agent
  pane has none.
- **Opening it.** It replaced a `window.prompt`, which a VS Code webview ignores, as it does
  `confirm()`. `terminal-find.test.mjs` sweeps for `window.prompt`. It opens from the toolbar's
  Find button, Cmd+F on a Mac or Ctrl+Shift+F elsewhere; Cmd+G and Cmd+Shift+G step on a Mac.
- **Keys the program keeps.** Ctrl+G and plain Ctrl+F always reach the program: Claude Code and
  Codex open the prompt in an external editor on Ctrl+G, and readline moves forward a character on
  Ctrl+F.
- **Matches.** Highlights use the search addon's `decorations`, which accept `#RRGGBB` only, so the
  colours are the theme's yellow mixed into its background. With decorations on, the addon searches
  again after every burst of output until `clearDecorations()`, so closing the bar clears them.
- **Links.** OSC 8 hyperlinks go through a `linkHandler` (`terminal-links.js`). Without one,
  xterm.js 6.0.0 opens a link only after a native `confirm()`: a browser dialog, and in VS Code a
  dead click. The handler opens http(s) links the way web-links does and puts the target in the
  terminal's tooltip on hover, because the text of an OSC 8 link need not be its URL.
- **Tests.** `terminal-find-links.spec.js` (static, `playwright.terminal-input.config.js`) covers
  all of it in the real xterm.js.

**Terminal themes and cursor.** Terminal settings > Theme and Cursor. The look is in
DESIGN_SYSTEM.md, "Desktop terminal themes and cursor".

- **Where.** `assets/xterm/terminal-themes.js` is the catalogue, a classic script the session
  replayer reads too. `terminal-appearance.js` holds the saved choices, what they mean and the cursor
  rules; `terminal-appearance-picker.js` draws the controls; `terminal-settings.js` saves a choice and
  puts it on every tab; `terminal-colors.js` has the color arithmetic.
- **A choice only repaints.** It writes four xterm.js options (`theme`, `minimumContrastRatio`,
  `cursorStyle`, `cursorWidth`), none of which changes the grid. Never fit, resize, reset, write to or
  focus a terminal from here, and send nothing to the PTY. With nothing saved, nothing is written.
  A new shape writes only the shape: writing the theme also puts back every ANSI color the program
  has changed for itself (OSC 4), so only a new theme or cursor color may do that.
- **The program owns the cursor.** xterm.js 6 keeps a program's shape request (DECSCUSR) apart from
  `cursorStyle` and lets it win in every renderer (Canvas through the patch above); Codex resets its
  request every frame, so it follows the saved shape. `cursorBlink` stays false.
- **Codex suppression** keeps the 90 ms timer. On Canvas, hide only the cursor layer, including
  in captures. Writing the theme during a split synchronized update clears the text layer
  before xterm can repaint it. WebGL and DOM still swap the theme's two cursor colors.
  Keep the chosen color inside the theme. On Canvas, `setTheme` defers an explicit theme or
  cursor color change until xterm finishes the update or its render timeout fires. A later
  choice replaces the pending one. Disposal cancels both listeners.
- **Selection (VIBE-438).** The catalogue specifies the visible highlight. `resolveTerminalTheme`
  supplies the matching translucent color for xterm. When replacing `addon-canvas.js`, keep
  the selection on the text layer. Omit the separate tint layer and redraw the old and new
  selection rows. Use `CellColorResolver` for both the selected cell background and the glyph,
  including inverse video and decorations. `TextureAtlas.ensureSelectedContrast` adjusts only
  selected ink, targeting 4:1 so painted text clears 3.5:1. Leave drawing glyphs alone.
  `terminal-canvas-sync.spec.js` checks synchronized changes and pixels across every theme.
- **Light themes** raise the minimum contrast from 3 to 4.5, because a CLI in its dark mode writes
  pale text. The replayer does the same.
- **When replacing `assets/xterm/xterm.min.js`** reapply the VIBE-438 fixes. In
  `DomRenderer._setCellUnderline` and the DECRQSS ` q` branch of
  `InputHandler.requestStatusString`, prefer DEC private cursor style and blink, falling back
  to the saved options only when unset. Clear `isCursorHidden` in `fullReset` (RIS) and
  preserve it in `softReset` (DECSTR) to match the server's reconnect snapshot.
  Keep `DomRenderer.renderRows` from painting during synchronized output. Focus, blur
  and selection can call it directly even when the render service is holding the frame.
  In `DomRendererRowFactory.createRow` use the theme
  background for an inverted default foreground. Only join cells with the same contrast
  treatment so a box glyph cannot exempt adjacent words. Check `terminal-dom.spec.js`,
  `xterm-cursor-report.test.mjs` and `session-viewer.spec.js`.
- **Adding a theme.** Add an entry with every color as `#rrggbb`, next to the theme it looks most
  like, and run `terminal-themes.test.mjs`. Never rename or remove a key: whoever saved it would
  fall back to Default.
- **A closed panel is `inert`.** Closing only slides it out of sight, and an arrow key on a theme
  radio in there would change the theme unseen.
- **Limits.** Choices are in `localStorage`, like the font size, so a second project's window (another
  port) has its own. Below 992px the gear is hidden, and these settings with it. Script and setup
  windows and the hosted viewer do not use them.
- **Tests.** `terminal-themes.test.mjs` measures the catalogue, `terminal-appearance.test.mjs` holds
  the rules, and `terminal-theming.spec.js` (static, `playwright.terminal-input.config.js`) checks the
  drawn pixels in the real xterm.js under WebGL, Canvas and DOM.

Dashboard inline scripts use `{{VIBERAILS_CSP_NONCE}}`, replaced per response by the backend
and by the VS Code HTML builder. Keep `window.__viberails_NONCE__` available to script loaders
and Atlas. Other static HTML uses external scripts.
The bootstrap HTML also needs the response nonce so it can save the tab token and redirect.
VS Code command/visibility handlers use `isParentMessage`: normally `window.parent`, with
the actual frame hierarchy checked when VS Code replaces parent/top with the webview itself.

## Shared design system (VIBE-252)

`style.css` owns the shared tokens and Bootstrap component appearance from the root
`DESIGN_SYSTEM.md`. Use Manrope for controls and body text, Sora for headings and
JetBrains Mono for technical values. Buttons, fields and labels use the common rules;
page styles own layout. Avoid adding later overrides that restore monospace uppercase
labels, bright Bootstrap alert fills, blue primary actions or faint focus glows.
The Board's scoped controls and type badges live in `index.html`. Replay mirrors the
base color tokens in its isolated document; terminal output and syntax themes stay independent.
The optional VS Code theme adapter still supplies host colors and fonts. Notifications use the
shared app palette without a separate appearance preference. Shared controls have 44px targets on touch/narrow screens.

Validate with `playwright.page-headers.config.js` (includes `design-system.spec.js`) and
the relevant feature harnesses; these use static frontend files and intercepted APIs.
The shared heading band places Quality's title, scan status and actions above the map.

## Seasonal logo (VB-GLCQD-486)

`js/modules/seasonal-logo.js` swaps the `src` of every `img[data-brand-logo]` (the nav brand
button and the Git Guard focus bar) for the holiday file in `assets/img/seasonal/`, by the
browser's local date, and picks again after local midnight and when the page becomes visible.
`app.js` installs it before the app starts. Dates and rules are in `assets/img/LOGOS.md`; a new
year's New Year's logo needs its year in `NEW_YEAR_LOGO_YEARS`. Give a new full-colour mascot in
`index.html` or a template `data-brand-logo` and it switches too. Board avatars and fallbacks
(`board-brand.js`, the system author in `board-controller.js`) keep the normal logo: they are
icon-sized, and Board changes start in VibeRails-Front. Tests: `Tests/wwwroot/js/seasonal-logo.test.mjs`.

## Page headings (VIBE-70)

Rules, Quality, Vibe AI and Settings use `vb-page-header`, `vb-page-heading` and
one `h1.vb-page-title` in their view templates. `style.css` owns the shared title typography,
left alignment, surface band, shared top inset, spacing and narrow-screen stacking. Optional supporting text uses
`vb-page-description`; grouped controls use `vb-page-actions`. Grid workspaces supply their
own gap after the header. Keep page-specific status/action styles, but do not restore local
title rules, uppercase utilities, inline letter spacing or gradient page titles. Quality's
header is the Quality bar (`.code-quality-bar`) above the map, retaining the shared classes
and hooks. Its scan guide opens beneath the header and its options menu opens downward.

**Terminology:** "Web UI Chat" refers to the xterm.js-based terminal, NOT a separate chat UI.

## UI visibility (VIBE-173)

`ui-visibility.js` combines `document.hidden` with VS Code's `hostVisibility` bridge message.
Use `app.isUiHidden()` and disposable `app.onUiVisible` subscriptions for Board, Jobs,
card-check, lane and script-workbench polling. The latter fires on visibility return and
visible-window focus; repeated host states do not trigger another refresh. Ordinary browsers
use document visibility alone. Keep terminal transport and lifecycle independent of this helper.
Use microtasks, not short-delay `setTimeout` batching, for webview activity events.

## Architecture

| File | Purpose |
|------|---------|
| [app.js](app.js) | Central controller, routing, API layer |
| [js/modules/internal-tools-modal.js](js/modules/internal-tools-modal.js) | Triple-click the brand icon to open Internal tools: About/version, retained upload attempts, and filterable application/Demon logs and feature journal; lazy loaded with bounded pages and no polling |
| [js/modules/settings-controller.js](js/modules/settings-controller.js) | App settings (`loadSettings`: General / LLMs / Context / Setup / AI board manager) and Account settings (`loadAccountSettings`: Account / Keys), each with section tabs (panels stay in the DOM so dirty tracking and the save bar keep reading hidden-tab controls; `_initSettingsTabs` owns click + arrow-key switching). Account settings saves only the API key: it repeats `remoteAccess` and `useVsCodeTheme`, which the settings route always writes, and omits every other field. The Context tab mounts `context-controller.js` the first time it opens; one navigation guard covers settings and context drafts. Git Guard trailer cleanup and completed-session sharing are always on (no switches). The one-shot Export Data button and its progress modal are gone; smaller complete backups stay. |
| [js/modules/remote-account-link.js](js/modules/remote-account-link.js) | Navigation account modal: user code, external browser link, countdown, polling and cancellation over the protected local `settings/remote-link` API. |
| [js/modules/account-nav.js](js/modules/account-nav.js) | Signed-in account chip and popover in the top bar: email, key ending, Account settings, viberails.ai account page, Switch account; the managed-organization placeholder. |
| [js/modules/pro-upgrade.js](js/modules/pro-upgrade.js) | The one sign-in / upgrade prompt for the hosted Pro features, the entitlement read behind `app.entitlements`, `requirePro`, `showProRequired` and the Pro badge (see "Vibe Rails Pro features" below). |
| [js/modules/project-picker.js](js/modules/project-picker.js) | What the bar above the app says about the launch folder (`folderNotice`) and the **Open a project** dialog: recent projects, Browse, and the hand-off to the dashboard it starts (see "Open a project" below). |
| [js/modules/settings-keys.js](js/modules/settings-keys.js) | Lazy Keys panel in Account settings: create password-protected RSA-4096 keys, sync public keys to the saved API-key account, download public/encrypted private PEMs, and sign a message/file into public-verification JSON. Independent of the settings save bar. |
| [js/modules/terminal-multitab.js](js/modules/terminal-multitab.js) | Reusable xterm.js terminal manager with per-tab lifecycle and environment picker |
| [js/modules/llm-picker-controller.js](js/modules/llm-picker-controller.js) | Shared launch-picker catalog, Tom Select lifecycle, customization modal, and live preference refresh |
| [js/modules/terminal-token-compression.js](js/modules/terminal-token-compression.js) | Persistent token-savings meter and per-tab pause-badge display (the per-tab on/off toggle was removed 2026-07-19; the saver is now per-LLM in Settings) |
| [js/modules/environment-controller.js](js/modules/environment-controller.js) | The saved CLI setup form — an **Agent** (with a starting message) or a **Quick Launch** (without one) — plus launch into a terminal tab or a separate window, and delete |
| [js/modules/launch-kind.js](js/modules/launch-kind.js) | The one display rule (2026-10-11): a setup with a non-blank `customPrompt` is an Agent, otherwise a Quick Launch; a Job with a Worker action is an Agent's job, otherwise an Automation (`classifyCatalog`) |
| [js/modules/dashboard-controller.js](js/modules/dashboard-controller.js) | Independent Rules (dashboard/agents) and full-width Quality (code-quality) pages; no embedded terminal |
| [js/modules/code-analyzer-dashboard.js](js/modules/code-analyzer-dashboard.js) | MintLint report model helpers (plus the unmounted legacy workspace renderer) |
| [js/modules/code-report/viewer.js](js/modules/code-report/viewer.js) | Code Atlas / Quality Lab report in the dedicated Quality workspace: repository graph, Monaco file-details modal with findings/fix actions, and explicit teardown; see [integration contract](js/modules/code-report/README.md) |
| [js/modules/project-health-fix-launcher.js](js/modules/project-health-fix-launcher.js) | Inline shared agent/environment pickers beside Rules and Quality Fix actions; synchronizes and remembers the target for direct launch |
| [js/modules/jobs-controller.js](js/modules/jobs-controller.js) | Agents and Automations pages (one controller, `mode`): cards, the editor (an Agent step plus scripts/checks, or scripts/checks only), per-action run details, recipes, and "Run now" (queues a native-terminal run; `launchFromNav` for the nav launcher); owns the shared `PythonScriptsController` |
| [js/modules/python-scripts-controller.js](js/modules/python-scripts-controller.js) | The script library's rows in the Automations list (pwsh, bash and python; `listParts()` for the page) + shared lifecycle and signing flows |
| [js/modules/script-runtimes.js](js/modules/script-runtimes.js) | The `.ps1`/`.sh`/`.py` → pwsh/bash/python table (labels, icons, Monaco language, starter templates, name rule) every script surface reads |
| [js/modules/python-script-workbench.js](js/modules/python-script-workbench.js) | `python-script` view: Monaco editor beside the script's agent pane (see "Python script workbench" below) |
| [js/modules/script-agent-pane.js](js/modules/script-agent-pane.js) | The workbench's agent pane: one xterm (`TerminalTab`) for one script's agent in an owned backend tab, never listed on the Terminals page (VIBE-159) |
| [js/modules/python-run-window.js](js/modules/python-run-window.js) | The little run window: argument rows + stdin in, exit code / output / return value out, no terminal (see "Python script run window" below) |
| [js/modules/launch-menu.js](js/modules/launch-menu.js) | Nav Play flyout (saved launches and signed scripts) with the shared show/hide dialog in `quick-action-preferences.js` over `/api/v1/quick-actions/preferences`; `openCustomizationFromHost()` serves the VS Code Launch view, and saved switches call `__viberails_launcherChanged__` |
| [js/modules/vscode-launcher-bridge.js](js/modules/vscode-launcher-bridge.js) | VS Code Activity Bar launcher view → dashboard commands (`runScript`, `openLauncherCustomize`, `manageAutomations`, `automationQueued`), each routed to the exact call the nav flyout makes; installed before the script-import bridge posts the ready signal that releases queued host messages. Also relays `PythonScriptsController.onStateChange` to `__viberails_launcherChanged__` when a script's id, display name, file name or approval changed (signed, revoked, renamed, edited, imported, deleted), so the view re-sorts; an identical refresh stays quiet |
| [js/modules/review-inbox-controller.js](js/modules/review-inbox-controller.js) | `review-inbox` view ("Reviews requested of you", VB-50 slice D; reached from Review requests in the account menu): the hosted review requests addressed to the account as the root last fetched them, Check now, an inline Reject comment, and Approve, which only opens the signing popup. Re-reads the local cache once a minute while visible (every 5 s while a popup is open). Nothing on the page signs. See [Review requests](../Services/ReviewRequests/README.md) |
| [js/modules/review-inbox-view.js](js/modules/review-inbox-view.js) | Inbox wording (statuses, popup outcomes, the checked/next-check line), `canAct`, and escape-first rows that link only a vetted `https://viberails.ai/Reviews/requests/rvw_…` page; node-tested in `review-inbox-view.test.mjs` |
| [js/modules/board-card-request-review.js](js/modules/board-card-request-review.js) | The saved card editor's **Request review** section (VB-50 slice E, the `board-card-sharing.js` pattern): the staged preview (`/api/v1/review-requests/staged`: files with `+/−`, omissions, tree, matched Signed Approval rules prefilling reviewers), the Sessions-rail picker, Create, and the project's requests with status, trailer Copy, Send… (the disclosure in `confirmDialog` first), Cancel and Delete. Also the header badge (`reviewStatusBadge`) and the Commits-rail badge (`commitApprovalBadge`, from `/commit-approvals`). Refreshes on `review_request_updated`. Node-tested in `board-card-request-review.test.mjs`; Playwright case in `board-ux.spec.js` |
| [js/modules/board-controller.js](js/modules/board-controller.js) | `board` view: the lane board — drag cards between lanes, drag lanes to reorder, filter, and the card editor with comments |
| [js/modules/board-api.js](js/modules/board-api.js) | Board data layer: a thin client over `/api/v1/board/*` (every call rides `app.apiCall`, so cookie + tab header apply). `BoardApi.attach(app)` once from the controller |
| [js/modules/board-card-links.js](js/modules/board-card-links.js) | Linked cards rail: project-wide key/title search, immediate link/unlink, and navigation through the card editor's unsaved-edit guard |
| [js/modules/board-text.js](js/modules/board-text.js) | Renders a comment/description body. **Escape-first**: the input is escaped before any transform, so no sanitizer is needed and none is present |
| [js/modules/board-file-refs.js](js/modules/board-file-refs.js) | The composer's `@` typeahead over `GET /api/v1/board/files`: inserts `@path` / `@"path"` text, "Browse for a file…" fallback through the shared file explorer; pure helpers are node-tested |
| [js/modules/board-card-context.js](js/modules/board-card-context.js) | The card editor's **Agent context** block (VB-63), inside the saved card's collapsed **Advanced** section: fetches `GET /api/v1/board/cards/{id}/context` when Advanced is opened and after rail changes while it stays open, and shows ≈tokens for the launch prompt, `get_board_card` and `list_board_columns`, a by-content breakdown, what is available but not sent, and the last recorded launch; a failed measurement reports inline only; node-tested |
| [js/modules/board-ghost.js](js/modules/board-ghost.js) | The post-processing ghost (VIBE-185): `ghostSummary` (fixed text per `ghostReason`, never the raw value), the tile's key-row runner, the saved card's **Advanced** "Ghost" checkbox and `readGhostField` (`clearGhost` only while that box is shown); node-tested in `board-ghost.test.mjs` |
| [js/modules/board-card-label.js](js/modules/board-card-label.js) | The one card-naming rule: `cardDisplayId` (display ID, else key), `cardLabel` (`ID · Title`), `shortCardKey` and `cardSearchText`. Board, linked cards and chat history import it rather than composing labels themselves |
| [js/modules/diff-modal.js](js/modules/diff-modal.js) | Shared Monaco diff viewer as a nested modal layer. Used by Board commits |

## Vibe AI navigation

The Vibe AI UI is hidden: there is no navigation link, registered view loader or startup/
duplicate-tab destination. Its controller and template are retained for future use. There is
no visibility setting. The retired `ShowVibeAiUi` key stays in `settings.json` for older versions
that still read it: the settings route ignores a requested value, preserves the stored one,
and always reports `showVibeAiUi: true`. The frontend neither sends nor reads it.

## Retired HTTP relay setting

General Settings no longer exposes **Route through viberails.ai**. The frontend does not
read, send or track `routeThroughVibeRailsAi`. Keep its stored value and backend compatibility
contract intact; the relay only serves the explicit proof/test endpoints.

## Navigation account sign-in

The top navigation offers **Sign in / Sign up** only when no API key is saved (VIBE-243): one
accent pill (`app-subnav-account-prompt`), never a popup, toast or repeated reminder. Sign-up
uses the same device link, because the viberails.ai sign-in page also creates accounts; the
modal's `data-remote-link-signup` line says so until an account is saved. Do not add a second
external sign-up URL: the VS Code bridge allowlist accepts only `/link`, review pages and the
Billing page. General Settings
always has an **Account** card: **Sign in** when signed out, or **Logged in {email}** and
**Switch account** when linked. Manual/older keys without an approved email say **API key
configured**. Both entry points open the shared modal from `remote-account-template`.

Signed in, the top bar shows the account instead (VB-0U0SI-331): `account-nav.js` renders a chip
beside Exit (avatar initial and email; **API key** for a key without an approved email) and a
popover of ordinary buttons, not ARIA menu items. It shows the masked key ending, **Account
settings** (switches to the General tab in place when Settings is already open, so drafts
survive), **Manage account on viberails.ai** (`https://viberails.ai/Account`) and **Switch
account**, which opens the same modal. Escape and an outside click close it; Escape returns focus
to the chip. Signed-in controls never use `data-account-nav` or `data-action="remote-account"`,
which tests count for the signed-out prompt. Below 1500px the chip caps the email and shows only
the organization icon; at 1040px and below only the avatar. There is no footer status: `.app-footer` is
hidden on every view.

**Managed-account placeholder.** Nothing supplies an organization yet. When settings carry a
non-blank `remoteAccountOrganization` for an account with an approved email, the chip adds a
building icon, the popover shows **Managed** and an organization block, and **Switch account** is
disabled in the popover and the Settings Account card, which reads **Logged in {email}, managed by
{organization}**. Every place that sets `remoteAccountEmail` also sets the organization (null when
the source has none), so a stale organization cannot outlive its account. A backend that supplies
it must save it with the email's key fingerprint and return it response-only, like the email.
Settings retains the manual API-key field. `app.js` owns modal creation, panel disposal and
navigation state; Settings does not mount a second polling panel. Email is rendered as text.
The approved email is saved with a full-key fingerprint and returned as response-only
`remoteAccountEmail` in settings. It survives restarts; replacing/clearing the key invalidates it.
An account event refreshes authoritative settings even when the modal is closed.
Start, status and cancel use `POST`, `GET` and `DELETE /api/v1/settings/remote-link` through
`app.apiCall`; only the backend sees the device secret and API key. The UI displays the user
code and opens `https://viberails.ai/link#code=ABCD-EFGH` from a separate **Open sign-in page**
click, so browser popup blockers do not swallow an asynchronous launch. Feature-detect
`window.__viberails_openExternal__` for VS Code; an anchor remains the browser/older-host fallback.
Only the strict public eight-character user code may enter that fragment. The website clears
it before login, retains it in same-tab session storage for at most ten minutes, and submits
the authenticated `/link` form with its antiforgery token. Approval remains a separate click.
Never put a device secret, key, callback URL or arbitrary query in the link. The backend's
verification URI must still equal the fixed, fragment-free `/link` page.

Account sign-in currently supports the production `https://viberails.ai` origin in both the
dashboard and VS Code bridge. The backend reads `VibeRails:FrontendUrl` (the same nested key
used by application initialization); alternate HTTPS/loopback origins are supported by transport
fixtures, but their verification pages are not allowed by this UI. Never silently substitute
the production origin for a configured override or broaden the external-link allowlist as a fix.

Requests never overlap within a panel. Generations and abort signals discard superseded results;
Cancel supersedes an unfinished start or poll. Closing the modal stops polling without cancelling
the shared backend attempt, so another tab or a later visit can resume it. Pagehide suspends and
pageshow refreshes. The server decides expiry even when the displayed countdown has reached zero.
An approved link awaiting a local save has no expiry and keeps polling without displaying the code.
`remote-account-linked` triggers an authoritative status read; delayed events cannot restore an
account superseded by a manual key save. Settings saves also refresh account status. When save
and linking overlap, re-read the saved key rather than assuming event arrival order wins.
Link completion refreshes only the masked key and its dirty-tracking baseline. It must
preserve unrelated Settings drafts and must not call `_markSettingsClean` on the whole form.

Another VibeRails window can sign in, switch accounts or remove the key. The root then sends
`account_settings_changed` (no payload), and `app.refreshSavedAccount` reads `/api/v1/settings`
again; opening the account dialog does the same read. The same event reads the account's plan
again (`refreshEntitlements`), as `remote-account-linked` and `account_key_changed` do. Only a changed mask or email redraws the
open dialog. A key removed elsewhere clears the Settings box and its baseline through
`_applyRemovedApiKey`, unless the user is typing a replacement. Never show sign-in or an account
from this page's own copy of the settings when the saved file may be newer.

## Settings signing keys

Keys (Account settings) initializes and fetches only when selected. Its create, backup, and sign
forms are separate from `account-settings-form` and excluded from settings dirty tracking. Reopening
Keys refreshes the
saved API-key status. Public keys sync on creation when that credential exists; existing keys have
an explicit Sync public key action, which asks for the key password so the backend can prove
possession with a registration challenge. The account link opens `https://viberails.ai/Keys` for stored
public keys and validation history. The panel explains that successful public verification reveals
the signer's account email.

PIN/password validation counts Unicode code points (4–128, nonblank); confirmation must match
exactly. Never normalize or trim the password, save it in browser storage, or retain it in panel
state. Password fields clear after every attempted operation, on section changes, on pagehide,
and on unload. Unload aborts pending requests and prevents late results from triggering downloads.
Only encrypted private PEM backup bytes may leave the backend. Public metadata is escaped before
rendering. Signing preserves exact UTF-8 message bytes or file bytes, bounded to 64 KiB before
base64 encoding. The resulting JSON is for
`POST https://viberails.ai/public/api/v1/signatures/verify`, using RSA-PSS-SHA256.

## Vibe Rails Pro features (VIBE-169)

Remote Boards, remote terminals, session sharing and card sharing are hosted Pro features.
Everything local stays free, with sign-in, device linking, API keys and code signing. The hosted
server decides; the UI only avoids starting an action it already knows will be refused.

`app.entitlements` holds the local backend's answer from `GET /api/v1/account/entitlements`:
`{ state, enforced, features, billingUrl, checkedUtc }`, with `state` one of `signed_out`, `free`,
`pro`, `inactive` or `unknown`. `normalizeEntitlements` in `pro-upgrade.js` reads anything else
(a failed request, an older backend, the `{}` a test harness answers) as `unknown`, which
reports every feature available: unknown never locks anything. `app.refreshEntitlements({ force })`
reads at startup without being awaited, on `remote-account-linked` and `account_key_changed`
(the backend keeps one answer per account key, so a new key needs only a new read), and when the
window returns and the copy is a minute old. `force` (`POST …/refresh`) makes the backend ask the
hosted server again; only **Check again** uses it. A failed read returns to `unknown`, and
generations drop a superseded read.

`pro-upgrade.js` is the one module for the prompt (DESIGN_SYSTEM.md, Desktop Pro upgrade prompt):

- `requirePro(app, feature)` returns true when the feature may run; otherwise it opens the prompt
  and returns false. Call it at the activation, before any request.
- `showProRequired(app, feature, denial)` opens the same prompt when a response body or a thrown
  `app.apiCall` error is the server's `pro_required` denial (`code`, or `status` on the session
  share route), and returns whether it was one. `app.apiCall` copies `code`, `feature`, `payer`
  and `status` from a JSON error body onto the thrown `Error`. `payer: 'board_owner'` selects the
  informational state: an invited member is never asked to upgrade.
- `proBadge(app, feature)` renders the badge in generated markup; static markup uses
  `<span class="badge pro-badge" data-pro-badge="…" hidden>Pro</span>`. `app.updateProBadges()`
  runs after each view loads and after every entitlement read.

The prompt is an `app.showModal` dialog, so it replaces any open dialog. Inside an editor, check
for unsaved work first: card sharing keeps its "save first" rule ahead of `requirePro`. It opens
only from a user action. Board sync status shows `pausedCode` / `pausedPayer` inline with an
**Upgrade** button and never opens it from a read. Turning a feature off, listing and revoking
links, and removing collaborators are never intercepted.

Billing opens from an anchor, or through `window.__viberails_openExternal__` in VS Code, whose
allowlist accepts `https://viberails.ai/Billing` with an optional `?feature=` of lowercase words
joined by hyphens. Build the link with `billingUrl()`: it carries the feature name and never a
board, session, sharing link or key. **Check again** is the only thing that unlocks a feature in
place; nothing in a URL or a return visit counts as proof of payment.

Call sites: Board sync on and Sync now (`board-settings.js`), inviting a collaborator
(`board-sharing.js`), creating a session link
(`terminal-session-share.js`), creating or refreshing a card link (`board-card-sharing.js`) and
switching Remote Access on (`SettingsController._guardRemoteAccess`). Tests:
`pro-upgrade.test.mjs`, plus cases in `app-account`, `board-settings`, `board-card-sharing` and
`settings-controller`.

The Remote boards dialog (`board-remote.js`) is not gated on opening: its list and Delete stay
free so a downgraded owner can clean up and an invited member can find a paying owner's Board.
A paid action inside it that the hosted server refuses opens the prompt through `showProRequired`.

## Board

**Epic cards (VIBE-443).** An epic is a card whose description holds a `## Cards in this epic` list;
the rules, and what the server does with it, are in the
[Board guide](../Services/Board/AGENTS.md#epic-cards-vibe-443). `board-epics.js` reads that
text and works out who waits for whom. It never writes it: a new epic is created with `epicCards` and the
server writes the list. The reader mirrors `BoardEpics.cs`: change both, and the shared cases in
`Tests/Fixtures/board-epic-lists.json`, together. The first page of the Board carries `epics`, every epic
with its cards whatever the filters are; tile excerpts never contain the list. `indexEpics`
(`board-epic-tile.js`) lays the loaded cards over it, because their agents are polled, and
`refreshEpics` repaints only epic rows when an agent starts or stops. `board-epics-tab.js` owns
Lanes | Epics; its **Go to agent** (`goToCardAgent`) opens the terminal or the card and never launches; the tab and folded epics are a browser preference (`viberails.board.epics.v1`).

`board-epic-picker.js` owns ticking cards. Only New epic card and Add cards start it, both on the Epics tab. While it is active
a tile, including a search result, is only its tick box. Ticks survive search, filters, hidden lanes and
closing the naming dialog; a board switch or leaving the page ends it. A card that is an epic, or is in
one on this board, can't be ticked. Search also finds other boards' cards; an epic among those is refused
when the new epic is named, with the ticks kept. Starting and ending repaint the search results too.

`board-epic-section.js` is the dialog's list. A saved epic's changes go through `PUT …/cards/{card}/epic`
at once, with the list the dialog last saw as `expected`, so a change made elsewhere is refused instead
of overwritten. Save and Start work wait for a change that is still on its way (`epicListSaved`) and stop
if it was refused, and the list can't change while the dialog saves, starts or merges the card (`isHeld`); a refusal is shown even after the dialog closed. **The description field of every saved card holds only the text around the list and saves as
`epicText`, never `description`**, because a card can become an epic while its dialog is open: use
`readDescription(editor)` and `descriptionText(card.description)`, or a save would drop or restore
somebody's list change. More actions > **Make this an epic card** mounts the same
section on an ordinary card.

The Board has no general select mode. Deleting several cards at once (VIBE-283) was removed with it
(owner decision, VIBE-443); a card is deleted from its dialog, with `cardDeletionConfirmation`.
Coverage: `board-epics.test.mjs`, `UITests/tests/board-epics.spec.js`, `BoardEpicsTests.cs` and
`BoardEpicCardsTests.cs`.

Retained shared-board copies are read-only. The board disables dragging, creation and work
launches; its card viewer disables editing while preserving history/session/attachment reads.
The foreign-project card response also carries `shared` so its editor enforces the same rule.
Backend guards remain authoritative for every write and launch.
**AI board manager (VIBE-52 follow-up, VIBE-204).** Settings > **AI board manager**
(`settings-ai-board-manager.js`) is an immediate-save, default-off switch. While it
is off the manager status says `enabled: false`: the header chip is hidden, Board settings has no
**Manager** tab (`boardSettingsNavigation({ manager })`), the card editor offers no **Use the board
manager**, and board-managed tiles behave like any Agent card without a manager; a saved card
whose workflow and manager are unchanged still saves ordinary edits (`validateCardTitle` checks only
a new Agent card or a changed assignment), and Start work reports the server's reason. `board-manager.js`
renders the chip (`[data-board-ai-manager]`; its own `.board-ai-manager-*` classes, because
`.board-manager-chip` is the card foot's per-card manager label): Set up board manager when none is
saved, Start manager when it is stopped, and while it runs Go to manager, Stop (behind
`confirmDialog`) and a summary of managed cards, busy workers and cards that need the user. The
chip's `poll()` rides the board's ten-second poll, but while the chip is hidden it asks for the
status at most once a minute (`BOARD_MANAGER_HIDDEN_POLL_MS`); a board switch, a launch and a
manager save call `refresh()` and ask at once. Below
860px it takes its own header row. While another VibeRails window runs the board's manager
(`elsewhere`, VIBE-262) it reads Running in another window, with no buttons. While the manager
runs here the chip repeats its tab's status word (Thinking, Ready, Waiting for user input, through
`TabStatusController.statusText()`; Connected and Disconnected read as Running). The Board page has
no mounted manager tab, so the chip runs a headless `TabStatusController` on the app-wide session
events for that session (`session_input`, `session_waiting_for_user`, `session_busy`,
`session_idle`, `session_completed`). A manager the chip started begins at Thinking, as its tab
does; one already running when the page loaded shows Running until its first event. The word is
display only: never use it to decide that an agent is done. "N need you" is a button opening the
flagged Agent cards (the Menu panel standard; Escape, an outside click or focus leaving closes it,
and a poll waits while it is open); picking one opens its card editor. The panel is right-aligned
to its button and flips to stay 8px inside the window; below 640px the button shows only its flag
and count, keeping "N need you" as its accessible name. `mountBoardManagerChip` refreshes with the controller's
ten-second poll and on every board switch, drops a reply for a board that is no longer current,
and hides itself when the route is unavailable; `onStatus` feeds `state.boardManager` and
`state.aiBoardManager` and repaints the lanes when the manager's availability or live tab changes.
A board-managed tile names **Board manager · <agent>** in its foot, its Start work starts or joins
the board manager (no selection override), and it reads Go to manager while the manager runs, with
a fallback to the manager's tab when the card is not linked yet. The Manager tab in
`board-settings.js` is a `mountSettings` section with the shared LLM picker, base launch options,
Workers at a time and Manager instructions; `mountSettings` has `afterRender`, `clear` and
`reloadAfterSave` for it. `UITests/tests/board-manager.spec.js` covers the off state, the chip,
Stop, the Manager tab and the Settings switch.

`board-code-links.js` renders the saved card's **GitHub links** rail. Add/remove saves immediately
through authenticated Board routes without replacing card or comment drafts. The input accepts
GitHub PR/commit URLs; canonical links are separate from the saved local commit/diff rail.

Desktop MCP work leaves a monitor icon on the tile for the card’s lifetime. Its tooltip and
accessible name use `desktopAppName` and say whether the app is working or worked on the card.
When there is no saved assignee, the chip shows the app’s display name, with the CLI’s logo when
a word in the name is one the server matches in MCP handshakes (`Codex`, `Claude Desktop`,
`ChatGPT`) and initials otherwise (`desktopAppInfo`). The assignment menu
and launch actions continue to use the saved CLI or environment selection. Refresh the name
and `hasActiveDesktopAgent` through the activity poll. Only current desktop-only activity
gets the purple marching border. A live terminal keeps its cyan border and green dot alongside
the monitor icon. Respect reduced motion.

**Local search (VIBE-6).** Typing in Board search switches from lanes to ranked results across
every local board, including other projects; clearing it restores lanes and their filters.
`board-search.js` owns debouncing, cancellation, escaped snippets and ownership labels.
Type, assignee, priority, origin and ghost filters stay enabled during global search and apply before
the result limit. Search includes full descriptions, visible comments/notes and saved handoffs;
assignee choices also include agents on search results. Search renders the same lane card summary
in a responsive grid, with an accent-colored board name above the title, literal highlights and
a two-line match preview. Cards from another project use the local editor below and have no
project-scoped launch or assignment actions. Current-board results join the normal activity poll.
Each tile rises into view once during the search. Keyboard focus and reduced motion skip the
entrance. Header counts reflect the active search. The linked-card picker uses the same local scope,
while the merge target and `!`/`#` card reference pickers request `currentProjectOnly=true` before
the server's search limit; already-linked local cards stay eligible. `@` is file-only.
Search and links visibly label the
owning board and warn on another project. Current-project cards use the normal editor. Foreign
cards use `board-local-card.js` through explicit authenticated `local-cards` routes, with ownership
resolved on the server: fields, lane, comments and links can be edited without changing the open
repository. It never sends a project path or invokes that repository's launch/file/session APIs.
Both editors preserve drafts during discussion/link activity and send only edited card fields.
Both expose **Priority** with Low, Medium, High and Critical choices, preserve a saved priority,
and use Medium when no priority is supplied. New cards default to Medium.

The saved card's Display ID and permanent ID are in the dialog header (VIBE-409). The sidebar
begins with the agent-maker/session block, shown only for an agent-made card.
A compact outline **Recheck code** button with a refresh icon appears on its own line only while
the card has a ghost; refreshing the annotation also updates its visibility. With neither, that
block takes no room. Recheck calls only that card's authenticated POST `/ghost/recheck`, then refreshes its
annotation without saving form drafts; stale/unavailable results remain explicit. Link changes
refresh the same annotation. Advanced retains manual Ghost dismissal. Neither opening the editor
nor ordinary UI polling runs a landing check. The ghost filter uses `ghost=true|false` across
server paging/counts and indexed search; no filter is applied only to loaded tiles.

Read the cross-layer [Board contributor guide](../Services/Board/AGENTS.md) and
[architecture/review](../Services/Board/ARCHITECTURE.md) for API/storage contracts and open
concurrency findings. Card saves intentionally accept the last write;
filtered drag positions need full-lane semantics, and the current 12-file UI limit disagrees
with the server's 40-current-attachment contract.

The `board` nav destination (`board-template` in index.html, `BoardController`) is a lane board
for the current project. It rides the `.vb-rules-workspace-active` flowing shell, so the lanes
fill the viewport height and the board scrolls sideways while the page itself does not. Lanes are
`flex: 1 1 0` with a 252px floor: they share the width evenly and only start scrolling once they
cannot all fit. The lane group's `min-width: min-content` keeps its trailing Add lane button
after all lanes, including on empty boards with more lanes than fit in the viewport.

Each lane header offers **Hide lane**, collapsing it to a 52px strip with its name, card count
and **Show lane** button. Collapsed lane IDs are a browser-only preference in localStorage
`viberails.board.collapsedLanes.v1`; cards, lane order and Automations are unchanged. Refreshes
retain the collapsed state and in-view lane scroll positions. Hidden lists cannot receive dragged
cards or trigger infinite scrolling; expanding restores the ordinary lane controls and keyboard focus.

The lane editor keeps its preset colour swatches and offers a native **Custom colour** picker
for any RGB colour, with the selected hex value beside it. Both controls stay in sync when
creating or editing a lane, and reopening a lane retains its saved custom colour.

Completed lanes (names containing Done, Complete or Ship) initially fetch 30 cards through
`GET /api/v1/board/cards?pageSize=30`. Scroll near the lane bottom to load another batch, or use
Load more. Other lanes load normally. The server applies filters to the entire board and returns
full lane counts, statistics and assignee/tag choices even for unloaded cards. Refresh/filter
changes reset paging. Each continuation sends the lane's opaque ordering token; activity that
changes the filtered order marks the offset stale and triggers a full refresh before paging resumes,
so a promoted unloaded card cannot be skipped. Aborted or stale pages cannot repaint another board,
and append still deduplicates card IDs. Drag ordering is disabled while filters are active.
Board-only viewport sizing and non-shrinking cards keep scrolling inside each lane.

Flagged cards always lead each lane, including before server pagination. New cards and ordinary
card activity rise to the top of their flag group. Explicit drag positions remain authoritative
within that group. This ordering is persisted, including comments, notes, session links/renames,
attachments and commit links, rather than being a browser-only sort.

The compact **Vibe Board** header groups the title, searchable Tom Select **board picker**, `+` for a new
board (default lanes; opens at once), and a settings cog for rename/delete. New card sits on the right alongside board statistics (card count, flagged count, blocked
count). The flagged count is cards with `flagged=true` in the scope the remaining-points total
used: the active filters, cards paging has not loaded, and open lanes only; completed lanes are
excluded by the server page and the client fallback alike. The ten-second board poll
rewrites it when a card is flagged or unflagged. Stored story points stay on the card and are
not shown. Search and filters share a second
row on the same surface. Lane headers retain their card counts. There are no lane-bottom entry
fields: **New card** opens the editor, whose Lane selector chooses the destination.
The settings modal has General, Jira Cloud, Azure DevOps, Context and History tabs
(VIBE-103, VIBE-165) for local boards. A dedicated tracker board combines the board settings and
its own tracker's controls in **General**, followed by Context and History, with that
tracker's logo beside the board name in the modal header; the other tracker's tab is hidden, so a
Jira board shows no Azure DevOps tab and an Azure DevOps board no Jira tab.
The sync status's `remoteProvider` (`isJiraBoard` for older responses) determines this layout and
logo from the current dedicated connection, never past links or imported-card badges.
`mountBoardSettingsNavigation(...).followProvider(provider)` moves the panels; its `onSelect`
callback names the tracker whose controls are visible, so the matching heading sits in the header. Moving a legacy connection to its dedicated
board refreshes the source settings status while preserving General drafts. Move
existing controls without replacing drafts or interrupting the selected section when status arrives.
Each tab has a thin button border, with a filled active tab. Jira controls (`board-jira.js`) target
the explicit board being edited. The Jira Cloud connection status sits at the right of the modal
header while the Jira controls' tab is selected. Since VIBE-102 it asks for a Jira board link, an API token (with a
"Create a token" link to Atlassian) and the account email, filled in from the saved value, then
the server's git `user.email` suggestion (`GET …/jira?settings=true`), then
`app.appSettings.remoteAccountEmail`. **Connect** saves and then reads the board (name, issue
count, column-to-lane map, story points field); **Pull now** pulls. Narrowing JQL, a story points
field override and per-column lane picks sit under a collapsed Advanced section and are saved by
Connect. There is no site, JQL-filter or Dry run input. A VB-40 JQL connection shows what it pulls
and keeps pulling it until a board link is pasted. Both actions are independent of
Save board. Closing/replacing the modal clears the token and ignores late responses; saving
follows the returned dedicated Jira board ID, and a pull refreshes cards. There are no Jira toolbar actions.
Imported cards derive a Jira logo/key badge from `jiraIssueKey`; the origin filter includes Jira and
Human-made excludes imports. Assignee filter choices deduplicate canonical CLI identities. A new
local board must be saved before its Context levels can be edited.
**New board** has Local, Jira Cloud and Azure DevOps tabs (`newBoardNavigation`, same tab ids and
`mountBoardSettingsNavigation` as settings). The tracker tabs mount the ordinary panels on the open
local board, else the first local one (`trackerSourceBoard`), with `lanesFrom` naming it: Connect's
save sends `newBoard: true`, so the server always copies that board's lanes into a new dedicated
board, and the dialog selects the new board, titles itself with it and stays open. Panels made with
`newBoard` send it until the connection has moved and pull once after a successful Connect;
settings keep Connect and Pull now separate and never send it. From settings, a board nothing else
uses becomes the tracker board itself: Connect returns the same board id, and the settings dialog
reloads its sync status (title logo, connection under General) and the board list (picker logo).
With no local board left, the dialog offers Local only.
On lane cards the Jira badge has its own row, with long issue keys wrapping inside the card.
Board settings hide viberails.ai sync for boards whose sync status names a tracker
(`remoteProvider`, or `isJiraBoard`); the section stays hidden until status loads. Tracker
connection and pull controls remain available.
Saved Jira tokens show a fixed 32-dot placeholder; the input value stays empty until a replacement is typed.
**Unlink Jira** confirms before removing the connection and its saved token; the board, imported
cards and discussion stay. A successful unlink clears the Jira form and logo, restores the separate
Jira tab and local sync controls, and preserves drafts in other settings sections. Failed unlink
requests leave the connected form available for retry.
Azure DevOps (`board-ado.js`, `BoardAdoPanel`, VIBE-165) mirrors those controls: a dev.azure.com
team board, backlog or saved query link and a personal access token, with no email field. Under
the link, `readAdoLink`/`adoLinkHelp` say what the typed link is (team board or backlog, saved
query, an organization page, an old `{org}.visualstudio.com` address, or not dev.azure.com); only
Connect's server parse decides. The "Create a token in {org}" button points at
`https://dev.azure.com/{org}/_usersSettings/tokens` once the organization is known from the typed
link (an https dev.azure.com link with a valid organization name, or a visualstudio.com host, which
is the same organization) or the saved one; until then a hint says to paste the link first. The
scope note asks for **Work Items: Read & write** and **Project and Team: Read**. Narrowing
WIQL (board links only), a points field reference and per-column lane picks sit under Advanced.
**Connect** sends PUT then POST `…/ado/test`, following the `boardId` each returns (the save moves
the connection to its dedicated board) and dropping source-board lane picks when it moves. The
status badge reads Connected, Token saved, Expired or Not connected; the result card shows the
board or query name, team or query type, an approximate work item count (`2000+` when capped),
the column map, the points field and escaped warnings. Errors go to the panel's `role="status"`
report. **Unlink Azure DevOps** asks with `confirmDialog` and keeps the board and cards. The saved
token shows the same 32-dot placeholder and is cleared when the modal closes.
Card badges, the comment checkbox and the "Not sent to …" label follow the tracker:
`board-brand.js` exports `cardTracker(card)` (`remoteProvider`/`remoteIssueKey`/`remoteIssueUrl`,
falling back to the Jira fields of older responses), `boardTracker(board)` and `trackerLabel`.
`remoteBadge` renders "Jira · KEY" or "Azure DevOps · #123" and links only to an https URL without
credentials. The editor's **Post this comment to …** checkbox (`data-board-remote-sync`) and the
local-card editor's `syncToRemote` field send `syncToRemote`; "Not sent to …" follows the card's
own board. Delivery status reads `remoteDeliveries` and the ten-second poll re-renders the
discussion when they change. The origin filter offers Jira and Azure DevOps; Human-made excludes both.
Token entry uses a text input with autocomplete, spellcheck, autocapitalization and autocorrection off.
The header keeps the display ID on the left and the pin at the far right. Work type, workflow mode
and priority wrap together at the lower left, opposite activity and comments, above the assignment footer.
Lane cards have an 11rem minimum height and keep activity and assignment at the bottom; longer content grows the card.
The thumbtack button pins a card's slot during automatic activity promotion. Its narrow save
preserves other fields, focus and the open editor; failures keep the previous pin state. Explicit
dragging still moves pinned cards, and ordinary polling reads the saved marker from card summaries.
**Context** is the App settings Context tab (`context-controller.js`, mounted the first time the
tab opens). The retired `?view=context` URL opens it, and the Board settings link preselects the
board. The tab shows the open repository and lists
existing editable boards without creating one or changing the active Board selection. The editor
mounts App, Project, Board, Card and Card type disclosures in that order; only App starts open.
Project context requires a Git repository. Board and card levels require an editable board.
Each changed unit saves through the same **Save context** action. Card and Card type share one
record. The App disclosure's Nudge switch for built-in CLIs and Agent presets saves through
`PUT /api/v1/settings/context-nudge`. A partial save keeps drafts and advances successful units'
revisions. Changing boards keeps App and Project drafts and confirms discarding board drafts.
App settings' single navigation guard also protects unsaved context when leaving the page, and
switching tabs keeps drafts.
The picker footer's **Manage boards** opens an up/down order editor. **Save order** persists the
complete project-scoped order through `PUT /api/v1/board/boards/order`; the first board opens
on each Board view load, regardless of the last selection. Explicit card navigation still opens
that card's board, and refreshes keep the current selection. `board-picker.js` owns the Tom Select
lifecycle and order dialog; unchanged polling snapshots preserve open searches. The current
board summary's `remoteProvider` (`isJiraBoard` for older responses) selects Jira, Azure DevOps or
VibeRails artwork in both picker options and the selected item; connection changes refresh that
artwork while retaining the open search. `boardBrandLogo(provider)` in `board-brand.js` shares
local image markup with the tracker card badges and settings heading.
`assets/img/jira.svg` is the Jira brand icon from `@atlaskit/logo` 23.3.1, with its source and
adaptation noted in the SVG and license in `jira-LICENSE.txt`. `assets/img/azure-devops.svg` is the
Azure DevOps glyph from simple-icons 9.21.0 (CC0; later releases dropped Microsoft logos) on a
brand-blue tile like the Jira icon; local boards reuse `logo.png`.
The current selection is still recorded in `localStorage` (`viberails.board.selected.v1`) for compatibility,
and every list call carries the board id. Refresh generations discard stale catalog, lane, card, and error
responses; switching boards clears the previous lanes/cards until the new board loads. The card
editor's Lane field offers lanes on the current board. Use **Move or merge** to transfer a card
to another writable board. The permanent ID stays with the card.

**The board is per project and server-backed.** `board-api.js` is a thin client over
`/api/v1/board/*` (`VibeRails/Routes/BoardRoutes.cs`, root backend only). The server resolves
all ownership, so the client never sends a project path. The list endpoint returns
card **summaries** (including the canonical `type`, but no comments/commits/sessions/attachments,
plus `commentCount`, `activeSessionId`, `activeTabId`); `getBoardCardAsync` returns the full card, which is why
`openCardEditor` always re-fetches — an LLM may have commented on or moved the card since the
board loaded. There is no "Reset sample" any more; a new project starts with five empty lanes on a board
named after the custom project name, or the repository folder when none is set. The retired
`"Main"` default is no longer written.

**Cards are work items for LLMs.** `card.assignee` is an LLM picker key (`base:claude`,
`env:7:codex`), never a person: the editor's Assignee field is `mountLlmPicker(app, select,
{ context: 'assignee' })` from `pickers/llm-picker.js` (built-in CLIs without the plain Terminal,
Quick Launches and Agents) with an unassign button beside it; `assigneeInfo()` turns a key into a label
(from the picker catalog) and a CLI-brand avatar (`getCliBrand`), and the toolbar's assignee
filter lists the keys present on the board. **Start work** (`startWork`) saves the form, POSTs
`/cards/{id}/launch`, remembers the tab with `taskKey: 'board-card:<cardId>'`, and refreshes
the board without adopting/focusing the terminal or navigating away. Creating or saving a
card never immediately launches an agent (a lane Automation can queue after its delay). Sessions
opens a linked terminal. The
**Start discussion** action has a separate discussion section: an optional initial question
with blank-question guidance, the labelled shared LLM/environment picker, then a full-width
primary button. It defaults to the card's assignee (or the first enabled
target for an unassigned card); its selection is independent of the saved assignment. It saves
the card and uses the same launch route with the selected target and `intent: 'chat'`,
then adopts/focuses the returned tab (or navigates to `terminal-focus`). The prompt asks for a
status/history review and discussion, waiting for the user before implementation. The initial
question comes last, after every generated instruction, and a question that asks for the work
counts as the user asking. Both launch
actions share the in-flight guard. A known running session changes Start work to Go to agent; Chat stays disabled. The
server composes the LLM's first message from the card and prepends it to the selected environment's
Initial Message (`Services/Board/BoardPromptComposer.cs`), then links the session to the card.
Both card pickers are disposed on modal replacement/close and Board unload.
Task-key namespace: `board-card:<cardId>` (keep it distinct from `python-script*:`).

Cards offer **Manual** and **Agent** workflows. Agent mode requires a separate **Manager agent**
selection (`managerSelection`) and relabels the usual assignee as **Worker**. Both use the shared
assignee picker; model/effort/start mode/speed/YOLO controls remain scoped to their own host and
persist as `managerBaseLlmOptions` and `baseLlmOptions`. The YOLO labels use different IDs.
Switching workflow mode keeps the draft manager settings. Saving never launches the manager;
**Start Agent workflow** saves first and launches with `intent: 'manager'`, staying on Board.
**Go to manager** focuses the active `agent_manager` session, even when worker sessions appear
first. `agent_worker` sessions do not block manager launch. For Agent cards the server's
`activeSessionId`/`activeTabId` refer to the manager. Dispose the manager picker and launch-option
listeners alongside the existing card controls. Chat defaults to the manager in Agent mode and
retains its independent launch selection.

Every card also has one canonical work type: `task` (the neutral default and legacy backfill),
`bug`, `feature`, `research-spike`, or `chore` (shown as **Chore / tech debt**). The fixed taxonomy
lives in `BoardCardTypes`; the editor, tile chip, toolbar filter, REST responses, MCP tools, and
launch prompt all use those same storage values rather than deriving type from tags.

Card headings, launch session names, and remembered terminal labels use `KEY · Card title`, where
`KEY` is the server's `card.key` (`VB-n` for existing projects, the project's own prefix such as
`VR-n` for projects that got their first card after 1.10.19). Never rebuild a key from `'VB-'`.
Base assignees show `board-launch-options.js` controls for model, effort, start mode, and an
explicit warning-styled YOLO toggle; saved environments keep their own configuration. The pinned
model catalog is shared with
Environments through `llm-model-catalog.js`. Choices persist on the card and reach the backend
as typed `baseLlmOptions`, never browser-built CLI argument strings. Changing/unassigning the
provider clears those controls. Picker mount is asynchronous: initialize controls using the
saved assignee, and explicitly clear them after the picker's silent unassign operation.

Start work becomes **Go to agent** when the card has a live working agent: a linked session that
is not an Automation's (`isWorkingSession`). Lane Automations and the CLIs they spawn stay on the
Automations rail but never drive the button, the Chat lock or the live dot, so a running review
leaves the card on Start work once the launched agent's tab is gone. Go to agent focuses that
terminal without saving the form or launching another agent. The save response is checked again before launching, and the backend refuses a launch
when its live tab list already contains one of the card's linked sessions.

Discussion (`chat`) sessions do not replace Start work with Go to agent. The editor footer's
**Open terminals** links include every active linked non-Automation session with a live tab,
including chats, independently of working-agent status. They focus the existing terminal without
saving or launching. The links update with the Sessions rail and disappear as sessions end.

`TODO(board)`: an **Auto Launch** option (per card and/or per lane) so dropping an assigned card
into a lane starts work by itself — noted in the controller header and `BoardLaunchService`;
not built.

Lane **Automations** are separate from that assignee-launch TODO. The lane settings modal
selects any number of existing project Automations using checkboxes, with a separate **Save automations** action. The server
waits 60 seconds after a card enters the lane; another move replaces the pending trigger. The
browser owns no debounce timer. New cards count as lane entries; same-lane edits/reorders do
not. Saved settings affect future entries and cancel pending entries for the lane. Disabled
Automations run in selected order per card. Unavailable Jobs hold the chain; active-job overlap waits. Clear all
checkboxes to disable lane Automations; selected disabled/deleted jobs remain removable. The ordinary root Automation scheduler and
trigger-based run lifecycle apply: Board lane runs and runs started from a card open terminal tabs; ordinary manual runs, retries and other triggers open native terminals. Automation recordings appear in the Automations rail immediately below Sessions.

`board-lane-agents.js` also exposes these settings through compact robot buttons across lane
header corners, in the existing gutters. Each button belongs to the lane on its right: all
entries to that lane count, including newly created cards. The badge counts assigned Automations,
including disabled or unavailable ones. The first lane has its own accessible agent button too.
The anchored list panel is 440px maximum. Add replaces its body with a dedicated form and
widens to 720px, constrained to the viewport; Back/Cancel restores the list. The type picker
is separate from the existing-Automation picker. VCA and Code quality additions choose their
scope in `launch-lane-editor.js` (above). Each row has **Move up** / **Move down** buttons; each move immediately saves
the full ordered selection with its revision. Reordering preserves paused/unavailable selections,
never rewrites Jobs, and cancels pending entries like any lane-settings save. A failed move keeps
the last saved order and offers Reload latest for conflicts. Restore focus to the moved row's controls.
The pencil opens the shared Agent or Automation editor over the Board through
`JobController.openFromBoard`, without mounting another page or changing navigation history.
New Agent and New Automation use that same flow. Closing returns focus to the lane button;
reopening the lane reads fresh names/settings. Navigation cancels pending editor loads and a
newer dialog wins over late responses. Removing a lane selection keeps the Automation and recordings.

`board-lane-workflow.js` renders per-card step badges, completion arrows and user Skip/Stop and skip.
Detailed step reasons stay out of the lane display, including badge tooltips.
Failed, stopped current entries and entries **Awaiting result** offer **Retry** when `canRerun`
is true. The scoped rerun endpoint takes the exact Job/event identity, preserves the run snapshot and opens its new
attempt in a Board terminal tab. Duplicate clicks are disabled; stale polls cannot repaint a rerun.
The running-agent poll carries workflows too; update only status containers so add-form drafts
survive. Selected checkbox order must survive a settings save. There is no sequencing toggle.

`board-lane-agents.js` owns positioning/disposal, `board-lane-agent-body.js` owns asynchronous
CRUD and drafts, `board-lane-agent-list.js` and `board-lane-agent-add.js` render each body, and
`board-lane-agent-display.js` resolves Worker identity. The list shows identity and per-card progress;
reviewer, output, setup and description text stay in the full editor. Preserve a created Job ID through lane
revision conflicts so retries do not duplicate it. Failed/stale script loads cannot repaint a
closed form. The repository-script picker shows discovered paths and valid/approved counts;
approval means the saved Automation hash matches current contents, not a digital signature.
Its Find script field submits a bounded server search (Enter or Search scripts) before catalog
limits. Preserve name/argv/query drafts and focus while results load; older searches cannot
replace newer ones. A truncated catalog prompts the user to narrow the search.

Worker purpose is optional (work/not specified, code_review, testing, building, deploying,
documentation, other). The shared selector lives in `agent-purpose.js`; adding an existing
Automation may update its shared Worker's purpose. Comment filters use each posted comment's
purpose snapshot. Attention comments remain visible under every filter.
Worker rows use the shared CLI brand logo and provider name, resolved from the Worker action
and its Environment. Script-only workflows use a code icon; the lane-entry buttons keep robots.
The panel loads the Environment catalog alongside Jobs so direct Board navigation also resolves
the Worker's saved model and effort. `llm-display.js` formats those argv values as friendly labels;
unknown values remain escaped text and unset options stay absent. `cli-arguments.js` shares the
tokenizer with the Environment editor. Lane buttons show a softly glowing robot, a pulsing dot and Running caption
from the activity endpoint's `activeAutomationColumnIds`, independently of filters and loaded
cards. Reviewing/Running step spinners rotate, including on reruns. Polling preserves panel drafts;
reduced-motion preferences leave a static lit robot, dot and status icon.
Lane selection saves use the existing revision check and cancel pending triggers. The existing
endpoint only accepts enabled selections when membership changes: an Add explains disabled selections that must first be
enabled/removed, and a Remove confirmation lists other unavailable selections being cleared.
Lane rerenders (including background pagination) reattach the existing panel to the replacement
button, preserving creation drafts, focus and pending panel requests. Navigation or removal of
the lane button disposes the panel, requests and document listeners; Escape restores focus to the
current button. Theme-aware styling lives in `assets/board/board-lane-agents.css`.

### Assign from the card face (VIBE-145)

The card footer also has **Start work** at the right. It reads the current saved card and uses
the same launch route and terminal metadata as the editor, without saving fields or leaving
the Board. Agent cards start their saved manager. A running card offers **Go to agent** or
**Go to manager**; desktop activity and Automations do not turn it into terminal navigation.
Without the required assignee/manager, it opens the editor for selection. Card-face and editor
launches share a per-card in-flight guard, retained across lane repaints. Activity polling
updates the button, and navigation discards unfinished card reads.

The assignee (including **Unassigned**) and the action share one non-wrapping row
(`.board-card-controls`): chip flush left, action flush right, vertically centred, at least 8px
apart, at every lane width and text scale. A lane too narrow for both ellipsizes the assignee
name (the chip's title keeps it); the action label is never clipped. A manager label is its own
line above that row. Stacking and wrapping were both tried and rejected because the two controls
landed at different heights from card to card. Cover the minimum lane width as well as roomy
layouts in the Board harness (`expectAlignedCardControls`).

`board-card-assign.js` is the lane card's assignee menu. The whole assignee chip, assigned or
**Unassigned**, is one button that opens it; an assigned card's menu leads with an **Unassign** row.
The chip never filters the board: sharing one chip between a large filter target and a small
selector made reassigning clicks filter the lane, so cards looked deleted. Filtering by assignee
belongs to the toolbar. The menu lists every `assignee`-context picker item, including those hidden
in "Manage quick launches…" (that list curates the launch picker, not assignment; the editor's
Assignee and Manager pickers pass `includeHidden: true` for the same reason), grouped
Built-in CLIs / Quick Launches / Agents (`launch-kind.js` decides the group, an unloaded setup
counts as an Agent) behind a type-to-filter box; Enter takes the first match only after typing.
Choosing a base CLI loads its saved LLM defaults and sends them with `assignee` in the ordinary
card patch, just like changing Assignee in the editor. Wait for defaults before saving; a failed
load leaves the assignment unchanged and the menu open for retry. Environments and Unassign send
only `assignee`; selecting the current assignee preserves the card's saved launch options.
The controller repaints from the saved card and resyncs the board snapshot so the toolbar's
assignee filter agrees; a failed save toasts and leaves the menu open. The menu is body-mounted
and positioned like the lane Agents panel; after a lane repaint it re-anchors to the replacement
chip and rebinds to the refreshed card summary (its current marker follows an assignment made
elsewhere, and the no-op test reads the board's current card, never the menu's stale copy). It is
disposed on navigation. Styling lives in `assets/board/board-card-assign.css`.

The view uses the app's shared surfaces rather than its own: `app.showModal` (upgraded to
`modal-xl` for the card editor, the same way the rule and quality modals do it), `confirmDialog`
for every delete, and `app.showToast` for results. It owns no toast stack, no Bootstrap modal, and
no theme toggle. Drag and drop is the globally loaded Sortable; `unload()` destroys those
instances, because they attach document-level listeners that outlive the view's DOM.
When `window.__viberails_VSCODE__` is set, both card and lane Sortables use
`forceFallback: true`, `fallbackTolerance: 4` and `fallbackOnBody: true`. This keeps
drags out of Chromium's native drag session (which can get stuck window-wide), tolerates
small click movements and keeps the dragged clone outside scrolling-lane clipping.
Ordinary browsers retain native dragging. Preserve lane autoscroll, Done pagination,
card opening and multi-select behavior when changing these options.
Card/lane CSS must also match body-mounted `.sortable-fallback` clones and their
contents; keep their appearance shared with the originals, not a separate preview theme.
From selection through drop completion, defer lane replacement, cancel pending
pagination and suppress new scroll pages so refreshes cannot detach the active drag nodes.
An unchosen click without a drag must also release the guard. Cover both lifecycle races
and real pointer movement in the synthetic Board harness (`board-pagination.spec.js`) and
the VS Code webview regression (`board-drag-webview.test.ts`).

### The card editor

Laid out like a Jira / older Azure DevOps work item, not a tabbed dialog. The dialog fills the
viewport (`height: calc(100% - 2rem)`); `app.showModal`'s `modal-dialog-scrollable` class is
stripped so `.modal-body` does not grow a second scrollbar. One region scrolls:
`.board-editor-scroll` (both columns together). The body flows top to bottom — title, description,
then the comment thread at the bottom. Everything *about* the card lives in the right rail: the
fields, then Commits (git-commit icons) and Sessions (terminal icons — commits use `fa-code-branch`,
which stays legible at 0.78rem where `fa-code-commit` reads as a faint dot). Save/Delete sit in a
footer sibling of that scroller, so they stay reachable and never paint over the commit list.
The viewport-fill + single-scroller layout is pinned in
`Tests/wwwroot/js/board-card-modal.test.mjs`.

Buttons follow the shared design system. **Start discussion** uses the primary action below
its question and agent picker; the existing editor footer keeps its outline actions. The
comment composer's submit sits in a footer **below** the textarea, not in its toolbar.

**Do not reintroduce tabs here** — they were tried and rejected.

**Linked cards** sits directly below the fields in the right rail, above Discuss this card
(VIBE-409). Its "Links save immediately" note shows inside **Link a card**, when it matters.
Saved cards can link to cards on any
board in the same project; each relation appears on both cards. The full card response carries
`linkedCards[]` with current key/title, board and lane names. `board-card-links.js` uses the shared `board-card-search-picker.js`
search picker (up to 50 matches by key or title), immediate link/unlink calls, and its abortable
search lifecycle. The links picker searches only nonblank queries; empty input shows a hint
without fetching or displaying candidates. Successful linking clears the query and results
and returns focus to the open search field. Failed links preserve the query for retry.
The shared history picker retains its empty-query browsing behavior.
Self/already-linked cards are omitted. All displayed metadata is escaped.
Opening a linked card checks for unsaved fields, description or comment text first; cancel
leaves the draft intact. Link mutations never save or reload the surrounding form. New cards stage links and save them atomically on Create. Dispose the rail on modal close/replacement and unload.

**Shared sessions (VB-25)**: the same session ID may appear on several cards in one project, and
an agent's session on cards of other local projects too (VIBE-352). Agents use
`attach_board_session`; users can paste the same ID into each Sessions rail of the project the
session ran in (the manual link stays project-scoped). Each card
uses its returned `activeSessionId`/`activeTabId` for the live dot and running-agent controls.
Both rails open the same terminal/replay; unlink removes only that card's entry. Linked-card
relationships do not automatically share sessions or commits. Refresh to see MCP attachments.
Once the session is attached, one agent `link_board_commit` call shares the snapshot with all
its attached cards; the frontend reads the ordinary commit lists and needs no extra request.

Editable card titles, descriptions and comments always use `board-spelling.js` for offline English
spelling in browsers and VS Code (whose Electron host disables native checking). The shared
Agent prompt composer uses the same binding. The settings API reports `vsCodeSpellCheck: true`
to older clients and ignores the retired preference. The spelling module decorates
the native fields with a transparent, non-interactive mirror, skips Markdown code, URLs,
identifiers and references, and offers click/right-click and Alt+Down entry points
(`aria-keyshortcuts` names the key). There is no Check spelling button (VIBE-409). Suggestions use native `insertText` for undo; input events preserve dirty tracking,
auto-grow and references. Ignore words live for the page session; Add to dictionary stores only
normalized words under `viberails.board.spelling.words.v1` in this browser/webview profile.
Storage failures fall back to session ignore with an inline explanation. The lazy bundled
`assets/spellcheck/english.js` contains nspell plus one English dictionary, with licenses and
rebuild instructions beside it. No external request, worker, API or database change is involved.
Dispose each field's binding with its editor; stale async checks cannot repaint a changed draft.
The same binding covers editable foreign cards. Other prose fields (Chat with agent and board
context) retain native `spellcheck="true"`; commit SHAs, session IDs and other identifiers stay unchecked.
Descriptions always open as editable source, with no preview pane or Edit/Preview controls.
New and saved cards use the Agent prompt's shared reference highlighting, image-only
attachment previews and the toolbar's Variables menu. Comments keep their Markdown preview.
Markdown is always enabled for rendered comments; the retired browser preference is ignored.
Previous work remains available as a collapsed sidebar section for saved handoffs and file entry
points. Checks (Code quality and VCA) live inside the sidebar's collapsed Advanced section. The main column flows from
Description to uploads to Comments.

The description textarea grows in normal document flow. Do not make the new-card description
block, composer, or textarea a `flex: 1` chain constrained to leftover viewport height: the
auto-grow routine can then make the textarea taller than its composer and its text paints over the
Attachments section. `.board-editor-scroll` is the one viewport overflow owner.

**Board text (VIBE-34)** uses escape-first rendering in `board-text.js`. Markdown
styles include headings, emphasis, strikethrough, lists/tasks, quotes and HTTP(S) links;
`board-markdown.js` emits fixed markup only after escaping and parking code/reference fragments.
Raw HTML and external image URLs never become active markup. Posted comments render with
`boardTextOptions` (Markdown enabled, attachments, sessions, commits); the comment composer is a
plain field with no live preview. `board-image-previews.js` owns authenticated large-image
loads for posted Comments, including cancellation, Blob URL disposal and retry on
the next render after a failed fetch. New-card image tokens use temporary IDs rewritten after
upload; failed saves preserve the unfinished queue. Markdown attachments have a separate
read-only Preview/Source viewer; TXT previews as source.

**Reference typeahead** is shared by descriptions/comments/new cards. `board-references.js`
uses the disposable/debounced popup in `board-file-refs.js`. `@` searches files only, even when
the query resembles a card ID or GUID, and always offers Browse. `!` searches current-project
cards by title, keywords (including spaces), or card ID. Choosing a card inserts its readable
permanent key directly (`!VB-ABCDE-12`). An exact card-ID search puts the card first and
then explicitly labelled session choices, showing names, agent, available time and status.
Only a complete dashed or 32-hex GUID after `!` reads an exact session from history; partial
GUIDs and ordinary text never query session history. `#` keeps linked commit/SHA/card lookup.
Email, fences and inline code suppress lookup. Selected sessions/commits link immediately on
saved cards and queue on drafts. References remain plain source: `!PERMANENT-ID`, `!GUID`,
`#SHA` and `@path`. Previously saved `![display ID](card:row-id)` and `@[display ID](card:row-id)`
still render without rewriting stored text. Bare card keys resolve in the current project
before row-ID navigation. Navigation uses existing replay/diff/unsaved-draft
guards. Abort and generation checks prevent stale results or asynchronous selections from
overwriting edited text. Completed picks leave the caret after the separating whitespace,
including existing spaces or line breaks, so continued typing does not reopen the search.
Whitespace also ends a plain card ID after the card choice; prose typed later
on that line must not turn the completed ID into another title search. Multiword title
searches and a fresh `!` after the completed reference remain available.

The card keeps the latest Checks summary and optional saved report under Advanced. Run checks and Earlier results
are unmounted. Code reviews is a read-only sidebar section below Agent & Automation runs: it shows
the newest attempt and latest saved MCP/Automation report, with older runs paged on demand.
View report displays escaped findings, validation, limitations and captured scope; Compare review
inputs checks freshness. The existing activity refresh retains loaded history and open reports,
without changing editor drafts. Dispose review requests on close/replacement/unload. Reviewer
setup and launch controls remain unmounted; report readers use the existing review APIs. Lane Agents
lists the originating lane’s running agents (including cards outside loaded pages), and offers
VCA/Code quality choices with explicit scope as ordinary one-action Automations. These choices
configure future lane entry; they do not launch during setup. Automation names are unique per
project: a same-name check is reused (re-enabled if disabled); one with another workflow is
reported in the panel instead of POSTed. Closing the popup stops its refresh.

Layout rules worth keeping: `pre.board-code` uses `white-space: pre` + `overflow-x: auto`, and
every ancestor carries `min-width: 0` (including `grid-template-columns: 28px minmax(0, 1fr)` on
`.board-comment`). Without that chain a wide stack trace widens the whole dialog. Long comment
bodies clamp with a Show more expander, and the clamp class must be applied **before** measuring
overflow — an unclamped body always reports `scrollHeight === clientHeight`, so measuring first
detects nothing.

**Measure synchronously, not in `requestAnimationFrame`.** Reading `scrollHeight` forces layout, so
no frame is needed — and a frame never arrives while the page is occluded, which a backgrounded VS
Code webview routinely is. The clamps, the composer's initial auto-size and the scroll-to-new-comment
all depend on this; putting any of them behind rAF silently breaks them in the webview with nothing
to re-measure later. (Same failure class as the cold-start `setTimeout` throttling documented in
TERMINAL.md.)

Attachments accept any file, preserving its original bytes. There is **no size limit**, per file
or per card — only the count is bounded (12 current files), because that is a list someone has to
scan rather than a number of bytes. The upload route lifts Kestrel's body limit in middleware; a
`RequestSizeLimitAttribute` on a minimal-API endpoint does nothing, because only the MVC filter
pipeline honours it, so the documented cap used to be a no-op sitting under Kestrel's 30 MB
default. New-card uploads queue in the editor until Save; existing-card uploads persist
immediately. Small verified raster images keep
their inline `data:` previews for `![name](attachment:<id>)`; other content loads with both
credentials through `/attachments/{id}/content` using `app.apiCall(..., {responseType:'blob'})`.
No credential is placed in a URL, and no uploaded file is served from static assets.

`board-attachments.js` owns a nested, disposable viewer: TXT and Markdown Source reach the
DOM through textContent. Markdown Preview lazy-loads `board-attachment-markdown.js` and the
vendored markdown-it browser module, with raw HTML disabled, no plugins/highlighter, inert
image placeholders and only absolute HTTP(S) links without credentials. Relative and custom
scheme links stay literal. No HTML sanitizer is needed under that configuration; enabling HTML
or plugins requires a new security decision. Preview/Source never modifies stored files or
the surrounding draft; failed renderer loading leaves Source and Download available.
PDF.js paints canvas pages without document scripting,
annotations, XFA, or eval. Other file types only download as octet-stream. Uploaded
filenames and metadata remain untrusted. Close/unload aborts requests, terminates PDF work,
and revokes Blob URLs. Image previews use tracked Blob URLs directly, avoiding a full base64 copy;
both the browser and VS Code image CSP allow these URLs.

`assets/board` holds PDF.js (`pdf.min.js` plus `pdf.worker.min.js`) and the self-contained
markdown-it browser module with dependency licenses and an update script. PDF.js's CMaps,
standard fonts and Wasm decoders are deliberately not
vendored (194 files and 6.4 MB against 1.7 MB for the renderer), so CJK text and PDFs that
omit the base-14 fonts fall back to system faces. Read `assets/board/README.md` before
upgrading or before adding a frontend library here; preserve the documented Markdown safety
configuration and the browser/webview security regressions.

Cards have one current state: no History rail or expected-description token. Attachment changes
do not require a revision refresh. Failed queued uploads retain the card ID and unfinished queue
so Save retries only remaining files. Removing an attachment deletes its stored bytes.
Each uploaded image/file has a visible **Delete** button with confirmation; queued new-card
files have **Remove**. Deletion serializes with uploads/saves, keeps failed removals available
for retry, and refreshes inline description/comment/note previews without changing draft text.

**Needs your attention** is the `flagged` editor checkbox. A flagged tile is red with a small
flag beside its key and an accessible attention label. `blocked` remains a separate field.
Both the REST editor and MCP can set or clear the flag. Lane settings have no WIP option;
lane headers show the full card count without warnings or limits.

**Comments, Agent notes and History** (VB-51): the main editor displays Comments; Agent notes
remain in a separate collapsed section. Card and Board settings each contain collapsed History,
loaded on demand by `board-history.js`. Ordinary card responses contain no history. History has
no MCP tool and is excluded from launch prompts. Cancel requests and ignore stale responses
when closing or replacing the view. Recorded field values render as escaped text.
Saving an existing card sends only the form fields changed since opening it, preserving unrelated
remote edits. Cards cannot transfer between boards; create a new card on the destination board.
See [the sync contract](../Services/Board/SYNC.md) for supported data and reconciliation.
**Saving a description never sends terminal input.** There is no notify endpoint: it was removed
2026-09-15 because the sequence it sent — two Escapes, the text, Enter — opens Claude Code's rewind
menu on an idle prompt rather than clearing it, so the message and its Enter landed in that menu and
could restore a checkpoint. Nothing else on the board types into a terminal either: the Codex
plan-mode handshake that did was removed the same day, so every launch option is a command-line
argument decided before the CLI starts. Do not reintroduce a "tell the running agent" action, or
any other write into a live TUI.

### Commits, sessions, and the diff viewer

Linking a commit sends only the sha. The server captures metadata and before/after file contents
from the current checkout and saves the link and code snapshot atomically. The diff endpoint
reads only that snapshot in the shape the sandbox viewer uses, so deleted workspaces do not
break saved code history. A failed capture creates no link. More than 500 changed files is
rejected; large text previews keep 400,000 characters and a truncation marker. Older links
without snapshots must be unlinked and linked again while their checkout is available.
Sessions are the terminal sessions linked to the card — by Start work
(origin `launch`), by an LLM touching the card over MCP (`mcp`), or by hand (`manual`); a live
one (`session.active`, computed server-side from the open tabs) shows the pulsing
`.board-live-dot` on the lane card and its row jumps to the tab (`focusSessionTab`, adopt or
navigate). Clicking a commit opens `diff-modal.js`; clicking an ended session opens the shared
terminal replay (`session-viewer.js` `showReplayModal`, the chat-history sidebar's "Replay
Session"), which mounts its own overlay on `document.body` — the controller wraps it so Escape
closes the replay (captured) and `app.hasActiveNestedModalLayer` recognises
`.vb-session-replay-layer`. Card session rows offer open/replay and unlink. Pasting a
session id into the Sessions form links that session by hand. Agent comments carry
`author.sessionId`; their "in session" pill opens the same replay with `seekToUtc: createdAt` —
the player fast-forwards to 1.5 s before that wall-clock instant (offset against the replay's
`startedUtc`) and plays on from there, so the reader sees the tool call that wrote the comment. Comments carry `author: { kind: 'user'|'agent', label, cli }` — the UI posts as
"You", agent comments come from the MCP tools and get an "agent" pill. Both are **nested modal layers**, not `app.showModal` calls:
`showModal` rebuilds `#modal-container` wholesale, which would destroy the card editor underneath
and, on close, restore focus past both dialogs. The layers append themselves, `inert` the existing
children, own their focus trap and Escape, and restore on close — the same pattern as
`environment-steps.js`. Their classes are registered in `app.js`'s `hasActiveNestedModalLayer`.

`diff-modal.js` began in the Sandboxes card (UI removed 2026-10-11) and now serves Board commits.
Two behaviours must not regress: Monaco
does **not** dispose externally-set models with the editor (each holds a whole file's text), so
they are disposed explicitly and always before the container is removed; and an Escape raised from
inside `.monaco-editor` belongs to Monaco's own widgets and must be left alone. Note that
`monaco.editor.getDiffEditors()` accumulates and is never pruned on dispose — use
`getModels().length` as the leak signal, which is what the e2e test asserts.

Filters (search, assignee, type, priority, origin) persist per browser in
`localStorage['viberails.board.filters.v1']`. Origins include `agent`, `human`, `jira`, `ado`
and `remote` (**Remote push**). Remote push selects `remoteCreated` cards first received
through viberails.ai sync, across paging and global search; later remote edits do not relabel
local cards. Human-made excludes remote-created cards and tracker imports. Older unmarked
cards keep their existing classification. A card that `create_board_card` made as an agent
carries `agentMade` and shows a robot mark beside its key. Cards made before that mark existed
do not gain it retroactively. Since VIBE-96 the
mark's tooltip and the editor's provenance block (`board-agent-provenance.js`) name the agent
(`agentMadeBy`), when (`createdAt`, with the year) and its session (`agentMadeSessionId`), whose
button replays that session seeked to the creation moment; all three are escaped card data. Clicking a card's tag or avatar toggles that filter,
which is why those two controls stop propagation before the card's own open handler runs.

A card with `ghostReason` (VIBE-185, initially set by server post-processing) wraps its key row in
`.board-key.has-ghost`: a permanent ghost stays beside a clipped animation stage. Every 14 s
the key and robot mark fade out, a larger Font Awesome ghost bobs across the stage, and the key
returns (`board-ghost-*` keyframes in the board template). Reduced motion keeps the permanent
ghost and key still and hides the runner. Never name it `is-ghost`: that class is Sortable's drag
placeholder on `.board-card`. Clearing is the Advanced checkbox plus Save, which sends
`clearGhost: true`; the browser never sets a ghost.

## Chat history sidebar

Job recordings stay out of the sidebar, including exact-session lookups during lifecycle
refreshes. `ChatHistoryItem.isAutomation` reflects the existing `JobRunId`; single-session access
remains available for Board replay. `automation_terminal_started` refreshes the outer recording
after its run link is saved, removing any provisional shell row seen before that link existed.

Checks and scripts recorded as Shell Actions stay visible with the VibeRails logo. Both
history queries use the recorded start source for `isAction` so renaming preserves the logo.
Only older shells without a recorded source fall back to the saved name's `Action: ` prefix.
The provider filter still uses the recorded CLI.

History loads and soft refreshes synchronize generated session titles to matching live terminal
tabs through `TerminalManager.syncSessionTitles`. Match the current session ID after the request
finishes, preserve user-renamed tab labels and in-progress renames, and never activate or reconnect a
tab to rename it. Board card launch labels are temporary fallbacks: generated conversation titles
replace them. Tab metadata records `labelSource` so a manual name identical to a card label stays
protected after reload; legacy Board labels are eligible only while they match the linked card.
Generated names remain automatic; starting another session restores its launch label.

Session titles span the full card width above the icon, project, metadata and actions.
They wrap to at most four lines with no reserved minimum height; short titles leave no
blank title rows. Collapsed history shows only the session icons, including for linked,
resumed and live sessions.
Reserve space for the collapsed rail's fixed History label outside the scrolling session
list, so retained scroll positions cannot move icons behind the label.

Each associated card's metadata label is a keyboard-accessible link (VIBE-72), using its display
ID with the permanent key and title in the tooltip. It navigates to `board` with `openCardId`
set to the immutable row ID; the existing Board navigation handles local and cross-project cards.
All associations get separate links, while unlinked sessions have none. Replay stays in Actions.

The three-dot menu offers session replay and **Share session**, which opens the existing
`terminal-session-share.js` dialog for the selected history entry's session ID and display name.
There is no Session Data Dump action. Send to keeps the
editable handoff, regeneration and terminal launch; it does not display the rendered text it sends.
These are presentation choices only: stored session data, transcripts and backend APIs remain intact.

Send To (VIBE-363) renders the recording itself: `session-handoff-text.js` pages
`/api/v1/session-replay/sessions/{id}/frames`, applies recorded resizes with
`session-replay/timeline.mjs` and writes everything into an xterm.js that is never opened. Lines are
read as they scroll out of a 10,000-line scrollback, before xterm trims them, and a full-screen
program's screen (Codex, Grok, OpenCode) is kept before each user message, when it leaves the
alternate screen and at the end, as `=== Full-screen view (...) ===` blocks. Do not filter or
parse the text into turns: imperfect rendering is accepted, a conversation extractor is not wanted.
A session over 800,000 estimated tokens (four UTF-8 bytes each) is refused before anything is sent.
The text goes to `POST /api/v1/chatHistory/{id}/handoff`. There is no Regenerate (VIBE-370): the
handoff is edited by hand, and sending again replays again (no cache).

The replay queues each piece from the previous piece's xterm write callback (VIBE-370). Do not go
back to awaiting each `term.write`: a write into xterm's empty buffer starts a `setTimeout`, clamped
to 4 ms in a browser and held about a second in an unfocused or covered VS Code webview, which
reports itself visible throughout. One timer per write made a 9.5 MB recording take 1.3 s in a
browser and minutes in VS Code; the pump leaves only xterm's own 12 ms time slices, and the
rendered text is byte-identical. Only one piece is queued at a time, so the scrollback is still
read after every piece. Progress is reported in whole percents.

`session-handoff-dialog.js` owns the work, keyed by app, not the dialog or the history sidebar
(which is rebuilt whenever the Terminals view mounts). **Minimize** closes the dialog and keeps
working; a `#script-run-dock` button shows the phase and reopens it. Escape, navigation and
another dialog taking the modal container minimize too; only Cancel and the header close button
discard it. Finished while minimized, the dock button reads Ready and a sticky success toast
offers **Open** (`showAppToast`'s `action`); a failure is a sticky error toast instead. Edits to
the handoff survive reopening. Sending the same session to the same target again reopens it;
anything else asks before discarding, since only one handoff is written at a time.

The dialog displays the response's associated card links and permanent keys separately from the
editable handoff. `SessionResumeService.GetBoardContextAsync` re-reads source-session attachments
through `IBoardStore` at launch. The launcher reserves room for the references and MCP guidance
after the handoff. Card titles and display labels stay out of the remote request and recap cache.
Send the full edited handoff up to the response's `maxChars` (20,000). The backend saves that text
for `get_session_handoff` and fits up to 18,000 characters on the command line, with a notice
if shortened. Opening a card uses the existing local-card editor for cross-project
history; the handoff waits in the dock meanwhile. Cancel, the close button, Launch or a replacing
Send to abort the replay and invalidate late responses, so no summary request follows a cancelled
replay. No Board grants or attachments are inferred.

`chat-history-sidebar.js` combines provider, selected Board card and current-folder filters.
Provider selections are OR; the other filters intersect. The **Find a card** dropdown reuses
`board-card-search-picker.js` and the Board's all-local link-candidate search (ID or words,
board/lane/project metadata, 50-result limit, debouncing and abort/generation guards).
Typing searches candidates; selecting applies an exact immutable card-ID filter across every
session attachment, including secondary cards. Clear card filter removes only that selection;
Clear all resets every filter, including free-text search. Environment, Board-association and
status selectors are removed. General search still covers names, session IDs, project/path,
environments and every attached card; full keys, display IDs and shorthand such as `VB-64` match.

`ChatHistoryService` enriches pages and individual session lookups with `boardCards` through
`IBoardStore.GetSessionCardsAsync` in batches. The default attachment comes first, additional
attachments remain searchable, and deleted cards are omitted. Blank names or automatic 120-character
prompt previews display the default card's key/title; explicit names take precedence. This is
read-time presentation: no stored names, old Board tables or session history are rewritten.

Active filters progressively scan older pages; counts have a `+` while history is incomplete.
Filters remain usable during loading. A failed continuation keeps loaded matches and offers Retry.
Refresh/destroy abort requests and invalidate late results; preserve that guard when adding async work.
The filter drawer scrolls independently so it cannot consume the entire history viewport.
Coverage: `Tests/wwwroot/js/chat-history-sidebar.test.mjs`, `ChatHistoryRoutesTests`, Board store
tests, and `npx playwright test --config playwright.history.config.js` from `UITests`.

## Internal tools modal

Three clicks on the brand icon within 900ms opens `Internal tools`. `app.js` dynamically imports
`internal-tools-modal.js`, so this surface adds no requests to normal startup. Its `SECTIONS`
registry owns each tab's markup and lazy load function; add new diagnostic/CRUD screens there.
The modal uses `app.showModal` with `onClose` cleanup, preserving the shared focus trap,
background inert state, Escape behavior and focus restoration. Arrow keys, Home and End switch
the About, Data uploads and Logs tabs.

About reads `/api/v1/update/version`. Data uploads and Logs read the authenticated
`/api/v1/internal/uploads` and `/api/v1/internal/logs` endpoints in pages of 100. The upload
screen shows the latest retained event for each attempt; Details and operation-linked View logs
work, while Create/Edit/Delete are explicit disabled placeholders. Logs defaults to existing
application files (`source=application`); the source selector also offers VibeRails Demon files
(`source=daemon`) and the new feature journal (`source=features`). Existing files are read on
demand without copying or backfilling them. Filter by feature/category, level, and search text;
status and operation ID apply only to the feature journal and are disabled for other sources.
Changing sources clears incompatible filters, categories, and old results and starts on page 1.
An upload's View logs explicitly selects the feature journal and its operation ID.
Filter submits, selection changes and Refresh are the only reload triggers. Requests abort on
tab changes or modal close; there are no polling timers or global subscriptions. Render server
text with escaping/textContent, including multiline exception details and the source filename.
Keep endpoint results bounded and show `truncated`/logger health notices so a bounded window is
not presented as complete history. Upload history and the feature journal remain forward-only.
CSS uses the `vb-internal-*` prefix and theme tokens with fallback colors.

## Reusable local File Explorer

Call `await app.pickFileSystemEntry({ mode, initialPath?, title?, includeHidden?, filters?, triggerElement? })`
from any view. `mode` is `file`, `directory`, or `any`. A selection resolves to
`{ canceled: false, path, kind, name }`; every dismissal resolves (rather than rejects) to
`{ canceled: true, path: null, kind: null, name: null }`. The component is a nested modal layer,
so it can safely open over an existing `app.showModal` form.

`filters` is optional and only honoured in `file` / `any` mode:
`[{ label: 'Python files', extensions: ['py'] }, { label: 'All files', extensions: [] }]`.
Extensions are matched case-insensitively without dots; an empty list means all files; folders are
never filtered. The first entry is the default and renders as the "Files of type" `<select>` next
to the file-name box, labelled with its pattern ("Python files (*.py)", "All files (*.*)"). Omit
the option and every file is listed, as before. Filtering is client-side over the loaded page(s),
so the footer count reads "12 of 340 items (Python files)" while a filter hides rows.

The dialog is laid out like a desktop Open / Select Folder dialog (`file-explorer.js`, styles in
the "Server-backed File Explorer" block of `style.css`): title bar; toolbar with Back / Forward /
Up, a breadcrumb address bar (click the empty part, Ctrl+L, or F4 to type a path; Enter goes,
Escape/blur revert), Refresh, and a search box; a places sidebar ("Quick access": Project, then
the server-provided Home / Desktop / Documents / Downloads that exist; "This PC" / "Drives": the
roots) that collapses to a chip strip under 860px; a details list with sortable Name / Date
modified / Type / Size headers (folders always first, type-ahead, Enter opens, Alt+Up up,
Backspace back — or up while there is no history — Alt+Left/Right history); a "File name:" row
("Folder:" in directory mode) whose Enter opens the typed name or navigates an absolute path (a
name missing from a partially loaded or searched folder is searched for server-side before it is
declared missing); and a footer with the status, "Show hidden items", and Open / Select Folder +
Cancel. In directory mode the primary button picks the highlighted folder, else the folder being
viewed (a highlighted muted file counts as nothing). Only Escape, Cancel, and the X dismiss;
clicking the backdrop does nothing. Without `initialPath` the dialog reopens at the folder the
last picker of that mode in the current project was accepted from (localStorage
`viberails.fileExplorer.lastPath:<mode>:project:<normalized-project-path>`). Each open resolves
the current project root, or launch directory when there is no root. A project without a saved
folder starts there; a saved folder that no longer loads falls back there silently. Legacy global
last-folder keys are ignored, and no folder is remembered when the project is unknown. Nested-layer rules
apply: it appends its own layer to `#modal-container`, marks everything else inert, traps Tab, and
stands down for `confirmDialog()`.

The authenticated root backend serves one metadata-only level at
`GET /api/v1/filesystem/entries`; the payload's `places` array (label, path,
kind ∈ home|desktop|documents|downloads) feeds the sidebar and lists only existing local
directories that pass the same eligibility rules as roots. Cursor paging and debounced server
search keep every item in a large directory reachable. Network/device paths and navigation
through links/reparse points are rejected; linked rows are shown for context but cannot be opened
or selected.

## Open a project (VB-0JWK0-467)

The Windows Start menu and desktop shortcuts start `vb --web` in the user's profile folder, so a
shortcut launch never lands in a project. `GET /api/v1/context` reports `canBeProject: false` for
a folder that must never become a repository (a system folder, a user profile, one of its
personal folders): the server's `git init` guard, `ProjectRoutes.CanBeProject`. The dashboard
asks; it keeps no copy of that rule.

- **The bar** (`app.showNotInGitHelper`, text from `folderNotice`): outside a project it reads
  "No project open." with **Open a project** and never offers to initialize Git. In an ordinary
  folder without Git it keeps the Git notice, **Initialize Git Here** and **Open a different
  folder**. Both buttons open the dialog.
- **The dialog** (`openProjectPicker`, an `app.showModal` at 600px, class `project-picker-dialog`):
  recent projects from `GET /api/v1/projects/recent` (newest first, at most 12, only folders that
  still open), **Browse for a folder** through `app.pickFileSystemEntry({ mode: 'directory' })`,
  and a safe action (**Continue here** outside a project, otherwise **Cancel**). It opens by
  itself on startup only when `shouldOfferProjectPicker` says so: the root dashboard, outside a
  project, in a folder that is not already a Git repository, not in the VS Code webview, not the
  Git Guard window, and not after it was dismissed in this browser tab (sessionStorage
  `viberails.projectPicker.dismissed`).
- **Opening** posts the folder to `POST /api/v1/git/open-directory`. The backend starts a plain
  `vb --web` there, which opens its own browser tab and signs it in. The response carries no URL
  and this page never navigates to one: do not add one, the sign-in link must not pass through
  another dashboard's page. A refusal (folder not found, a link, a personal or system folder, a
  terminal running or starting here, no browser tab could be opened) shows the server's sentence
  in the dialog's status line and leaves this dashboard working. While a replacement is being
  started the backend creates no terminal tab and starts no session (`TabHostReplacementTests`);
  those requests fail with "This dashboard is closing because another one replaced it."
- **Hand-off**: a browser holds one Vibe Rails sign-in cookie for all of `localhost`, so the new
  dashboard's tab takes this page's sign-in, possibly before the answer to the open request
  arrives. A browser page therefore sends `replaceThisWindow: true` and the backend stops itself
  after answering; the page never calls `/api/v1/shutdown` or anything else afterwards. Around
  the request it calls `app.beginHandOff()`, which makes `apiCall` report a 401 as a stopped
  host instead of redirecting the tab to `/auth/bootstrap`, and `app.cancelHandOff()` when
  nothing started. On `closeThisWindow` the dialog becomes "Project opened" and cannot be
  closed; `app.leaveForAnotherWindow` stops the heartbeat and the event socket and sends
  nothing. A browser will not let the page close a tab it did not open, so the text asks the
  user to close it. The VS Code webview signs in with headers, is not affected, never asks to be
  replaced, and gets a toast while both dashboards keep running.

**VibeStudio** uses the shared Setup tab on first launch and the project picker afterwards.
The desktop bridge opens other projects in their own windows, with independent credentials.
The native File menu reuses the same picker. Send Exit to the desktop close handler so it can
protect active terminals and unsaved edits. Never post shutdown from the renderer in Studio.
On a 401, use `sessionExpiredError` to show one persistent instruction to close and reopen
the Studio project. The browser sign-in redirect is blocked in a desktop window.
Create project and Clone from GitHub create a new folder through the root dashboard and then
run the normal open flow. Both use `context.newProjectParent` outside existing Git checkouts.
Cancel clone, Escape and the dialog close button abort the pending request and leave the form
available for retry. A failed open can be retried without creating the folder again.

**Files & Git** is a VibeStudio sidebar. Only the desktop preload bridge enables the dynamic
import of `files-git.js` and its stylesheet. It mounts beside `.app-main` and survives
dashboard navigation. Keep it out of shared templates, top navigation, deep links and
duplicate-tab routes. The browser and VS Code never load the sidebar or its assets.
Explorer lists directory metadata lazily, skips links and searches Git files through the
project file picker API. Pass the listed context path as `expectedRoot` on `scope=project`
source reads. Source control reuses the working-tree diff contract. History is a bounded
HEAD log. A read-only preview leaves the dashboard mounted and inert. Release Monaco models
and cancel pending reads on close or navigation. See `files-git.spec.js` and
`studio-projects.spec.js` in the page headers Playwright suite.

`project-picker.test.mjs` covers the notice, the startup rule, the dialog flows and the absence
of a client-side folder rule, and that nothing is sent after a hand-off;
`OpenProjectRoutesTests`, `TabHostReplacementTests`, `ProjectRoutesOpenDirectoryTests`,
`RecentProjectsTests`, `RecentProjectUsesTests`, `ProjectWindowTests` and `LaunchBrowserTests`
cover the backend.

## Token Saver Integration

Local provider proxies are always enabled. In Settings → LLMs, each provider instead exposes
an optional **Enterprise Network Proxy** API gateway base URL (including `/v1` when required);
empty uses the provider default. These text fields participate in dirty tracking, Save and
saved-value restoration. Token Saver switches remain independent. Gateway edits apply to the
next request; auth-mode edits apply to newly launched terminals. Each field's **Test** button
(`data-enterprise-proxy-test`) posts the entered value to
`/api/v1/settings/enterprise-network-proxy/test` without the loading overlay; its result line
clears on edit, and a suggested corrected URL is applied as an ordinary (dirty) edit. Saving
shows the server's validation message. See `TokenSaver/README.md`.

Codex/Claude also expose write-only gateway credential inputs and explicit removal checkboxes
(`settings-enterprise-gateway.js`). Empty fields preserve saved tokens; responses expose only
`has*GatewayBearerToken`, never masks or secrets. These edits participate in the same Save/dirty
tracking flow. Route status shows the saved URL, inherited backend environment URL, or provider
default and the TokenSaver switch state. An inherited URL can be adopted before saving a token;
inherited traffic itself already uses TokenSaver. Connectivity tests remain credential-free.
Each provider selects Bearer or raw API-key-header mode, with a configurable header name and a
placeholder-only header preview. Auth mode and header name participate in save/restore/dirty
tracking; switching the mode never clears a typed key. Route text explicitly shows CLI → Token
Saver → destination and marks unsaved routing changes as a preview.
The route line is labelled **Default managed route** and names the CLI overrides that can bypass
it; it is configuration guidance, not evidence that a running session used the relay.
Setup is one step (VIBE-244). Typing a credential into a blank-URL provider fills in its
inherited URL and labels it "filled in from the environment". Clearing the credential undoes a
fill the user has not edited since. With nothing inherited, the route line says a URL is needed.
The auth select also offers **OpenAI API key** / **Anthropic API key**. These client-side presets
fill `https://api.openai.com/v1` + Bearer or `https://api.anthropic.com` + `x-api-key`. Saves still
post an ordinary mode and header. Reload re-selects the preset when the saved URL, mode and header
match, and editing the URL away from it falls back to the plain mode. Claude's **Gateway supports
tool search** switch (`claudeGatewaySupportsToolSearch`) rides in `gatewayCredentialEdits` with
the other gateway edits. Tests: `Tests/wwwroot/js/settings-enterprise-gateway.test.mjs`.

Settings → LLMs also includes an **Antigravity Settings** card with a write-only **Gemini API key**
password field (`#setting-antigravity-api-key`) and explicit removal checkbox
(`#setting-antigravity-api-key-clear`, shown only when `hasAntigravityApiKey` is true). Responses
return only `hasAntigravityApiKey`; blank/omitted input preserves the saved key. Tests:
`Tests/wwwroot/js/settings-antigravity-api-key.test.mjs`.

The token-savings meter sits at the far right of the terminal controls bar and is owned by
`terminal-token-compression.js`. The per-LLM on/off switches live in Settings (Claude, Codex,
OpenCode); the per-tab compression toggle that used to sit on each tab was removed 2026-07-19.
The meter displays accumulated savings and a `Paused m:ss` badge while any tab's compression is
paused via the `pause_token_saver` / `resume_token_saver` MCP tools.

## Terminal Environment Integration

The terminal dropdown shows two groups:
- **Base CLIs**: Claude, Codex, GLM 5.2, GLM 5.3, GLM 5.4, DeepSeek V4 Pro, Kimi K3, Grok, OpenCode, Copilot, Antigravity (each shown as "(default)") — resolved to its executable server-side (Antigravity → `agy`, Grok → `grok`). Grok's model (`grok-4.7` or `grok-4.6`) is chosen on the environment or Board launch, not by a separate CLI entry.
- **Custom Environments**: User-created environments — spawned directly via the tab start endpoint

Terminal tab selection uses a shared blue fill, bright top edge and inset outline across all
CLIs. Brand accents stay as muted bottom underlines on inactive tabs; progress also stays at
the bottom, separate from selection. Attention tabs retain their red alert treatment while the
selected tab keeps its blue top edge and outline, including minimized tabs.
Completion and status flashes animate inactive tabs only, keeping the selected fill stable.

## Terminal auto-reconnect

Takeover closes show the shared application warning toast, identifying the terminal and remote
host (or another viewer) and explaining that Connect takes the terminal back. Pass
`requireDismiss: true`: the toast stays until the user clicks its close button, including through
reconnect or tab changes. This also applies to the script workbench's agent pane.

Navigation destroys the `TerminalManager` (every xterm + WebSocket). On re-entry the restored
manager reconnects the active tab at once and then `scheduleBackgroundReconnect()` brings the
other restored tabs back one at a time, each hidden xterm pinned to the visible tab's PTY geometry
(`terminal-reconnect.js` → `resolveHiddenConnectGeometry`): a `display:none` host cannot be
fitted, and shipping xterm's 120×40 constructor default in the WS URL would resize the PTY to a
size nothing on screen has. An unexpected socket close retries with backoff (2 s doubling to 30 s,
five attempts) through `TerminalAutoReconnect`; a "Session taken over" close is never retried
(two viewers would steal the session from each other forever), and plain tab clicks still pass
`connectIfNeeded: false` — selection is not a reconnect. Kill switch: Terminal settings →
Rendering → Auto-reconnect (`viberails_terminal_autoReconnect` = `off`). Tests:
`Tests/wwwroot/js/terminal-reconnect.test.mjs`, `UITests/tests/terminal-reconnect.spec.js`
(the fake CLI echoes its command line, so assert replay fidelity as text equality, never as a
marker count).

## Terminal attach width (VIBE-372)

A connecting tab measures its panel and sends that grid in the WebSocket URL. The server resizes
the PTY to it before it sends the screen, and the screen it sends is cut at that width: history
rows keep their own width on the server, and a snapshot cuts each one at the viewer's. Nothing
repaints history afterwards, so a tab that attaches narrower than it settles shows long lines
with their ends missing until its next attach, whatever is resized later.

Everything that sets the terminal's width must therefore be in its final state before
`bindTerminalActions` runs, because the bind connects the active tab. `loadTerminalFocusView`
draws the history rail in its saved state (`ChatHistorySidebar.initiallyOpen()`) into the view's
first markup for that reason. It used to draw the rail open and collapse it when the sidebar
mounted, after the bind: every visit attached 220 px too narrow and then sent two wider sizes
while the rail animated shut. A new rail, panel or animated width beside the terminal needs the
same treatment. Tests: `UITests/tests/terminal-automations.spec.js` ("a tab attaches at the width
the Terminals view settles to"), `Tests/wwwroot/js/chat-history-sidebar.test.mjs`.

## Console host and terminal queries (VIBE-354)

Windows requires bundled ConPTY for all new sessions (VIBE-438). Never offer a switch or
retry with the built-in host. Follow the host reported for each running session. On the
bundled host the server answers queries and nothing repaints after resize. See the
[Terminal guide](../Services/Terminal/AGENTS.md#windows-console-host-vibe-354).

- The script and Setup windows handle `ready:bundled` before any output. Apply
  `setConsoleHost` on every run, including plain `ready` for Unix and older servers.
- `terminal-device-queries.js` holds the xterm.js parser handlers that keep the viewer from
  answering (`installServerAnsweredQueries`) and the `windowsPty` value that turns re-wrapping off
  (`BUNDLED_HOST_WINDOWS_PTY`). `VibeTerminal.setConsoleHost({ bundled })` applies both and undoes
  both. Every other session keeps xterm.js's defaults.
- The host belongs to the session, not the tab. `TerminalTab` keeps `state.consoleHost`
  (`'bundled'`, `null` for known and not bundled, `undefined` for not known yet) with the session
  it describes in `state.consoleHostSessionId`. It reads the tab status when the host is not
  known and applies it after the terminal exists and before the socket is created. If that read
  fails, or the tab's process did not answer, `connect()` does not attach: with xterm.js's
  replies on, a bundled-host session would get every answer twice. The retry is the one a
  dropped socket gets. Every disconnect cancels an attach that is still waiting for the read. Start, status,
  tab-list and adoption responses all carry `consoleHost`; new code that builds tab state has to
  copy it.
- `shouldResetDisplayBeforeResize` is false for these sessions: nothing would repaint the screen.

Tests: `terminal-device-queries.test.mjs`, `settings-console-host.test.mjs`,
`terminal-multitab-adoption.test.mjs`, `UITests/tests/settings-console-host.spec.js` and
`UITests/tests/xterm-device-queries.spec.js`.

## CLI update popup

`cli-update-offer.js` shows one popup when a CLI announces its own update in a terminal, the same
for every CLI. The server finds the notice and sends a Setup tool and method
(`cli_update_available`, or `cliUpdate` on a live tab's status and in the tab list); see
[CLI update notices](../Services/Terminal/AGENTS.md#cli-update-notices).
`SettingsController.offerCliUpdate` passes it on, and the popup's button opens the shared Setup
install window, which sends those two IDs.

- A notice is offered once per page for its tool, method and version. Codex's notice has
  versions; Claude Code's has none.
- After an update finishes with exit code 0, notices from sessions that started before it are
  ignored, across reloads (`localStorage` key `viberails.cliUpdates.updatedAt`): the old session
  keeps running the old version and keeps announcing it.
- A click the installer refuses, because another install is running, shows the offer again.
- Do not add a per-CLI branch, and never write the notice into a terminal.
- Every eligible new tab watches for its CLI's update notice during the first two minutes.
  Offers are automatic. Only a click on the update button starts the installer.

Tests: `cli-update-offer.test.mjs`, `settings-controller.test.mjs` and
`UITests/tests/terminal-cli-update.spec.js`.

## Terminal tab card link (VIBE-36)

`GET /api/v1/terminal/tabs` names the Board card each tab's session is linked to as
`boardCard { id, key, title, displayId }` (`TerminalTabsRoutes.WithBoardCardsAsync`, the session's
primary link from `IBoardStore.GetSessionCardsAsync`; a board.db failure drops only the links).
The server link is the source, not the browser-local `board-card:` task key, so it also covers
other windows, lane Automation viewers and cards an agent attached itself. The active tab shows
`#terminal-card-link-btn` (display ID; `ID · Title` in the tooltip) in the controls bar actions,
after the hidden Reconnect button. VIBE-82 styles it as a compact `btn-link` with a columns icon,
theme accent, hover/focus underline and keyboard focus outline; it hides once an ordinary tab has
no session. Restore, adoption
and `refreshAutomationTabs` (same session only) set `state.boardCard`; starting or stopping a
session in the tab clears it. Clicking opens the full card editor over the mounted terminal via
`openCardEditor(id, { overlay: true })`, loading board/lane context and shared editor styles without
navigation. Closing returns to the same terminal. The overlay header's **Open on Board** link
closes the editor and navigates directly to the card's board; unsaved edits, pending work and draft
comments keep the editor open with a save-first reminder. Overlay activity uses the existing session poll,
preserves drafts and disposes its listeners/requests on close or navigation. Other callers can
still navigate to `board` with one-shot `openCardId`. Tests:
`Tests/wwwroot/js/terminal-board-card-link.test.mjs`, `TerminalTabsRoutesTests`, and the focused
`UITests/tests/terminal-board-card.spec.js` overlay/footer cases.

## Agents and Automations pages (2026-10-11)

The user sees three things and nothing else: an **Agent** (a saved CLI setup with a starting
message — run it now, on a schedule, around commits or from a Board lane), an **Automation**
(scripts and checks — VCA, Code quality — with no LLM step) and a **Quick Launch** (a saved CLI
setup with no message, offered only by the terminal picker). Nothing changed underneath: an Agent
and a Quick Launch are both `Environments` rows and share `environment-editor.js`; an Agent's
schedule and an Automation are both `Jobs` rows. `launch-kind.js` holds the one display rule
(`launchKind`, `jobLaunchKind`, `classifyCatalog`): a non-blank `customPrompt` makes a setup an
Agent, a Worker action (kind 0, or a legacy top-level `environmentId`) makes a Job an Agent's job.
Every save writes exactly what it wrote before this split; do not add fields, flags or endpoints
for it.

`jobs-controller.js` renders both pages from one `mode` (`ai-agents` / `automations` views; `jobs`
stays an alias of the Agents page and redirects an Automation's `editJobId` to its own page). The
Agents page lists one card per Automation that runs a setup (name, CLI, model summary, the first
line of the message, triggers, the Enabled switch, Run now) and one card per message-bearing
setup with no Automation (Run now opens it in a terminal tab, Edit opens the setup form, Delete
removes the setup). Every Agent has an Enabled switch. Disabling a setup with no Job creates an
on-demand, disabled Job referencing that setup in the current project; subsequent toggles use
that Job. No setup is rewritten or schedule added, and Run now remains available while disabled.
`deleteAgent` deletes the card's Automation and then the setup only when no
other Automation uses it. Standalone cards have an empty `data-job-id` (numeric zero after click
parsing); only positive Job IDs select an Automation, otherwise deletion uses the setup ID.
Saved setups belong to exactly one project. Legacy setups with a null
or blank `projectPath` stay stored but are excluded from project lists and launch pickers; there
is no shared group. `classifyCatalog` also omits explicitly unscoped setups from stale responses.
Project Jobs with an unavailable Worker remain manageable as missing-worker entries.
The Automations page lists the rest **and the signed script library in one list** (VIBE-159):
there is no separate Scripts section. `renderAutomationsListHtml` composes enabled workflows,
signed scripts (`PythonScriptsController.listParts()`), then the collapsed **Unsigned scripts**
and **Disabled automations** groups; with neither kind present it shows one empty state offering
both. The Scripts controller mounts on the page root with `onListChanged`, keeps its own row
actions there and calls back to `renderJobs`, which owns the one render cache and skips a
repaint while a row menu is open. The header has one **Import** menu (From repository…, Recipe
file…, Script from disk…) and one **New** menu (Script, Workflow); both are `<details
class="job-more jobs-page-menu">` and close on a pick, an outside click or Escape. The list
toolbar holds an All / Workflows / Scripts filter (`data-filter` on the list, CSS only), the
signing PIN and refresh; the count reads `N workflows · M scripts`, and the list is the drop target
for script files. The Agents page keeps its own header and **Disabled agents** group. The native
`details` groups start closed and preserve their open state across list refreshes.
The Agent editor has no Switch reviewer preset or reviewer-routing controls. It retains the
ordinary Code review preset and omits `reviewerRouting` on save, preserving any existing routing
configuration. Card review controls and saved reviewer behavior are unchanged.

An Automation is an ordered workflow of repository Script actions and checks. Script actions
select `.py`, `.ps1`, or `.sh`, an explicit matching runtime, optional repository-relative working
directory, optional per-action timeout, and zero or more argument rows. Each row is one argv
value; never replace the rows with a command-line textbox or join them into shell text. The
backend remains authoritative for containment, links, runtime availability, and SHA-256 approval.
A script step's **Which script?** picker (VIBE-159) lists your library scripts that live in this
repository, then the repository's other scripts from `GET /api/v1/jobs/scripts`; library scripts
outside the repository are listed disabled with that reason, because the server only runs files
inside it. **New script…** opens the library's New script form with the folder set to
`<repo>/scripts` and puts the created file in the step; **Browse repository…** keeps the file
picker. A file chosen by browsing stays selected even when no list reaches it.

The editor opens through `app.showModal`, with focus trapping, inert background, scrollable
content and one submit action. In Agents mode it always carries one required **Agent** step that
mounts `environment-editor.js` (the same form as the setup modal; the created setup is flagged
`automationWorker: true` exactly as before); there is no Worker picker, second name or nested
configuration save. In Automations mode the Agent step is neither shown nor offered, so a
check-only workflow (lane VCA/Code quality checks among them) saves unchanged (VIBE-58 F3); the
old **Add instructions** conversion left the UI with this split. New setup names derive from the
Agent name, normalized for the identifier rules, existing names, and the names
`EnvironmentRoutes` rejects: a built-in CLI name, any number or a Windows device name gets a
` Worker` suffix (`Codex` → `Codex Worker`) while the Agent keeps its display name. Editing loads
that step's setup through `loadEditorSettings` and saves its settings along with the Job.
Existing descriptions are retained on save.

**A save writes only what changed.** An existing Worker's loaded form is the editor's baseline,
so a save that touched none of its controls (an Automation rename, a schedule change) sends no
Environment or settings write. Codex and Claude flags without a control (`--sandbox read-only`,
`--search`, unknown `-c` keys, `--permission-mode`) load into their **Additional Arguments**
field, as the other providers' already did, and are appended again when supported controls
change; an unlisted saved effort stays selected as `(custom)`. Rebuilding `CustomArgs` from the
controls alone silently removed launch restrictions from every user of a shared Worker
(VB-8WE2S-129 F1); keep both guards and their `agents-editor.spec.js` round-trip tests.

Model, Effort and YOLO sit beside the LLM picker. Work type, workspace, provider settings and
prompt helpers are normal visible form fields. Prompt-variable buttons insert at the instruction
cursor, replace selections and dispatch input. Keep catalogs, normalization and argument handling
shared; form lookups are scoped to the host. Provider-specific controls retain their native meaning.

Validate the workflow before saving. Environment, settings and Job writes still use separate
existing endpoints; remember successful writes so later failures retry against the same Worker.
Canceling an unsaved draft writes nothing. These writes are not a backend transaction.

The workflow is state-backed in `editorActions`. Text/select input updates state without a rerender.
Structural operations (add/remove/move script/check action, argument rows, file/folder picker)
rerender the list. Detach and reattach the shared editor so text, provider drafts and step edits
survive. The required Agent step can move in the sequence but cannot be removed from this form.
Dispose the form when the modal closes, is replaced, or navigation unloads the page. Late settings
loads must not open a dialog after navigation or supersede a newer modal.

Run details fetch the individual run and render its immutable action snapshot: per-action status,
argv, error, and captured stdout/stderr. Worker actions link to their own normal terminal replay.
All arbitrary output uses escaped text/pre content. A completed workflow with no Worker therefore
has useful history even though it has no `Sessions` recording.

Recipes export V2 action order plus portable script configuration, never action ids, Environment
ids, or approval hashes. V1 one-Worker recipes normalize to V2 on import. Imports are untrusted:
the confirmation shows Worker arguments/instructions and script paths, creates the Automation
disabled, and lets the backend resolve and pin the local repository bytes. Do not accept a hash
from the recipe as local approval.

Import from repository (VB-31) is the same review modal fed from `GET /api/v1/jobs/catalog` instead of a
file: `openImportFromRepository` renders the catalog picker (grouped by repository, searchable, with
Worker reused/copied, scripts-to-copy, folder-missing and cannot-import badges), and
`confirmImportRecipe(recipe, { importSource })` adds the source path, a name field for the copied
Worker (only when no visible Worker matches by name and CLI) and the fate of each script. Apply goes
through `applyRepositoryImport` -> `POST /api/v1/jobs/import`; the server copies missing scripts,
reuses or clones the Worker and creates the Automation disabled, so the browser never creates the
environment itself on this path. The catalog is already de-duplicated server-side: a copy records
its origin and is hidden while that origin exists (VB-33), so the picker needs no client filtering. A 409 (Worker name taken) stays in the modal. The header groups
Import from repository, Import recipe and New agent / New automation in `.jobs-page-actions`; the
nav launcher customize modal hands off with `app.navigate('ai-agents', { importFromRepository: true })`.
The catalog picker shows entries with a Worker on the Agents page and scripts-only entries on the
Automations page. Repository sections keep their full content height inside the scrollable
catalog; do not shrink the sections to fit its maximum height and clip their entries.

Card/run-detail styles use the `job-action-*`, `job-script-*`, and `job-run-action-*` prefixes and
must keep explicit `var(--token, #fallback)` colors in every theme scope.

## Environment Steps editor

`environment-steps.js` is the editor for an Environment's ordered shell commands — the ones that
run in their own native terminal window before the CLI launches or after its PTY exits.

`environment-editor.js` composes CLI settings, workspace mode, and args for both
Automation creation and `showEnvironmentForm`; steps stay in their own module. The form gets a
`Steps (2 before · 1 after)` summary button; the editor lives in its own module and opens over the
form.

**It opens as a nested modal layer, not a second `app.showModal`.** `app.showModal` rebuilds
`#modal-container`'s `innerHTML` wholesale (`app.js`), so a second call would destroy the
environment form underneath. `openStepsEditor` follows `llm-picker-controller.js`'s
`openCustomizationModal`: append an own `.llm-picker-modal-layer`, set `inert` + `aria-hidden` on
the existing `#modal-container` children, trap focus, restore all of it on close. Reordering
copies the same hand-rolled HTML5 DnD — drag handle only, `is-dragging` / `is-drag-target`, drop
side from `clientY > rect.top + height/2` — plus its ArrowUp/ArrowDown handling and explicit move
buttons. (The vendored `sortable.min.js` in `index.html` is still unused by any first-party
module. Keep it that way.)

Pass the Steps button as `triggerElement` so focus returns to that button on close. The layer
uses the existing modal container; callers outside a modal mount on `document.body` instead
and make body siblings inert.

Things that will otherwise bite:

- **`null` vs `[]` on the wire.** `editedSteps` stays `null` until the editor is opened *and*
  saved, and the PUT omits `steps` entirely in that case. `null` means "leave them untouched" —
  sending `[]` from a form whose steps modal was never opened would wipe a configured setup chain.
- **No `window.confirm`.** Step deletion uses `confirmDialog` from `utils.js`; a sweep test over
  every first-party JS file enforces this.
- Any capture-phase Escape listener starts with `if (isConfirmDialogOpen()) return;` — asserted as
  a literal string by the jobs-controller tests.
- Text fields write straight into state with no re-render, so the caret survives typing. Only
  structural changes (add / delete / move) re-render, and a re-render aborts any in-flight test
  stream because it replaces the row elements.
- Test output reuses `VcaConsole` (`vca-console.js`) — `begin()` / `writeLine()` /
  `finishStream()`, tone via `data-tone`. It is `textContent`-only, which is what arbitrary
  command output needs. The stream is read with `createSseParser` from `git-guard-preflight.js`
  over an authenticated POST, with an `AbortController` for cancel.
- CSS is prefixed `env-step-*` and every colour is written `var(--token, #fallback)`: an undefined
  custom property invalidates the whole declaration, which is the documented cause of the
  transparent-background bug.

A failed **pre-launch** step aborts the launch, and the reason arrives separately as an
`environment_step_failed` AppEvent handled in `terminal-multitab.js` beside the `session_*`
handlers — the step's own window shows the error, but nothing in it explains why the tab never
started.

## Rule management forms

`agent-controller.js` owns the inline rule manager, full editor, and new-file wizard.
The Rules page displays **Rule files** below validation, with a searchable file list beside
the selected file's rules, enforcement controls, and Add rule action. **Refresh** and
**New rule file** live in that section's header; narrow screens stack the list and editor.
Add uses the same dialog in the manager and full editor; the full editor has explicit
per-rule Edit/Remove actions. **Back to Rules** from creation/details restores the selected
file through the parent route's `restoreRuleManager` data, consumed after that route loads.
Do not bind `go-back` locally: `app.js` already handles it globally, and a second listener
pops history twice.
The full editor keeps individual file cards visible above Rules, using each file's type
icon and filename. Large scopes scroll within the card grid. Display-name controls sit
beside the name and use Set/Edit display name; the value is a friendly searchable label
only, and does not rename `vc.rules.md` or change its path/scope.

Parameterized rules need their arguments before any write. File Lock and Directory Lock
use the shared `app.pickFileSystemEntry` with file/directory mode; `relativeRulePath`
converts the absolute selection relative to the declaring `vc.rules.md` directory and
rejects selections outside it. `Directory Lock('.')` includes that directory and every
subfolder; `/` is absolute and invalid. Keep Browse and these examples in Add and wizard
forms. `Check commit message for` requires a plain comma-separated list of forbidden
whole words/phrases (case insensitive), such as `WIP, fix later, temporary`. The frontend
materializes `Check commit message for: ...`; empty lists/entries, control characters,
and CSV quote wrappers are rejected. Backend write validation remains authoritative.

## Quick actions visibility

Agent and Quick Launch rows also offer **User message (optional)**, empty on each
opening. It is a `<textarea data-launch-message>` behind an **Add message** toggle
(`data-launch-message-toggle`, `aria-expanded`/`aria-controls`, VIBE-334); the panel's
click handler must handle that toggle before the branch that closes the menu. Expanding
adds `has-message` to the row, gives the input the full row width, and moves the same
Run button below the input in both visual and keyboard order. Collapsing restores Run
beside the name. Keep the persistent label and omit the helper paragraph. Enter
runs the row, Shift+Enter adds a newline, and a collapsed box still sends its text
(the toggle then reads **Edit message**). Opening focuses the first Run, not the box.
`launch-menu.js` passes it through `ai-agents-controller.js` and
`launch-api.js` as `userMessage`, separately from `initialPrompt`. The VS Code
bridge accepts the same bounded string. `{{user_message}}` is a reserved built-in
in template preview, shared help and caret suggestions. Manual preset launches
opt into `collectUserMessage` in the shared prompt-values dialog: if that token
appears and no nonblank message was supplied, collect a required User message
(maximum 8,000 characters) alongside any custom variables before queuing the run.
The controller forwards the returned `userMessage` separately for native terminals,
the VS Code bridge and the terminal picker. Cancel/Escape queues nothing.
Only the backend inserts
it (empty when omitted), or appends it if there is no placeholder. Never substitute
it in the browser and then send its contents through the backend template pass.

The top-bar Play menu (`launch-menu.js`) and VS Code Launch view use
`GET /api/v1/quick-actions/preferences`. **Manage quick actions…** opens the same
native dialog from either surface (`quick-action-preferences.js`); show/hide switches
save immediately with `PUT { key, hidden }` and notify the extension through
`__viberails_launcherChanged__`. Hidden items remain in the dialog for restoration.
Keys are `preset:<id>`, `action:<id>` or `script:<registration-id>` and survive renames.
The backend stores one GlobalCache row per shortcut in normal `state.db`, under
`ui.quick-actions.hidden.v1.`, avoiding lost updates between different shortcuts or
projects. Missing choices default to visible. This does not change definition Enabled,
project scope, signing, Board pickers or terminal-picker preferences. Retired definitions
and unsigned library scripts remain excluded from Quick actions. The AI Agents harness
tests both menu entry points, reloads, failures, restoration and narrow-screen layout.

## Customizable LLM Pickers

The shared Board launch-options editor places **Make Default For LLM** below YOLO.
It saves model, speed, effort, start mode and YOLO through root-only GET/PUT
`/api/v1/llm-picker/defaults/{cli}`. `LlmPickerPreferenceService` validates with the
normal launch builder and stores one `GlobalCache` row per base CLI in normal
`state.db` (`ui.llm-launch-defaults.v1.<cli>`); no schema change or CLI config write.
Worker, card-manager and board-manager selectors fill these defaults when changing
LLM or opening a new card. Saved options, including null for an explicit all-default/YOLO-off
choice, win on saved cards and managers; abort a
replaced editor's load and preserve edits made while a default request is pending.
Saved environments retain their own options and do not offer this action.

Rules and Quality Fix actions use inline selectors with the shared `assignee` picker context,
including Quick Launches and Agents. Selecting one remembers the choice across both pages; each Fix button launches directly without an intermediate dialog.
The page disposes its pickers on unload, and the inline quality report is destroyed with it.

`LlmPickerController` loads the resolved machine-wide catalog from
`/api/v1/llm-picker/preferences` before the initial view renders. It mounts the native selects,
owns their Tom Select instances, tracks mounted pickers, and refreshes them after a preference
save or reset while preserving current selections and search text. Each mount returns a disposer;
view/modal owners must call it when their select is removed.

The controller applies one of four contexts after the global ordering is resolved:

| Context | Items shown |
|---|---|
| `terminal` | Built-in CLIs (plain Terminal included) and Quick Launches; the only context with the **Manage quick launches…** footer |
| `assignee` | Built-in CLIs without the plain Terminal, Quick Launches and Agents (Board assignee and chat, reviewer routing, Fix launchers) |
| `multi-run` | Built-in CLIs only, excluding plain Terminal |
| `environment-provider` | Supported providers, excluding Terminal; ignores visibility preferences |

Consumers import the facades in `js/modules/pickers/` instead of touching the controller:
`llm-picker.js` (`mountLlmPicker` / `setLlmPickerValue` / `getEnabledLlmItems`) for the contexts
above. The Agent editor uses `environment-provider` through the shared form; the old
`worker-picker.js` facade is gone. Setups flagged `automationWorker` never appear in any launch
context — the server excludes them from the preferences catalog — and a regular setup with a
starting message is grouped under **Agents** (listed in `assignee`, hidden in `terminal`). The
catalog's `group` and `label` strings are the server's (`Base CLIs` / `Custom Environments`) and
are echoed back on save; `LAUNCH_KIND_LABELS` renames the groups at display time only.

Environments are scoped to a project. The list endpoint filters them, so `app.data.environments`
already contains only setups owned by this project. Legacy null or blank `projectPath` rows are
excluded, and the same ownership rule is enforced when resolving a saved launch.

Each environment also carries `workspaceMode` (0 project dir / 1 own clone / 2 fresh clone each
run) plus `workspaceSandboxId` / `workspacePath` / `workspaceBranch`, exported as `WORKSPACE_MODE`
from `environment-controller.js`. The Agent form offers the mode. The clone badge, the
Diff / Merge / Push row buttons and the Sandboxes card that showed a workspace clone left the UI
on 2026-10-11; the backend routes and the clone handling are unchanged.

The `terminal` context adds a persistent **Manage quick launches…** footer to its dropdown. Its
nested modal lists built-in CLIs and Quick Launches, changes visibility and within-group order
globally (Agents ride along in the save untouched), and offers **New quick launch** plus per-row
**Edit** and **Delete** (today's environment create / edit / delete; a server 409 stays in the
modal) and **Launch**, including hidden items, through the existing focused Web Terminal flow.
Launch never saves draft preferences or enables an item; custom environments are resolved by id
from the current catalog's environment data. Picker owners can pass `getLaunchWorkingDirectory`
to retain their terminal host directory; otherwise launch uses the project directory. A disabled
or out-of-context selection that is already referenced is reinserted with a `(hidden)` or
`(agent)` label so editing another field cannot silently clear it. The Environment provider picker deliberately has no customization footer, and Chat
History remains unfiltered so launch preferences never hide historical sessions.

### Flow: Launching a Custom Environment

1. User selects a Quick Launch from the terminal picker (or clicks Run now on an Agent card that has no Automation)
2. `startFromSelection()` creates a tab via `POST /api/v1/terminal/tabs`
3. `tab.instance.startSession(body)` calls `POST /api/v1/terminal/tabs/{tabId}/start` with `{ cli, environmentName, workingDirectory, title }`. The client **always** sends the project root here — if the environment has a workspace mode, the server swaps in the clone directory (`TerminalTabHostService.ApplyWorkspaceAsync`). Do not try to resolve workspaces client-side; a failed clone comes back as a 400 with the reason.
4. Frontend opens a WebSocket to `/api/v1/terminal/tabs/{tabId}/ws`
5. Backend spawns the LLM CLI directly in a PTY inside the tab's session (with isolated env vars for the chosen environment)

### Flow: Launching a Base CLI

1. User selects e.g. "Claude (default)" from dropdown (selection value `base:claude`)
2. Same tab-based flow as above: `POST /api/v1/terminal/tabs` then `POST /api/v1/terminal/tabs/{tabId}/start` with `{ cli: "claude", workingDirectory, title }` (no `environmentName`)
3. WebSocket connects to `/api/v1/terminal/tabs/{tabId}/ws`

Both base CLI and custom environment launches share one unified tab API; the only difference is whether `environmentName` is included in the start body.

Board lane Automations open **Terminal tabs**. All other triggers, including manual retries, open
**Native terminals**. The editor has no launch-location selector; older stored preferences remain
in place but do not choose the launch location. `runNow` still just POSTs, toasts and refreshes history.
Tab workflows run the ordinary `vb --job-run` child in a
recorded shell tab, retaining Worker workspace/arguments and script ordering. History shows a
copyable session ID and a full-workflow replay alongside individual Worker recordings.

Automation terminals live in a separate **robot/count** menu beside recently closed terminals.
The list shows running, starting and unavailable hosts, and hides confirmed completed agents.
Live entries attach on selection; Board links can still open retained completed output with
scrolling and copying. Restoring or receiving a launch event updates the menu without opening an
xterm/socket per run or stealing focus. Server-owned `jobRunId` and `automationName` classify the
entries across reloads; unavailable status must not be treated as completed. Ordinary close/undo
keeps its independent two-minute grace window. The root's cap is 100; at capacity it may reclaim
the oldest finished Automation host after the recording is finalized, preserving history.

### Flow: Run now on an Agent card / Launch in the Manage quick launches dialog

1. User clicks Run now on an Agent card with no Automation (Agents page) or Launch on a row of the Manage quick launches dialog
2. `launchInWebUI(envId, envName, cli)` calls `terminalController.launchInFocus(...)`
3. `launchInFocus` navigates to `terminal-focus` carrying one-shot `launchOptions`
4. `loadTerminalFocusView` mounts and binds the terminal manager, consumes those options, and calls `startTerminalWithOptions`
5. A fresh tab starts the selected environment. Project health remains terminal-free.

## Sandboxes (no UI since 2026-10-11)

The Sandboxes card and `sandbox-controller.js` were removed with the Agents / Automations / Quick
Launch split. `SandboxRoutes` and `SandboxService` are unchanged: an Agent or Quick Launch with a
clone workspace mode still creates and reuses sandbox rows through `EnvironmentLaunchService`,
and `DELETE /api/v1/sandboxes/{id}` still refuses an owned clone. Launching a terminal into a
directory is unchanged too: the focused terminal consumes the launch options, creates a tab
(`POST /api/v1/terminal/tabs`) and starts the session (`POST /api/v1/terminal/tabs/{tabId}/start`)
with `{ cli, environmentName, workingDirectory, title }`.

### Key Design Decisions

- **Backend spawns the CLI directly** — the frontend sends the CLI type + optional environment to the tab start endpoint; the backend spawns the LLM CLI in a PTY (no command string is sent to a shell by the frontend)
- **optgroups** separate built-in CLIs, Quick Launches and (for the Board) Agents visually
- **Value format**: `base:cli` vs `env:id:cli` enables easy parsing in `startTerminal()`
- **Navigation data** passed as object through `app.navigate()` (same pattern as agent-edit)

### API Endpoints

The terminal UI is tab-based. Each tab is a blank container until a session is started in it:

```
POST   /api/v1/terminal/tabs                  # Create a blank tab
GET    /api/v1/terminal/tabs                   # List tabs (and max tab count)
DELETE /api/v1/terminal/tabs/{tabId}           # Close a tab
GET    /api/v1/terminal/tabs/{tabId}/status    # Tab + session status
POST   /api/v1/terminal/tabs/{tabId}/start     # Start a CLI session in the tab
POST   /api/v1/terminal/tabs/{tabId}/stop      # Stop the session in a tab
WS     /api/v1/terminal/tabs/{tabId}/ws        # Bidirectional PTY byte stream
```

The blank tab the strip opens with ("Select LLM to launch.") is a real server-side tab, so it
survives navigation. Once an ordinary tab has a live session it is pruned without an undo window
(`selectBlankPlaceholderTabIds` / `pruneBlankPlaceholderTabs`): after `restoreTabs`, after a
Board/script tab is adopted and focused, and after a `forceNewTab` launch starts (VB-6Q8ZS-68). A
tab with a picked CLI, a user label, a pin, or an Automation viewer is never pruned.

The `start` body: `{ cli, environmentName?, workingDirectory?, title?, initialPrompt?, resumeSessionId?, resumeSummary?, makeRemote? }`.
The WebSocket URL accepts `?cols=&rows=` so the backend can resize the PTY before
replaying the session buffer (avoids the stale-geometry "double print" bug).

See also: [Services/Terminal/AGENTS.md](../Services/Terminal/AGENTS.md) for backend terminal service.

## Python script workbench

The script library is an explicit user library, listed with workflows on the Automations page
(New › Script, Import › Script from disk). New script includes display name, Global/Repo
scope, PIN on each run, and a destination folder (UI default `scripts/UserScripts/{project_name}/`,
using the current repository folder name, with the shared
folder picker). Add from disk registers the original file in place. The kebab's Script settings
edits metadata; removing an entry retains its file. API IDs, not display names, key the workbench,
run inputs and nav launcher. The controller retains `fileName` for runtime selection. Both the
workbench agent and script execution use the registered file's own directory. The old scripts
folder is never scanned and no legacy entries are backfilled.
**The agent pane** (`script-agent-pane.js`, VIBE-159) is the script's own xterm, built like the
run window: a title bar with the script's name, a CLI picker (the `terminal` picker context) and
Start / Connect / Restart / Stop, the xterm, and a status strip whose chip is the ordinary
`TabStatusController` (Thinking / Ready / Waiting for user input). There is no tab strip, and it
never mounts the Terminals page's panel. It hosts one `TerminalTab` with the pane standing in as
its manager, so every CLI's input handling and the snapshot reconnect are the Terminals page's.
The agent stays an ordinary recorded session (TokenSaver proxy, MCP, history): Start creates a
backend tab with `POST /api/v1/terminal/tabs?owner=script-agent:{id}`, and the Terminals page
skips every tab whose list entry has an `owner` (restore, adoption). `TerminalController`'s
`registerOwnedTab` routes that tab's session events to the pane instead of the Terminals toasts.
Opening the workbench reattaches to the script's running agent. Leaving only drops the xterm and
socket: the pane never deletes its host (review F3: its view can be stale, a Start may still be
landing, and windows share the owner's host), so a script keeps at most one idle host, reused by
its next Start, until the root exits. A host whose status is unavailable counts as live, and a
failed status read forgets the tab only when the root says it is gone. Start stays disabled until that first look at the tab list finishes,
waits for it, and refuses (with a retry message) when the list cannot be read; the server also
returns an owner's existing host, which the pane attaches to instead of starting another agent. A dropped socket asks the tab's status once: an exited CLI reads
Finished with its last screen, a live one offers Connect. **Start** appends the selected script's
absolute-path/read-and-wait brief and signing constraint to any resolved environment prompt and
uses the file's current directory, read through `getLaunchContext` at each Start so switches and
stable-ID renames cannot reuse an old path; shell starts omit the brief. A switch to another
script (Duplicate) mounts that script's pane; a rename relabels the same one. Covered by
`script-agent-pane.test.mjs` and the workbench suite.
Creation resolves the returned registration ID even when the server canonicalizes the destination.
A rename keeps that ID but must refresh the editor language and clear prior run output. Missing-file
recovery rechecks content after a library refresh: retained registrations do not prove a file exists.

- **View** `python-script` (data `{ name }`), module `js/modules/python-script-workbench.js`
  (`PythonScriptWorkbench`, constructed in `app.js`; Automation stays the highlighted nav
  entry and a duplicated tab lands on `automations`). Opened from a script row in the
  Automations list: the row's **Edit** button (outline-primary, first in the row) and the
  script name navigate here in every host; "Open in VS Code" is a secondary menu item
  when the extension bridge exists. Leaving without a stack entry returns to `automations`.
- **Script rows** live in the Automations list (see "Agents and Automations pages"); New,
  Import, the PIN and refresh sit on the page. Since VIBE-56 the signed library holds pwsh (`.ps1`), bash (`.sh`) and
  python (`.py`) scripts; the extension picks the interpreter, and every surface says which
  one through `script-runtimes.js` (row chip, workbench icon + "runs with", run-window title, launcher icon). New script has a **Runs with**
  picker kept in step with the file name (picking bash renames `script.py` to `script.sh`;
  typing `deploy.ps1` moves the picker; a bare name takes the picked extension). A workflow's
  script step picks from the same library (in-repository files) or the repository's own
  scripts. The API, view and class names keep their historical `python` spelling.
- **Layout**: Back bar (`data-action="go-back"`, bound globally) + identity/status pill +
  Run / Sign / kebab; a `.rules-section` card with Monaco for the selected script
  (`viberails-dark`, Ctrl/⌘+S saves in place; the shared model's language follows the
  loaded file: python, powershell or shell); an optional last-run drawer; a draggable
  splitter (`role="separator"`, Arrow keys ±24px); and the agent pane above, whose sessions
  start in the **selected script's directory**. **Side by side is the layout**: from 880px up
  (`isSideBySideLayout()` = the CSS `@media (min-width: 880px)`) the terminal is a grid
  column BESIDE the editor, full working height, and the (vertical) splitter sets its
  width — `--python-workbench-terminal-width`, persisted in localStorage
  `viberails.pythonWorkbench.terminalWidth`, ArrowLeft/Right. At desktop widths the
  `vb-python-workbench-active` shell bounds the flex chain to the available viewport;
  Monaco and xterm scroll internally so the terminal prompt stays visible
  even in short windows. The editor body reserves space for code; the last-run drawer
  shrinks and scrolls with a sticky collapse control. Exceptionally short windows can
  scroll the editor card independently. 880px is the floor at which both columns clear their minimums
  (`EDITOR_MIN_WIDTH` 380 + 12 + `TERMINAL_MIN_WIDTH` 320) and is deliberately low so a
  docked VS Code webview still gets columns; **only below it do the panes stack**
  (horizontal splitter, `--python-workbench-terminal-height`, localStorage
  `viberails.pythonWorkbench.terminalHeight`, ArrowUp/Down; the floor drops to 180px on
  viewports ≤ 720px tall). The editor has no file rail or chip strip; use **Back** to the
  Automations list to select another script or create one. The shell class
  `vb-rules-workspace-active` is applied to this view too.
- **Shared flows**: signing (PIN prompt), revoke, rename, delete, duplicate, copy path,
  run and `saveContent` are public methods on `PythonScriptsController`
  (`app.jobController.pythonScripts`) that work unmounted; the workbench follows list
  updates through `onStateChange`. First signing-PIN setup prompts for the remote access password or PIN
  or a fresh dashboard confirmation code. Server-provided `requiresWritePin` prompts for the
  signing PIN on external saves/renames; cancelling sends no mutation. PINs/proofs stay in
  local call variables and never enter controller state. New files stay inside UserScripts
  or the current repository. **Run** everywhere opens the private script terminal below,
  refusing unsigned or unsaved scripts. `runInTerminal` remains a compatibility alias.

## Python script run window

- **Module** `js/modules/python-run-window.js` (`PythonRunWindow`), shared by the Scripts row,
  workbench and nav launcher. `PythonScriptsController.runWindows` owns one window per script.
  Styles are `.vb-run-*` and `.vb-script-terminal-layer` in `style.css`.
- **Private PTY**: xterm connects to the authenticated root-only
  `/api/v1/python-scripts/run/terminal/ws`. It runs the signed interpreter directly, separate from
  main terminal tabs, agent sessions, recordings, history and remote sharing.
- **Input** goes straight to the PTY as binary frames, so `input()`, `getpass`, `Read-Host`,
  live output and Ctrl+C work. There are no remembered argument/stdin fields. Legacy localStorage
  run-input values are ignored, not read, migrated or deleted. Nothing is recorded by this runner;
  scripts still control whether their own terminal input is echoed or written to files.
- **Run PIN** uses the shared masked prompt before each required launch. Cancellation starts
  nothing; fields and launch closures release the PIN after use. Never store it in window state.
- **Minimize** hides the floating, nonmodal window and creates a restore button with live status.
  The socket and process keep running without a run timeout; ordinary SPA navigation and other
  dialogs do not dispose them. Restore reuses the same terminal and never launches again.
- **Stop** terminates the process tree and waits for acknowledgment. **Close**, page unload,
  connection loss and backend shutdown terminate it too. Run again creates a fresh PTY.
  Output stays only in the open window's bounded xterm scrollback; closing disposes it.
- **Keys** are passed to the program while xterm is focused. The window does not trap focus or
  block the page. Escape from its title-bar controls minimizes it.
- The older captured HTTP run and main-tab interactive APIs remain compatible for callers;
  the Scripts UI uses neither and does not call `recordRun` for private terminal output.
- **Signed scripts** remain available for human-initiated runs. The dashboard has no
  option to expose them as MCP tools.
- **Live reload**: while mounted and visible, `GET /api/v1/python-scripts/content` is
  polled every ~4s (and on focus / visibilitychange); a new `version` swaps the text
  preserving cursor + scroll when the editor is clean, or raises an inline banner
  (Reload / Keep my edits) when dirty. Stale saves (400 from the server) show the same
  banner; a file deleted on disk offers "Re-create from my edits". Never polls while a
  save is in flight; everything stops in `unload()`.
- **Guards**: an app navigation guard (retry-replay via `confirmDialog`) and
  `beforeunload` protect unsaved edits. `app.js` no longer treats Escape as Back / close
  modal when the key was already handled or its target sits in `.xterm`, `.monaco-editor`,
  `input`, `textarea`, `select` or `[contenteditable="true"]` (Claude Code uses Esc to
  interrupt).

---

*Last checked: 2026-09-01T00:00:00Z by Codex*

## Notifications and session replay

`toast-service.js` keeps the shared notification entry point and stacking library, using compact,
opaque cards in the shared app palette. General settings has no notification appearance picker;
the retired browser preference is ignored and left in storage for older versions. CSS owns
the palette and compact spacing; toasts retain escaped content, hover pause and manual dismissal.

Session/history/Board/Automation replay uses `session-replay/viewer.mjs` through
`js/modules/session-viewer.js`. See [the component contract](session-replay/README.md) for mounting,
data adapters, lifecycle, mobile readable snapshots and explicit syncing to the website and lab.
Each instance owns an isolated document and must be disposed when its host closes. The old
`session-replay-playback.js` remains a legacy helper; the shared viewer owns the current replay clock.


### Board Automation activity

Saved cards also expose **Run automation** in this rail. `board-card-automations.js` owns its
project workflow selector, submit guard, inline queued/failed runs and abortable catalog reads.
It uses the saved card without saving or replacing editor drafts. Close/replacement/unload
dispose it alongside the card pickers; the existing activity refresh updates it. New cards show
a Save-first hint. The two `/cards/{card}/automations` endpoints resolve both the card and job
within the server-derived project; card-originated runs open terminal tabs and keep the card
link in their immutable run trigger. Linked recordings use the existing open/replay rail.

Board tags are hidden: no tile chips, editor field, or tag filter. Ignore legacy saved tag filters
and omit tags on card saves; keep stored tag data and API compatibility. The discussion controls
have their own section away from Start work, ordered question, shared agent picker, then
**Start discussion**, with explanatory text associated with the question.

The card editor groups linked recordings into Sessions and Automations (`session.isAutomation`),
with separate counts and the same live-terminal/replay/remove actions. New Automation links carry
an `automation` origin; older recordings are identified by their project-scoped JobRuns recording
IDs through `IBoardStore`, so renaming a recording does not change its group. List/detail responses
include `hasActiveAutomation`; cards show the Environment UI's `fa-robot` icon blinking alongside
the live-session border. Reduced-motion preferences disable the animation.
Running Job state supplements local tab liveness, so another root (including Debug) can see
the card's active Automation. Clicking that icon focuses a local Automation tab when available;
otherwise a running run explains that its terminal belongs to another VibeRails window. The
workflow shell and its Worker have separate recordings but belong to one run.

While Board is mounted, a ten-second visible-page poll and window focus/visibility events refresh
card summaries, lane membership, counts and filters. `refreshBoardSnapshot` reloads only the
previously loaded depth of completed lanes, with fresh continuation tokens, and skips stale or
inconsistent responses. Paging, dragging, navigation and explicit refresh cancel it. Lane scroll
positions and editor drafts survive. The activity endpoint still batches loaded IDs (at most 100)
and session lifecycle events update badges promptly. The open editor refreshes sessions and
Comments with their attachment/commit metadata, rejecting reads made stale by local rail changes
and deferring updates during uploads/saves. Fields, pending uploads and composer drafts survive. Unload disposes subscriptions, timers and requests.
The editor no longer shows the YOLO warning text; YOLO remains an explicit checkbox.
Priority and Points sit beside Type, with Tags under Advanced. Saves send only changed fields
so existing values survive unrelated edits.

Card labels use `displayId || key` through `board-card-label.js`; `key` remains the immutable
identity. Board settings edit `displayPrefix` for future cards (only a changed value is sent; an
emptied field sends `''`, which returns the board to the repository default). A saved card's
sidebar identity section edits the individual display ID and shows the permanent key.
Advanced holds Checks, the Agent context measurement and History. Both IDs remain searchable,
including in chat history, which shows the display ID and keeps the key in the tooltip. New-card links live on the editor's draft card
and are sent as `linkedCardIds` only on Create; link search and disposal retain generation guards.

### Agent completion and Automation navigation (VIBE-9)

VIBE-78: `agent_terminal_closed` removes the agent's exact tab/session after the backend has
finalized its recording. A standard informational alert dismisses automatically after five
seconds and explains that the agent called
`end_agent_session` and points to Replay/linked Board cards. The same closed-tab guards reject
late restore/adoption responses, and pending close/undo timers are cancelled. Session completion
or socket disconnection alone never closes an ordinary tab. No status line is written to xterm.

The blinking robot on a Board tile is a button that focuses the active Automation session.
Its lookup ignores responses after navigation. Ordinary working-agent selection is unchanged.
The terminal manager consumes `automation_terminal_closed`, disposes an open viewer, selects an
ordinary tab if needed, and remembers closed IDs so an older list response cannot restore them.
VIBE-34 automatically closes confirmed completed Automation hosts after their recordings finish
flushing, and emits the existing closure event. Dismissal, capacity reclamation and child exits
also emit it; a viewer socket disconnect alone never removes a host. Snapshot loads are lazy,
guarded against navigation/session changes, and never open a socket or enable terminal input.
The terminal robot group now hides confirmed finished agents (VIBE-18 follow-up): a successful
status read reports `hasActiveSession=false` with a recorded `sessionId`. Starting and unavailable
hosts stay visible. Completion events and the ten-second status poll refresh the list and badge;
the group closes and disappears when empty. Focus moves to a remaining agent or Add terminal.
Board session links still open retained recordings after the host closes. Stored recordings
remain available; ordinary terminal hosts and active or starting Automation hosts stay open.
Automation descriptions are optional, escaped, limited to 2,000 characters, and included in
editor saves, recipes and repository imports.
