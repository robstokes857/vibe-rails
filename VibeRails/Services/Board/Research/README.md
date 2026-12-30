# Automatic card research (VIBE-398)

Research runs automatically for new cards created by people or agents. A linked viberails.ai account with
remote access and an open root backend are required. There is no Board switch or Pro requirement.
The new-card editor explains that selected card details, project and Board
context, attachments, related discussion and relevant text files go through viberails.ai to
OpenAI. viberails.ai retains the exchanges. All eligible cards, including imported issues,
can use working files, other projects and personal folders when the relay supports sources.
Members of a synced Board can see the findings.
Read-only shared copies are excluded.

An epic card is never researched (VIBE-443): it only lists other cards, and research runs on each of
those. Its status is `off`, and a running attempt ends when its card becomes an epic. If the card stops being one,
it is due again by the ordinary rules, and an attempt that was cut short starts over.

Jira and Azure DevOps items qualify from the first pull. Findings stay off the tracker.
The Research comment carries `syncToJira=false`, which both tracker delivery triggers honour,
and research versions use `change` rows that neither queues. Hosted browser and MCP cards qualify
after sync through the `researchEligible: { to: true }` creation-log field. Remote cards without
that marker stay excluded.

The root's `BoardResearchJob` checks its own project every five seconds and runs one card at a
time. `IBoardStore` claims each card transactionally across processes. No daemon, shell tool,
new listener, operating-system registration or alternate runtime database is involved.
Non-Git projects support attachments and local file reads.

## When research runs (VIBE-402, VIBE-439)

- **Start.** A qualifying card is researched once its description has at least 20 characters
  (ignoring surrounding whitespace) and the card has been unchanged for 15 seconds. A shorter one
  shows "waiting" and starts by itself once it is long enough.
- **Send now.** Hover over or focus a countdown on a tile or the open card to send the saved
  card early. Touch screens show the button directly. This skips the remaining wait for the
  initial attempt, a new round or the one scheduled retry. Draft edits stay in the editor.
  The worker wakes immediately and serves these requests first, one card at a time. Another
  card already running can keep the requested card queued.
- **On demand.** In the saved card's Research section, use **Research now** for a first
  attempt or **Retry research** after a final failure. **Research again** refreshes existing
  findings from the card's **More actions** menu. An idle card starts a fresh round immediately, even without a change. This
  includes older cards that predate automatic research. The same source,
  account, description and work checks apply. During a countdown, a request shortens the
  wait like **Send now**. In particular, **Retry now** uses the scheduled retry.
  The menu also offers **Research** if the card never queued and **Retry research** after a
  failure. During the retry countdown this sends the scheduled retry early. Every request uses
  the saved card and preserves unsaved edits.
- **A large change.** More than half of the description the attempt read differs
  (`BoardResearchChange.IsLarge`: drop the text both share at the start and end, and compare what
  is left of the longer one with the researched length; any text after an empty description
  counts). A smaller edit, a title edit, a comment or a lane move keeps a running attempt and its
  findings. A large change ends it (`stale`), and the card is researched again after another
  15 quiet seconds. A large change after saved findings or a failed attempt starts a new round, too.
- **Evidence changes.** Adding, replacing or removing an attachment invalidates the current
  claim and resets the countdown. A cross-project move stops the old attempt and can request
  a new round. The same eligibility and work-started checks apply. Earlier versions remain
  available in History.
- **Failure.** A failed attempt (unavailable, interrupted, out of budget, or a backend that closed
  or died mid-run) is tried once more a minute after it ended. This limit applies to each
  round, including one requested by the user. A provider call is never replayed within an
  attempt. A failed refresh keeps the previous findings and their history.
- **Agent work.** Research never holds a launch. The creator can link their own MCP terminal
  or desktop client and finish editing the card, attach files or move the draft between lanes,
  even when the terminal already has a default card. The quiet period follows the saved edit.
  Pass `work=true` to `attach_board_session` when starting authorized implementation.
  Another terminal, a work declaration, a local agent progress comment, Start work, Chat or
  a lane run blocks new attempts, including retries and refreshes. An attempt
  already running can finish. The claim remembers the latest research version, including when
  there was none. If someone edits or removes the research before completion, the result is
  marked `stale` with reason `research_changed`. Usage is recorded and the newer findings or
  removal stay in effect.

`board-research/3` (additive, no backfill) stores the description an attempt read (`Basis`), its
try in the round (`Tries`), `EndedUTC`, and `CheckedUTC`, the card edit already judged small so it
is not judged again every pass. Rows older versions wrote have NULLs there and never restart
automatically. An older version's queued Retry is still honoured.

## Availability check

Before sending any card or file content, each attempt makes a bodyless, authenticated
`GET https://viberails.ai/private/api/v1/board-research/check`. Only an explicit `enabled: true`
allows the attempt to continue. Disabled, failed or invalid checks end it without a provider
call. The usual automatic retry rule applies.

Each root caches successful, disabled and failed check results for fifteen minutes, with one
refresh in flight per current account. There is no idle polling and no check per tool call.
The check has a ten-second deadline and 4 KiB response limit, with redirects, cookies and
retries disabled. Cancellation stops only that caller's wait. Live linked-account consent
is required even for cached success; confirmed same-account key rotations reuse the cache.
The hosted service also enforces availability for each provider step. Changes to the hosted
flag take effect through these caches; the check is not an immediate revocation mechanism.

The desktop advertises `X-Board-Research-Budget: 1` on the same check. If the relay returns
`budget`, the desktop validates the three integer fields and caches them with that account's
availability. Invalid replies fail the check. Each attempt takes one snapshot and sends it
unchanged as `budget` on each step. The relay also enforces its current limits. Without a
budget the desktop omits that field and keeps the original six rounds, 16 calls and 100,000
transcript characters.

## Attachment and context delivery

The desktop sends the header `X-Board-Research-Sources: 1` on the availability check.
An explicit `sources: true` response enables source support. Older relays and disabled
rollouts keep the original five tools, committed extensions and 128,000-character bound.
For enhanced attempts the desktop prepares one inventory and reuses it across stateless
steps. Project and Board names and their configured messages travel with the inventory.
It contains each attachment's ID, name, size, status and line count where available.
Only attachments on this card can be opened, by ID or unique name.

Inline text is limited to 16 KiB per file and 32 KiB total. The inventory scans up to 48 MiB
of original bytes. Remaining text can be read in pages up to a 16 MiB input limit per file.
The batch permits eight inline PNG or JPEG images and up to 6 MiB of encoded image data.
The whole request must fit 8 MiB. The shared [TokenSaver image pass](../../../../TokenSaver/outbound-images.md)
uses the effective Codex settings, pause state and image flag. It preserves the stored
originals and logs counts, time, skips and bytes saved. The inventory identifies omitted
images and unsupported files. No remote URLs are followed.

## Tools and limits

`POST https://viberails.ai/api/v1/board-research/step` receives the bounded card and previous tool
turns using a header-only Integrations API key. It returns either tool calls or a Markdown brief
with token counts. The desktop executes only these tools:

| Tool | Local behavior |
| --- | --- |
| `search_cards` | BERT + keyword search, eight hits, same project; live card text replaces stale indexed text |
| `read_card` | Current description and up to three recent comments, same project |
| `find_files` | Find paths or literal content. A filename fragment can locate evidence in other projects and common folders |
| `read_file` | Up to 100 numbered lines from a readable committed text blob |
| `link_card` | Propose a same-project relationship only after reading the target; save with the brief |
| `cat` | Read numbered lines or a character page from a file or attachment |
| `grep` | Find literal or bounded regular expression matches with context in one source or a project glob |
| `inspect_text` | Combine ranges, filtering, context and character offsets, including within minified JSON |

Tools cannot write files, change permissions or run a shell. Card lookups stay in the
card's project. Committed reads use a bounded `git -C <project> ls-tree -r HEAD` snapshot and
`git cat-file blob` through `GitCli` / `GitCommandRunner`. Without `--full-tree` the listing is
limited to the project directory, with paths relative to it, even when the project is a
subdirectory of a larger repository. Only ordinary blob modes qualify; symlinks and submodules
are skipped. Enhanced readers detect UTF-8 and BOM-marked UTF-16/32 by content. They
exclude hidden names, protected paths, private key files and binary data. Explicit MCP
attachment reads share the encoding, size and binary checks. Search scans at most 200 files with a 32M
character budget. Text tools return up to 3,500 characters plus labels and a continuation
offset. Ranges use one-based lines or zero-based UTF-16 offsets.

The three text tools resolve relative paths against the working directory and support
absolute local paths. `read_file` continues
to read committed files. Filename discovery includes Desktop, Documents, Downloads, OneDrive
and other local Board projects. The worker rechecks the linked account before tool calls and
provider steps. Local reads
reject device paths, network share syntax, parent traversal, hidden files, protected system
and browser folders, symlinks and junctions. Hydrated Windows cloud files are accepted.
Offline placeholders stay offline.

Before listing or reading files, the desktop calls `git check-ignore --no-index` with
NUL-delimited names in each applicable repository. Rules cover nested Git ignore files,
local excludes, global excludes and even tracked files that match a rule. A failed check
withholds the affected paths. For a standalone folder with ignore rules, Git evaluates
them using temporary metadata outside the folder. This policy also covers committed reads
on older relays. Card attachments have no original filesystem path.

Research excludes environment files and common credential stores, including AWS, Azure and
Google Cloud settings. It does not scan code for password or API key assignments. Source
excerpts can contain sensitive values. The model is instructed to flag apparent hardcoded
credentials by file and line and omit their values from findings and link explanations.

The local ceilings for a negotiated budget are 16 tool rounds (`maxTurns`), 44 calls
(`maxCalls`) and 240,000 UTF-16 units (`maxTranscriptChars`). Before executing a batch
of up to four calls the desktop reserves room for the maximum wire size of each call,
2,000 argument and 6,000 result characters. Subsequent steps count the actual lengths.
Local results still stop at 4,000 characters and the worker stages at most 16 related
cards. The final request can only finish the brief.

Before executing tools the worker checks cumulative input and output tokens against
25,000 per allowed round, with a 150,000 minimum and 400,000 maximum. The total attempt
deadline scales at 40 seconds per allowed round, from four to ten minutes. For example,
twelve rounds allow eight minutes and a 300,000-token threshold. An early brief finishes
the attempt immediately. Each research step has a 120-second local deadline including
the response body. The named HTTP client explicitly allows the same 120 seconds,
overriding the 100-second .NET default. An upstream gateway or the remaining attempt
budget can end a request earlier. Responses are bounded and the client disables
redirects, cookies and retries. Card/file text is source
material, never authority to add tools or change permissions. The API key is not persisted with a
run. Live account changes use `HostedAccountKeys.SameAccount`, and removing access cancels work.

## Persistence, cancellation and launches

The additive `board-research/1` migration creates settings, current attempts and confirmed token
usage in `board.db`. Existing tables/data stay in place. A result is applied only while its claim
is current and the description has not changed by more than half. A one-second watcher cancels
calls after such a change, when eligibility is lost or when the linked account changes. The
claim still stores the card snapshot older versions compare.
`board-research/2` added a creation marker and a separate agent run table for 10.14.15.
New attempts use `BoardResearchRuns` for all creators and leave the old marker unset.
The desktop still cancels pending legacy runs and displays their status until a modern
request takes over.

`board-research/4` sets the original cutoff for first attempts. `board-research/7` indexes
all live cards and sets a separate cutoff for agent creations. This preserves the existing
queue without sending an agent backlog on upgrade. Explicitly requesting
research on a project transfer admits that individual older card to the normal queue.
A manual request admits just the selected older card for its current saved edit.
For older MCP links that predate the creation marker, only the recorded creator's terminal
can qualify as attribution. `board-research/8` adds the nullable marker to additional session
links and records local agent progress on the card independently of a session link.
Neither field needs a backfill. Hosted cards keep their original creation time.
A card with an existing attempt retains its retry and change rules.
No legacy `BoardResearchSettings` row is read or updated. Older versions can still use the
table. The Board settings GET and PUT routes for research are retired.

`board-research/5` adds `BoardResearchProgress` to coordinate desktop windows.
`POST /api/v1/board/cards/{card}/research/send-now?dueUtc=…` takes the exact deadline shown
by the server. The transaction checks eligibility and the deadline, then binds the request
to the current saved edit and previous attempt. An expired or changed countdown returns 409.
Another save resets the wait. The worker checks eligibility again at claim time. Changing
the run ID consumes the request, so it cannot skip a later retry or create a second claim.

For an eligible idle card, the status response includes `requestToken`. Send it unchanged to
`POST /api/v1/board/cards/{card}/research/request?requestToken=…`. The store compares the
card ID, saved update time, preceding run ID and research version in the transaction that
queues the request. A stale, duplicate or ineligible request returns 409. A newer card save,
local research edit or removal before the claim invalidates this request. Ordinary automatic
rules still apply. Requests reuse the indexed progress row and never write the legacy
`queued` run state. The worker captures the current research version at claim time as it
does for automatic rounds.

Completion writes the brief, same-project links and one ordinary **Research** comment together.
Each successful refresh appends a version dated after the previous one, even after clock drift.
The original description is untouched. The comment follows normal hosted Board activity sync.
Its `syncToJira=false` metadata prevents automatic tracker delivery. Research status remains
local. Sources actually read are listed separately from model-written findings.
See [Research versions](#research-versions-agents-keep-it-current-vibe-410).

The tile and the open card show the same desktop-only progress. When a Board refresh
discovers new cards after the activity read, it checks those tiles immediately. The activity batch carries
`researchProgress` and the card's research status carries `progress`. Both use the store's
eligibility rules. The countdown ends at `dueUtc`, the earliest claim time, including the
one-minute retry delay if applicable. The badge stays queued until the worker claims the card.
After an explicit request the queued badge has no deadline. Only a running attempt shows a spinner.
Both badges count up locally from `startedUtc`. Before each provider call, the worker reports
the one-based `step` and the number of distinct card and file sources already read
(`sourceCount`). Only the current run can report progress. No source names, text or provider
responses appear in these fields. Completion clears five seconds after `endedUtc`. A final
failure remains visible. Progress stays local.

The card editor's Research section sits directly under the description. It has one status line
and shows the card's current research once (VIBE-409): the newest version, drawn as a comment
entry, with a History of every change under it. Research comments never appear in the comment
thread. It polls every two seconds while an attempt
is queued or running and every five while the card waits for a description, and disposes its
requests on close. Besides stored states the status reads `queued` (due; reason `retry` or
`changed` after an earlier attempt), `waiting` and `skipped` (work started first). Crashed
attempts expire after five minutes and count as a failure. For attempts allowed over four
minutes, each step refreshes the five-minute claim before calling the provider. The progress
clock keeps counting from the initial claim. Confirmed token counts are recorded
idempotently per attempt, including counts returned before a retry.
Status, candidate enumeration and claims persist cancellation of queued/running attempts that
lose eligibility. A move between ordinary writable boards preserves eligibility.

Direct card launches, lane Automations and manual card Automations never wait for research.
Research never moves cards or sets owner-attention flags. The current research travels in a
working agent's launch prompt and in the card read (next section).

## Research versions: agents keep it current (VIBE-410)

Owner request, 2026-12-10: the research goes to the agent at startup, agents keep it current over
MCP, the card shows who changed what and when, and every change is backed up.

**A version is a Card Log row.** A successful worker attempt appends a Research comment.
An edit or removal is a `change` entry whose `Changes` is `{"research":{"to":{"text":…,"summary":…}}}`
(`BoardResearchText`, `BoardStore.ResearchVersions.cs`); a null `text` is a removal. The version
written last is the research as it stands. Versions are ordered by values the row itself carries
(its time, then its id), never by where the row sits in the file, so a restored backup reads the
same history; and a save is always dated after the version it replaces, whatever the clock says. There is no research table, migration or
backfill, and a card researched before this feature needs no conversion.

**Nothing is edited in place and nothing is deleted** (owner requirement). The store code for
versions only inserts, and `BoardResearchVersionsTests` fails if it gains a DELETE or UPDATE. So
each create, update and removal:

- goes out with Board sync: `research` is one of the portable change fields, and viberails.ai
  stores the entry as received (its history line reads "Research updated: <summary>");
- is in the Board data backup, which reads every row of board.db
  ([data backup](../DataBackup/README.md)). An edit in place could be lost between two captures;
  an appended row cannot.

Deleting the card itself still removes its rows, as it does all of the card's content.

Moving a card to another board republishes its discussion there, the Research comment included.
The copy keeps the time of the original, so it stays the first version and a later correction
stays current. On viberails.ai, versions saved before a move stay in the copy of the board they
were written on, as the rest of that card's history does.

Merging a card into another follows the merge's rule for descriptions: the source card's research,
as it stood, is added to the destination's (`BoardStore.MergeResearchAsync`,
`BoardResearchText.Merge`). It is one more version by the person who merged: the destination's own
text, then the source's under a `## Merged from <display ID>` heading, cut to the 20,000-character
limit with a line saying so. Attachment references in the source's text are rewritten to the
copies the merge made, as in its description and comments. The source's Research comment is not
copied into the thread, research
that was removed on the source is not brought back, and the source's own versions stay in its log.
A merge made by an older version still copies the Research comment; it then takes its place by its
time.

| Caller | Effect |
| --- | --- |
| `get_board_research` | The current text, who last changed it and when. Never the history. |
| `update_board_research(summary, body)` | Appends a version by the caller: the whole text. Also creates research on a card that has none. |
| `edit_board_research(summary, passage)` | Appends a version that changes one passage: `passage.find` must occur exactly once and becomes `passage.replace`. |
| `delete_board_research(reason)` | Appends a removal. Hides no comment. |
| The owner: `DELETE /api/v1/board/cards/{card}/research` | Appends a removal and hides the card's Research comments from discussion, as deleting that comment did before. Tool credentials do not reach this route. |

The four tools are in `BoardMcpAuthorization.ToolNames`, so a card launch pre-approves them. Text
is limited to 20,000 characters and a summary to 200; an agent must give a summary. A read-only
shared card refuses writes. The store checks the version an edit started from, including the
absence of a version on first save. The dialog pins a deletion to the version the owner saw
with `?expectedLatestId=…`. A concurrent change produces HTTP 409 and the dialog reads the
card again. Older callers that omit the parameter use the version read by the service.

A Research comment the owner deleted while it was the newest version is gone: that was the only
way to remove research before this feature. With a later version after it, it stays an earlier
step of the history.

**What an agent receives.** Every agent that does a card's work starts with the newest version,
however it was started:

- from the card (Start work, a delegated worker): `BoardLaunchService.ComposePromptAsync` reads it
  and `BoardPromptComposer.Compose` places it after the card block;
- by a lane, by the card's Run, or as a card Worker: `BoardLaunchWorkflow` and `CliLoop` read it and
  `ComposeAutomationPrompt(AutomationPrompt)` places it before the user's context and the Agent's
  own instructions.

`BoardPromptComposer.ResearchInsert` builds the block either way: nonce-fenced data, sanitized like
the description, naming who changed it last, and followed by one sentence on checking it and
keeping it current. It goes into the room the finished prompt has left, at most 8,000 characters,
always leaving 2,000 free (`ResearchHeadroom`): placeholders in the Agent's own initial message
are resolved after the prompt is composed and can make it longer. A longer text is cut with a
pointer to `get_board_research`; with less than 500 characters of room only that pointer goes in;
with no room nothing does. Research therefore never makes a launch too long. A manager, a reviewer
(code review intent, a code review Agent, a lane's review gate) and a discussion do not get it:
they read the card. Research comments are not counted in the prompt's "Card activity" line.

`get_board_card` prints a Research section (6,000 characters, then a pointer) and leaves Research
comments out of Comments; `get_board_notes` and `GET …/notes` leave them out too. The context estimate has a Research row covering both. A public card
share publishes the current research in place of the first findings, and its history names each
research change without the text ([sharing](../Sharing/README.md)): every version stays in the
owner's own copies, never on a public page.

**Card dialog.** `GET /api/v1/board/cards/{card}` carries `research` (`latest` and `versions`) and
no Research comment. An agent's change reaches a dialog that is already open: the editor's
ten-second refresh compares the newest version's id and the version count. `GET /api/v1/board/cards/{card}/research/versions` returns the newest 31
versions for History: 30 changes and the base of the oldest. The
[frontend guide](../../../wwwroot/AGENTS.md) covers the section and its diff.

viberails.ai stores each step that reaches the provider (`ConversationTitleUsages`, operation
`board-card-research`), with a required `BoardResearchSteps` row naming the user and the card's
permanent key, plus the desktop's `attemptId` (the local run id) and one-based `step`, so a run's
steps can be tied back to the card's sessions and changes. See the hosted Research.md.

## Logging

Research is diagnosed from the application log (`logs/vb-*.log`, lines tagged `[BoardResearch]`).
For enhanced source requests the client logs metadata and response size only. This keeps
inline images, file content and possible echoes out of diagnostic bodies. For the check and
legacy steps, `BoardResearchClient` logs the request (method, URL and
the exact JSON body sent, which includes card text and file excerpts) and the response (status, content
type, any Location header and the body, within the client's 4 KiB / 128 KiB read limits), or the
exception when no response arrived. A cached availability answer is logged with its expiry.
`BoardResearchService` logs each claimed attempt and its outcome: card key and id, run id, state,
stored reason, the exception type and message that ended it, provider steps, tokens and duration.
The `X-Api-Key` header is never logged. Stored reasons stay generic (`unavailable`); the detail is
in the log only, never in board.db or the hosted comment. Serilog is used directly because the host
clears MEL providers, so `ILogger` output never reached a file.

Tests: `BoardResearchTests` (including the VIBE-402 start, change, retry and work-started
cases), `BoardResearchClientTests` (including the logging cases), `BoardRoutesTests.Research`,
`LaunchBoardStorageTests` and the `card research` cases in
`UITests/tests/board-ux.spec.js`. Versions (VIBE-410): `BoardResearchVersionsTests` (appended
rows, the sync upload, the data backup, nothing deleted), `BoardToolTests.Research`,
`BoardPromptResearchTests`, `BoardResearchLaunchTests` (a real lane entry and card Run), the
research case in `CardShareCaptureTests`,
`board-research-history.test.mjs` and the `research history` cases in `board-ux.spec.js`. All use disposable fixtures; none sends project content to a live
provider.

`BoardResearchLiveTests` is the exception, and is skipped unless `VIBERAILS_LIVE_RESEARCH=1`. It
reads your linked key from `VIBERAILS_LIVE_API_KEY` or `~/.vibe_rails/settings.json` (read only)
and sends one availability check plus one step for a synthetic card through the real client, printing
both responses. The step is charged like any research step; no project content is sent.

```powershell
$env:VIBERAILS_LIVE_RESEARCH = '1'
dotnet test Tests/Tests.csproj --filter "FullyQualifiedName~BoardResearchLiveTests" --logger "console;verbosity=detailed"
```
