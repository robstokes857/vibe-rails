# Board sync (VB-51)

Local boards publish automatically when an eligible viberails.ai account is connected and a
root backend is open. Board settings shows status and **Sync now**, with no per-board opt-in
switch. A board without a sync link is eligible for its first publication; after publication,
the retained `Boards.SyncEnabled` field still distinguishes active and paused copies. **Sync
now** resumes a paused copy explicitly. Deleting a hosted copy therefore does not cause the next
scheduled tick to recreate it. Signing out prevents network sync. No schema change, historical
backfill or stored-data deletion accompanies removal of the switch.

Only boards whose current Jira connection has `DedicatedBoard=true` use Jira for remote access.
Board settings hide the viberails.ai sync section, and manual publication/sync and automatic sync
exclude those boards, including paused or expired connections. A legacy connection on an ordinary
Vibe board does not change its identity or hosted-sync eligibility; Connect/save or a writing pull
separates that connection and its imports into a dedicated board. Unlink makes the retained board
local again. Existing sync settings, ledgers and hosted copies are retained; no history or schema
is rewritten. Jira pulls remain available.

Dedicated Azure DevOps boards (an Azure DevOps connection with `DedicatedBoard=true`) are excluded
the same way (VIBE-168): `SetPublishedAsync(enabled: true)` and `SyncNowAsync` refuse them, and
`SyncDueAsync` skips them even when their sync flag is set, so they never upload to viberails.ai.
They are also created unpublished (`SyncEnabled=0`), so an older binary that does not know the
Azure DevOps tables never uploads one. `TrackerBoards.DedicatedProviderAsync` is the one check:
the status reports `RemoteProvider` (`jira`, `ado` or null) beside the retained `IsJiraBoard`.

## Pro plan pause

Remote Boards are a Pro feature of the hosted service; local boards are not affected. The hosted
`pro_required` denial is its own `BoardSyncClientException` code with `Feature` and `Payer`, never
the rejected-key wording. `BoardSyncProPause` holds the two fixed reasons (the account's plan, or
the Board owner's plan for an invited member). The reason is stored as the link's `LastError`, and
the status adds `pausedCode` / `pausedPayer` derived from that text: no schema change. While the
account's plan says no, `SyncDueAsync` writes the reason once per link and sends nothing, and the
remote Start work poll is skipped; a Board refused for its owner's plan pauses alone and is asked
again about every 15 minutes. Queued entries, cursors and the hosted copy are kept, and the next
successful sync clears the reason. Publish and Sync now are always sent, and their refusal reaches
the dashboard as HTTP 403 with the code. Contract and rules:
[Pro plan denials](../Integrations/VibeCodeRemote/ProPlan.md).

## VIBE-88: linking, unlinking and linking the account again

A link's `DestinationKey` is SHA-256 of endpoint and key. Every **Link account** mints a new key
and hosted keys expire (90 days by default), so the destination changes routinely while the
account stays the same. Each case below keeps local work and needs no schema change.
`BoardAccountRelinkTests` repeats them several times in a row against a multi-account stand-in host.

- **Unlink (key removed).** Nothing is sent. The status reports `configured: false`, queued entries
  wait, and nothing local is deleted.
- **Same account, new key.** The next tick publishes again. Publish is idempotent per account and
  local board, so the remote board ID, cursor, sent marks and the rejected and skipped ledgers are
  kept, and nothing is reset or sent twice.
- **Another account.** That account gets its own copy, as any owned board does when it is linked,
  and the marks start over for that copy.
- **Back to an account this board used before.** The publish reply's `LastSeq` is above 0, so the
  desktop reads that copy's history first, before anything local changes. It reads only identities
  and sequences, in bounded pages. A failed read leaves the link as it was and the next tick
  retries. Queued entries the copy already stores are then recorded as sent at its sequences
  (`IBoardStore.AdoptHostedLogEntriesAsync`: same card and kind, unsent rows only, no sequence
  collision), and only the rest is pushed.

  Before this, resending everything in local order was refused as an invalid acknowledgement on
  every tick. An entry pulled from that copy can sit locally after one this desktop pushed to it
  later, so the copy's own sequences are not in local order.
- **A pending hosted-copy rebuild follows the configured key**
  (`IBoardStore.RebindSyncRebuildAsync`: one compare-and-swap of the rebuild and link
  destinations).
  - Delete and publish phases move over at once. The delete phase still deletes only a copy the
    configured key's account owns. Another account cannot see the old copy, so it never deletes
    it and publishes its own instead.
  - An uploading replacement moves only when that account owns the replacement. Otherwise the
    board waits with `BoardSyncService.RebuildAccountMessage`.
- **Dead or limited keys.** These hosted denials have their own wording in `BoardSyncCredentials`
  ("link your account again"), also when the remote-access status check is what refuses:
  - 401 `api_key_expired`
  - 401 `api_key_revoked`
  - 403 `capability_required`

  After an expired or revoked key, the scheduled tick skips that link while the configured key is
  unchanged. Sync now still tries.
- **Retained imported copies** (VIBE-235) are untouched by all of this. They make no request, and
  their link row and queued entries stay as they are.

The card's original design (a hosted `accountRef`, new `BoardSharedOrigins` columns and a
confirm-relink prompt for imports) was not built. VIBE-235 removed imports, and retained copies
never sync, so nothing is left for it to relink.

The same key change drops every remote terminal socket (`ParserConfigs.ApiKeyChanged` →
`TerminalStateService.DropRemoteConnectionsForAccountChange`). A terminal reconnects only under
the hosted account it first connected as (`RemoteSafetyStatus.AccountId`). Otherwise it stays
local, so after unlinking or switching, the previous account's viewer can no longer watch it or
type into it.

## Remote board manager

The Board toolbar's **Remote boards** screen lists owned and accepted shared boards, including
remote-only boards left behind when a local board was deleted. It supports search within loaded
pages, a **No local copy** filter, open, rename and confirmed owner-only deletion. Shared
boards remain read-only in this manager. Local deletion does not implicitly delete a hosted board.

There is no create (VIBE-235). A hosted board is always the publication of a local owner's board,
started automatically by the desktop; a board made on the website with no local board had nowhere
for its cards to land. Remote-only boards made before this change can still be listed, renamed and
deleted here.

`RemoteBoardsService` backs the root-only `/api/v1/board/remote` routes (GET, PUT `/{id}`,
POST `/{id}/delete`; a POST to the collection is 405). Both local credentials are required.
Discovery uses the existing hosted
GET `/api/v1/boards?offset=…` in 100-board pages, ordered by name then identity; offset is a
nonnegative multiple of 100. Paging requires the companion Front release. Refresh after concurrent
catalog edits to rebuild the list. Old servers that repeat a page produce an explicit UI error.

The list supplies an opaque destination context required by writes, protecting open screens from
account changes. Rename updates linked local
names under the cross-process sync lock. Delete takes that lock, checks ownership, pauses linked
local boards across projects for the same destination, and then calls the hosted DELETE endpoint.
Local cards, history and links stay stored, including after an uncertain deletion response.
An owned board missing during sync also pauses; **Sync now** publishes it again.
Older running clients may still recreate removed remote copies; update those clients as well.

## VIBE-26: remote Start work

A failed desktop launch optionally reports a portable `reason` such as `no_assignee` or `missing_agent`. The hosted board translates known codes into guidance. Earlier hosts still receive the ordinary `failed` status.

The hosted card's **Start work** button saves edits and asks an open desktop for that project
to launch the saved assignee. One desktop is selected automatically; multiple desktops require
a choice. Only the Board owner can request execution, and only a key belonging to that owner
can advertise the Board. Imported/shared boards never advertise launch targets.

`BoardRemoteLaunchHostedService` runs only in an active root backend (excluded from fake-CLI
test hosts). Every ten seconds it sends a bounded outbound poll through `IBoardSyncClient`,
using the existing HTTPS/no-redirect/header-key transport and destination fingerprint. It
advertises at most 100 published boards from the root's resolved project, not other projects.
No terminal must already be running. Closing the root stops polling; there is no OS service.

`BoardRemoteLaunchService` syncs through the hosted request's sequence, checks local project,
Board, card, destination and imported status again, and calls `IBoardLaunchService` with no
override. Local environments, argv handling, Board grants and launch conflict checks still apply.
Cursor progress alone does not authorize launch: `IBoardStore.IsCardSyncAppliedAsync` reads
the target card's complete skipped-entry ledger and current field protection in one read snapshot.
It rejects unapplied entries through the synced cursor and pending/protected rejected fields.
Other cards' failures and historical rejections whose fields were corrected do not block it.
The status response's latest-50 entry preview is never used as proof of application.
The command carries no directory, executable, arguments or prompt. The hosted broker consumes
each request once; the desktop also suppresses repeat IDs. Only result acknowledgements retry.
Lost results become unknown, never success or an automatic second launch. The website polls
status every two seconds while waiting and keeps the user on the Board.

When the card's agent is already running, the `busy` result carries that session id (VIBE-104)
so the website offers Go to agent instead of a second launch.

The companion Front release is required. Its process-local live registry expires desktops after
35 seconds and requests after ten minutes; outstanding results become unknown after two minutes.
Requests are interactive, not durable offline jobs. Multi-instance hosted deployments need
consistent routing, as with the existing live relay. See Front `Services/Boards/RemoteLaunch.md`
for the five hosted routes and credential contract. No schema or local endpoint changes.

## VB-52: shared boards

Publishing is one-way and owner-only (VIBE-235, from research spike VRF-8XZ8G-109). The owner's
local board is the source of truth. Its hosted copy shows the latest capture and can create new
cards, which the owner's pull brings home; collaborators are read-only on the website and never
push. The companion Front change makes the host refuse every member write.

Owners use **Share** on either client to manage three collaborators, including pending invitations.
Inviting has the same response for registered, unregistered and blocked addresses. Recipients use
the website's **Invitations** and **Blocked users** screens; only a verified account email can
accept. No email notification is sent. The hosted API enforces owner-only member management.
`BoardSharingService` carries those owner calls; it has no discovery or import.

The desktop no longer imports shared boards: the **Shared boards** toolbar entry and its
`/api/v1/board/shared` and `/api/v1/board/shared/{remoteId}/import` routes are gone. Copies that
earlier versions imported are kept exactly as they are, with their cards, discussion, activity
rails and queued Card Log entries, and are never deleted or rewritten at startup. They never
push, pull or publish activity. `BoardSyncService.SyncLinkAsync` returns an imported link untouched
(no request, no status write), so the scheduled tick only brings an old import's `ActivitySchema`
up to the VIBE-85 value below; **Sync now** and turning sync on refuse with
`SharedBoardReadOnlyMessage`. The board list marks these copies (`shared`, `sharedUrl`, read through
`IBoardStore.GetSharedBoardOriginsAsync`), the board view shows a short read-only notice with a
link to viberails.ai, and Board settings shows that notice instead of the sync choice.
Local writes now enforce that notice: card edits, discussion, links, attachments, lanes and
settings are refused behind the store, with matching REST and MCP behavior. Launch services
and manual/queued Automations reject shared copies before running work. Existing pending entries
and historical member edits stay stored; no cleanup or schema migration is performed. Owned
boards still pull cards created by their owner on the website and accept remote Start work.

Automatic additive `board/26` added `BoardSharedOrigins` in the normal `board.db`. It pins remote
board ID, API destination/key fingerprint and remote key prefix independently of legacy sync
fields, and it is what still identifies a retained copy. No schema changes for VIBE-235. An older
backend (VB-52 to before VIBE-235) running against the same `board.db` still syncs an imported
copy; once the Front change ships the host refuses its writes, and the VIBE-85 rules keep it from
republishing the copy as its own.

`IBoardStore.ImportSharedBoardAsync`, the layout reconciliation and the shared restore replay stay in
the store for those retained copies and their tests; no current path calls them for an import.

### VIBE-85: the sharing boundary

An imported board is another account's data with a local copy. Four rules keep a member's view
from being written into it, or into the member's own boards, by accident. None needs a schema change.
They stay for the copies VIBE-235 retains: this version never syncs those copies, but an older
backend on the same `board.db` may, and local edits and owned-board pulls still meet them.

- **No republish by an older binary.** An import's `BoardSyncLinks` row stores
  `ActivitySchema = 1` (`BoardStore.ImportedLinkActivitySchema`), the value an owned publication
  reaches once activity sync is set up, so v10.11.4's "already published" predicate
  (`Enabled && ActivitySchema >= 1 && same destination`) holds and that binary only syncs the
  board. An import stored with 0 before this change is brought up to 1 on its next sync tick by
  the current binary (the link's own state, written in the ordinary loop; not a startup backfill).
  The host guards the rest: `POST /api/v1/boards/publish` refuses to **create** a board whose
  lanes include a lane id of any board the caller has or had a membership on, in its current
  layout or in any earlier one (the hosted layout history), with HTTP 400 and code
  `shared_board_copy`. The desktop reports it as an ordinary publish error and changes no
  data; it also covers the older binary's 404 recreate path after revocation, including a copy
  whose lanes the owner has since replaced. Only a board the owner deleted on viberails.ai
  leaves nothing to recognize its copy by. A member's push
  may rename the board and edit lanes, but the host ignores `keyPrefix` and `displayPrefix` from
  anyone but the owner, so a ≤ v10.11.3 member build cannot relabel the shared board.
- **Labels never cross the boundary.** Display IDs stay unique per project (the board/20 index is
  unchanged). When a pulled label collides with a card already on this machine, and either card is
  on an imported board, no card is renamed: the incoming card takes a locally allocated label on its
  own board's prefix, and the correction is recorded as local-only History (`RemoteSeq = 0`, body
  "Display ID X is shown as Y on this machine …"), never queued, protecting no field. The shared
  board keeps the owner's label. The same rule keeps an owned board's incoming label from
  renaming an imported card. The VB-69 rename-and-correct
  path remains for collisions where both cards are on owned boards.
- **Cards never move or merge across it.** A move whose source and destination boards differ is
  refused when either board is imported, in `MoveCardAsync` and in a lane patch alike; a merge is
  refused when either card is on an imported board. Both checks run inside the write transaction
  and report the shared board as read-only. Lane-to-lane moves inside an imported board are also
  refused. (A departure from an imported board would delete the
  card for every collaborator and publish a copy under the member's account.)

`Tests/Services/Board/BoardSharingSafetyTests.cs` holds the VIBE-14 proofs as regressions,
including a replay of the older binary's predicate against the stored link row; the Front
`BoardSharingTests` cover the host guard for a current and a revoked membership and the
member prefix lock. `Tests/Services/Board/BoardSharingTests.cs` covers VIBE-235: an imported copy
is skipped by scheduled and manual sync with its local data intact, and owned boards beside it
still push, pull and publish activity.

## VIBE-1: transfers and one discussion stream

Board settings has a per-board viberails.ai sync choice. Boards created by this version start local;
boards that existed before `board/31` remain enabled. Disabling stops push, pull, activity and
remote Start work advertising without deleting the hosted copy or local cursor. Enabling resumes
from that cursor. The board name is the hosted label; source repository (folder name only) and
computer name travel as bounded metadata on owner publish/push and appear on the hosted list.
Owner sync can send source metadata without a layout edit; the persisted layout hash remains the
portable board/lane fingerprint so an older publication can pull pending remote layout changes.
An older backend running against the same `board.db` predates this choice and may still publish
the board while it is open; use updated backends wherever a disabled board must stay local.
Comments includes retained legacy notes; new notes are written as comments.

Cards can move between boards while keeping their immutable identity. In the move transaction,
existing log rows receive their source `SyncBoardId`, a departure is queued there, and a new
baseline, full current-state change, `restored` event and discussion copies are queued for the
destination. Superseded discussion remains stored but hidden. Outbox queries, rejections, resets,
conflict checks and acknowledgements use each event's board, so sequence numbers from different
boards cannot collide. Returning to an earlier board restores that hosted projection and reapplies
the current fields. Both boards synchronize independently; an offline transfer can appear on both
hosted boards until the departure is delivered.

Transferred events keep delivery marks in `TransferRemoteSeq`, exposed through `BoardSyncLog`.
Their legacy `RemoteSeq` stays 0 (local-only); a conditional trigger preserves that value even
when an older backend resets the destination's marks. An older outbox therefore cannot send a
source-board deletion or stale field change to the destination. Untransferred cards keep the
original ledger and write behavior. No historical rows are converted during schema setup.

`deletedComment: {to: entryId}` is an additive portable change. Desktop tombstones and the hosted
indexed `SyncedCardLogEntries.DeletedCommentId` projection hide only discussion on the same card
and board. Event bodies remain retained, retries remain idempotent and pull carries the original
change. The companion VibeRails-Front migration must ship for hosted hiding; older hosts retain
the unknown field but continue showing the comment. Merging uses ordinary destination changes,
copied comments/activity and source soft deletion. No additional listener or credential is used.

A configured viberails.ai API key automatically publishes opted-in local boards and their linked
activity. The root backend pushes and pulls every 60 seconds while open. Without a key,
opted-in local edits wait for a configured account. Protected APIs retain the manual sync action.
VB-52 adds invitations through the hosted Board ACL described above; since VIBE-235 members read
shared boards on the website only.

## Conversation and history

Comments includes agent checkpoints and legacy notes. Card settings and Board settings each have a
collapsed History view, fetched only when opened. The desktop shows the first 100 events in
each view, including across offset requests. History includes
card creation, supported field changes, deletion, and board/lane layout changes. Recorded field
values can be expanded for inspection. Routine card reads, MCP tools, and launch prompts never
include History. There is no History MCP tool.

History is diagnostic. Description entries contain the new description. Older superseded
edits can expire under [local history retention](#local-history-retention-vibe-433).
Each side records its own board and lane history. The website records layout snapshots as
it receives them. Reordering cards within a lane and machine-local resources are outside the
sync protocol.

Synchronized card history follows the server sequence, so clock skew and offline timestamps
cannot reverse the order that decides a conflict. The desktop places local-only, rejected and
unsent entries (including local board/lane history) before synchronized entries in its newest-first
view, ordered by authored time with insertion order as a tie-breaker. These entries have no
server order yet. Authored timestamps remain visible regardless of the ordering.

The website groups board layout changes first and then card events in descending server
sequence. A snapshot pins the two streams while paging. SQL selects at most 101 metadata
rows before loading the selected payloads; History and sync pull responses use a conservative
8 MiB budget. Hosted comments/notes load in pages of 20 with a sequence cursor. Board polling
reads summaries with at most 180 description characters per card.

### Local history retention (VIBE-433)

The desktop selects up to 100 events from indexed metadata before loading message bodies
and changed values. This limit applies to the settings views. It leaves sync paging, the
discussion and the dedicated research version history independent.

While a root backend is open, a low-priority job starts a sweep every five minutes and yields
to Board sync. Each pass in `board.db` removes at most 128 old layout rows and compacts up to
64 old edits. A pass with more work resumes after two seconds. A busy writer leaves the
scan position unchanged for a later attempt. Compaction preserves the poll change stamp
within the same transaction, since it only removes edits that the editor and tiles never
load. Opening a board, polling, reordering lanes and writing cards never run the sweep.

- Keep the newest 100 `BoardHistory` entries per board. A deleted board needs no layout history.
- Preserve the newest 100 confirmed, non-transferred changes per card. Only a plain single-field
  edit with a confirmed replacement for the same field later in both server and insertion order
  can lose its text. The pull cursor must cover the replacement and at least 100 later changes.
  Keep pending, rejected, local-only, transferred, compound and unknown changes, research,
  discussion, deletion markers and creation baselines. Skip shared copies and active rebuilds.
- `BoardPrunedChanges` retains the entry, card and board IDs and delivery sequence in the same
  transaction that releases the text. It blocks duplicate pulls and sequence collisions.
  Recovery remaps receipts. A fresh destination gets the surviving edits, which include the
  replacement values. Expired text is unavailable for later history exports and replays.
- The limit controls diagnostic history and redundant text. Storage still grows with cards,
  pending work, required records and compact receipts. SQLite can reuse freed pages. Cleanup
  never vacuums the file or changes an existing backup, hosted record or legacy `state.db` table.

## What leaves the machine

The payload contains the board name and key prefix, lane IDs/names/colours/order, card identity,
title, description, type, priority, points, tags, blocked/attention flags, lane, portable assignee,
comments, notes, and their recorded changes/authorship/timestamps. An environment assignee is
represented by its base CLI; its environment ID stays local. Author session IDs are omitted.
The same holds on the way in: a pulled assignee must be a base CLI (`base:<cli>`). An entry that
names a saved environment or a local Agent (`preset:…`) is skipped as invalid, so a remote change
can never select a definition, with its own arguments, that exists only on this machine. A pulled
entry whose `changes` is not an object is skipped the same way instead of failing every pull.
Field changes use an explicit allowlist. Generated summaries are rebuilt from portable fields.
The allowlist also carries `context` (VB-63): not a card field but the agent-context sample a
launch records (estimated tokens, prompt and card-read split, intent, CLI and the breakdown),
sent as an ordinary `change` entry. The hosted contract stores unknown change fields verbatim
and never applies them, so no server change was needed; the desktop's pull side retains them
the same way. Session ids stay out of it.
The allowlist carries `research` too (VIBE-410): one version of a card's research as
`{"to":{"text":…,"summary":…}}`, where a null `text` is a removal. The desktop appends one such
`change` entry for every save or removal and never edits or deletes one, so the hosted copy holds
the whole research history. The server stores it as received and never applies it; its history
line reads "Research updated: <summary>" or "Research removed: <summary>".

Configured boards also send a desktop-owned snapshot per card: linked session
IDs, names, CLI, creation/end time, exit code, bounded summary and Automation classification; linked commit metadata and saved
before/after file contents; current attachment metadata/content; and linked card identities and
labels. The snapshot never reads the current checkout or follows a file reference. Session replay
bytes use the existing completed-session upload pipeline; the website enables replay only when
that same owner's uploaded session is available. These rails are read-only on the hosted board.

Tab IDs, project paths, environment definitions/IDs, lane Automation definitions and
agent-context settings remain local.

**Launch settings (VIBE-104).** The worker's base CLI settings sync as the portable `launchOptions`
field: model, effort, start mode and Codex speed, written by the Card Log on create and when they
change. YOLO is a permission choice made on this machine: it is never written, pushed or read, so a
YOLO-only change writes no entry and a pulled change keeps this machine's own YOLO flag. Pushes copy
only the four keys and only values the hosted contract accepts. Pulled values become CLI arguments
here, so they are never trusted as sent: `BaseLlmOptionsBuilder.Normalize` re-validates them for the
card's resulting base CLI (model shape, per-CLI effort and mode, per-model Codex speed and effort),
and anything it refuses is dropped while the card keeps its settings. Dropping is not skipping: the
entry still applies its other fields and never blocks sync or remote launch. A pulled assignee change
without settings clears the old CLI's settings (as a local change does), and a protected local
assignee or settings edit protects them from an older remote change. Manager launch settings stay
local. The web board's catalog is a copy of `llm-model-catalog.js`; see the vibe-books runbook
`custom_envs/CLI_OPTIONS.md`. An older desktop stores the field without applying it. `@path` travels as text; no referenced file is read or
uploaded by sync. User-written text and saved code can themselves contain private information.

VIBE-13 replaces the old publication and linked-activity switches. Existing paused or text-only
publications upgrade on the next scheduler tick. The legacy publish route accepts its old fields
for compatibility but they cannot disable sync. Existing `board/23` columns `ActivitySchema` and
`ActivityAfter` remain; no migration or stored-data removal is required. Older binaries retain
their old behavior. The website and desktop may ship separately; complete automatic activity
publication requires the updated desktop as well as a compatible website.

After each successful push/pull of an enabled publication, `PUT /api/v1/boards/{board}/cards/{card}/activity` replaces the
activity of up to ten cards. A bounded identity query rotates through the board across scheduler
scopes and processes using its stored cursor and the existing cross-process sync lock. A bounded
singleton .NET MemoryCache holds at most 10,000 successful check hashes/timestamps, partitioned
by destination, board and card. A repeat check within 60 seconds skips capture before any state,
saved-code or attachment reads; Sync now bypasses this window. Failed acknowledgements are never
cached. No recording or code payloads are retained in memory. Identical snapshots are skipped for
upload for up to an hour in this process; changed/removal snapshots are sent on that card's next
turn. The server must acknowledge `{schema:1,cardId}` before its hash is accepted.
A failed card does not stop the bounded rotation; it retries on its next turn. Older servers,
failures and invalid acknowledgements stay visible in sync status; completed Card Log progress
is preserved. Removing the configured API key stops both protocols. A large board's first activity
pass takes multiple ticks (ten cards per minute); **Sync now** advances another batch.

Each JSON snapshot is capped at 8 MiB, with 200 recent sessions, 200 recent commits, 100 linked
cards and 40 attachments. Commit file text is capped at 256 Ki characters per side and a shared
content budget; warnings/truncation markers explain omitted content. Attachment content is sent
only up to 1 MiB per file and when it fits the snapshot. Larger files keep their original size and
metadata with an explanation directing the reader to the desktop. Metadata is selected before
reading attachment content. Up to 200 linked session outcomes come from one state connection
and one joined SELECT, with schema checks once per batch and bounded summary text selected in
SQL. Session summaries, code and attachment content share the transfer budget; newest summaries
take priority over older summaries. If verbose metadata still exceeds the limit, trimming uses
individual encoded item sizes rather than repeatedly serializing the entire snapshot. No stored
summary or code is changed. SQL also checks actual BLOB/data URL size and stored commit JSON
length before materialization; a saved snapshot over 8 Mi characters keeps commit metadata with
an availability warning. Metadata queries fetch only the row limit plus one for truncation
reporting. Local upload/storage limits are unchanged. No live session control, remote launch
endpoint or new local listener is introduced.

The desktop uses `X-Api-Key` over HTTPS; plain HTTP is accepted only for a loopback test server.
Redirects, URL credentials, query strings and fragments in the configured endpoint are rejected.
Each exchange is bound to a hash of the endpoint and API key. Both are resolved on every
call, so changing either interrupts an in-flight exchange. The next tick republishes against the
configured destination and resets delivery marks when the remote identity changes. No credential is
returned by status routes. Requests have a full 30-second timeout and responses have a 16 MiB
ceiling, twice the hosted 8 MiB pull-page budget.
Push/pull pages contain at most 20 entries; a tick handles at most 25 pages in each direction.

## Ordering, retry and identity

Each entry has a stable ID. The server assigns a sequence in arrival order, and the last
received change to each field wins. An exact retry receives its original acknowledgement;
reusing an entry ID with different content is rejected. Failed or invalid acknowledgements
leave entries queued. The local outbox sends creation entries first and later entries in
insertion order, independent of clock skew.
Future Card Log entries and permanent-deletion receipts share `BoardSyncEntryOrder`'s
monotonic insertion sequence; their table-local rowids must never be mixed as an order.
Pre-sequence log rows retain their rowid order before future entries, without a backfill.
Deleting a card removes its log-order rows but does not reset the sequence high-water mark.

Acknowledgements must match request identity order, use distinct positive sequences no greater
than `LastSeq`, and advertise a `LastSeq` at least as high as the applied cursor and previously
recorded sequences. A tick also rejects a `LastSeq` below an earlier response in that tick. Each
server sequence can identify only one entry on a board, checked transactionally across batches
and retries before any acknowledgement is committed. Creation entries
and other entries must each retain their insertion order. A retried change may have an older
sequence than a newly queued creation sent ahead of it, so those two groups may interleave.
An exact replay can return an old sequence, and `LastSeq` can include unrelated web writes.
Invalid acknowledgements leave the whole batch queued; they never advance the pull cursor.
For a locally owned board, **the owner's local host is authoritative when hosted history conflicts**.
A conflicting receipt or regressed high-water mark triggers a bounded, validated history read.
Recovery retries a rate-limited page after the bounded standard `Retry-After` delay, preserving
the history already read; cancellation and repeated refusal leave local receipts untouched.
The actual hosted history must corroborate a conflicting receipt; a malformed acknowledgement
alone never resets the ledger. `IBoardStore.ReconcileOwnedSyncHistoryAsync` proves the fork and
atomically remaps receipts by immutable entry identity, requeues missing retained events,
and appends fresh current-state baselines plus final local field/liveness corrections.
Compact receipts have no payload to requeue. Rejected entries and local-only metadata
remain stored. When the server confirms the
exact board's owner, the desktop records replacement intent, deletes that conflicting remote
board, and publishes a fresh copy from the local host. `board-sync-rebuild/1` adds the resumable
`BoardSyncRebuilds` ledger automatically; it does not rewrite existing application data at startup.
Delete, publish and upload progress survives interruption. An uncertain deletion is checked with
the existing authenticated read API; a lost publication response retries the same local board
identity. The local link, receipt reset and final current-state snapshots commit atomically.
Old creation rows for current cards stay local and fresh creations preserve those cards' original
creation times, including cards whose old creation was rejected. Departure history for cards
moved to another board retains its original creation and deletion. Discussion/history is replayed, followed by final local values and
liveness; local-only metadata stays local. Normal pull waits until the outbox drains.

Replacement creates a new remote board identity and URL. Remote-only content, invitations and
collaborator contributions on the discarded copy are not retained; this is the owner's explicit
host-wins recovery policy, not an ordinary merge. Imported/shared boards never delete or replace
their owner's remote. Older servers without owner descriptors retain the in-place recovery path.
When the descriptor names another owner or another board for an owned link, the refusal is terminal
(VIBE-213): neither the in-place repair nor deletion runs, sync pauses so the background tick stops
retrying, a replacement that has not deleted anything is marked `abandoned`, and the board's sync status
says the account no longer owns the hosted copy (view it on viberails.ai, or turn sync back on to
publish this account's own copy). The feature log records it once at Warning.
Authentication failures, malformed history, changed accounts and unproven conflicts never
authorize deletion. Subsequent new web events retain the ordinary push/pull contract.
Progress is persisted as it is made (the layout hash after a batch, the cursor after each pull
page), and a failure records its error on the stored link, so a bad page never rewinds the
cursor past pages that were already applied.

A bounded HTTP 400 `invalid_entry` error can name one entry from the attempted batch. The desktop
sets that entry aside, keeps its complete local row, and continues with later eligible entries.
Arbitrary remote error text, unknown codes, malformed IDs and IDs outside the batch cannot change
the outbox. The same bounded parser recognises three other codes, each reported in the desktop's
own wording: `invalid_request` (400) keeps entries queued and asks the user to check board and
lane names; `board_not_found` (404) pauses an owned board's sync and preserves local history and
unsent changes. Explicitly turning sync back on republishes it and restarts delivery if its remote
identity changed. `write_conflict` (409) normally retries on the next tick. A validated remote
counter below this device's acknowledged history instead enters the same proven owner recovery,
so a persistent sequence collision cannot keep retrying forever.
The sync status API retains a rejected-entry count and the latest 50 identities even
after subsequent syncs succeed. Comments and notes appear in Comments; field changes
remain in History. Rejected creation entries keep that card and its dependent edits local; create
a replacement card with corrected data to publish it. Other cards continue syncing.

Rejected fields stay protected from incoming edits until a later local edit to that field is
acknowledged. Corrections release protection per field, without deleting the rejected record.
Incoming web history cannot release this protection. To resubmit an unchanged value, edit it and
save, then restore and save it; only actual field changes create entries. Rejected comments or
notes can be copied into a new comment or note. Removing/re-adding a key retains rejections; publishing
to a different remote board resets their delivery marks and protection for the new destination.

A rejection can be wrong. Hosted releases before 2026-10-25 compared a retried entry's timestamp at
full precision with their stored microsecond copy and answered `invalid_entry` for entries they had
already stored (VIBE-175). Before each owner push, a board with retained rejections asks
`GET {board}/entries/receipts?id=…` (at most 50 ids, identities and sequences only) which of them the
host stores. Each one stored under the same card and kind, at a sequence no other entry of the board
holds, is recorded as sent and its protection released, so a falsely rejected creation's held-back
edits leave the queue. Nothing is resent; an entry the host does not store stays rejected. A host
without the lookup (404) changes nothing. The process asks again only when the retained count changes.

Pull validates each whole page's shape before applying entries: sequences must rise from the
cursor (a gap, a sequence the server no longer serves, is passed over rather than waited on), no
entry may exceed the page's `LastSeq`, `HasMore` needs a page that stopped short of `LastSeq`, and
entry identity, author and sizes must meet the hosted wire bounds. A malformed page stops the
cursor for retry, and an empty page cannot skip to an advertised sequence.

Each entry is then checked for what this version can apply. Creation requires title and lane;
known fields must hold values this version accepts. A missing remote card requires a stored
random key; an existing legacy card may still receive its baseline. Unknown fields remain history
only. An entry this version can never apply (an unknown kind such as the reserved `restored`, a
value added after this version, a conflicting identity, a card of another board, or a card that
never reached this machine) is recorded in `BoardSyncSkippedEntries` (board/21) and passed over,
so it cannot hold back every later entry. Board settings count the skipped entries and list the
latest 50 with the desktop's own reason. Transient failures, such as a busy database, still stop
the cursor for retry. Publishing to a different remote board forgets the skipped records along with
the delivery marks.

Skipped entries stay on viberails.ai, and each record names the desktop version that last tried it
(board/22; a record from before it names none and counts as earlier). The first pull of a newer
version moves the cursor back to just before the earliest entry an earlier version skipped and marks
those records as tried by itself, in one transaction, then pulls on from there. Entries already
applied are recognised by id and passed again. A skipped entry that now applies has its record
removed in the same transaction as the write; one that still cannot keeps its record, with the new
reason. A replayed change is an older server sequence, so it leaves alone every field that a later
entry changed. An older version never retries a record a newer one wrote, and an entry the server
no longer serves stays recorded until a later version looks again. The rewind costs one pass over
the entries since the earliest skipped one, so newer web changes can wait a few ticks behind it.

Local unsent edits and already acknowledged later edits protect only their changed fields. A
publication baseline (the system-authored `created` entry Publish, or a later push, writes for a
card that had none) is not an edit: while unsent it protects no field, so a web change pulled
before a large board's baselines have all been pushed still applies locally. The server applies
entries in arrival order and a `created` entry overwrites the card's fields there, so if the
server already knew such a card (a lost acknowledgement, or a board database copied to another
machine), a web edit made before the baseline arrived is overwritten on viberails.ai while the
desktop keeps it; the next local edit of that field brings the two copies together again.
The complete remote event is retained even when a field loses. Application and conflict checks
share a SQLite transaction. Applied entries never echo back to the server.

Every push first writes a baseline for live cards of the board that have no `created` entry. Cards
an older binary created while the board was published (older binaries write no Card Log) would
otherwise never leave the queue, and neither would their comments. The check only reads when
nothing needs a baseline.

New cards have immutable `{PREFIX}-{10 random A-Z0-9}-{N}` keys by default; legacy keys stay unchanged.
Full keys are case-insensitive on input. Short forms resolve only when unambiguous, using the
stored key's number rather than an imported card's local sequence number. Unique indexes and
identity checks reject collisions.
Moves between boards retain that identity and use the transfer protocol above.

Web creation and lane moves queue the normal local lane Automations, including their existing
60-second settling time. A web edit aimed at a lane deleted locally is retained in history;
the surviving local lane generates a correction for the next push. Incoming remote soft deletes
retain card data. Confirmed local deletion (VIBE-282) removes the card and its owned data, retaining
only identity/import receipts and a payload-free hosted deletion outbox. These identities cannot
be re-created by a later pull. Delivery acknowledgements, rejection status and history recovery
include that outbox; replacement publications retire its old delivery marks. Existing soft-deleted
rows are not purged. Local deletion never calls the independent backup archive service.
Deleting a local board does not delete its published copy.

## Storage and compatibility

`board/14` adds card keys, soft deletion, change JSON, acknowledgement sequences and sync links.
`board/15` adds board/lane history and triggers. `board/16` adds the destination fingerprint.
`board/17` adds `BoardSyncRejectedFields`, which tracks unresolved fields without changing the
rejected log data, and the partial index `IX_BoardComments_RemoteSeq` over acknowledged rows.
`BoardComments.RemoteSeq = -1` marks a retained rejection; NULL is eligible
unsent state, 0 is local-only, and a positive value is the server acknowledgement.
`board/18` drops and recreates the board/15 history triggers with `COALESCE(BoardId, '')`, so a
lane whose `BoardId` is still NULL (an older binary's write before adoption) never fails on
`BoardHistory`'s NOT NULL; no row is rewritten. `board/21` adds `BoardSyncSkippedEntries`, one row
per pulled entry the desktop passed over (board, entry id, sequence, card key, kind and reason),
cascading with the board. `board/22` adds its nullable `Version`, the desktop version that last tried
the entry. All are automatic additive migrations. Older binaries can still open the database but do not
participate in sync reliably: they cannot emit change entries and may show soft-deleted cards.
Use a current backend to edit a published board.

The website owns its authenticated representation and SQL Server migrations in
`VibeRails-Front/Services/Boards`, `Data/Entities/Synced*`, and `Migrations`.
The desktop's four new routes remain root-only behind session and tab credentials; see
[API_SEC.md](../../../API_SEC.md). Tests use disposable databases and fake network clients.
Passing these tests is not a production deployment or verification of a live account.

The coupled test project in [Tests/headless/BoardSync.Integration](../../../Tests/headless/BoardSync.Integration/README.md)
requires the sibling Front checkout. It sends actual desktop HTTP JSON through the hosted
controller and sync service using disposable data and an in-process transport. It covers
bidirectional fields/comments/notes, offline conflicts, lost acknowledgements, identities,
local lane Automations and upload boundaries. Authentication middleware and SQL Server
concurrency remain separate verification concerns.

## Display labels (VB-69)

`displayId` is a portable card field; `displayPrefix` travels with board layout. Immutable card
keys and IDs still identify every event. Old cards keep their original keys as display labels.
The hosted board accepts the first label, allocates an available numeric label on conflict,
and appends a distinct correction event. It retains the original event unchanged for retries.
Desktop imports reserve the incoming label, rename any local occupant, and queue that change
atomically. Immutable legacy keys are reserved; an import colliding with one gets another label.
When either card is on an imported shared board, nothing is renamed or queued; see the VIBE-85
boundary rules above. The hosted LastSeq concurrency token serializes label allocation with all
other card writes.


## Complete attachment and commit content — October 20, 2026 (VB-ZXF0B-18)

Activity schema 2 preserves original attachment bytes and the complete stored
`SandboxDiffResponse` for every linked saved commit independently of display budgets.
`BoardSyncContent` reads all commit/attachment metadata (bounded at 2,001 to detect overflow),
uses `IBoardStore` for original content, and sends verified 4 MiB SHA-256 parts through
`PUT /api/v1/board-content/parts/{sha256}` on the configured Front origin, with the same
account/destination fingerprint and no redirects. Identical parts are reused. Successful
part ACKs are cached for an hour; failures are never acknowledged and retry on later ticks.

The small activity JSON holds full-content digest, length and ordered part references.
A schema-2 ACK is required, including for empty replacements. An older server cannot silently
accept omitted references; deploy Front before installing the desktop. Front rejects a
publisher's schema-1 downgrade once schema 2 has been stored. Portable Card Log delivery
continues independently. Rotating activity refresh upgrades existing published cards without
rewriting stored local data; unavailable/corrupt originals fail that card's publication rather
than acknowledging a shortened backup. Existing metadata-only links without saved code cannot
invent a missing original snapshot.

Each full asset has a 128 MiB transfer ceiling and at most 32 parts; a card can carry 2,000
commits and 2,000 attachments within the existing 8 MiB reference/metadata envelope. Oversized
content remains local and surfaces a retryable sync error; it is not silently truncated.
The ordinary session/summary/link display limits remain. Full code loads on demand in the
hosted viewer; attachment downloads recover original bytes. Browser reads retain current
card/membership authorization and verify every part and the complete content hash before
serving a private temporary file. No content hash alone grants access.

Parts use the existing owner quotas/reservations and orphan lifecycle. Activity publication
marks account-owned verified parts referenced in the same save as the activity row, while
holding the existing owner backup lock. Referenced parts and all older complete archives
are retained. Account quota still applies; removing automatic full capture does not delete
or reclaim previous versions. No schema migration or historical data conversion is required.


### Card key reader compatibility

Readers accept 5–10 ASCII letters/digits in the random middle section. New extended keys
remain limited to 32 characters total by storage. Existing five-character and legacy
PREFIX-N parsing runs first and is retained. New keys have ten cryptographically random
uppercase letters/digits by default. The local environment flag
`VIBERAILS_USE_LEGACY_CARD_KEYS=true` restores five-character generation for new cards only;
restart desktop processes after changing their environment. Generation lengths and the
rollback flag are independent of the reader bounds. Keys are never truncated, renamed
or reissued by the reader. Optional bounded
diagnostics report extension use without key input and cannot interrupt validation/sync.

Short-key lookup and display-ID reservation also accept all 5–10 middle lengths,
including deleted-key receipts. These SQL predicates retain the legacy branch and use
reader bounds independently of generation. Ship this fix with ten-character generation;
earlier compatibility releases could read full keys but still assumed five characters here.

## Clone parent links

A hosted clone's `created` entry can carry `clonedFrom: {"to": "card_…"}`. The create
operation validates a live parent on the same hosted board. Desktop pull adds that parent
to `NewBoardCard.LinkedCardIds` only when it still exists on the same local board; the normal
creation transaction saves both the card and link. Missing or locally deleted parents are
not resurrected. Existing entries and data are not backfilled. Desktop-created clones use
the ordinary draft-link path and publish their links through Board activity.
