Himan made note:

Hey next time we go through the optimization process I want to look for re-runs. When the LLM had to call again to get something we trunked.

> Re-measured 2026-10-13 by content (vibe-books `token_saver/recovery_2026-10-13.md`): on Claude the cut lines came back within 3 turns in ~70% of truncations (3% for long outputs that were not cut), so `truncate-long` netted roughly break-even; on Codex it was a large net win. It is now **off by default** for every provider (VIBE-154), so the saver's claim covers only stages that never hide anything the agent needs. This supersedes the 2026-09-03 estimate that it cost ~3× what it saved on Claude.

# TokenSaver

The [compression savings research paper and review package](../docs/research/tokensaver/README.md)
includes editable Word and Markdown copies, mathematical arguments, charts, aggregate evidence,
and instructions for independent agent review.

TokenSaver is the library that sits between a coding CLI (Claude Code, Codex,
OpenCode) and its model provider, and makes the request smaller on the way up.

It is a **library**, not a service. It is compiled into `vb.exe` and its routes are
mapped into the same Kestrel host as the rest of VibeRails. There is no separate
process, no separate port, and no way to run it standalone.

[Outbound images](outbound-images.md) describes the optional screenshot pass,
its safety checks and the transfer measurements available for review.

- [The one-paragraph version](#the-one-paragraph-version)
- [Where the compression actually lives](#where-the-compression-actually-lives)
- [The stage catalog](#the-stage-catalog)
- [The invariants, and why they are not negotiable](#the-invariants-and-why-they-are-not-negotiable)
- [Following one request through the system](#following-one-request-through-the-system)
- [Debugging: how to watch a request compress](#debugging-how-to-watch-a-request-compress)
- [Captures](#captures)
- [Settings](#settings)
- [Project layout](#project-layout)
- [Tests](#tests)
- [Things that will bite you](#things-that-will-bite-you)

## The one-paragraph version

The local LLM proxy authenticates each request, snapshots its remote limits and reads
the original bytes before contacting the provider. With TokenSaver active it can resize
eligible screenshot copies, then rewrite allowlisted tool output. Text eligibility always
uses the original size. Unsupported content and failed optimizations pass through unchanged.

## Where the compression actually lives

This is the part worth knowing. Read these five files in this order and you have the
whole thing:

| # | File | What it is |
| - | ---- | ---------- |
| 1 | **`Pipeline/CompressionCatalog.cs`** | **The source of truth.** Every stage, its id, its default, its order. The settings UI, the what-if preview, and this README all render from here. Adding a stage starts here. |
| 2 | **`Pipeline/CompressionPipeline.cs`** | **The whole compression path for one string.** If you set one breakpoint, set it on `Run`. There is no other path. |
| 3 | **`Minify/OutputMinifier.cs`** | Stages 1–6, fused into one forward scan. The lossless pass. Its class comment is the real spec — read it before touching a byte. |
| 4 | **`Shape/ShapeFilters.cs`** | Stages 7–10. Rewrites the output of a *recognised command*: regroups `git status --short`/`rg -n`/`find`, elides passing tests from a recognised test runner. |
| 5 | **`Minify/OutputCondenser.cs`** | Stages 11–12, fused. The lossy pass — dedupe runs, elide long middles. |

And the three files that decide **which strings ever reach the pipeline**:

| File | What it is |
| ---- | ---------- |
| `Minify/AnthropicMessagesRewriter.cs` | Walks the Anthropic JSON body, finds `tool_result` blocks, matches each to the `tool_use` that produced it (for the tool name **and the command text**), and splices rewritten strings back in. |
| `Minify/CodexResponsesRewriter.cs` | Same job for Codex's `/responses` shape. |
| `Minify/ChatCompletionsRewriter.cs` | Same job for the OpenAI Chat Completions shape used by OpenCode's zai/Z.AI (GLM) and xai (Grok) providers. |

Everything else in this project is plumbing: relays, buffers, auth gates, settings
seams. If you are debugging *compression*, it is one of the eight files above.

### The mental model

```
                    the CLI                                    api.anthropic.com
                       |                                              ^
                       v                                              |
   LlmAnthropicProxyRoutes  ->  AnthropicBodyTransform  ->  LlmProxyRelay
                                        |                             ^
                          buffers body, |                             | rewritten
                          then hands to |                             | (or original) bytes
                                        v                             |
                          AnthropicMessagesRewriter --------------------
                                        |
                       for each allowlisted tool_result string:
                                        |
                                        v
                          +----------------------------+
                          |   CompressionPipeline.Run  |   <-- BREAKPOINT HERE
                          +----------------------------+
                                        |
             1-6  OutputMinifier (fused) |  lossless
             7-10 ShapeFilters           |  reshaping + test elision
             11-12 OutputCondenser (fused)| lossy
                                        |
                                        v
                          rewritten string + StageTrace[]
                                        |
                                        v
                          ILlmProxyExchangeSink  ->  proxy_exchanges.db
```

## The stage catalog

Defined once in `Pipeline/CompressionCatalog.cs`. This table is generated from that
file by hand — if they disagree, **the code is right and this table is stale**.

Order is fixed and is not a user preference, because the stages don't commute:
cleanup must run before shape filters (so they don't have to parse ANSI), and dedupe
must run before truncation (so lossless collapse gets first shot at bringing the
payload under the truncation threshold).

| # | Id | Kind | Default | What it does |
| - | -- | ---- | ------- | ------------ |
| 1 | `cr-collapse` | Lossless | **off** | Keeps the final frame of a `\r`-redrawn line (progress bars, spinners), only when that frame provably covers every earlier one. Also normalizes CRLF→LF. |
| 2 | `crlf-normalize` | Lossless | on | Rewrites Windows `\r\n` line endings to `\n`. Every later stage fails open on a surviving `\r`, so without this the group, elide, dedupe and truncate stages all no-op on output from rg, PowerShell and dotnet. Split out of `cr-collapse` (2026-07-28) so CRLF normalization is on by default while `cr-collapse` stays off. |
| 3 | `ansi-strip` | Lossless | **off** | Drops SGR colour, OSC titles, BEL. Cursor moves/erases kept verbatim. |
| 4 | `trailing-whitespace` | Lossless | on | Spaces/tabs at end of line. |
| 5 | `blank-edges` | Lossless | on | Blank lines at the start/end of the payload. |
| 6 | `blank-runs` | Lossless | on | Runs of 3+ blank lines → 2. |
| 7 | `git-status-group` | Reshaping | on | Groups porcelain `XY path` lines under one header per status. |
| 8 | `grep-group` | Reshaping | on | Groups `path:line:content` under one header per file. |
| 9 | `find-group` | Reshaping | on | Groups a flat path list under one header per directory. |
| 10 | `elide-passed-tests` | Lossy | on | Runs of passing result lines from a recognised test runner → one `[... N passed ...]` marker. Supports narrow shell wrappers and literal Codex code-mode calls/JSON results. Failures/errors/skips/logs/overall summaries stay in place. N counts result lines, which can include suites or packages. |
| 11 | `dedupe-lines` | Lossy | on | 3+ identical lines → one, tagged `[xN]`. |
| 12 | `truncate-long` | Lossy | **off** | Keeps first 150 + last 50 lines, elides the middle. Widens to 1200/200 when the producing command reads file contents and the payload is at most 256 KiB — see [the side door](#the-side-door-scope-read-is-off-cat-is-not). |

**Why are `cr-collapse` and `ansi-strip` off by default?** They are the two largest
lossless wins available, and they are off by deliberate product decision (2026-07-15,
reaffirmed 2026-07-18): they reshape terminal-looking output, and the owner wants to
opt into that consciously rather than inherit it. This is a preference, not a safety
finding. Do not "fix" it by flipping the defaults.

**Why are two of the three lossy stages on by default?** Curated-set decision
(2026-07-18/19, narrowed 2026-10-13): `elide-passed-tests` and `dedupe-lines` leave an
explicit marker (`[... N passed ...]`, `[xN]`) and drop only content with no further
information in it, a green test's pass line or an identical repeat. `truncate-long`
also leaves a marker, but the middle it elides is often what the agent needed: the
content-based re-check found Claude re-fetching the cut lines within 3 turns in ~70%
of truncations, which erased the saving. It shipped on from 2026-07-19 and is **off
by default since 2026-10-13 (VIBE-154)**. On Codex it was a large net win (~85% of the
cost Codex's saver removed in Sep/Oct); turning it off gives that up knowingly, so the
saver's claim covers only stages that never hide anything. The catalog default is
global: keeping it on for one provider would need per-provider defaults. The stage, its
file-read budget and its tests remain, and `TokenSaverStageOverride` can switch it back
on. The default set is pinned by `LlmProxySettingsServiceTests.CuratedDefaults_*`.

**`elide-passed-tests` earns its place twice.** A green test's only information is
that it passed, so per-test pass lines (pytest -v, jest/vitest `✓`, dotnet test,
go test -v, cargo test — commands recognised in `CommandShapes.Classify`, including
the narrow wrappers described below) compress to a counting marker at near-zero information cost.
And because it runs *before* `truncate-long`, it fixes that stage's worst case on
test output when an override enables truncation: without it, a big suite's failure
section can land in the truncated middle while 150 lines of passes survive at the head.

### Test commands and Codex code-mode

`Shape/TestRunCommands.cs` recognizes `node --test`, .NET/Go/Rust tests, unittest/pytest,
nextest, deno, and JavaScript test scripts/runners (including `npm --prefix … run test:e2e`).
Executable paths work with either slash style; xUnit `Tests.exe`, `*.Tests.exe` and
`*.Tests` apphosts are supported. `dotnet run --project IntegrationTest` is a specific
allowance for this repository's integration runner, not a general `dotnet run` rule.

Only TestRun gets a quote-aware shell subset: literal directory/environment setup,
inline environment assignments, `timeout`, a single runner, optional `2>&1` / `*>&1`,
stdin-only `tail`/`head`/`grep`/`findstr`/`Select-String`/`Select-Object`, then optional
status echoes. Unknown syntax, output redirects, file-reading filter arguments, a second
runner, build prefixes, substitution, and runner arguments containing `$` decline.
The dollar exceptions are the `$env:` assignment prefix and `$?` in status echoes.
All other command shapes retain their whole-command metacharacter rule.

`Shape/CodexTestCommands.cs` recognizes complete, bounded JavaScript programs, never
evaluates them, and requires every call to be a literal `tools.exec_command({cmd:…})`
or `tools.shell_command({command:…})` test invocation. Supported output forms include
`text(await …)`, a result variable followed by `text(result)` / `text(result.output)` /
`text(JSON.stringify(result))`, and `Promise.all` / `Promise.allSettled` batches printed
as arrays or with `forEach(text)` / a simple `forEach(x => text(x))` callback.
Simple `for (const result of results)` loops and objects projecting that result's
`output`/exit/session/timing fields are supported too, including `JSON.stringify`.
The specific ``if (result.session_id) text(`SESSION_ID=${result.session_id}`)`` suffix
is allowed; it cannot inject another command or arbitrary output.
Mixed test/file-read batches, dynamic command expressions, interpolated templates,
mutations and unrecognized statements get no new test elision. Background `wait` /
`write_stdin` calls without the original command do not gain test classification.

`Minify/CodexTestOutput.cs` validates known result envelopes, decodes only their `output`
strings, runs those through `CompressionPipeline.Run`, then splices them back. Metadata,
exit codes, session IDs and surrounding JSON are preserved exactly. Arrays and fulfilled
`allSettled` results are supported; unknown envelopes and rejected batch entries decline.
The inner JSON token, enclosing string and outer request all enforce never-grows. Captures
keep the original JavaScript and envelope and aggregate one trace entry per stage.
Direct function calls read the tool's own `cmd`, `command` or `code` argument; duplicate
call IDs are not trusted for correlation. Scope and stage switches remain unchanged.

New pass patterns cover TAP (excluding `# SKIP`/`# TODO` directives), verbose unittest,
nextest duration lines, Go package results and deno. A marker counts result lines rather
than asserting a distinct-test total: a suite/package and its individual results may both
appear. Default .NET runs usually have no per-test passes to remove. The xUnit v3 4.0.2
verbose reporter was checked directly: it emits `[STARTING]` and `[FINISHED] Time: …`;
those are not proof of passing and remain intact. ANSI-bearing output still fails open;
`ansi-strip` remains off by default. Emitted markers remain fixed points.

### Scopes — a separate axis

Stages say *how* we compress. Scopes say *what we are allowed to touch*. They are
separate because they fail in completely different ways, and conflating them makes
"why did my Edit break?" unanswerable.

| Id | Default | Tools |
| -- | ------- | ----- |
| `scope-shell` | on | `Bash`, `PowerShell` (Claude) · `shell_command`, `exec_command`, `exec` (Codex) · `bash` (OpenCode) |
| `scope-shell-background` | on | `BashOutput` (Claude) · `write_stdin`, `wait` (Codex) |
| `scope-read` | **off** | `Read` (Claude) · `read` (OpenCode) |
| `scope-grep` | **off** | `Grep` (Claude) · `grep` (OpenCode) |

Codex's code-mode `exec` and background `wait` joined the shell scopes 2026-08-16:
exec alone carried 61% of every tool-output char the proxy had ever relayed, all
untouched. Its output can quote file contents the model later edits against — the
same accepted risk class as `cat` through `shell_command` — which is why
allowlisting was paired with a capture-audited soak on real code-mode traffic.

**`scope-read` is the dangerous one.** The model builds Edit `old_string` values out
of Read output. If we rewrite Read output, the model constructs an `old_string` that
does not exist in the file and **the edit fails**. That is a correctness bug, not a
lost saving. It ships off, and it should stay off until captures prove otherwise.
`scope-grep` is milder — the model navigates by those line numbers rather than
quoting them — but has not been proven either.

### The side door: scope-read is off, `cat` is not

Turning `scope-read` off protects the `Read` **tool**. It does not protect *file contents*,
because `cat` / `sed -n` / `Get-Content` / `rg -n '^'` through a shell tool is a file read and
`scope-shell` is on. `truncate-long` counts lines and has no idea what produced them, so until
2026-08-29 it treated multi-file source dumps as log spew and elided the middle — measured at 71%
of everything the saver removed from Claude's context on 2026-08-28, and the single most common way
an agent loads source into context.

`CommandShapes.ReadsFileContents` now recognises those commands (including explicit executable
paths such as `/usr/bin/cat`) and widens `truncate-long`'s keep budget to 1200/200 for their output.
Since 2026-10-13 `truncate-long` is off by default, so this budget only applies when a
`TokenSaverStageOverride` switches the stage back on.
Responses `shell_call.action.commands` is correlated with `shell_call_output`; an output-only native
shell item conservatively gets the wider budget because its command may live behind
`previous_response_id`. Three things about this are easy to get wrong:

- **It is deliberately permissive, and that is the opposite of `CommandShapes.Classify`.** Classify
  authorises a *rewrite*, so a wrong answer mangles output and every rule fails toward `None` —
  hence the whole-command metacharacter rule that makes it return `None` for `cat a.py; cat b.py`.
  `ReadsFileContents` authorises nothing; it only makes the pipeline do *less*. A false positive
  costs savings on one tool result, a false negative costs 250 lines of somebody's source. Do not
  "harden" it to match Classify — that is precisely how the hole existed.
- **It widens the budget, it does not disable the stage.** `cat` of a 50k-line generated file still
  has to be capped, or the stage stops protecting the context window it exists to protect.
- **The wide budget has a 256 KiB selector ceiling.** Larger file-read payloads fall back to 150/50,
  so a 1000-line generated file with enormous lines cannot bypass the catastrophic-payload guard.

Known gaps this does *not* close: `git diff`/`git show`, and genuine grep searches.

Unknown tool names always fail toward *no savings*: they are counted in the `seen`
counter and never rewritten. So if Anthropic renames `Bash` tomorrow, savings quietly
drop to zero and the seen-vs-minified gap is the canary. Nothing corrupts.

## The invariants, and why they are not negotiable

Every stage must be **deterministic**, **idempotent**, and **never-grows**. These
aren't taste; each one is load-bearing:

- **Deterministic** — a pure function of the string. Not of the time, not of the
  request count, not of what we saw last turn.
- **Idempotent** — `f(f(x)) == f(x)`.
- **Never grows** — if the output is longer, the original is used.

The reason is **prompt caching**. The CLI re-sends its entire conversation history on
every single turn. If a `tool_result` from turn 3 compresses to different bytes on
turn 9 than it did on turn 4, the provider's cache breaks at turn 3 and *everything
after it re-processes at full price*. A transform that drifts doesn't just lose
savings — it costs more than doing nothing at all. This is why the answer to "can we
compress older history more aggressively?" is **no**: age-based tiering is
non-deterministic by construction and would thrash the cache on every turn.

Both fused passes enforce these with **whole-string fail-open** rules that look
paranoid and are not:

- A malformed/truncated escape sequence aborts the **entire string**. Splicing around
  a partial sequence can *fabricate* a well-formed one that a second pass would then
  strip: `"\x1b[" + "\x1b[0m" + "m"` → `"\x1b[m"`. Not idempotent.
- A deletion immediately after a kept bare ESC aborts, for the same reason:
  `ESC + BEL + "[0m"` → `ESC[0m`.
- With `cr-collapse` off, any bare CR aborts. With T1 disabled, bare CRs are inert
  content — but a T2/T3 deletion can make one line-final, and the next pass would
  reclassify it as CRLF framing and strip more.

`OutputMinifier`'s class comment says *"Do not 'improve' any of these rules to
copy-and-continue."* It means it. Every one of those rules is closing a specific
idempotency hole, and each hole is a cache-thrash bug that would be nearly impossible
to diagnose from the symptom (a slow, expensive session).

## Following one request through the system

The five authenticated provider routes accept **100 MiB (104,857,600 bytes)** by default.
Only the public `increased_request_size` flag raises that to **500 MiB (524,288,000 bytes)**.
The desktop fetches that boolean and, for an active saver, `image_compression` independently
from fixed HTTPS GETs under `https://viberails.ai/api/public/v1/`. A shared refresh per key
uses the server's max-age or the interval from Date to Expires, at most 15 minutes.
Only the first read waits for the network (up to three seconds). Later refreshes run in the
background. An expired or failed read defaults to off. Failures delay the next retry by
15 minutes, doubling up to two hours until a success. Each admitted request
keeps its snapshot. Neither flag changes provider quotas or lower gateway upload limits.

The relay checks declared sizes before the first read. HTTP/1.1 chunk framing has a separate
wire allowance. The relay counts decoded payload bytes before any rewrite and returns a local
413 with recovery advice before sending any oversized request upstream. Provider errors pass
through. Large uploads add disk I/O and delay the start of the provider request.

Per process, up to four uploads buffer in memory concurrently. A separate pool of four
permits covers rewriting and final capture. Streaming responses and uploads waiting
for disk capacity hold neither permit. The relay keeps up to
32 MiB of request bytes in memory per upload before spilling to private delete-on-close files.
Three 500 MiB reservations cap temporary request data at 1,500 MiB across uploads, queued
captures, inspection and the SQLite writer. Additional requests wait for capacity. A response
capture stops at 32 MiB even when the provider keeps streaming. The writer queue allows 128
entries and 256 Mi UTF-16 code units including its active item. The scanner retains at most
eight queued forwarded bodies plus its active item. Large bodies count against the file
reservations until both consumers release them. These are component bounds. UTF-16 strings,
codec buffers, SQLite pages and the runtime add memory beyond the payload sizes.

The persistent exchange log can grow by hundreds of MiB **per turn**. A large unchanged
request is stored once as ordered `ProxyRequestBlocks` in batches of 32 blocks. The
`ProxyExchanges` row with `RequestChunked` set is published last. Older exporters see
empty request fields. Replay reads a bounded preview from the blocks and the current
exporter streams both complete copies. Retention deletes the blocks and their exchange
together. Allow additional space for
the SQLite WAL and exports. Incomplete reads carry `CaptureIssue`. Queue drops, failed writes
and incomplete inspections are logged. The scanner searches every decoded block with overlap
and uses a bounded copy of the JSON envelope for tool attribution.

1. **`LlmAnthropicProxyRoutes.cs`** maps the proxy endpoint. Auth-gated
   (`ILlmProxyAuthGate`) — session **and** tab, not session alone. A third local header,
   `viberails_terminal_session`, may also ride the request: it carries the terminal
   `Sessions.Id` for exchange-log attribution, is **not** a credential (the gate never
   validates it), and is stripped with the auth headers before the upstream hop.
2. **`AnthropicBodyTransform.TryTransformAsync`** decides whether this request is even
   a candidate: POST, path ends `/v1/messages`, JSON content type, body present.
   Anything else returns `null` and the relay forwards it unchanged.
3. For original requests up to 10 MiB the text transform uses a pooled `BufferLease`.
   The separate screenshot pass accepts up to 24 MiB.
4. **`AnthropicMessagesRewriter.Rewrite`** does the real work:
   - `LocateToolResults` walks the JSON once, collecting (a) a map of
     `tool_use_id → tool name`, (b) the command text for shell tools, and (c) the byte
     ranges of every `tool_result` string.
   - Entries whose tool isn't in the scope allowlist are skipped (counted, not touched).
   - For each surviving string: unescape → **`CompressionPipeline.Run`** → re-escape
     into a scratch buffer → **size check** → splice.
5. The size check is not redundant. The JSON encoder escapes non-BMP chars as
   surrogate pairs (a raw 4-byte emoji becomes 12 bytes), so a *shorter* string can
   re-serialize *larger*. When that happens the original token is spliced instead.
   The never-grows promise is enforced at the **wire**, not just in char-space.
6. The relay sends the rewritten bytes upstream and disposes the `BufferLease` — not
   before, because the forwarded `HttpContent` reads straight out of those pooled
   buffers.
7. `ILlmProxyEventSink.SavingsMeasured` reports byte counts (never content) for the
   tally. `ILlmProxyExchangeSink.Record` keeps the whole before/after request and the
   response (see [Captures](#captures) for why that is the only body log now).

## Debugging: how to watch a request compress

**The short version: breakpoint `CompressionPipeline.Run`. That is the entire
compression path for one string. There is no other.**

Because this is AOT there are no MVC controllers, no filters, and no middleware you
can hang a debugger off. The seams are explicit instead, and they are these:

| I want to see… | Look at |
| -------------- | ------- |
| Did this request even qualify? | `AnthropicBodyTransform.AppliesTo` — returns false → relay streamed it, nothing to debug. |
| What did the body look like? | `AnthropicMessagesRewriter.Rewrite`, `utf8Body` param. This is the raw request. |
| Which tool_results did we find, and what tool made them? | `LocateToolResults` return value: `toolNames` + `toolResults`. |
| Why was this one skipped? | The `qualifying` filter loop. Skipped = tool not in the scope allowlist. |
| **What config are we running?** | The `CompressionPlan` param. `plan.EnabledIds` is the literal stage set. |
| **What did each stage do?** | The `StageTrace[]` the pipeline appends. |
| Why did nothing change? | A trace of all `Disabled` = config. All `NoChange` = nothing to do. Any `Aborted` = a fail-open rule fired; see `OutputMinifier` remarks. |
| Why did the saving get thrown away? | `scratch.WrittenCount < token.Length` in the rewriter — re-serialization grew. |

**The trace is a contract.** Every stage in the catalog appends *exactly one*
`StageTrace` on every call — including stages that were off, and stages that weren't
applicable. A stage missing from a trace is a bug in `CompressionPipeline`, not a
stage that did nothing. This is deliberate: it means a capture shows you the **whole**
pipeline, so you can tell "that stage is off" apart from "that stage ran and
declined", which are the two answers you actually need and are otherwise
indistinguishable.

The per-stage char counts are not estimates. `MinifyStats` already attributes every
removed char to the transform that removed it inside the fused scan; the pipeline just
maps those counters onto stage ids.

### Why the fused stages are not five separate passes

`CompressionCatalog` lists stages 1–6 as six independent toggles, but they execute
as **one** forward scan in `OutputMinifier`. This looks like a leaky abstraction and
is a deliberate trade:

The idempotency proofs are **cross-transform**. The rule "with cr-collapse off, a bare
CR aborts the whole string" only makes sense if T1 and T3 can see each other. Six
genuinely independent passes would each be idempotent alone and **not** idempotent
composed — which is the exact bug class that quietly destroys prompt caching.

So: the transforms are individually **killable** (that's what the toggles give you,
and it's what makes bisecting a misbehaving transform possible). They are not
individually **schedulable**. Same story for stages 11–12 in `OutputCondenser`.

## Captures

**The per-tool_result capture table is gone (2026-09-17).** `CompressionCaptures` in `state.db`,
its opt-in `TokenSaverCaptureEnabled` setting, the `/api/v1/compression/captures` routes, the
Vibe AI capture browser and the `{captureId}` preview form were all removed. The table itself is
kept, schema-only, so existing databases need no migration (`CompressionCapturesSchema`).

Why: every request re-sends the whole conversation, so the store saw every tool_result again on
every turn and bumped a re-sight counter with `UPDATE ... WHERE ContentHash = ?`. The only index
on that column is partial (`WHERE ContentHash != ''`), which SQLite cannot use for a bound
parameter, so each bump was a full scan of the table — taken under `state.db`'s single writer
lock, hundreds of times per Codex request. That starved every other writer in every vb process
(board, job scheduler, the tab's own terminal writer) for 30-60 s at a stretch.

What replaces it: nothing new. The always-on exchange log (`ILlmProxyExchangeSink` →
`proxy_exchanges.db`, own file, insert-only) already holds every raw and rewritten tool_result
inside `RequestBefore`/`RequestAfter`, plus the response. Per-output questions ("was this
compression correct?") are answered by mining that log — see `runbooks/token_saver/` — or by
pasting the text at `POST /api/v1/compression/preview`, which still runs the real pipeline.

The library seam (`ICompressionCaptureSink`, the rewriters' optional `captures` parameter) is
still there for unit tests; no host registers an implementation.

## Settings

**On/off per LLM is the whole user-facing surface** (2026-07-18): one switch each for
Claude, Codex, OpenCode, and Grok in the settings UI. Local proxy routing is always on;
when a provider's saver is on, the pipeline runs `CompressionCatalog.DefaultSelection`
— the curated set in the table above. The per-stage picker UI is gone.

- `ClaudeTokenSaverEnabled` / `CodexTokenSaverEnabled` / `OpenCodeTokenSaverEnabled` /
  `GrokTokenSaverEnabled` in `settings.json` are the four switches. The Codex/OpenCode/Grok keys are **nullable**:
  a pre-split file has only `ClaudeTokenSaverEnabled` (which used to be the master
  kill switch for every provider), and absent Codex/OpenCode keys inherit its value (Grok inherits OpenCode) — so an old
  "everything off" choice stays off after upgrading. Saving from the UI writes
  explicit values and severs the inheritance.
- `TokenSaverStageOverride` is a hand-edit escape hatch with no UI: a non-null list of
  stage/scope ids replaces the curated set wholesale, so a misbehaving stage can be
  bisected on live traffic without turning the whole saver off. `null` (the only value
  the product itself writes) = curated defaults; `[]` = saver on but a no-op. Unknown
  ids are ignored. It is deliberately **not** the old `TokenSaverStages` key — the
  retired stage picker persisted that key on every save, and honoring it would have
  frozen early adopters on their old selection, silently exempting them from the
  curated set. The old key and the pre-2026-07 tier/bool knobs are ignored on read
  and dropped on the next save.
  For Codex requests processed by the saver, this also observes recognized textual tool output
  when the tool is outside the compression allowlist; observation alone never makes that output
  eligible for rewriting.

The per-tab toggle that used to sit on each terminal tab was removed 2026-07-19 (the tab action
strip was overcrowded, and per-LLM is the granularity that matters). The four settings switches
are now the only gates.

Settings are read in **one fresh snapshot per request** (`ILlmProxySettingsService`)
so a concurrent save can't tear a single body's rewrite in half.

### Enterprise Network Proxy

Each provider has an optional enterprise **API gateway base URL**, such as
`https://genai.example.test/v1`. The request path is CLI → VibeRails local proxy
(and Token Saver, when enabled) → enterprise gateway → the gateway's chosen backend.
The gateway must accept the provider's API format and either existing CLI credentials or a saved
gateway bearer token (Codex/Claude); it owns any
translation/routing to Bedrock or another service. This setting is not an HTTP CONNECT proxy.

`CodexEnterpriseNetworkProxy`, `ClaudeEnterpriseNetworkProxy`,
`OpenCodeEnterpriseNetworkProxy`, and `GrokEnterpriseNetworkProxy` live in settings.json.
Blank uses the inherited API base for Codex/Claude when present, otherwise the normal provider
destination. A supplied base replaces the provider API root,
including its API path: `/v1/responses`, `/backend-api/codex/responses`, and
`/api/paas/v4/chat/completions` become `<base>/responses` or `<base>/chat/completions`, so
OpenAI-style bases are used exactly as `OPENAI_BASE_URL` would be (usually ending in `/v1`).
Claude's gateway works either way it is handed out: `https://gw.example` (what
`ANTHROPIC_BASE_URL` takes) gets `/v1` added, and `https://gw.example/v1` is used as is; both
send `/v1/messages`. OpenCode's setting covers both Z.AI and xAI. Query strings and endpoint
suffixes are preserved. Changes apply on the next request, without interrupting an in-flight
response.

Each field has a **Test** button (`EnterpriseNetworkProxyProbe`). It sends one `{}` POST with
no credentials to the provider's real endpoint under the entered URL, saved or not, through the
relay's own `llm-proxy` client, so it crosses the same corporate proxy, TLS trust and
no-redirect transport as CLI traffic. 401/403 (credentials requested) or 400/422 (the endpoint
validated the empty body) mean the URL is right; 404 means a wrong path, and for an
OpenAI-style base without `/v1` the probe tries once more with it and offers the corrected URL.
DNS, TLS, proxy (407), redirect and timeout failures are named. The CLI's key is never read.
With a Claude gateway configured, launches leave `ENABLE_TOOL_SEARCH` unset unless the gateway
is marked as supporting tool search or is api.anthropic.com (see below).

The `llm-proxy` client signs in to an authenticating corporate proxy as the current Windows user
(`MapRegisterServices.CreateLlmProxyHttpMessageHandler`, `DefaultProxyCredentials =
CredentialCache.DefaultCredentials`). .NET offers those credentials only to the default
(system or environment) proxy, only after it answers 407, and only for NTLM, Negotiate or
Kerberos; the gateway itself never receives them. Without it, a proxy that requires Windows
sign-in answers 407 to every relayed request and to the Test button. On Linux it works only with
Kerberos (GSSAPI) configured. The shared client for viberails.ai traffic does not get it.

Only absolute HTTP/HTTPS URLs without embedded credentials, queries or fragments are accepted.
Pointing a gateway at a new host needs the same PIN or dashboard-code confirmation as the
relay toggle, because the gateway receives that CLI's prompts and credentials; clearing one
does not. Provider authentication is forwarded; local VibeRails credentials and cookies are
stripped, redirects stay disabled, and TLS verification stays enabled. A manually edited URL
that does not validate fails closed with a plain-text 502 naming the setting; it never falls
back to the public provider. Retired `*LlmProxyEnabled` values remain stored for older
versions, but cannot disable routing in the current version.

**An inherited base URL remains the destination while the saved gateway is blank.** If VibeRails inherits
`OPENAI_BASE_URL` (Codex) or `ANTHROPIC_BASE_URL` (Claude) and that provider's gateway is
blank, its requests now pass through the local relay and TokenSaver to that inherited destination.
The inherited URL is validated on each request. One the relay cannot represent (a query such as
`?api-version=`, a fragment, or embedded credentials) is left to the CLI at launch: it uses that
base directly, without TokenSaver, as it did before inherited bases were routed. Managed Claude
launches capture the original validated upstream in `VIBERAILS_CLAUDE_UPSTREAM_BASE` before
injecting local routing. (Codex needs no capture: it is routed through `model_providers`, so its
`OPENAI_BASE_URL` is never a relay URL.) An explicit `provider-default` marker distinguishes a
known public-provider launch from unrecoverable metadata. Nested backends recover this destination
behind an inherited `/llm/...` URL, without recursively forwarding to the parent relay. Empty,
invalid or `viberails-upstream-unavailable` metadata fails closed; set the gateway in Settings or
restart VibeRails outside the parent terminal. No metadata at all means the parent is a release
from before the capture: its relay only ever used the gateway saved in the shared settings.json or
the provider default, so the nested backend does the same. A saved gateway plus credential
takes precedence over a saved Codex provider or Claude environment URL. Without that complete
choice, custom provider configurations retain their routing; explicit Codex launch profiles or
provider overrides also retain their routing.
Managed proxy launches preserve existing `NO_PROXY` exclusions and add loopback hosts to both
uppercase/lowercase variables. Only the CLI → local relay hop bypasses the HTTP proxy; the relay
continues using the backend's corporate/system proxy for the gateway request.

Codex and Claude each have **Gateway authentication** controls in Settings → LLMs. Choose
**Bearer token** for `Authorization: Bearer <token>`, or **API key in a named header** for
`api-key: <key>`, `x-api-key: <key>`, or your gateway's custom header. API-key mode sends the
key unchanged without `Bearer `. Routing/content/cookie/proxy/local-auth header names are
reserved. Paste a bearer token alone or with `Bearer `. A credential is saved with an explicit
gateway URL. Typing one while the URL is blank fills in the inherited `OPENAI_BASE_URL` /
`ANTHROPIC_BASE_URL`, and the route line says so (**Use environment URL in Settings** does the
same without a credential). For a plain provider key, choose **Anthropic API key** (saves
`https://api.anthropic.com` with `x-api-key`) or **OpenAI API key** (saves
`https://api.openai.com/v1` with Bearer). These choices are client-side shorthand: the server
stores the URL, mode and header like any gateway, and a reload shows the choice again when they
match. The token is saved in the private local settings file,
never returned by the API, and used only for that saved gateway. Blank input preserves a token;
**Remove saved credential** clears it. Saving the gateway at another origin (scheme, host or port),
for example by choosing **OpenAI API key** in place of a corporate gateway, or clearing its URL,
removes the saved credential unless you enter a new one in the same save; the credential field says
so before you save. A path change on the same host keeps it. Token replacement takes effect on the next request;
start a new terminal when changing authentication between CLI credentials and a gateway token.
Codex uses API auth automatically while a gateway credential is saved; the stored ChatGPT/API choice
is not changed, so removing the credential returns to it. Both CLIs receive only a
non-secret local placeholder, and the relay supplies the real token after compression, replacing
provider Authorization/API-key/account headers. TokenSaver is the in-process body transform before
that HTTP send; it is not a separate server. Proxy activity is reported even if no compression
was possible. The Test button checks connectivity without a
token; a 401/403 means the endpoint answered, not that the saved token was accepted.

### Pausing — the agent's escape hatch

Every elision leaves a marker, so a model always knows something was removed. Until 2026-07-31 it
had no way to get it back short of asking the user to flip a switch. Now it can pause compression
for **5 minutes, for its own terminal tab**, re-run the command, and read the output verbatim.

Three MCP tools drive it — `pause_token_saver`, `resume_token_saver`, `get_token_saver_status`
(`VibeRails/Services/Mcp/Tools/TokenSaverTool.cs`). They call
`/llm/control/token-saver/*` (POST for pause/resume, GET for status), which sits under the same
prefix and behind the same session+tab auth gate as the proxy routes.

**The pause is held in memory by the process that hosts the proxy**
(`VibeRails/Services/LlmProxy/TokenSaverPauseState.cs`), and that is the terminal tab's own child
`vb.exe`. Everything else follows from that:

- It is **per-tab by construction** — no tab id to plumb, no shared file to key or prune. One
  agent's pause cannot disable another tab's saver.
- No SQLite on the request path, and no ephemeral runtime state written into `settings.json`
  where it would race the settings UI's read-modify-write save.
- It dies with the tab, which is the right lifetime.
- Expiry is evaluated **on read**, so nothing has to fire for compression to come back. There is no
  timer to drop and no way to get stuck paused.

It is applied in exactly one place: `LlmProxySettingsService.Resolve` forces the three
`*TokenSaverEnabled` fields false while paused, so **every provider — and any provider added
later — inherits the pause for free**, and this library needed no changes at all. The
`*LlmProxyEnabled` flags are deliberately untouched: a pause makes requests pass through
unrewritten, it does not 404 a CLI mid-conversation. The resolved plan is untouched too, so a
capture taken during a pause still reports the configured stage set rather than looking like a
saver configured to do nothing.

**A pause costs two prompt-cache breaks, and that is the reason it is short and fixed.** The CLI
re-sends its whole history every turn. Turning compression off rewrites the bytes of
`tool_result`s that already went up compressed, which breaks the provider's cache at the first one
and reprocesses everything after it at full price — once when the pause starts and again when it
ends. That is a fair trade for a deliberate "I need to see this output" moment and a bad one for a
speculative toggle, which is why the tool description tells the agent not to call it on a hunch,
why there is no `minutes` argument to inflate, and why the window expires by itself.

The dashboard's piggy-bank meter shows a `Paused m:ss` badge while any tab is paused, fed by the
`token_saver_pause` app event the control route publishes. The browser counts down from the
absolute expiry it was given, so the badge clears itself on time without polling. Known gap: a
browser reload mid-pause loses the badge until the next pause or resume — the pause itself is
unaffected and still expires on schedule.

## Project layout

```
TokenSaver/
├─ Pipeline/
│  ├─ CompressionCatalog.cs      ← START HERE. Stages, scopes, defaults, order.
│  ├─ CompressionPipeline.cs     ← The compression path. Breakpoint target.
│  ├─ CompressionPlan.cs         ← A resolved selection (flags + shapes + allowlists).
│  └─ CompressionTrace.cs        ← StageTrace / StageOutcome.
├─ Minify/
│  ├─ OutputMinifier.cs          ← Stages 1-6, fused. Read the class comment.
│  ├─ OutputCondenser.cs         ← Stages 11-12, fused. Read the class comment.
│  ├─ MinifyFlags.cs             ← 6 bools ← catalog stages 1-6.
│  ├─ CondenseOptions.cs         ← 2 bools ← catalog stages 11-12.
│  ├─ MinifyStats.cs             ← Per-transform char counters (= the trace source).
│  ├─ CondenseStats.cs
│  ├─ AnthropicMessagesRewriter.cs  ← JSON walk + splice (Claude).
│  ├─ AnthropicBodyTransform.cs     ← Buffering + fail-open (Claude).
│  ├─ CodexResponsesRewriter.cs     ← JSON walk + splice (Codex).
│  ├─ CodexBodyTransform.cs
│  ├─ ChatCompletionsRewriter.cs    ← JSON walk + splice (zai/Z.AI + xai/Grok via OpenCode).
│  ├─ ZaiBodyTransform.cs           ← Buffering + fail-open (OpenCode Chat Completions).
│  ├─ PooledBufferWriter.cs      ← Plumbing.
│  ├─ PrefixedBodyStream.cs      ← Plumbing (the over-cap stitch-back).
│  └─ ToolOutputRewriteResult.cs
├─ Shape/
│  ├─ CommandShape.cs            ← Classifies a COMMAND (not output) into a shape.
│  └─ ShapeFilters.cs            ← Stages 7-10.
├─ LlmProxyRelay.cs              ← The generic forwarding relay.
├─ LlmProxyRoutes.cs             ← Codex proxy endpoints.
├─ LlmAnthropicProxyRoutes.cs    ← Claude proxy endpoints.
├─ LlmZaiProxyRoutes.cs          ← zai/Z.AI (GLM) proxy endpoints (via OpenCode).
├─ LlmXaiProxyRoutes.cs          ← xai proxy endpoints (OpenCode xai + native Grok).
├─ ILlmProxySettingsService.cs   ← Settings seam (impl lives in VibeRails).
├─ ILlmProxyEventSink.cs         ← Telemetry seam. Counts only, never content.
├─ ILlmProxyExchangeSink.cs      ← Whole-request/response exchange log seam.
├─ ICompressionCaptureSink.cs    ← Capture seam (test-only since 2026-09-17; no host wiring).
├─ ILlmProxyAuthGate.cs
├─ ILlmProxyBodyTransform.cs
└─ LlmProxyBaseUrl.cs / LlmProxyClaudeConfig.cs / LlmProxyCodexConfig.cs / LlmProxyZaiConfig.cs / LlmProxyXaiConfig.cs / LlmProxyGrokConfig.cs
```

Host-side implementations live in `VibeRails/`:

- `VibeRails/Services/LlmProxy/` — the settings, event-sink and exchange-sink adapters, and the in-memory pause state (`TokenSaverPauseState.cs`).
- `VibeRails/DB/LlmExchangeLogStore.cs` — the whole-request/response log. Its own database file
  (`~/.vibe_rails/proxy_exchanges.db`), never state.db. Every authenticated exchange handled by
  any proxy route is logged; there is no settings flag or UI toggle. This is the artifact to reach
  for when judging where compression could go next, because unlike a stage trace it stays valid
  after the stages change. Rows carry a nullable `SessionId` (the terminal `Sessions.Id` from the
  `viberails_terminal_session` header): NULL for everything written before attribution existed
  and for session-less launches — old rows are never backfilled. The column is added to existing
  files by an idempotent `ALTER TABLE` on first write after the upgrade. Nullable `Model`,
  `ReasoningEffort` and `ServiceTier` (VIBE-155) record what each request body asked for, read by
  `LlmRequestedModel` after the response is relayed. Nullable `ServedModel` (VIBE-156) records the
  model the upstream response reports, which can differ from that requested alias. `LlmServedModel`
  reads the captured response after relay completion: Anthropic `message_start.message.model`,
  Responses `response.created` / `response.completed` → `response.model`, Chat Completions SSE
  chunks' `model`, or non-streaming JSON's top-level `model`. Error, malformed, unsupported and
  model-less responses leave it NULL. A complete first SSE event survives a later 32 MiB capture
  truncation. No value is inferred from the request or backfilled; see
  `VibeRails.Data.Sqlite/DB/AGENTS.md`.
- `VibeRails/DB/TokenSavingsStore.cs` — the byte tally.
- `VibeRails/Services/Decoys/DecoyExchangeScanner.cs` — wraps the exchange sink and looks for decoy
  markers in recorded requests (VIBE-399), including local failures. The background scan leaves
  requests untouched. `LlmProxyExchange.UpstreamHost` names the intended destination. See the
  [Decoys README](../VibeRails/Services/Decoys/README.md).
- `VibeRails/Routes/CompressionRoutes.cs` — catalog, preview.
- `VibeRails/Routes/TokenSaverPauseRoutes.cs` — the pause/resume/status control surface (see [Pausing](#pausing--the-agents-escape-hatch)).

## Tests

```powershell
dotnet test Tests/Tests.csproj --filter "FullyQualifiedName~TokenSaver"
```

The suite that matters most is the **property tests**. `OutputMinifier` has a 32-combo
test that runs every flag combination over a corpus and asserts deletion-only,
idempotency, and determinism. If you add a stage, it needs the same treatment — a
stage without an idempotency property test is a prompt-cache bug waiting to happen.

Golden fixtures live under `Tests/TokenSaver/`. **New fixture directories need
`-text` in `.gitattributes` BEFORE the first commit** — `text=auto` will otherwise
smudge byte-exact fixtures on a fresh Windows checkout and you'll get failures while
`git status` shows clean.

## Things that will bite you

- **A custom `ANTHROPIC_BASE_URL` changes how Claude Code budgets context.** Claude Code
  disables MCP tool search behind a non-first-party base URL and sends every MCP tool schema
  in the first request (about 40k tokens per session, measured 2026-09-27), and it budgets a
  200K window for natively-1M models unless the `--model` ID carries `[1m]`. The proxy
  therefore ships `ENABLE_TOOL_SEARCH=true` next to the base URL
  (`LlmProxyClaudeConfig.BuildClaudeProxyEnvironment`); the relay copies `tool_reference`
  blocks through verbatim, which is what that opt-in requires. The exception is a Claude
  Enterprise Network Proxy (saved or inherited): a gateway that translates for Bedrock or similar
  may reject those blocks with a 400 on every request, so the launch leaves Claude Code's own
  default (tool search off) in place unless Settings → LLMs → Claude **Gateway supports tool
  search** (`ClaudeGatewaySupportsToolSearch`) is on, or the gateway is `https://api.anthropic.com`
  itself, which is what the **Anthropic API key** choice saves (`LlmProxyClaudeConfig.KeepsToolSearch`).
  The switch defaults off because a wrong "on" breaks the gateway outright while a wrong "off"
  only costs context. When a gateway answers 400 with `tool_reference` in the body, the relay logs
  a Warning naming the switch; the response is not retried or rewritten.
  The window half is the launcher's job: the Board and Environment catalogs offer `[1m]` model IDs.
- **`token_saving_plan.md` does not exist, and nothing points at it any more.** It was
  deleted; the comments that cited its `§2`/`§3`/`§5`/`§6` were rewritten (2026-07-15) to
  state the rule they rely on, or to point here. The invariants were always real — only
  the pointer was dead. If you find a fresh citation to it, it came from an old branch.
- **Char counts ≠ wire bytes.** `MinifyStats` and `StageTrace` count chars; one
  stripped ESC is 6 wire bytes after JSON escaping, one stripped space is 1. Use char
  counts to compare stages; use the rewriter's byte counts to quote savings.
- **A shorter string can serialize larger** (surrogate escaping). Hence the wire-level
  size check.
- **`ClaudeTokenSaverEnabled` is still the inherited default for Codex and OpenCode**
  when their nullable keys are absent from settings.json (pre-split files). Once the
  UI saves, each provider stands on its own value. See [Settings](#settings).
- **Shape filters key off the command, never off output sniffing.** `CommandShape.Classify`
  refuses anything containing a pipe, redirect, `&&`, `;`, or `$(` except the narrow
  TestRun wrapper grammar above — if we can't see
  the whole command, we don't know the output's shape, and guessing means mangling
  output we didn't understand.
- **On Windows-native runners the shape stages silently no-op on `dotnet test`.**
  `ShapeFilters.Apply` fail-opens on *any* CR (`IndexOfAny('\x1b', '\a', '\r')`), and
  `cr-collapse` — the only stage that normalizes CRLF→LF — is **off** by default. So a
  `dotnet test` (or any) payload with CRLF line endings used to reach the shape stage still
  carrying `\r`, so `elide-passed-tests`, the three group stages, `dedupe-lines` and
  `truncate-long` all returned it untouched — six of eleven stages dead on every Windows payload,
  reporting `NoChange` rather than `Aborted` so it never looked like a failure. Fixed 2026-07-28
  by splitting CRLF→LF out of `cr-collapse` into the on-by-default `crlf-normalize` stage. The
  fail-open itself is unchanged and still correct: it now fires only on a genuine bare CR (a
  redraw frame), which is what it was written for. `cr-collapse` remains off.
- **The relay must never wait on SQLite.** `TokenSavingsStore` and `LlmExchangeLogStore` persist
  in the background through a single ordered consumer each; both set `busy_timeout` and swallow
  write failures. A lost record is a bad afternoon, a blocked relay is a broken product. And
  never hold `state.db`'s writer lock for anything proportional to a table's size: the retired
  capture writer's re-sight UPDATE scanned its table under that lock and starved every other
  writer in every vb process (2026-09-17).
- **No single process knows what the app has saved.** The proxy runs wherever the CLI runs, and
  that is the terminal tab's own child `vb.exe` — never the root backend that serves the
  dashboard. So a savings number held in one process's memory describes one tab: the root's would
  sit at zero forever, and a tab's restarts at zero every time that tab is spawned. Anything the
  UI displays has to be re-read from the `TokenSavings` table (`ITokenSavingsStore.RefreshAsync`),
  which is why `GET /api/v1/token-savings` refreshes before answering and why the root rewrites
  the tallies on a `proxy_activity` ping it relays out of a child
  (`TerminalTabHostService.EnrichPayload`). "This session" is a delta — what the table has gained
  since this process started — not a counter of this process's own requests.

---

*Last checked: 2026-08-06T16:53:19Z by opencode (glm-5.2)*
