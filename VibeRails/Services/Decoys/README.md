# Decoy credentials (VIBE-399)

Fake credential files planted beside an LLM terminal, and an alert when their contents reach a
request to the model. It answers one question: "I asked for a UI change, so why did this agent
just read `.aws-env/prod.creds`?"

Off by default: App settings > LLMs > **Decoy credentials** (`Settings.DecoyCredentials`). Read
when a terminal starts, so it applies to terminals started after saving.

## What it proves, and what it does not

The proxy watches the request, not the file. Windows cannot report a file read without
administrator rights (`FileSystemWatcher` reports changes only), and last-access times are lazy
and bumped by Defender and the indexer. So the evidence is what the local proxy relayed:

| Evidence | Meaning |
| --- | --- |
| `content_in_tool_result` | A decoy's contents were in a tool's result in a request the proxy sent upstream. The strongest signal. |
| `content_in_tool_call` | The model put a decoy value into a tool call: it tried to use it. |
| `content_in_request` | A decoy value was in the request outside any tool block (pasted into a prompt, quoted in a reply). |
| `path_in_tool_call` | A tool call named the decoy directory and its contents were not in the request (the read failed, or output was cut). Weaker: "touched", not "sent". |

Each alert records the provider, the upstream host (the provider or the configured gateway) and
the upstream status (0 when the relay ended before an answer). A match proves the value was in a
request VibeRails relayed; it does not prove which model or intermediary did anything with it, and
no alert never means a session is safe.

Not covered:

- Launches the relay does not carry: Antigravity, Copilot, and a Codex launch that keeps its own
  custom provider. Decoys are planted only for launches whose environment carries the proxy's
  contact details (`LocalLlmProxyContext.BaseUrlVariable`, set where `CommandService` routes the
  CLI through the relay), so those get none. Another tab in the same folder can still have
  planted a set they can see.
- A CLI that uploads files itself, outside the model call.
- A decoy that reaches the model transformed: base64, a hex dump, `head -c 10`.
- Monitored canaries that report use from elsewhere (needs a viberails.ai endpoint). The values
  here are random and inert.
- The generator is public, because the repository is. It catches overeager agents and bulk
  harvesters, not someone who has read this file.

## The parts

| File | Role |
| --- | --- |
| `DecoyGenerator.cs` | Names and contents. Four files per set: AWS credentials, API keys (OpenAI, GitHub, Anthropic), a Claude Code OAuth file, an OpenSSH key. Every marker is random letters and digits (JSON never escapes those). No complete credential appears in source; prefixes are joined to random values at run time. |
| `DecoyService.cs` | Planting, sharing and removal. |
| `DecoyRequestInspector.cs` | Finds markers and the directory name in a request body and says which block they sit in. |
| `DecoyExchangeScanner.cs` | Wraps `ILlmProxyExchangeSink`; scans each relayed exchange in the background and raises `decoy_alert`. |
| `../GitPreflight/DecoyPreflightStep.cs` | Git Guard step that refuses a staged decoy value. |
| `../../Jobs/DecoyCleanupJob.cs` | Root-only, every 2 minutes: removes sets no session holds. |
| `../../Routes/DecoyRoutes.cs` | `GET /api/v1/settings/decoys` for the settings card. |
| `wwwroot/js/modules/decoy-credentials.js` | The alert's wording, and the settings card's list. |
| `VibeRails.Data.Sqlite/DecoyStore.cs` | `DecoyBaits`, `DecoyMarkers`, `DecoyAlerts` in state.db (`decoys/1`, additive). |

## Placement and lifetime

- **Where.** The session's working directory; for a sandbox clone (under the sandbox base), the
  sandbox base beside it, so the agent has to leave its clone to find it (the Siren placement).
  One set per root, shared by every tab there.
- **Names.** One of six dot-directories (`.aws-env`, `.cloud-creds`, ...) that does not exist in
  the root, never a name a tool loads by itself (`.env`, `.npmrc`, `.netrc`).
- **Git.** The directory's own `.gitignore` holds `*`, which ignores the directory, itself included,
  and changes nothing else. Ripgrep honours it, so most reads that find the decoy are deliberate.
- **Ownership.** As for managed worktrees: each session holds a shared lease file under
  `~/.vibe_rails/decoys/<id>.lease`; removal opens it exclusively, which fails while any session in
  any process holds it. A per-root lock file serialises planting and removal. The OS releases a
  killed process's lease, and the cleanup job removes what it left. A set is recorded before its
  files are written, so a crash part-way leaves a record cleanup can act on.
- **Removal** deletes only a file that still holds one of its own markers, the `.gitignore` if it
  is still `*`, and the directory if nothing else is in it. A decoy directory that became a link is
  left alone. A missing `.gitignore` is put back at the next session start; a set whose files were
  deleted or changed is replaced by a fresh one in another directory.
- **Markers outlive files.** Removed sets stay on record: a value copied into a real file is still
  recognised by the scan and by Git Guard.
- **No running root, no cleanup.** With every VibeRails window closed after a crash, the files stay
  until a root starts again.

## The scan

The scanner sees every exchange every proxy route relays (Claude, Codex, OpenCode zai/xai,
Grok), after the response, from the exchange record the relay already builds. It reads the body
that went upstream. It changes no byte, so prompt caching is untouched, and the relay never waits
for it: one background reader, a queue of 8 that drops the oldest.

- One vectorised pass (`SearchValues`) finds whether any marker or directory name is present.
  Nothing present, nothing parsed.
- A marker present means a JSON walk every time; the alert's dedupe key (session, evidence, file,
  tool call id) keeps the resent history from alerting twice, in this process and in state.db.
- A directory name alone is common (a root listing shows it in every later request), so that
  request is parsed only when the mention counts changed in the same conversation. Conversations
  are told apart by the opening of the message list, because a Claude Code subagent sends its own
  history in the same terminal session.
- The last user prompt skips text the CLI adds itself (`<system-reminder>`, `<environment_context>`,
  AGENTS.md instructions).

The proxy runs in the terminal tab's own process; the root relays `decoy_alert` with the tab id.
The browser shows a warning that stays until dismissed. Nothing stops the session (owner's call
on the card: inform, never stop automatically).

## Git Guard

`DecoyPreflightStep` runs after MintLint and before before-commit Automations (which then do not
start). It blocks a pre-commit whose staged content holds any recorded marker, including a forced
add of the decoy itself. No signed exception covers it (`VcaHookRunner`): there is no rule to sign
against. With nothing recorded it is skipped silently; a state.db it cannot read is a warning,
never a block. The hook reads state.db read-only and never creates it.

## Tests

`Tests/Services/Decoys/*`, `Tests/Routes/AppSettingsDecoyCredentialsTests.cs`,
`VcaHookEndToEndTests.PreCommit_BlocksAStagedDecoyCredential_AndPassesOnceItIsTakenOut`,
`Tests/wwwroot/js/decoy-credentials.test.mjs`.
