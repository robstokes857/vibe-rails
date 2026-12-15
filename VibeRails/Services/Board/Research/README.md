# Automatic card research (VIBE-398)

Enable **Automatically research new cards** in Board settings > General. It is off initially.
The disclosure covers sending selected card details, related-card discussion and committed text
files through viberails.ai to OpenAI, and retention of those exchanges by viberails.ai. A linked
account and an open root backend are required. Enterprise instructions are a later feature.

Only human-created cards newer than the latest enable time qualify. Agent-made cards never do
(owner decision, VIBE-402, 2026-12-09): an agent that makes a card has usually done the research
already, or does it then. Old cards and imported shared boards do not qualify either.

Items pulled from Jira or Azure DevOps do qualify (owner decision, 2026-12-11): a pull creates a
human-made card (`AgentMade = 0`) on the dedicated tracker board, and research follows that board's
own switch. A board a Connect creates starts with research off, so its first pull is never
researched; once the switch is on, only items pulled after that are. A board that became the
dedicated board itself (`CanTakeOverBoardAsync`) keeps its setting, so with research on, its first
pull is researched one card at a time. Moving an import to another board follows that board's
switch, like any card. The findings stay local: the Research comment carries `syncToJira=false`,
which both tracker delivery triggers honour, and a research version is a `change` row, which
neither queues. Hosted browser creation carries the additive `researchEligible: { to: true }`
creation-log field; after ordinary sync the desktop treats it like a new local human card. Hosted
MCP creation does not carry it. The marker never enables research without the local Board setting.

The root's `BoardResearchJob` checks its own project every five seconds and runs one card at a
time. `IBoardStore` claims each card transactionally across processes. No daemon, shell tool,
new listener, operating-system registration or alternate runtime database is involved.
Non-Git projects are supported; their file tools have no committed sources to return.

## When research runs (VIBE-402)

Owner decisions, 2026-12-10: research is automatic. There is no Retry or Cancel button or route.

- **Start.** A qualifying card is researched once its description has at least 20 characters
  (ignoring surrounding whitespace) and the card has been unchanged for 15 seconds. A shorter one
  shows "waiting" and starts by itself once it is long enough.
- **A large change.** More than half of the description the attempt read differs
  (`BoardResearchChange.IsLarge`: drop the text both share at the start and end, and compare what
  is left of the longer one with the researched length; any text after an empty description
  counts). A smaller edit, a title edit, a comment or a lane move keeps a running attempt and its
  findings. A large change ends it (`stale`), and the card is researched again after another
  15 quiet seconds. A large change after saved findings or a failed attempt starts a new round, too.
- **Failure.** A failed attempt (unavailable, interrupted, out of budget, or a backend that closed
  or died mid-run) is tried once more a minute after it ended. After that only a large change
  starts it again. A provider call is never replayed within an attempt.
- **Agent work.** Research never holds a launch. Once agent work starts on the card (any linked
  session: Start work, Chat, a lane Automation or an agent attaching; desktop agent activity; or a
  lane run that began), nothing new starts: no first attempt, retry or re-research. An attempt
  already running can finish. The claim remembers the latest research version, including when
  there was none. If someone edits or removes the research before completion, the result is
  marked `stale` with reason `research_changed`. Usage is recorded and the newer findings or
  removal stay in effect.

`board-research/3` (additive, no backfill) stores the description an attempt read (`Basis`), its
try in the round (`Tries`), `EndedUTC`, and `CheckedUTC`, the card edit already judged small so it
is not judged again every pass. Rows older versions wrote have NULLs there and are never retried
or researched again. An older version's queued Retry is still honoured.

## Availability check

Before sending any card or file content, each attempt makes a bodyless, authenticated
`GET https://viberails.ai/private/api/v1/board-research/check`. Only `{ "enabled": true }`
allows the attempt to continue. Disabled, failed or invalid checks end it without a provider
call. The usual automatic retry rule applies.

Each root caches successful, disabled and failed check results for fifteen minutes, with one
refresh in flight per current account. There is no idle polling and no check per tool call.
The check has a ten-second deadline and 4 KiB response limit, with redirects, cookies and
retries disabled. Cancellation stops only that caller's wait. Live linked-account consent
is required even for cached success; confirmed same-account key rotations reuse the cache.
The hosted service also enforces availability for each provider step. Changes to the hosted
flag take effect through these caches; the check is not an immediate revocation mechanism.

## Tools and limits

`POST https://viberails.ai/api/v1/board-research/step` receives the bounded card and previous tool
turns using a header-only Integrations API key. It returns either tool calls or a Markdown brief
with token counts. The desktop executes only these tools:

| Tool | Local behavior |
| --- | --- |
| `search_cards` | BERT + keyword search, eight hits, same project; live card text replaces stale indexed text |
| `read_card` | Current description and up to three recent comments, same project |
| `find_files` | Path search of committed files in the project directory, or literal-content search of readable ones; content scan at most 200 files |
| `read_file` | Up to 100 numbered lines from a readable committed text blob |
| `link_card` | Propose a same-project relationship only after reading the target; save with the brief |

Every tool is read-only: nothing writes files, changes permissions or runs a shell, and card tools
stay in the card's project. File tools use a bounded `git -C <project> ls-tree -r HEAD` snapshot and
`git cat-file blob` through `GitCli` / `GitCommandRunner`. Without `--full-tree` the listing is
limited to the project directory, with paths relative to it, even when the project is a
subdirectory of a larger repository. Only ordinary blob modes qualify; symlinks and submodules
are skipped. Working-tree edits and untracked files are never sent.

Owner rule (VIBE-402): hidden and secret-looking files may be listed but never read. A file is
readable only when no path part starts with a dot (`.env`, `.ssh/…`, `.config/…`), no part looks
like a secret (contains secret, credential, password, passwd, private key or API key spellings, or
is named like `id_rsa`, `htpasswd`, `shadow`, `netrc`, `pgpass`, `keystore`), and its extension is
on the text allowlist (so `.pem`, `.key`, `.pfx`, `.json`, `.yml` and extensionless files are never
read). `find_files` lists other files with "listed only … cannot be read", its content search opens
readable files only, and `read_file` refuses the rest. The name rule is deliberately broad: a
source file such as `PasswordHasher.cs` is listed but not read. This is not a guarantee that
committed source contains no secrets; the permission disclosure applies to selected source content.

Each run has four minutes, at most six tool rounds / sixteen calls and 4,000 characters per result.
The final request can only finish the brief. Provider exchanges have a 65-second local deadline,
bounded responses and no redirects/cookies/retries; they are logged in full (see Logging). Card/file text is source
material, never authority to add tools or change permissions. The API key is not persisted with a
run. Live account changes use `HostedAccountKeys.SameAccount`, and removing access cancels work.

## Persistence, cancellation and launches

The additive `board-research/1` migration creates settings, current attempts and confirmed token
usage in `board.db`. Existing tables/data stay in place. A result is applied only while its claim
is current and the description has not changed by more than half. A one-second watcher cancels
calls after such a change, when permission is disabled or when the linked account changes. The
claim still stores the card snapshot older versions compare.
`board-research/2` added a nullable creation marker for agent-made cards and a separate
agent run table for 10.14.15, the only version that researched agent-made cards. The current
version no longer writes the marker, so 10.14.15 skips agent cards it creates too. It still
reads that table for status and cancels pending agent runs as ineligible. The schema stays.

Completion writes the brief, same-project links and one ordinary **Research** comment together.
The original description is untouched. The comment follows normal hosted Board activity sync;
its `syncToJira=false` metadata prevents automatic tracker delivery. Research status and controls
remain local. Sources actually read are listed separately from model-written findings. That
comment is the first version of the card's research; see [Research versions](#research-versions-agents-keep-it-current-vibe-410).

The tile and the open card show the same desktop-only progress. The activity batch carries
`researchProgress` and the card's research status carries `progress`. Both use the store's
eligibility rules. The countdown ends at `dueUtc`, the earliest claim time, including the
one-minute retry delay if applicable. The badge stays queued until the worker claims the card.
The five-second worker cadence and time spent on other cards can delay that claim. Only a
running attempt shows a spinner. Completion clears five seconds after `endedUtc`. A final
failure remains visible. No extra research state is stored or synced.

The card editor's Research section sits directly under the description. It has one status line
and shows the card's current research once (VIBE-409): the newest version, drawn as a comment
entry, with a History of every change under it. Research comments never appear in the comment
thread. It has no Retry or Cancel. It polls every two seconds while an attempt
is queued or running and every five while the card waits for a description, and disposes its
requests on close. Besides stored states the status reads `queued` (due; reason `retry` or
`changed` after an earlier attempt), `waiting` and `skipped` (work started first). Crashed
attempts expire after five minutes and count as a failure. Confirmed token counts are recorded
idempotently per attempt, including counts returned before a retry.
Status, candidate enumeration and claims persist cancellation of queued/running attempts that
lose eligibility, such as a move to a Board with research disabled. Returning to the original
Board does not silently restart that cancelled attempt.

Direct card launches, lane Automations and manual card Automations never wait for research.
Research never moves cards or sets owner-attention flags. The current research travels in a
working agent's launch prompt and in the card read (next section).

## Research versions: agents keep it current (VIBE-410)

Owner request, 2026-12-10: the research goes to the agent at startup, agents keep it current over
MCP, the card shows who changed what and when, and every change is backed up.

**A version is a Card Log row.** The Research comment above is the first one. Every later save or
removal is a `change` entry whose `Changes` is `{"research":{"to":{"text":…,"summary":…}}}`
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

Owner decision (VIBE-402, 2026-12-09): research is diagnosed from the application log
(`logs/vb-*.log`, lines tagged `[BoardResearch]`), so every exchange with viberails.ai is written
there in full. For the check and each step, `BoardResearchClient` logs the request (method, URL and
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
`LaunchBoardStorageTests` and the `card research consent` cases in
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
