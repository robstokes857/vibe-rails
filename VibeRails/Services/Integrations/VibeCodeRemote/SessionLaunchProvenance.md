# Launch context in session backups

Newly prepared session envelopes (schema 3, VIBE-51) carry what the desktop already records about
how the session was linked and launched, in two private top-level sections beside `"start"`.

`cardLinks` lists every live card link of the session, primary first: `cardKey`, `displayId`,
`origin` (how the link was made: `launch`, `chat`, `code_review`, `automation`, `agent_manager`,
`agent_worker`, `mcp`, ...) and `selection` (the picker key it launched with). No titles,
descriptions or paths. Links to deleted cards are left out.

`launchProvenance` holds the run records:

```json
{
  "launchProvenance": {
    "schemaVersion": 1,
    "sessionId": "<the envelope session ID>",
    "records": [
      {
        "source": "launch",
        "runId": "run_example",
        "sessionId": "<the envelope session ID>",
        "definitionType": "preset",
        "definitionId": "preset_example",
        "definitionName": "Code review",
        "triggerKind": "board-lane",
        "triggerKey": "board-lane:entry_example",
        "purpose": "code_review",
        "relationships": ["main"],
        "sessionOrigin": "lane_review"
      }
    ]
  }
}
```

The records retain explicit run-to-recording relationships from `launches.db` and
legacy Automation runs in `state.db`. Legacy records have `source=job`,
`definitionType=job`, and the existing `JobTriggerKind` name (`Manual`, `Schedule`,
`Commit`, `PreCommit`, `BoardLane`); a retired value with no current name is written
as its number. Current launch records retain their existing trigger strings, such as
`manual`, `schedule`, `before-commit`, `after-commit`, `board`, `board-lane` and
`rule-violation`. Purpose and trigger remain separate: a manual review is still a review.
`sessionOrigin` retains the launch context's recorded Board role when available.

`relationships` says how the run links this recording, in fixed order: `main` (the run's
session), `terminal` (a legacy workflow shell recording) and `action` (a legacy action's
recording). One recording can have several; a script-only workflow's shell recording is
both `main` and `terminal`. Launch records are always `main`.

Additional nullable fields preserve definition revision, binding, Board/card/lane
entry, retry source run, reviewed source session, base/head commit and staged tree
when the run recorded them. A launch retry keeps its original trigger and records
`sourceRunId`; the trigger alone does not establish who requested that retry. A
`board` trigger likewise needs its recorded role/context. The legacy review source
and revisions come from `ReviewLaunchJson`, never from later card settings. A legacy
`cardKey` comes from that review snapshot, else from the card recorded in a lane or
Board-card trigger key (the same identity the store uses for retries).

Only the saved run snapshot supplies name/purpose/configuration identity. Editing
a definition after launch does not change the archive's account of that launch.
The projection excludes prompts, argument lists, environment settings, local paths,
claim tokens and process credentials. It does not add inferred human authorship,
review findings or proof of completed/deployed work.

`records: []` means no matching run evidence was found, not human-started. A direct
Board launch without a launch/Job run is outside this run-based projection. Existing
`parentSessionId` and `jobRunId` fields stay unchanged. Metadata is collected through
the owning stores using indexed session lookups, including legacy terminal/action
recordings and retained runs removed from the history UI. The databases have separate
read snapshots; this is not a cross-database atomic snapshot.

Both sections are best effort. Each is read in full before it is written; a store that is
missing or fails writes `null` for its section, which means unknown, and the upload goes ahead.
A backup can never be changed, so neither section may cost the recording itself. The rule that
decides which sessions viberails.ai's summary worker sends uses `"start"` only, never these.

The account-owned archive, checksum and receipt cover this object with the recording.
The Front contract is `VibeRails-Front/Services/SessionLaunchProvenance.md` in the sibling
repository. Front accepts it as an additive envelope field and strips it from compact
shared replay. Its existing owner-scoped storage and access rules remain in force.
Hosted consumers must check the provenance version and session binding before use.

Already acknowledged archives and frozen retry spools are not rewritten or re-uploaded.
Archives made by older clients may omit this object. Consumers must keep that unknown;
there is no historical backfill, automatic paid reprocessing, or summary/inspection UI
change in this producer/transport update. Newly prepared uploads start carrying the
metadata after the updated desktop is installed and running.
