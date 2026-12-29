# Board persistence

Local History (VIBE-433) has a [retention contract](../../VibeRails/Services/Board/SYNC.md#local-history-retention-vibe-433).
`board-history/1` adds indexes and `BoardPrunedChanges` without rewriting existing rows.
`BoardStore.HistoryRetention.cs` is the only maintenance path for superseded edits. Keep
its selection and receipt insertion in the same snapshot as the delete. Preserve the
server sequence and the local outbox order independently. The compact receipts participate
in pull deduplication, acknowledgement checks, account changes and recovery. Never prune
research, discussion, unsent entries or deletion markers to satisfy a display limit.

Epic cards (VIBE-443, `BoardStore.Epics.cs`) add no schema. An epic's list is text in `BoardCards.Description`;
reads find candidates with `LIKE` (about 4 ms over 860 real cards), parse them with `BoardEpics` and resolve
the listed keys in one query. The first page of `GetCardsPageAsync` carries every epic on the board from
the same read snapshot. List and text edits go through `UpdateCardCoreAsync`, so history, sync and
backup see an ordinary description change. Epics are passed over while the research queue is read, and
nothing is stored about it, so a card that stops being an epic is due again. The queue query has no useful
`LIMIT` for that reason: reading stops at the tenth card that isn't an epic.

Research versions (VIBE-410, `BoardStore.ResearchVersions.cs`) add no schema. A version is a
BoardComments row: the Research comment automatic research writes (`Kind='comment'`, system author
`Card research`), or a `change` row whose `Changes` has `research.to` (`text`, `summary`; a null
text is a removal). `ReadResearchHistoryAsync` lists them in the order they were written, from
values every copy of a row keeps: `CreatedUTC`, then `Id`. Never rowid: a restored data backup has
new rowids, moving a card to another board republishes its Research comment as a new row, and an
older version's merge copies the other card's in. All three keep the original time, and insertion
order would put first findings after every later correction. A merge by this version copies no
Research comment (`CopyDiscussionAsync`): `MergeResearchAsync` adds the source's current research
to the target's as one new version by the person who merged, with its attachment references
rewritten by the merge's own remap, and never brings back research that was removed on the source. `SaveResearchVersionAsync` dates a version strictly
after the one it replaces, so a clock that stepped back cannot reorder or tie them. It reads the
row ids first and the texts of only the versions asked for, because a card detail needs one. A Research comment with a `BoardDeletedComments`
tombstone and nothing after it is not a version: that is how research was removed before this
feature. `SaveResearchVersionAsync` appends to the log through `InsertLogEntryAsync`, so the row is
queued for sync like any change; a user's removal also writes the `deletedComment` entries that
hide the card's Research comments. **Do not add an UPDATE or DELETE here**: every change must
survive until Board sync and the data backup have it (owner requirement), and a test checks the
file. A research edit or removal expires an outstanding request in the local progress table
without touching or promoting the card.

`board-research/1` (VIBE-398) adds BoardResearchSettings, BoardResearchRuns and BoardResearchUsage.
`board-research/2` adds nullable `BoardCards.ResearchAgentEligible` and `BoardAgentResearchRuns`.
Only 10.14.15 wrote this marker and used this separate queue. Leave the marker unset. The
legacy runs are read for status until a modern request and pending ones are cancelled. Its
settings trigger still cancels them when any version disables research. No backfill, no cleanup.
`board-research/3` (VIBE-402, additive) adds nullable `BoardResearchRuns.Basis` (the description
an attempt read), `Tries`, `EndedUTC` and `CheckedUTC` (the card edit already judged a small
change). The candidate query and claim apply the start, retry, large-change and work-started rules
in SQL, except the size of a change, which the claim judges in its transaction. Older rows keep
NULLs and never restart automatically. Older versions ignore the columns.
`board-research/4` adds a partial index for the queue. Its `AppliedUTC` marks the start of
automatic research for cards created by people and for Jira and Azure DevOps imports.
Existing attempts keep their normal retry and change rules. Never enqueue an untouched
backlog on upgrade. Leave the legacy settings table and trigger for older clients. This
version neither reads nor writes the preference. Claims and completion are conditional
and cross-process. The usage ledger keeps confirmed counts after
cancellation/retry. These tables have their own UI polling and are intentionally unstamped;
successful results also write an ordinary stamped comment. See
[the research contract](../../VibeRails/Services/Board/Research/README.md).

Attachment additions, removals and merged files invalidate the claim within the write transaction.
An explicit cross-project refresh also marks the old attempt stale. The existing eligibility,
quiet and work-started checks apply before a new round. A transfer retires only republished
discussion rows, so previously removed research remains in local history.

`board-research/5` adds `BoardResearchProgress` and a partial index on request time.
The local, unstamped row holds a countdown or fresh research request scoped to the card's saved update
and preceding run ID, or a running attempt's step and source count. Step zero with a null
run ID records an explicit transfer refresh on an older card without an attempt. Send now
preserves that request and another transfer without refresh clears it. A fresh request admits
an older card only for the matching edit. It never sets the transfer marker. The deadline or
idle status check and request write share a transaction. Recheck eligibility at claim time and match progress
to the run ID so an older worker cannot affect a newer attempt. No backfill is required.

`board-research/6` adds nullable `AttemptRunId` and `AttemptStartedUTC` to `BoardResearchRuns`
without backfill. For attempts longer than four minutes, each progress report renews
`StartedUTC` in the same transaction so older workers also observe the five-minute lease.
An expired or replaced lease cannot be renewed. Elapsed progress uses the original
`AttemptStartedUTC` only when `AttemptRunId` still matches `RunId`. An older writer can
therefore start another run without clearing either field.

`board-research/7` adds an index on all live cards. Its `AppliedUTC` starts automatic research
for new agent creations. Keep the original cutoff for other cards. New attempts share
`BoardResearchRuns`, including retries and manual refreshes. The active lease on an agent
card uses `agent_running` on disk so a concurrently open older root cannot cancel it as
ineligible. Both active states report `running` to callers. The nullable `CreationOnly`
columns on `BoardCardSessions` and `BoardDesktopActivity` distinguish automatic MCP creator
attribution from subsequent work. The creator's card edits, ordinary MCP link and lease
renewals preserve attribution. Work declarations and progress comments end it.

`board-research/8` adds the same nullable marker to `BoardAdditionalCardSessions` and a
nullable `BoardCards.ResearchWorkStarted` marker for local agent progress. Write the latter
in the comment transaction even for an unlinked terminal or desktop. Tracker imports and
synced discussion leave it alone. Removing a progress comment does not undo work. Each
terminal link records 1 for attribution or 0 for work. A NULL link from before version 7
can count as attribution only for the exact MCP creator session. The cutoff still applies
to automatic research. An older card needs an individual request. No row is backfilled.

`board-session-commits/1` and `board-agent-skips/1` (VIBE-338, additive, no backfill;
`BoardStore.SessionCommits.cs`). `BoardSessionCommits` keys on card and sha: the post-commit hook
records the committing session for every card it is attached to (`ReadCommitTargetCardsAsync`, the
`link_board_commit` membership), in one writer transaction, first row wins. Unlinking a commit
(`RemoveCommitAsync`) sets `DismissedUTC` in the same transaction, so a check never names a commit
a person removed. `BoardAgentSkips` holds an agent's lane-step skips: `SkipLaunchEventForAgentAsync`
marks the launch event skipped, appends its `BoardLaunchReports` row with the session, inserts the
marker and the agent's comment (local-only, not sent to a tracker) and touches the card, all in one
transaction; `DismissAgentSkipsAsync` (people only) sets `DismissedUTC` and touches the card.
`GetLaunchEventsAsync` reads the newest skip's author as `SkippedByAgent`. Both tables cascade with
the card and are listed in `UnstampedTables`, because their writes touch the card instead.

`board-default-column/1` adds nullable `Boards.DefaultColumnId`, referencing `BoardColumns`
with `ON DELETE SET NULL`. No backfill or generation change. Lane creation/updates write it
in the same scoped, writable-board transaction as the lane; a single board value makes
replacing the default atomic. Clearing another lane never clears the selected one. The
column reader projects `IsDefaultForNewCards` only for a lane still belonging to that board.
Card insertion without an explicit lane resolves this preference inside its write transaction,
falling back to the first lane. The existing Boards change-stamp trigger covers the preference.
Older writers can omit the new column and keep their previous behavior.

`board-change-stamp/1` (VIBE-322, additive) adds the one-row `BoardChangeStamp` and AFTER
INSERT/UPDATE/DELETE triggers on the 24 tables the Board poll and the card editor's refresh read
(`BoardStore.ChangeStampTables`). Each trigger rewrites the row with `random()`, so every writer
moves it: other roots, older binaries, tracker and hosted sync. A random value rather than a
counter, so a restored file never repeats a value for different content. `GetChangeStampAsync`
returns it as 16 hex digits, or null without the row (the client then rereads everything). Hot or
unshown tables (desktop leases, dispatch and pending entries, launch events, embeddings, sync
ledgers, history) are listed in `UnstampedTables`; `BoardChangeStampTests` fails for a table in
neither list. The trigger list is frozen with the migration: a new table that a tile or the editor
shows needs its own migration with triggers. Dropping a stamped table drops its triggers too, so a
test that rebuilds one must also re-run `board-change-stamp`. No row is read or rewritten.

`WriteCardPositionsAsync` (VIBE-322) renumbers a lane in one `UPDATE … FROM` over `json_each`
instead of one statement per card; the ordering rule and the changed-rows-only write are unchanged.
`GetCardsAsync(descriptions: false)` reads `''` for every description, for title lists.

VIBE-282: local `DeleteCardAsync` permanently removes one live, project-scoped card through
`BoardStore.CardDeletion.cs`. Foreign keys cascade its content; explicit transactional cleanup
removes card-owned workflow reports/steps, dispatch, desktop activity and exemptions. Session
recordings, session completion records, other cards' links and repository-wide rules survive.
`board-card-deletion/1` adds empty identity/delivery receipts and tracker-import tombstones;
there is no backfill or purge. Sequences and reserved keys prevent identity reuse. The hosted
deletion outbox contains no card payload; remote history still uses the existing soft-delete
protocol. Backup archives remain independent. Older soft-deleted rows are left untouched.
Computed legacy keys are reserved per project; `StoredCardKey` reserves genuine stored keys
globally. Two legacy projects may both have a deleted `VB-1` without conflicting.
`board-card-deletion/3` repairs the first shipped `/1` table, which lacked `StoredCardKey`,
by adding the nullable column and its unique index when absent. Existing receipts are not
backfilled and old constraints stay in place (that earliest table still reserves `CardKey`
globally). Fresh databases already have the column and inline uniqueness. Never rely on
editing an applied table-creation migration to upgrade an existing database.
Identity checks recognize random keys in older receipts' `CardKey` without rewriting them;
older writers may continue omitting the new column.
The `BoardReleaseGate` HTTP integration cases create/read cards across host restarts using
both fresh databases and the pinned original deletion table. Release builds run them on
Windows, Linux and macOS before publishing; an empty or skipped test selection fails the gate.
`board-card-deletion/2` adds a shared insertion sequence for future Card Log entries and
deletion receipts, including inserts from older binaries. Existing log rows keep their
rowid order ahead of future entries; no history is backfilled. Card cascades remove their
log-order metadata, while the sequence high-water mark survives. This keeps lost-ACK retries
ordered across both outbox sources without using wall-clock timestamps.

VIBE-291 declares authorized discussion work by changing only the requested session/card link
from `chat` to `chat_work` through `AuthorizeDiscussionWorkAsync`. No schema migration or history
backfill is needed. The link keeps its name, creation time, tab ID, selection and default-card order;
context samples and previous comments remain unchanged. Only explicit `attach_board_session(work=true)`
calls make this transition. Coding-source checks may override historical chat-only provenance for
this session, but never planning, manager or review provenance. Board-managed worker counts include it.

`board-code-quality-exemptions/1` (VIBE-275, additive) stores explicit per-card/repository file
exemptions separately from legacy dashboard ignores. Scoped reads and transactional writes stay
behind `IBoardStore`; replacement/revocation retains original JSON and attributed revocation.
Local permanent card deletion removes card-scoped exemptions; repository-scoped rows survive.
There is no backfill. The existing all-table Board backup includes it.
Older versions cannot mistake a per-card exemption for a repository ignore. See
[file exemptions](../../VibeRails/Services/Board/CHECKS.md#file-exemptions-vibe-275).

`board-checks/2` adds nullable `BoardChecks.EvidenceJson` for full captured text and the exact
exemptions used by an attempt, separate from paged summaries. Completed evidence is immutable;
older rows remain readable without source text. `board-code-quality-ignores/1` adds the current
exemption/tombstone table and immutable history behind `IBoardStore`. Reads and data backups
observe the legacy ignore table in state.db without changing it; per repository, a process reads
it at most once every five minutes (VIBE-276), while a backup always reads it. Untouched adopted rules follow
old-side changes; locally edited rules/tombstones win conflicts, with old-side values archived.
New writes record the local OS account; never invent authors for legacy data. All these tables
are covered by the existing all-table Board data backup. See the [check contract](../../VibeRails/Services/Board/CHECKS.md).

`SaveLaneAutomationAsync` allows a pure permutation of the currently selected Job IDs even when
one has since become paused/unavailable. Soft-deleted Jobs hidden by the lane API may be omitted;
missing or wrong-project entries remain part of the visible set. The writable-board and revision checks still run inside
the transaction, and normal selection writes still cancel pending entries. Membership changes
retain the enabled, project-local Job validation for the whole new selection. No schema change.

`board-remote-origin/1` adds nullable `BoardCards.RemoteCreated`, with no backfill. Only a
new card inserted through `CreateSyncedCardAsync` sets it; local inserts write 0, old rows
read as false, and all update/acknowledgement paths preserve it. It stays local and travels
through card responses and indexed Board metadata. `origin=remote` filters before paging;
the human origin excludes remote-created cards. Older writers can omit the column.

`board-every-context/1` adds nullable message/revision columns to BoardContextSettings, independent
of the existing Agent context JSON/revision. Older Agent context writers omit and preserve them.
`board-app-context/1` (VIBE-229) adds the single-row `BoardAppContextSettings` table (`Id = 1`,
Message, Revision) for App context.
`project-context/1` adds `ProjectContextSettings`, keyed by the normalized Git project path
with the Board store's project path collation and an independent revision. It has no board foreign key.
It is in `UnstampedTables`: the App settings Context tab fetches it independently of Board polling.
No existing row is read, converted or moved. Every Context and
Agent context stay where they are and are read as the Board, Card and Card type levels.
`board-card-pins/1` adds nullable BoardCards.Pinned; old rows read as false. Automatic promotion
keeps pinned slots within attention groups, using the displayed order even when older writers
left interleaved Position values. Promote only unpinned cards in the touched card's group;
placing pins across the whole lane and regrouping afterward shifts them. New cards initially
have Position=0; allocate their extra unpinned slot at the group end before promotion so the
insertion itself does not redefine existing pin slots. Explicit moves retain
the marker. Both migrations are
automatic, additive and have no backfill. Pin writes and context reads/writes stay behind IBoardStore.

`board-sync-rebuild/1` adds the `BoardSyncRebuilds` ledger for owner-authorized replacement of a
conflicting hosted copy. Intent precedes remote deletion; delete/publish/upload phases survive
restarts. A replacement still in its delete phase can end as `abandoned` (no deletion made) when the
host no longer confirms ownership. Binding the replacement, resetting portable receipts and appending current host snapshots
commit together. Keep original local rows and local-only entries; retire old creation deliveries
and use fresh baselines, including for previously rejected creations. Completed receipts remain
until explicit board deletion. No startup backfill or manual upgrade step is required. See
[the sync contract](../../VibeRails/Services/Board/SYNC.md#ordering-retry-and-identity).
VIBE-88 adds no schema. After the account is linked again with a new key,
`RebindSyncRebuildAsync` moves a pending replacement and its link to the new destination in one
compare-and-swap. `AdoptHostedLogEntriesAsync` records queued rows as sent when a hosted copy
being published to again already stores them: same card and kind, effective ledger NULL, and no
sequence collision. Both are ordinary state writes made during sync, never at startup
([SYNC.md](../../VibeRails/Services/Board/SYNC.md#vibe-88-linking-unlinking-and-linking-the-account-again)).

`board-post-processing/1` (VIBE-185) adds `BoardCards.PostProcessed INTEGER NOT NULL DEFAULT 1`,
nullable `GhostReason` and `IX_BoardCards_PostProcessPending` (`WHERE PostProcessed = 0`). The
default is the no-backfill rule: every card that existed before the migration, and every card an
older binary inserts, is already processed; only `InsertCardAsync` writes 0. Candidates
(`BoardStore.PostProcessing.cs`) are live, unprocessed cards in the last lane (Position, then
CreatedUTC) of a board with at least two lanes, unchanged since the settle time.
`CompletePostProcessingAsync` re-reads the card in its write transaction and applies only while it
is unprocessed, live, in the same lane and not touched since the read, and while that lane and its
board keep the names the pass judged and the lane is still the last of at least two (lane edits
never touch the card, VIBE-185 review N1). It neither touches nor promotes the card. Ghost changes write local-only (`RemoteSeq 0`) Card Log entries; the ghost is
not a sync field. `FindSessionLlmAsync` (`BoardStore.SessionLlm.cs`) reads a session's Board launch
selection, then its `Sessions` row and `Environments` from state.db, behind the usual schema probes.

`board-code-links/1` adds `BoardCodeLinks` for up to 50 GitHub PR/commit references per card.
Canonical URLs deduplicate within each card. Add/remove rechecks live project membership in
its write transaction and touches the card; merge copies and deduplicates links while retaining
source rows. No old data is converted. Session export reads references through `IBoardStore`.

`board-agent-workflow/2` (additive, `BoardStore.BoardManager.cs`) adds `BoardManagers` (one
selection, options JSON and revision per board, cascading with the board; clearing deletes the
row so the revision reads 0 again) and `BoardManagerSessions` (each board manager launch). It
shipped in the first build (applied 2026-10-23 on the owner's machine), so its SQL never changes.
`board-agent-workflow/3` (VIBE-204, additive) adds the single-row `BoardManagerFeature` table (the
AI board manager switch; no row reads as off) and nullable `BoardManagers.Instructions` /
`MaxWorkers` (NULL reads as no standing orders and one worker). No backfill; the first build's
upsert names only its own columns and leaves the new ones as they are.
`ValidateAgentWorkflowAsync` runs inside the card write transaction: Agent mode needs the card's
own `ManagerSelection`, or, while the switch row says on, a `BoardManagers` row for the card's
lane's board. With the switch off it is the rule from before board managers, with the same
message. An update re-checks only when the workflow, the manager or the board actually changes
(a resent unchanged value is not a change), so removing a board manager or turning the switch off
never fails a title edit.
`GetBoardEventsAsync` unions `BoardComments` (all kinds, not hidden, not deleted; a soft-deleted card
keeps only its `deleted` row), permanent deletion receipts and `BoardAgentCompletions` for the board's cards after a `ToDb`
cursor, ordered by stamp, source and rowid; `managedOnly` keeps board-managed cards plus any card's
workflow/manager `change` row, `excludeSessionId` drops the caller's own rows, and a full batch is
trimmed so it never ends inside a group of rows that share a stamp; a batch that is one stamp
throughout returns that whole group (up to 10,000 rows) so the cursor never skips its tail. `GetManagedCardsAsync` reads
Agent cards through `CardSelectSql` plus lane names and the newest discussion time;
`GetManagedWorkerSessionsAsync` lists worker and planning-worker attachments (both session tables)
on board-managed cards. Older binaries ignore all three tables' new parts; an Agent card they save
still names its own manager, so nothing they read changes.
`GetOpenSessionOwnersAsync` (VIBE-262, no schema change) reads state.db `Sessions` rows still open
(`EndedUTC IS NULL`) with a recorded `OwnerPid`, for at most 200 ids, behind the `_stateFeatures`
probes; a file without those columns answers none. The host decides whether the owner still runs.

`board-agent-workflow/1` adds nullable `BoardCards.WorkflowMode`, `ManagerSelection` and
`ManagerOptionsJson` without converting older cards. NULL workflow reads as `manual`.
Agent workflow manager settings are independent of worker `Assignee`/`BaseLlmOptions`;
partial updates retain them and clearing the manager requires switching to manual in the
same transaction. Settings history is local-only (`RemoteSeq=0`), preserving the hosted
sync field contract. Existing session Origin text distinguishes `agent_manager` and
`agent_worker` without changing session tables. Lightweight activity reads include workflow
mode; older writers continue to omit and preserve the new columns.

`board-desktop-activity/1` adds leased desktop MCP activity behind `IBoardStore`, separately
from terminal sessions. Client identity comes from the MCP host. Starts validate current
project/card membership; renewal never revives expired or ended rows. Closing/deleting a card
or renaming its lane to a completed/closed lane ends activity through additive triggers, so
older writers also end live activity. Reopening requires an explicit new start. The tile and
editor read the app label from retained rows on requested, undeleted cards. A fresh lease on
an open card takes precedence, then the most recently renewed row. A declared name persists
across ordinary refreshes. Desktop creation writes an already-ended creator row in the card's
own transaction, including for cards created in a closed lane or another local project.

`board-lane-workflow/1` adds per-entry ordered workflow snapshots and append-only step reports.
All current lane dispatch is sequential per card; the existing per-Job overlap guard remains.
Use current workflow/event identity for decisions and user skips, and wait for actual run
completion before advancing. Setup is additive with no history conversion or backfill. See
[ordered lane workflows](../../VibeRails/Services/Board/ARCHITECTURE.md#ordered-lane-workflows).
`board-lane-workflow/2` removes the settings triggers that retired the entire snapshot. Lane
settings edits still cancel pending entries; committed runs retain their report/skip lifecycle
until the card moves. No stored workflows or receipts are rewritten.

VIBE-55 retires active use of `board-search/1`'s JSON-vector cache without deleting it.
`GetSearchDocumentsAsync` pages full live titles/descriptions, visible Comments/retained notes
and handoffs behind `IBoardStore`, preserving source boundaries and compact recall metadata.
It excludes change history and deleted/hidden discussion and never loads cached JSON vectors.
Background reconciliation copies these sources into the shared `search.db`; tokenization and
inference happen after the source read snapshot closes. UI/MCP queries use the shared index,
with no source-database enrichment or query-driven indexing. See the
[search contract](../../VibeRails/Services/BertV2/README.md).

`board-attention/1` adds `BoardAttentionRequests` and a trigger that resolves its rows when
`BoardCards.Flagged` is cleared, including by older binaries. No old rows are converted.
Agent flag updates validate `FlagReason` and write the flag, comment and request in one
transaction. Comments remain `Kind=comment`; `Changes.attention.to=true` marks them for red
rendering and survives sync/merge. Local request/session attribution is not synced. Requests
and comments remain stored after clearing. Terminal reads join current live cards and unresolved
requests, mapping Worker sessions through existing JobRuns/JobRunActions recordings.

`board-recall/1` adds `BoardHandoffs` and `BoardRecallEmbeddings` without modifying old rows.
Handoffs append with server provenance and a full Comments receipt in one scoped transaction;
the task description/history remain unchanged. Merge copies them and retains source data.
The derived BGE cache uses a version tied to current card text/handoff; stale vectors are ignored.
Candidate file names come from snapshot JSON metadata only. Keep recall reads project-scoped,
behind `IBoardStore`; historical description logs are not search documents.

`GetLocalBoardsAsync` lists existing local board identities without seeding projects.
`ReorderBoardsAsync` validates the complete project board set and updates existing `Boards.Position`
values atomically. The first position is the default board; reordering does not move cards or lanes.
`FindLocalCardAsync` resolves a live card by row ID or full stored permanent key across projects,
never by display ID or short-key alias. These support explicit MCP targeting (VIBE-28); writes
still use the resolved owning project and existing transactional checks. No schema change.

`board-starter-workflows/1` retains historical recipe intents and its settings triggers for
older versions. New boards no longer insert intents and current Board reads/scheduling never
recover them. Keep the schema, old intents, installed recipes and existing lane selections
intact. Compatibility store methods remain; do not backfill, reset, convert or clean up old rows.

`board-lane-dispatch/1` adds a dispatch ledger and cancellation triggers that write only to that
new table. Existing queue/schema writers remain compatible. Busy events stay pending; the drain
evaluates all due local entries oldest first, including multiple cards for the same Job. Per-card
prerequisite checks and the Job overlap guard decide which entries can run. Exact event
identity protects reentry from stale acknowledgments. Run commit and Board acknowledgment remain
independent. Status reads reconcile immutable trigger keys with local Job runs, including a run
committed before acknowledgment failed. Never backfill or infer execution from an empty queue.

`board-reviews/1` adds canonical review attempts/reports without changing old rows. Keep all
review access behind `IBoardStore`. Only the owning linked session can finalize evidence; the
report and its single discussion reference commit together. Saved reports are immutable.

## Remote launch sync check (VIBE-26)

`IsCardSyncAppliedAsync` scopes the live card to its project and Board, checks the complete
skipped-entry ledger by immutable card key through the requested sequence, and reuses the
incoming-sync field-protection rule. These reads share a deferred transaction; no writer lock
or schema change is needed. Retained rejected history is not a permanent launch block once
its fields have been corrected and acknowledged. Keep this check behind `IBoardStore`.

## Shared origins (board/26, VB-52)

`BoardStore.SyncRecovery.cs` reconciles proven hosted-history forks for locally owned boards.
Local content is authoritative (2026-10-20 owner direction): remap ordinary delivery receipts,
requeue missing events and append current local field/liveness snapshots atomically. Preserve
content, local-only rows and rejected delivery policy. Never apply this recovery to an imported
board. No schema change or startup rewrite is needed; see the [sync contract](../../VibeRails/Services/Board/SYNC.md#ordering-retry-and-identity).

`BoardStore.Sharing.cs` holds shared-board imports and atomic remote layout application.
`BoardSharedOrigins` pins remote identity, destination/key fingerprint and prefix separately from
legacy sync fields. Setup adds the table without converting old rows. Since VIBE-235 nothing
imports and imported copies never sync; `GetSharedBoardOriginsAsync` marks them in the board list
and their rows stay untouched. Keep imports project-scoped, retain cards when retiring remote lanes,
and preserve the expected-layout check. Legacy remote keys are accepted only for shared imports.
`ReadCardForWriteAsync` and the board/card write guards enforce read-only access inside write
transactions. Keep stamped legacy import/replay paths separate from user writes. The normal
application neither imports nor replays shared boards; pending shared lane entries are retained
but excluded from dispatch. No schema change or historical cleanup accompanies these guards.
See the Board `SYNC.md` contract.

## Card actions (board/25, VIBE-1)

`BoardStore.CardActions.cs` owns atomic merging, user-only discussion tombstones and cross-board
log delivery. `BoardDeletedComments` retains removed entries; `BoardComments.SyncBoardId` pins
each transferred event to its original board; `DiscussionHidden` hides superseded discussion
copies while leaving stored rows intact. `TransferRemoteSeq` holds transferred delivery marks;
`BoardSyncLog` reads the effective ledger. A conditional trigger keeps those rows local-only in
the legacy ledger even after an older sync backend resets it. Only moves bind existing rows;
schema setup is automatic and has no backfill.
Discussion reads/counts include legacy notes and exclude both deletion markers and superseded
copies. New notes are comments. Move and merge operations validate both endpoints inside the
writer transaction. Only moves with a resolved `BoardMoveTarget` may span projects (VIBE-434).
`BoardStore.Transfers.cs` freezes a computed legacy key, reserves the destination number and
display ID and updates ProjectPath and ColumnId together so lane triggers see the new owner.
The same transaction invalidates research in flight, optionally queues new research and
transfers log delivery. Do not expose merge or comment deletion as MCP tools.

Read the cross-layer [Board contributor guide](../../VibeRails/Services/Board/AGENTS.md) and
[architecture/data model](../../VibeRails/Services/Board/ARCHITECTURE.md), plus the
[database migration policy](../DB/AGENTS.md), before changing this component.

This directory owns `IBoardStore`'s SQLite implementation in `~/.vibe_rails/board.db`, including
component migrations `board/1`–`board/26`. The historical `VibeRails.Services.Board` namespace
does not move this code back into the application project. Keep DTO/contracts in
`VibeRails.Data.Abstractions/Board`; keep Git, live terminal state and UI policy in the host.

`SqliteStorage` chooses the same `board.db` beside `state.db` for root, stdio MCP and lane Automation
scheduling, including Debug. It starts fresh; legacy Board tables/data in `state.db` remain untouched
and unused. Do not import, merge, synchronize or clean them up without a new owner request.
All Board reads/writes, including the durable lane-entry queue, stay behind `IBoardStore` so a
future shared API-backed Board can implement that boundary. Jobs and terminal session history
remain local in `state.db`; `BoardStore` reads those references through a separate connection.

Only scheduler compositions opt in to Board event consumption (`consumeBoardEvents: true`).
Commit hooks and non-scheduling Automation hosts resolve a state-only `JobStore` and must work
without opening `board.db`, even if that file is newer, busy or damaged.

Reads that reach into `state.db` (`GetRunningAutomationsAsync`, `GetAutomationSessionIdsAsync`,
`DescribeLaneAutomationsAsync`, `GetAgentRunsAsync`, `FindSessionAuthorAsync`,
`FindSessionLaunchedEnvironmentAsync`, `FindSessionOutcomeAsync`, `GetSyncSessionOutcomesAsync`) still probe the schema first so a
stdio host can open a file that never held Automations or Sessions, but they go through the
store's `SqliteSchemaFeatures` memo (VIBE-27): a table or column seen once is never probed again
for the life of the instance, a missing one is asked for on every call. Use `_stateFeatures`
for any new state.db probe on a read path; keep `SqliteSchema.HasColumn` for migration SQL,
which must see the file as it is inside its transaction. Only the probe is remembered: the row
reads behind it stay live, so pruned `Sessions` history still falls back to the card-session
label (`BoardDatabaseIsolationTests` pins that) and a run's status is never served from memory.

Preserve scoped transactional lookups, persistent per-project numbering, dense ordering,
current-state card/attachment writes, and atomic commit snapshots. Add a new migration for schema
changes and update schema/compatibility tests. Use temporary databases for verification.

For future feature removals, stop the current code's reads/writes and retain unused tables,
columns, and data. Feature removal does not request destructive database cleanup; unused schema
is accepted technical debt. The owner accepted the already-shipped `board/8` retirement below
for that release only. It is not a precedent for dropping other retired storage.

A project's first board is named by `BoardStore.ChooseDefaultBoardName`: the custom project
name (latest `Sessions.ProjectDisplayName` for the working directory), otherwise the repository
folder name, never the retired `"Main"`. Existing boards are left as they are. Lane adoption
during schema reconcile uses the folder name, since that pass cannot read the custom name.
The custom-name lookup uses `OpenStateAsync`, retaining the shared SQLite configuration and
five-second timeout used by other state reads.

`board/6` adds revisioned board context, lane Automation settings and a durable debounced
lane-entry queue. SQL card-insert/lane-change triggers write only to these new tables, so older
card writers also participate. `DB/JobStore.Board.cs` reads settled entries through `IBoardStore`,
commits ordinary Automation run/action snapshots in `state.db`, then acknowledges the exact event
in `board.db`. The unique run TriggerKey deduplicates retries after a failed acknowledgement.
No transaction spans both files; a move/settings edit racing an already-read event can still
queue a run, an accepted best-effort tradeoff. Card/lane deletion cascades pending entries;
editing a lane's Automation cancels its pending entries without triggering existing cards.
Soft-deleting a Job rewrites every lane that selected it the same way (`RemoveJobFromLanesAsync`),
so a deleted Automation never lingers in lane settings or queues entries for new cards.

`board/7` adds `BoardLaneAdditionalAutomations` and `BoardPendingAdditionalAutomations` for
multiple selections. The first job stays in the board/6 tables, preserving existing selections,
pending entries and old schedulers. Additional card triggers write only to the new queue. A
header-update trigger clears additional selections (and cascades their pending entries), so old
single-job settings saves replace the whole selection and advance the same revision. New saves
rebuild the additional selections in that transaction. Both queues use the same separate-commit
handoff. An old binary still using `state.db` cannot see or consume this database's queue.

`board/8` is breaking: it drops the three description-history tables, purges soft-deleted
attachments (content cascades), removes `DeletedUTC` and `WipLimit`, and stamps generation 3.
Existing databases upgrade automatically, with a backup and SQLite transaction coordination. Current descriptions,
files, comments, notes, sessions, commits and automation settings survive. Old migration SQL
remains in `BoardStore.LegacySchema.cs` only for upgrade sequencing, never runtime history.
`board/9` adds `BoardCards.Flagged` (default false). It is separate from blocked and is returned
in list/detail responses. Replacements accept the last write; append uses the transaction's
current text and validates the combined length before changing any fields.

`board/10` adds `BoardAdditionalCardSessions` for multiple cards per session. Since VIBE-352 those
cards may belong to different local projects; no schema change was needed, and an older binary
reads the extra rows of its own project as before.
Keep primary rows in `BoardCardSessions`; do not convert/backfill them. Reads union both tables,
preferring the primary row for a duplicate pair from an older writer. The original link stays
the default, with oldest remaining attachment as fallback. `FindSessionLinkInProjectAsync` answers
the same ordering within one project. Link validation runs inside the write transaction and refuses
only a duplicate pair; rename/unlink scopes both card and session, and deleting a primary card does
not cascade additional attachments. Old versions keep reading/writing the primary table.

`board/11` adds `BoardProjectKeys(ProjectPath, Prefix, CreatedUTC)`: the prefix a project's card
keys display (`BoardStore.ProjectKeys.cs`). The migration seeds `VB` for every project present in
`BoardCardSequences` or `BoardCards`, so upgrading rewrites no key. `CreateCardAsync` assigns a
missing prefix inside the same write transaction, before the number: `VB` when the project already
numbers cards (an older binary numbered them and shows `VB-n`), otherwise the first of the
folder-name candidates from `BoardKeys.DerivePrefixCandidates`, then random letters, that no other
project's row uses. Card reads `LEFT JOIN` the table and `COALESCE` to `VB`; the lane-automation
TriggerKey and link-candidate search build the key the same way. Key lookups match the number
plus either the project's prefix or the `VB` alias. A prefix is never updated or deleted by the
current code; there is no override, and old versions ignore the table entirely.

`board/12` adds `BoardJiraConnections` (one row per board) and `BoardJiraLinks` (one row per
mirrored Jira issue, unique on site and numeric issue id, cascading with the card). The API
token is not a column; it stays in `jira-tokens.json` beside `state.db`. No backfill. An older
binary ignores both tables. A link's `SiteId` is the connection id, and Jira issue ids are only
unique within one site, so changing a board's site gives the connection a new id (the upsert
updates `Id`); old-site cards keep their old links and are no longer updated. A pulled card and
its link are written in one transaction (`CreateJiraCardAsync`). Saving a connection checks the
board exists in the same statement.

`board/13` adds the `Boards_DeleteJiraConnection` trigger: deleting a board, from any binary,
deletes its Jira connection. It is a trigger rather than a foreign key because `board/12` already
shipped the table. No cleanup of existing rows; `GetJiraConnectionsAsync` skips a connection whose
board is gone, and the next scheduled pull prunes tokens that no longer have a connection.

`board/28` (VIBE-102, additive) adds six nullable `BoardJiraConnections` columns for a connection
made from a pasted Jira board link: `BoardLink`, `JiraBoardId`, `JiraBoardName`, `ColumnMap`
(JSON: the board's columns in order, each with a picked lane id or null for automatic),
`NarrowJql` and `SkipOldDone`. No backfill: a VB-40 row (site plus JQL) keeps pulling as before.
A board connection still writes the board filter's JQL into `Jql`, so an older binary, which reads
only `Jql`, keeps pulling the same issues. An older binary's upsert names only the board/12
columns, so it leaves these as the current version wrote them.

`board/29` (VIBE-102, additive) adds nullable `BoardJiraLinks.Mapping`: where the last pull
placed that issue (a board connection's lane target and story points field). A pull skips an
issue whose Jira `updated` is unchanged only while this also matches, so a changed lane pick,
points field or JQL-to-board switch re-applies existing cards without editing them in Jira. A
NULL row (written before board/29, or by a JQL connection without a points field) still skips
on a JQL connection and is re-applied once by a board connection. No backfill. That describes
older versions: since VIBE-236 a pull never updates a linked card, and writes `Mapping`,
`IssueUpdated` (and the Azure DevOps `Rev`) only at import, so those versions still skip an
unchanged item. It never reads them; the columns and their data stay as they are.

`board/14` (VB-51, additive) adds `BoardCards.CardKey` (the stored random key of a new card,
unique where not NULL), `BoardCards.DeletedUTC` (soft delete), `BoardComments.Changes` (the
Card Log's field diff JSON), `BoardComments.RemoteSeq` (sync state; `IX_BoardComments_Unsent`
covers the unsent rows) and `BoardSyncLinks` (one row per board published to viberails.ai,
cascading with the board). Card Log rows are written by `InsertLogEntryAsync`
(`BoardStore.CardLog.cs`) inside the same transaction as the card write. Every read filters
`DeletedUTC IS NULL`. No backfill; an older binary ignores the columns, reads `comment`/`note`
rows only, and shows soft-deleted cards.

`board/15` adds `BoardHistory` and additive board/lane-change triggers. `board/16` adds the
nullable `BoardSyncLinks.DestinationKey` fingerprint. Neither rewrites historical rows. Human
History reads are explicit and paged; normal card detail does not query change history. See
[SYNC.md](../../VibeRails/Services/Board/SYNC.md) for conflict ordering and upload boundaries.

`board/17` adds `BoardSyncRejectedFields` for per-field protection of rejected sync entries
(`RemoteSeq = -1`); only acknowledgement of a later local correction releases those fields.
Rejected rows and their content stay in the Card Log. Rejected creations keep dependent edits
local while other cards sync. See the rejection policy in `SYNC.md` for repair and status behavior.
It also creates the partial index `IX_BoardComments_RemoteSeq` (`RemoteSeq > 0`).

`board/18` drops and recreates the five board/15 history triggers from the corrected constant
(`BoardStore.History.cs`): the lane triggers now `COALESCE(BoardId, '')`, because a lane's
`BoardId` is NULL until adoption while `BoardHistory.BoardId` is NOT NULL, and a trigger must
never make an older binary's lane write fail. No row is read, rewritten or deleted.

`board/19` (VB-63, additive) adds `BoardContextSamples`: one row per card launch with the session
id, intent, CLI, selection, the estimated tokens (total, prompt, card read), characters and the
breakdown JSON the host measured (`BoardStore.ContextSamples.cs`). `RecordContextSampleAsync`
inserts the row and, in the same transaction, a Card Log `change` entry by the system author whose
`Changes` is `{"context":{"to":{tokens, chars, prompt, cardRead, intent, cli, breakdown}}}` with a
readable "Agent launch context ≈ N tokens" body, so the sample syncs and shows in History. The
card is not touched or promoted. `GetLatestContextSampleAsync` reads the newest row for the card
editor. No backfill; an older binary ignores the table and the `context` field.

Session commit linking reads this membership inside the commit-write transaction and writes the
snapshot to the target and all same-project attachments atomically. One failed write rolls back
every new link. Repeats leave existing metadata/snapshots unchanged and fill missing links.

`board/20` (VB-69, additive) adds nullable `Boards.DisplayPrefix` and `BoardCards.DisplayId`,
a case-insensitive project/display-ID unique index, and `BoardDisplaySequences`. It backfills
DisplayId to the existing immutable/legacy key as requested. Allocation, local collision rename,
Card Log corrections, and draft-link creation run inside the card write transaction. NULL values
from older writers continue to display their immutable key. Nothing changes CardKey or row Id.
A label may never spell another card's key or a short form of it (`ShortKeyMatchSql`, shared with
lookup): the owner check reserves them, a manual collision is a 409 and an incoming label that
spells a key goes to a new label. A label prefix that keys also answer to (the project's key
prefix, or `VB`) numbers from the card high-water mark, and local key minting skips a number
whose short form a label already holds. A pulled web card's number is adopted only within
`MaxAdoptedCardNumberGap` of the high-water mark; an exhausted sequence is a validation error.

`board/21` (additive) adds `BoardSyncSkippedEntries`: pulled sync entries the desktop can never
apply, recorded so the cursor moves past them and the status view counts them. It cascades with
the board and is cleared when a re-publish lands on a different remote board. No backfill.

`board/22` (additive) adds the nullable `BoardSyncSkippedEntries.Version`: the desktop version that
last tried the entry. `RetrySkippedSyncEntriesAsync` moves the link cursor back to just before the
earliest entry an earlier version tried (NULL counts as earlier) and records the current version on
those rows in the same transaction; the stamped Card Log writers delete an entry's row in the
transaction that applies it. No backfill; older binaries never name the column.

`board/31` adds `Boards.SyncEnabled` (default 1 for existing boards); new boards explicitly start
at 0. It is separate from the retained `BoardSyncLinks.Enabled` legacy column, and its scoped
write does not delete a hosted copy or sync ledger. `board/23` adds `BoardSyncLinks.ActivitySchema`
(default 0) and `ActivityAfter`. Old publications keep these columns for compatibility;
unpaused boards upgrade publications automatically when an API key is configured.
The per-board opt-in UI is retired. `GetBoardsForSyncAsync` enumerates boards with no sync link
as well as enabled publications, so first publication is automatic. Disabled boards with a
retained link stay paused until **Sync now**; no old values are backfilled or removed.
The sync service excludes dedicated tracker boards and retained shared copies before publishing;
activity and card reads still use each board's project scope.
The cursor makes bounded card refresh fair across root processes/restarts under the sync lock.
Activity reads remain behind `IBoardStore`, with SQL row/actual-content bounds before loading
payloads. Existing stored snapshots and unlimited local attachment uploads are unchanged.
`GetSyncSessionOutcomesAsync` accepts at most 200 IDs obtained from scoped linked-session metadata.
It uses one state-database connection and a joined query after one batch of schema checks; summaries
are bounded before materialization. The single-session reader still serves ordinary card context.


## Dedicated Jira boards (VIBE-103)

`board/30` adds nullable `BoardJiraConnections.DedicatedBoard` with no schema-time backfill.
Connect and writing pulls call `IBoardStore.EnsureDedicatedJiraBoardAsync`: one transaction creates
a separate local board, clones lanes without Automations, remaps lane choices, moves only that
connection's live imports still on the source board using the ordinary log-transfer path, and
moves the connection. IDs, comments, attachments, sessions and commits survive; local cards stay.
Repeated calls use the existing dedicated board. Old writers preserve the new column. Card reads
project the Jira issue key from retained `BoardJiraLinks`; no card-origin backfill is required.
`CanTakeOverBoardAsync` checks, in the same transaction, whether the source board is unused (no
live card but the connection's imports, no lane Automation selections, no other tracker
connection, `SyncEnabled=0`, no `BoardSyncLinks` or `BoardSharedOrigins` row, and another board
without a dedicated connection remains). Such a board only gets `DedicatedBoard=1`: no clone, no
rename, no card move. `newBoard: true` skips the check. No schema change; nothing is backfilled.
`CreateColumnAsync(first: true)` inserts a lane at position 0 and renumbers the rest densely in
the same transaction; trackers use it for their on-demand overflow lane.

`board-jira-delivery/1` adds the outbound Jira ledger and a future-comment trigger without
backfilling history. Comment `Changes.syncToJira.to=false` suppresses delivery. Local session
linking records a deduplicated intent in its transaction. Copied discussion carries `jiraCopy`
and never requeues; same-card Board moves rebind existing source IDs. Preserve these rules
when changing discussion copy/merge/sync. Public capability URLs in this local ledger must
never enter logs or hosted Board projections.

## Azure DevOps boards (VIBE-166)

`board-ado/1` (additive) adds `BoardAdoConnections` (one row per board, `UNIQUE(ProjectPath,
BoardId)`, id `ado_` plus 12 hex), `BoardAdoLinks` (one row per mirrored work item, unique on
connection and integer work item id, cascading with the card, indexed on `CardId`) and the
`Boards_DeleteAdoConnection` trigger, a copy of `Boards_DeleteJiraConnection`. These are new
tables on purpose, never Jira's with a provider column: an older binary reads every
`BoardJiraConnections` row as Jira, and its `BoardComments_QueueJira` trigger and drain would
post Azure DevOps comments to Jira. The PAT is not a column; it stays in `ado-tokens.json`.
A link's `ConnectionId` is the connection id, and work item ids are unique only within one
organization, so a new organization or project mints a new connection id (the upsert updates
`Id`), exactly as a Jira site change does. `CreateAdoCardAsync` writes the card and its link in
one transaction; saving a connection checks the board exists in the same statement.
`EnsureDedicatedAdoBoardAsync` shares its takeover check, lane-clone and card-move core with the Jira version
(`BoardStore.TrackerBoards.cs`); the board is named "Azure DevOps · {team or query name}" and,
like every new board, starts with `SyncEnabled=0`, so no binary uploads it until the owner
publishes it. Card reads project the newest linked work item id as `AdoWorkItemId` beside
`JiraIssueKey`; the paging origin filter accepts `ado`, and `human` excludes both trackers.
Connect discovers a query's name after board creation and calls the same store operation again.
It conditionally replaces only the provisional project label, with the normal 60-character
limit; the name check and rename are atomic, so custom board names are preserved.

`board-tracker-reconnect/1` (VIBE-423, additive) adds `BoardTrackerRetiredConnections`: per
unlinked Jira or Azure DevOps connection id, the source it pulled (a key the tracker service builds),
plus `ReconnectedUTC`/`RefreshedUTC` for the one refresh after a reconnect. Unlink deletes the
connection and writes the row in one transaction (`RetireTrackerConnectionAsync`); a Save of that
source in the project reuses the id. Writing pulls then delete the cards the connection imported
before the reconnect that hold nothing but what the import wrote (`UntouchedImportsSql`: only the
`created` row and the pull's own notes, no later write, flag, pin, block, card link or row in a
work table), through the ordinary permanent delete without a tracker tombstone, so the same pull
imports them again. The deletion, fresh card and link commit together for each item actually read.
Jira waits for the final page and Azure DevOps waits for all detail batches. Cards outside the
query or past a cap stay intact. `CompleteTrackerReconnectAsync` ends the reconnect when a Jira pull has read
every page; Azure DevOps ends it after one pull, whatever its detail budget deferred. Anything
uncertain is kept. Bookkeeping only: no card data, no foreign keys,
listed in `UnstampedTables`, ignored by older versions; no backfill.

`board-ado-delivery/1` (additive) adds `BoardAdoDeliveries`, the same shape as
`BoardJiraDeliveries` with an integer `WorkItemId`, and the `BoardComments_QueueAdo` trigger,
which writes only to that table. Comment `Changes.syncToJira.to` is the generic "send to this
card's tracker" flag despite its name: `false` suppresses Azure DevOps delivery too, so an older
binary's internal note is never posted. The trigger also skips `jiraCopy` discussion copies,
comments by the `Azure DevOps` agent (the pull's own notes), hidden discussion and rows pulled
from viberails.ai, and uses `INSERT OR IGNORE`, so an older binary's comment write never fails.
`QueueAdoSessionAsync` runs beside `QueueJiraSessionAsync` in the session-link transaction, and
same-card Board moves rebind ADO delivery source ids with the Jira ones. No backfill of earlier
discussion or sessions; the Jira tables, triggers and ledger are unchanged.
