# Automatic card research (VIBE-398)

Enable **Automatically research new cards** in Board settings > General. It is off initially.
The disclosure covers sending selected card details, related-card discussion and committed text
files through viberails.ai to OpenAI, and retention of those exchanges by viberails.ai. A linked
account and an open root backend are required. Enterprise instructions are a later feature.

Only human-created cards newer than the latest enable time qualify. Agent-made cards, old cards,
tracker boards and imported shared boards do not. Hosted browser creation carries the additive
`researchEligible: { to: true }` creation-log field; after ordinary sync the desktop treats it like
a new local human card. Older hosted clients and hosted MCP creates without that marker do not
trigger research. The marker never enables research without the local Board setting.

The root's `BoardResearchJob` checks its own project every five seconds and runs one card at a
time. `IBoardStore` claims each card transactionally across processes. No daemon, shell tool,
new listener, operating-system registration or alternate runtime database is involved.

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
bounded responses, no redirects/cookies/retries, and no content in logs. Card/file text is source
material, never authority to add tools or change permissions. The API key is not persisted with a
run. Live account changes use `HostedAccountKeys.SameAccount`, and removing access cancels work.

## Persistence, cancellation and launches

The additive `board-research/1` migration creates settings, current attempts and confirmed token
usage in `board.db`. Existing tables/data stay in place. A snapshot of the card's input and last
activity prevents stale results from being applied. A one-second watcher cancels calls when the
card changes, the owner cancels, permission is disabled or the linked account changes.

Completion writes the brief, same-project links and one ordinary **Research** comment together.
The original description is untouched. The comment follows normal hosted Board activity sync;
its `syncToJira=false` metadata prevents automatic tracker delivery. Research status and controls
remain local. Sources actually read are listed separately from model-written findings.

The card editor polls only while pending and disposes its requests on close. Cancel and Retry
affect research only. Crashed attempts expire after five minutes and require an explicit retry;
an uncertain provider outcome is never automatically replayed. Confirmed token counts are
recorded idempotently per attempt, including counts returned before cancellation/retry.

Direct card launches refuse pending research with an explanation. Lane Automations retain their
pending entry and enqueue after research reaches a terminal state, including failure/cancellation.
Research never moves cards or sets owner-attention flags. Its comment is available to the normal
card-read / launch-context workflow.

Tests: `BoardResearchTests`, `BoardRoutesTests.Research`, `LaunchBoardStorageTests` and the
`card research consent` cases in `UITests/tests/board-ux.spec.js`. All use disposable fixtures;
none sends project content to a live provider.
