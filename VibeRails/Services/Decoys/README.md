# Decoy credentials (VIBE-399)

Enable **App settings > LLMs > Decoy credentials** to watch for unexpected access to a
credential-looking file. The setting defaults to off and applies to new terminals.

Vibe Rails picks one unused path from a small list, such as `.rsa/private.pem` or
`.aws-env/prod.key`. The file contains a plain-language notice and a random 128-bit monitoring
ID. There is no usable secret, remote callback or automatic stop. A persistent warning like the
terminal takeover notice appears once per session in the current dashboard. Dismissing it leaves
the terminal running. Settings lists the planted files and up to 20 recent observations.

## What the warning means

| Evidence | What Vibe Rails observed |
| --- | --- |
| `local_tool_result` | The local OpenCode hook found this session's monitoring ID in tool output. |
| `content_in_tool_result` | A request captured by the proxy contained the marker in a tool result. |
| `content_in_tool_call` | A captured tool call contained the marker. |
| `content_in_request` | The marker appeared elsewhere in the captured request, possibly in a pasted prompt. |
| `path_in_tool_call` | A tool call named the session's file. Settings only, since the operation could have failed. |

Proxy observations show the intended host and the recorded HTTP status, or that there was no
response. The relay can fail locally. The evidence cannot establish model delivery, successful
credential use or malicious intent. A broad search could include the notice. Someone can also
copy the marker. The alert gives the user a reason to review the task and the tool involved.

## Coverage

- `CommandService` records whether the launch actually routes the selected model through
  TokenSaver. Claude, Codex, native Grok and explicit OpenCode `zai/` or `xai/` routes can use
  this path. A custom Codex provider or an OpenCode contact variable alone is insufficient.
- For a standalone OpenCode launch whose route is direct or unknown, including Kimi K3,
  `OpenCodeDecoyMonitor` adds a local plugin directory to that session's inline config. It
  preserves the other settings and waits for the hook to signal readiness before planting.
  `opencode-decoy.mjs` implements the [server hooks](https://opencode.ai/docs/build/plugins/server/)
  for OpenCode 2 and the server export for 1.18.29+. A successful match creates an empty
  signal file containing the marker and a tool category in its name. Vibe Rails checks the ID
  against the session's lease. The hook sends no raw tool output, command or prompt.
- No local hook is installed for plugins-off or external server launches. An unavailable hook,
  unsupported CLI or bypassed route can miss reads. Other tabs in the same project still see
  an existing file. Switching models in a running CLI can change coverage.
- Neither mechanism watches operating system reads. Opening the file in an editor, reading
  only part of it, encoding the output, or uploading it outside the observed tools and proxy can
  go undetected. No alert gives no assurance about a session's safety.

## Placement and cleanup

`DecoyService` shares a single set per working root. Inside a sandbox the root is the sandbox
base beside the clone. The dedicated folder's `.gitignore` contains `*` and a unique ownership comment. Git and ordinary
ripgrep searches skip it, but packaging, archives and sync tools may still include it.

The service records a set before writing. Each tab holds a shared file lease under
`~/.vibe_rails/decoys`. The last close and the root's two-minute crash sweep take a root lock,
revalidate the live ID and path, and require an exclusive lease before cleanup. An exited process
releases its lease. With every backend closed, cleanup waits for the next root.

The `notice-v1` template and stored ID reproduce the original UTF-8 bytes. A changed file, link,
unrecognized version or older credential-shaped set with unknown original bytes is left alone.
Such a set is retired and its markers remain available. Edited notices stay ignored. No schema
migration or change to user settings is needed.

## Proxy scan

`DecoyExchangeScanner` wraps the exchange sink and examines recorded requests in a background
queue of eight. Overload drops the oldest exchange. No bytes change. A vectorized search checks
unique markers globally, including retired sets. A change in the append-only marker log refreshes
the search index, checked every 15 seconds and immediately on a local plant. Path matching
uses the active session's exact lease and simple commands or file arguments. Ambiguous paths
are skipped. The scanner records one observation per session, evidence, file and tool call
when history is resent. Bounded tool and prompt excerpts are available for proxy evidence.

## Git Guard

`DecoyPreflightStep` runs after MintLint and before before-commit Automations. A marker in
a staged file blocks the commit, including after a signed STOP exception. Binary, undecodable
and oversized blobs omitted from text snapshots are read in bounded chunks by frozen object ID.
Missing content produces an explicit warning. Missing tables are a silent skip and an
unreadable store is a warning. The hook reads the normal state database read-only.

## Regression tests

See `Tests/Services/Decoys`, `AppSettingsDecoyCredentialsTests`, `CommandServiceTests`,
`VcaHookEndToEndTests`, `StopBypassTests`, the decoy tests under `Tests/wwwroot/js` and
`UITests/tests/terminal-takeover.spec.js`.
