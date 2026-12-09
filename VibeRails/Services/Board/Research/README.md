# Automatic card research (VIBE-398)

Enable **Automatically research new cards** in Board settings > General. It is off initially.
The disclosure covers sending selected card details, related-card discussion and committed text
files through viberails.ai to OpenAI, and retention of those exchanges by viberails.ai. A linked
account and an open root backend are required. Enterprise instructions are a later feature.

Only human-created cards newer than the latest enable time qualify. Agent-made cards never do
(owner decision, VIBE-402, 2026-12-09): an agent that makes a card has usually done the research
already, or does it then. Old cards, tracker boards and imported shared boards do not qualify
either. Hosted browser creation carries the additive `researchEligible: { to: true }`
creation-log field; after ordinary sync the desktop treats it like a new local human card. Hosted
MCP creation does not carry it. The marker never enables research without the local Board setting.

The root's `BoardResearchJob` checks its own project every five seconds and runs one card at a
time. `IBoardStore` claims each card transactionally across processes. No daemon, shell tool,
new listener, operating-system registration or alternate runtime database is involved.
Non-Git projects are supported; their file tools have no committed sources to return.

## Availability check

Before sending any card or file content, each attempt makes a bodyless, authenticated
`GET https://viberails.ai/private/api/v1/board-research/check`. Only `{ "enabled": true }`
allows the attempt to continue. Disabled, failed or invalid checks end it without a provider
call and release pending launches. A user may explicitly retry later.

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
| `find_files` | Path or literal-content search of committed text files; content scan at most 200 files |
| `read_file` | Up to 100 numbered lines from an allowlisted committed text blob |
| `link_card` | Propose a same-project relationship only after reading the target; save with the brief |

File tools use a bounded `git ls-tree HEAD` snapshot and `git cat-file blob` through `GitCli` /
`GitCommandRunner`. Only ordinary blob modes and a text extension allowlist qualify. Hidden paths,
obvious secret/credential filenames, symlinks and submodules are excluded. Working-tree edits
and untracked files are not sent. This is not a guarantee that committed source
contains no secrets; the permission disclosure applies to selected source content.

Each run has four minutes, at most six tool rounds / sixteen calls and 4,000 characters per result.
The final request can only finish the brief. Provider exchanges have a 65-second local deadline,
bounded responses and no redirects/cookies/retries; they are logged in full (see Logging). Card/file text is source
material, never authority to add tools or change permissions. The API key is not persisted with a
run. Live account changes use `HostedAccountKeys.SameAccount`, and removing access cancels work.

## Persistence, cancellation and launches

The additive `board-research/1` migration creates settings, current attempts and confirmed token
usage in `board.db`. Existing tables/data stay in place. A snapshot of the card's input and last
activity prevents stale results from being applied. A one-second watcher cancels calls when the
card changes, the owner cancels, permission is disabled or the linked account changes.
`board-research/2` added a nullable creation marker for agent-made cards and a separate
agent run table for 10.14.15, the only version that researched agent-made cards. The current
version no longer writes the marker, so 10.14.15 skips agent cards it creates too. It still
reads that table for status and cancels pending agent runs as ineligible. The schema stays.

Completion writes the brief, same-project links and one ordinary **Research** comment together.
The original description is untouched. The comment follows normal hosted Board activity sync;
its `syncToJira=false` metadata prevents automatic tracker delivery. Research status and controls
remain local. Sources actually read are listed separately from model-written findings.

The card editor polls only while pending and disposes its requests on close. Cancel and Retry
affect research only. Crashed attempts expire after five minutes and require an explicit retry;
an uncertain provider outcome is never automatically replayed. Confirmed token counts are
recorded idempotently per attempt, including counts returned before cancellation/retry.
Status, candidate enumeration and claims persist cancellation of queued/running attempts that
lose eligibility, such as a move to a Board with research disabled. Returning to the original
Board does not silently restart that cancelled attempt.

Direct card launches refuse pending research with an explanation. Lane Automations retain their
pending entry and enqueue after research reaches a terminal state, including failure/cancellation.
Manual card Automations also refuse pending research, and execution validates the state again
in case research was retried after a run was queued.
Research never moves cards or sets owner-attention flags. Its comment is available to the normal
card-read / launch-context workflow.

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

Tests: `BoardResearchTests`, `BoardResearchClientTests` (including the logging cases),
`BoardRoutesTests.Research`, `LaunchBoardStorageTests` and the `card research consent` cases in
`UITests/tests/board-ux.spec.js`. All use disposable fixtures; none sends project content to a live
provider.

`BoardResearchLiveTests` is the exception, and is skipped unless `VIBERAILS_LIVE_RESEARCH=1`. It
reads your linked key from `VIBERAILS_LIVE_API_KEY` or `~/.vibe_rails/settings.json` (read only)
and sends one availability check plus one step for a synthetic card through the real client, printing
both responses. The step is charged like any research step; no project content is sent.

```powershell
$env:VIBERAILS_LIVE_RESEARCH = '1'
dotnet test Tests/Tests.csproj --filter "FullyQualifiedName~BoardResearchLiveTests" --logger "console;verbosity=detailed"
```
