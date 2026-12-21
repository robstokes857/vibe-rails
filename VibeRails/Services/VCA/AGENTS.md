# VCA — Vibe Control Automation

VCA is the rule engine behind Git Guard. It answers one question: **given a set of changed files,
which rules in the repository's `vc.rules.md` files apply, and does anything about this change
violate them?**

Rules are declared in Markdown, by humans, in `vc.rules.md` files. The file may also carry
ordinary documentation (the `## Files` section), and it may contain fenced examples of rules —
most of what follows exists to keep that documentation from becoming policy by accident.

## Who asks

Three callers, one engine:

```
Rules page (browser)              Git hooks (pre-commit, commit-msg)        MCP (validate_vca)
        │                                      │                                   │
 AgentRoutes                          VcaHookRunner → GitPreflightPipeline    RulesTool.ValidateVca
        │                                      │                                   │
 AgentFileService ────┐                 VcaPreflightStep                            │
                      │                        │                                   │
                      │                 VcaHookValidationService.ValidateAsync      │
                      │                        │                                   │
                      │                 RulesTool.ValidateVcaReportAsync ───────────┘
                      │                        │
                      └──────► AgentRuleSectionReader ◄──────┘
                                 (rule discovery — one implementation)
```

`AgentRuleSectionReader` is the only thing that decides what a file declares. It is shared on
purpose; see [Why discovery is shared](#why-discovery-is-shared). Rules-page working-tree
validation (`RuleValidationService` in `../RuleValidationService.cs`) is a separate step that
validates already-discovered rules — it does not call `AgentRuleSectionReader` itself (the
endpoint that invokes it calls `AgentFileService.GetRulesWithEnforcementAsync` for discovery).
`ValidationService` / `FileAndRuleParser` in this directory are legacy and no longer used in
production.

## The rule-discovery contract

A rule is a Markdown list item, inside a rules section, outside a code fence.

### 1. Rules live under a rules heading

| Heading | Status |
| --- | --- |
| `## Vibe Rails Rules` | **Canonical.** What `AgentFileService` writes and what new files get. |
| `## Vibe Control Rules` | Legacy. Still read, for files written before the canonical heading. |
| anything else | Not a rules section. |

`## Rules` is deliberately **not** accepted. It is far too common a heading in ordinary
documentation to treat as enforceable policy.

A file may contain more than one rules section. All sections together allow up to 256 rules,
including duplicates and disabled declarations. Excess rules fail the whole read with a line
number. Rule file reads and writes are limited to 5 MiB. Each validation caches the Files entries per declaring file. Working-tree line counts
and complexity checks use the Git Guard path guard and 5 MiB limit and retain only the counts.

### 2. A section ends at the next heading

Any Markdown heading (`#`, `##`, `###`, …) closes the section. This is what keeps a `## Files`
list from being read as rules.

### 3. Fenced code blocks are never rules

Anything between ` ``` ` or `~~~` delimiters is skipped — **including inside a rules section**.
Documentation that shows what a rule looks like is documentation. This is not a nicety; see below.

### 4. Three accepted forms

```markdown
## Vibe Rails Rules
- [STOP] Log all file changes      ← bracket form
- Log all file changes (STOP)      ← suffix form
- Log all file changes             ← bare form, means WARN
```

The bare form remains supported for existing and hand-authored files. `AgentFileService` writes an
explicit `(WARN)` for new default-level rules so an argument ending in `(STOP)`, `(WARN)`,
`(COMMIT)`, `(SKIP)`, or `(DISABLED)` cannot be mistaken for the rule's enforcement suffix.

Enforcement tokens are case-insensitive: `WARN`, `COMMIT`, `STOP`, `SKIP`, `DISABLED`.

### 5. Scope

A rule applies to changed files under the directory of the `vc.rules.md` that declares it. A nested
`vc.rules.md` governs its own subtree and nothing above it (`GetScopedFiles`). Rules with no changed
files in scope are not evaluated and do not count toward "applicable rule(s)".

Duplicate rules from the same source file are collapsed (`RulesTool.AddRuleIfNew`).

As of 2026-09-07, file-change documentation rules (`Log all file changes` and `Log file changes
> N lines`) treat their declaring vc.rules.md as implicit documentation. Creating or editing that
file does not require adding a Files entry for itself. This exemption applies only to that exact
declaring file: a parent policy still requires documentation for nested vc.rules.md files, and
other changed files remain subject to the rule. `RuleFileDocumentation` shares the identity check
between Git Guard, the Rules page, and legacy validators; staged-hook regression tests cover new
and existing policy files.

### 6. Bytes

Rule discovery rejects any source line longer than 4,096 characters with an explicit error;
it never silently skips oversized policy. Enforcement patterns use non-backtracking regexes
with timeouts. The legacy file reader counts lines in fixed-size buffers.

A leading UTF-8 byte-order mark is ignored (2026-09-26). The hook decodes index bytes
without a BOM-stripping reader, so a rules heading on the first line of a file saved with a
BOM was invisible to the hook while the Rules page and the MCP `validate_vca` tool, whose
readers strip it, both showed the rule. CRLF files are read line by line as before.

### 7. Parameterized path locks

`File Lock('path/to/file')` protects one exact Git path. `Directory Lock('path/to/directory')`
protects the directory and every descendant. Paths are relative to the directory containing the
declaring vc.rules.md; absolute paths and `..` escapes are invalid. Additions, modifications,
deletions, and both sides of renames count as changes. Matching uses Git path boundaries, so a lock
on `src/locked` does not match `src/locked-old`.

The declaring vc.rules.md is excluded from its own lock. This is the control-plane escape hatch that
keeps a STOP rule editable and removable; other vc.rules.md files beneath a directory lock remain
ordinary protected content.

## Thresholds

`Code quality minimum A`, `Code quality minimum B`, and `Code quality minimum C` gate the
**overall** MintLint grade of added code in supported source files under the declaring rule file.
They never require each file to pass separately. A requires health ≥90, B ≥80, and C ≥70;
C is the lowest configurable minimum. D/F are still possible results, but are not thresholds.
Health is 100 minus the scan's overall concern score, which is the mean of the file scores
**weighted by added lines** (VIBE-274): twenty one-line files no longer average one large failing
file up to a pass, and clean code that really outweighs it still does. The letters come from
MintLint (`ScoreCalculator.GradeFor` / `HealthFor`), the table the Quality page uses.

**A failure says what to fix.** Below the minimum, the message continues after the verdict with
`Fix these first:` and up to five files, worst for the grade first, each with its letter and up to
three problems: the measurement, the function or type and its line, the limit it is past, what it
was before the change when the function already existed, and a fix.
`F src/Orders.cs (health 40/100)` / `- Cyclomatic complexity 25 in ProcessBatch, line 380 (critical
at 20; was 22 before this change). Fix: Split it into smaller functions…`. The text is
`CodeQualityFixList.FixLines`, shared with Git Guard's Code quality step and lane checks, so all
three name the same problems. The console presenter prints each line of a multi-line reason on its
own. `EvaluateSnapshot` (lane checks) returns the verdict alone; the check lists the files itself,
and adds to its reason the failing files that local ignore settings hide from its report.

**What is graded** is the change, as `MintLint.ChangeAnalyzer` defines it (see
[MintLint's README](../../../MintLint/README.md#change-scoped-grading)): the added lines, each
function the change created (whole), and what it made worse in a function that existed. Adding a
branch to a function already past its critical limit therefore fails on that function; putting
the branch in a new helper does not. Hooks and MCP use the staged snapshot; Rules-page validation
uses working-tree additions. Deletions, unchanged renames,
binary files and unsupported file types contribute no added code. An empty scan is explicitly
skipped. Missing content or an invalid score must not silently pass. Report ignore preferences
are presentation settings and do not exempt code from this repository rule. Explicit file
exemptions created with `exempt_code_quality_file` do apply: repository-wide entries, plus only
the current card's entries. They are captured with the source snapshot and never skip unrelated
VCA rules. See [file exemptions](../Board/CHECKS.md#file-exemptions-vibe-275).

Quality failures follow the standard WARN/COMMIT/STOP policy, including re-evaluation at
commit-msg. Invalid handwritten thresholds warn as unsupported; rule writers accept only A/B/C.
Rules-page and legacy validation report snapshot I/O, access, invalid-operation and Git timeout
failures as `UNSUPPORTED:` quality results at the declared level, then continue unrelated rules.
Cancellation still propagates to the caller.
`CodeQualityRule` owns grading and scope, shared by the active validators and legacy adapter.
A lane Code quality check with a minimum grade calls `CodeQualityRule.EvaluateSnapshot`, so a
failing step and this rule agree (VIBE-278, see [minimum grade](../Board/CHECKS.md#minimum-grade-vibe-278)).
Change the thresholds here, once, for both. `EvaluateSnapshot` differs in one respect: changed
supported source captured only as binary (over 5 MiB or the capture budget) fails it as not checked,
where this rule skips binary files.
Regression fixtures and real-hook coverage live under `Tests/VcaRegression/Fixtures/code-quality`
and `CodeQualityTests.cs`; score boundaries and aggregate behavior are in `CodeQualityRuleTests.cs`.

Pinned by `Tests/VcaRegression` on 2026-09-26, after the regression sweep found the first one
wrong in all three validators:

- `Cyclomatic complexity < N` rejects an estimate of exactly N. It reads "under N"; 20 is not
  under 20. The estimate is 1 + decision keywords in the staged content of code files.
- `Log file changes > N lines` admits exactly N changed lines (numstat added + deleted of the
  staged delta) and requires a Files entry from N+1. Binary files cannot be counted and report
  `UNSUPPORTED:` at the declared level.
- Coverage rules decide "is production code staged" with `FileClassifier.IsTestFile`, the one
  classifier shared by the hook, the Rules page and the legacy validators. A test is named by a
  convention with a boundary: a capitalized suffix (`MyTest.cs`, `ABTest.cs`), a separated
  suffix (`parser_test.go`, `user_spec.rb`), a dotted segment (`calc.spec.ts`), a prefix
  (`test_math.py`, `TestOrders.java`), a whole stem (`test.py`), or a test directory. A
  substring match on "test"/"spec" used to treat `src/Inspector.cs` and `src/LatestReport.cs`
  as tests, and a case-blind "ends with test" treated `Contest.cs` as one; both let the gate
  pass silently.

## Enforcement levels

Rule violations may queue an AI Agent or script Action through a project-scoped launch binding
(VB-46). This does not change enforcement or add rule-file syntax. Only real pre-commit and
commit-msg invocations opt into admission; validation services and check Actions remain pure.
Keep explicit violation records separate from display warnings: unrecognized/deferred rules
must never launch work. STOP remediation is admitted before the generic before-commit skip.
See [rule responses](../Launches/README.md#vca-rule-responses-vb-46) for identity, captured context,
deduplication, loop prevention and tests.

`Require VibeRails session link` requires at least one public session replay URL in the final
commit message. It defers at pre-commit and in Rules-page validation, then follows the normal
WARN/COMMIT/STOP policy at commit-msg (including message-only commits). `SessionShareCommitRule`
checks dedicated `vibe-share:<url>` lines first, then scans URLs in prose or Markdown. It accepts
the sharing service's HTTPS `viberails.ai/shared/session?key=<64 lowercase hex characters>` shape;
API endpoints, unrelated hosts and malformed keys do not count. Git comment lines are stripped
before validation. Multiple links are allowed; one valid link satisfies the rule.

Agents can call `create_session_share_link(displayName: "Description of the work")`, then copy its
returned `vibe-share:` line into the commit message, one line per session. The rule only checks
text: it makes no network request and cannot prove the session belongs to the commit, has uploaded,
or remains accessible. Active-session links are accepted; sharing links expire and can be revoked.
The Rules catalog and deferred/violation messages carry this guidance. The rule is selectable,
not automatically enabled in every repository.

As of 2026-09-07, `Check commit message for: wip, temporary, do not merge` uses
`CommitMessageWordRule` for syntax and matching across Git Guard and the legacy validator.
It accepts a plain comma-separated list of whole words or literal phrases, trims entries,
deduplicates ignoring case, and matches case-insensitively with non-word characters (or the
message ends) around the literal entry. This preserves whole-word matching and also lets terms
such as `TODO:`, `C++`, and `[skip]` match naturally. Empty entries, quote wrappers, and control
characters are rejected by all rule writers.
The bare catalog template remains selectable but is not a complete rule. Existing malformed
lists produce an explicit unsupported warning, even at STOP; valid lists defer until commit-msg.
Rules-page validation reports the same configuration error or a clear deferred result.

| Level | Pre-commit | Commit-msg | Meaning |
| --- | --- | --- | --- |
| `WARN` | reported, allows commit | — | Visible, never blocking. |
| `COMMIT` | reported, allows commit | **blocks** until acknowledged | Needs `[VCA:<source>:<slug>] Reason: …` in the commit message. |
| `STOP` | **blocks** | blocks | A plain acknowledgment is insufficient. A signed exception must cover the exact staged snapshot, rule and recorded reason. |
| `SKIP` / `DISABLED` | not evaluated | not evaluated | An explicit opt-out. |

`COMMIT` is deliberately non-blocking at pre-commit: the acknowledgment lives in a commit message
that does not exist yet. The commit-msg hook is where it is enforced.

### Signed STOP exceptions

MCP `request_stop_bypass(reason, commitMessage)` captures the current STOP violations and opens
the separate human signing popup. `get_stop_bypass_status` reports pending/approved/stale/failure.
The agent never receives the key or password. A person approves the displayed snapshot, exact
rules and reason with a synced Account settings > Keys key; explicitly named approvers still apply.
Installed hooks verify the exception and record readable `VCA-STOP-Reason` / `VCA-STOP-Rule`
trailers plus signed `VCA-STOP-Bypass` evidence. Ordinary tree signatures do not bypass STOP.
Full format, lifetime and security contract: [STOP_BYPASS.md](STOP_BYPASS.md).

**From the commit (VIBE-331).** A person does not need an agent to ask. When pre-commit is blocked
by STOP and by nothing else (a validation error is never signed away), and the hook may prompt
(`--prompt-acknowledgment`, which both scripts pass only together with `--console-window`),
`StopBypassHookPrompt` asks for a reason below the transcript. A reason creates the request from
the pre-commit rules only (`StopBypassService.CreateAsync` with no message: message rules are
judged on the final message, where an uncovered STOP still blocks). The same approval popup then
runs, in Git Guard's window when the hook is already there, otherwise in a new one, so a password
is never read from a terminal. The runner re-validates: only the stored, verified approval lets
pre-commit pass, never the window's exit code. Commit-msg writes the trailers as it does for an
agent's request. Enter alone, Esc, or `ConsolePauseTimeout` (30 s) without a keypress closes the
offer, and the window closes without a second pause, so an unattended agent commit waits no longer
than before. Git gives hooks a null stdin and a redirected stdout (checked
with Git 2.54 in a real console on 2026-11-16), so on Windows the scripts' `--console-window`
branch runs for terminal commits as well as Git GUIs. Since VIBE-374 that window opens only when
the check fails; see [the Git Guard window](#the-git-guard-window-opens-only-when-needed-vibe-374).
That console is the one place a person is asked anything. The scripts used to prompt with a
terminal on both stdin and stdout as well; under Git that could never be true, and the branch is
gone (VIBE-376). Off Windows nobody is asked yet: the commit gets the guidance and stays blocked.
Installed scripts from an older version lack the flag and show only the guidance until the next
version reinstalls them. Tests: `StopBypassTests.FromTheCommit.cs`, `HookScriptGuidanceTests`.

Blocked guidance says what to do next for whoever reads it: the rule's file and line, that COMMIT
accepts a reason in the message, that a person can sign an exception, and that an agent asks with
`request_stop_bypass`. `Log all file changes` and `Log file changes > N lines` lead with the exact
`## Files` lines to add, relative to the declaring vc.rules.md. Hook scripts and Git Guard messages
never suggest `--no-verify` (`HookScriptGuidanceTests`); a commit made with it is refused, see
[Commits made with the checks skipped](#commits-made-with-the-checks-skipped-vb-q61eo-462).

## Signed commits: `Human verified` and `Signed Approval` (2026-10-20)

Two rules a person satisfies by signing the commit with an Account settings > Keys signing key
(`HumanSignatureRule`, `CommitSignatureFormat`):

- `Human verified` needs, for every commit in scope, a signature from a key registered on
  viberails.ai to an account with a verified email. It is also a commit-message rule, so a
  message-only commit (`--amend` with nothing staged) needs one too.
- `Signed Approval('db.cs', 'owner@example.com, other@example.com')` applies only when the path
  changes. The path is a file or directory relative to the declaring vc.rules.md and may not escape
  it (the path-lock resolver, with "approval path" wording). The signer's verified email must be
  listed, compared without case. Text that does not parse is Unrecognized (warns, never blocks), for
  the path-lock reason. Unlike locks, the declaring vc.rules.md is not exempt, so `'.'` also covers
  edits to the policy file.

**What is signed.** Not the commit id: it hashes the message, and the message carries the
signature. The signature (RSA-PSS-SHA256) covers `VibeRails human-verified commit v1\ntree <id>\n`,
where the id is the staged tree from the snapshot (`StagedIdentity.StagedTree`, i.e. `git
write-tree`). That is exactly the content being committed, so any staged change after signing
invalidates it, while amending only the message keeps it valid.

**Where it lives.** One trailer per signature, read after Git comments are stripped:
`vibe-signature: v1 key=<viberails.ai key id> fp=<fingerprint> tree=<tree> sig=<base64>`. Only
signatures over the staged tree go to viberails.ai, and only the newest (last) five of those, so
stale trailers left by an amend cannot crowd out a fresh one.

**Verification.** Deferred at pre-commit, on the Rules page and in MCP `validate_vca`. At commit-msg,
a signature over another tree fails locally ("the staged content changed after signing"); the rest
go to `POST https://viberails.ai/public/api/v1/signatures/verify` (`ViberailsCommitSignatureVerifier`),
which checks the server's registered key and returns the account email only for a valid signature
with a verified email. It fails closed: offline, rate-limited or a server error is a violation at the
declared level, never a pass. Definitive answers are cached for the process; failures are not.

**The popup.** When commit-msg is blocked only by signature findings (COMMIT or STOP) and a person
can answer (the hook script's `--prompt-acknowledgment`), `VcaHookRunner` offers the signing UI up
to three times, re-running the preflight after each signature. `HumanSignaturePromptLauncher` runs
it inside the Git Guard popup console when the hook is already there; otherwise it opens one with
`--vca-hook sign-commit-msg` through `VcaHookConsoleRespawn` (CREATE_NEW_CONSOLE). It never prompts
in the terminal that ran `git commit`, which may be an agent's pseudo-terminal. No popup opens in
CI, without a desktop or off Windows; the commit is blocked with the rule's guidance and a line
saying why no popup opened (the CI variable it found, no desktop, or a hook run without a Git
Guard console; VIBE-200). It is not offered while an
unrelated STOP violation, or an unreachable viberails.ai, would block anyway.

`HumanSignaturePopup` first shows what is being approved (VIBE-200): the repository; the Board card
(`HumanSignatureBoardCards`: the card of the VibeRails terminal that ran `git commit`, through the
inherited `VIBERAILS_TOOL_CURRENT_SESSION_ID`, then cards the message names by key or display ID,
read from board.db within 3 s and silently skipped when it cannot); the whole message minus comments
and old trailers; every changed file with `+added -deleted` counts from the two tree objects; the
tree; and the rules that asked. Card and message text is the committer's, possibly an agent's, so
control, format and separator characters print as `\uXXXX` escapes (`HumanSignaturePopup.Clean`)
and the popup says the signature covers the files and tree only. Paths and approver lists are
otherwise printed exactly and never cut; only the card and message lines are bounded, with "...".
Do not route this text through `BoardPromptComposer.SanitizeLine`: it collapses spaces, rewrites
braces and truncates, which made two different paths print alike. Then it lists keys synced for the current API key. With none, it waits in the same
window ("press Enter to check again") while the person creates and syncs one, rather than failing
and leaving a stale "no signing key" window behind a second attempt. It reads the password key by
key with echo off (redirected input refused, 10-minute idle timeout, three attempts), signs with
`SigningKeyService.SignCommitTreeAsync`, confirms with viberails.ai and appends the trailer above
any scissors line. Appending also drops trailers over another tree and earlier ones from the same
key, so signing rounds do not pile up.

Git Guard's transcript before the signing prompt uses the same escaping at the presenter input
boundary: rules, findings, reasons, guidance, paths, status messages and prompts cannot supply
terminal controls. Escape data before adding the presenter's own ANSI styles, in plain mode too
(redirected output may be replayed in a terminal). Preserve intentional transcript line breaks and
the original validation records. `VcaConsoleHookPresenterTests` covers both output modes.

A blocking popup closes itself after `VcaHookProcessHost.ConsolePauseTimeout` (30 s). Before
VIBE-200 it never did: `Console.In` is a `SyncTextReader`, whose `ReadLineAsync` blocks until Enter,
so the timeout race never started. Console reads that race a timer go through
`VcaHookProcessHost.ReadLineInBackground`.

**Stored review approvals (VB-50).** Before the popup, commit-msg asks `IStoredCommitApprovalSource`
(`ReviewRequestApprovalSource`, the review-request ledger in state.db) for a verified approval over
the staged tree from one of the rule's approvers (any verified signer for `Human verified`). A hit
is appended with `HumanSignaturePopup.AppendSignatureAsync` and the commit is rechecked, which
verifies it with viberails.ai like any trailer; the transcript says "Applied the signed approval
from <email>". This runs whether or not a person can answer the popup, so an agent's commit passes on
a person's approval and never without one. The ledger pass runs once, before and outside the three
popup rounds, appending every fitting approval (each signature once) and rechecking once, so a
commit under several approval rules is not charged the popup budget for them. The store is
resolved only when a signature is pending (building the runner opens no database),
the read is bounded to 3 s and quiet on failure, and a cancelled request's approvals are not
offered. `VcaRegressionRepository` and `VcaHookEndToEndTests` replace `IReviewRequestStore` with
the per-repository file beside their job store; keep that when adding a hook harness, or the
hook opens the developer's live state.db. Contract:
[Services/ReviewRequests/README.md](../ReviewRequests/README.md).

**Policy from HEAD.** Rules normally come from the staged vc.rules.md. These two rules follow the
committed policy instead, in both directions:

- *A new rule governs the commits after it* (VIBE-200). `RulesTool.DeferNewSignatureRules` takes a
  signature rule that a changed vc.rules.md declares but its committed text does not out of this
  commit's policy and reports it as a WARN finding ("New in this commit"). A level raised in this
  commit is checked at the committed level. Otherwise the commit adding
  `Signed Approval('vc.rules.md', …)` would need that approval, because it always touches
  vc.rules.md. Changes staged beside a new rule are not covered; they could equally have been
  committed just before the rule, so nothing is given away.
- *Taking a gate away needs the gate's signature.* `RulesTool.AddCommittedSignatureRules` reads the
  committed text of every modified, renamed or deleted vc.rules.md: a rule the commit removes or
  weakens is enforced at its committed level, and removing an approval counts as touching its path.
  Changing an approval's path or approvers counts as removing it, and so does moving the file, which
  re-scopes it. Rules are compared by meaning (`IsSameSignatureRule`: resolved path, approver set),
  so re-quoting or re-casing a line is not a change.

The snapshot provider keeps `PreviousContent` for a committed vc.rules.md whatever replaced it
(deleted, or staged as binary, oversized or a gitlink), so an unreadable staged policy cannot drop
the committed one. The direct MCP `validate_vca` reader takes a snapshot whenever a vc.rules.md
changes, because only the snapshot carries that committed text.

**Threat model.** It stops an agent from producing an approval: the key password is never stored,
the dashboard's Sign message route refuses the commit-approval prefix, no MCP tool signs, and the
popup is a separate window. `git commit --no-verify` is refused by the prepare-commit-msg hook
([below](#commits-made-with-the-checks-skipped-vb-q61eo-462)). It does not stop a commit made with
every hook switched off (`git -c core.hooksPath=…`, edited hook files, plumbing commands), a
process running as the user that knows the password (it can decrypt the key file itself), or UI
automation of the popup window. A signature proves the key holder approved the tree, not who was at
the keyboard. Use STOP: at COMMIT an acknowledgment token replaces the signature.

## When a rule cannot be evaluated

Three different failures, deliberately treated differently:

**Recognized but unevaluable** — a validator exists and refuses to guess. The coverage rules are
the live example: the hook has no coverage report for a staged snapshot, so it reports
`UNSUPPORTED:` rather than silently passing. This honors the declared enforcement level, so a
`STOP` coverage rule blocks. That is intended: the user asked for a gate, and pretending a gate
passed is worse than blocking.

**Unrecognized** — no validator matches the rule text at all
(`RuleValidationState.Unrecognized`). This says nothing about the staged code; it says the rule is
unenforceable as written. It is always reported as a **warning regardless of declared level**.
Blocking a commit over a typo in `vc.rules.md` would enforce nothing while costing the user the
commit, and the level on the line describes a check that is not running.

**Recognized but with an unusable argument** — the path locks are the live example. A lock whose
path will not parse, escapes the declaring directory, or escapes the repository has no target to
compare the staged files against. That is not the coverage case: a coverage rule with no report
still describes a real gate over the staged files, while a lock with no path describes nothing,
so a violation would fire on *every* commit regardless of what changed. At `STOP` that wedges all
work until `vc.rules.md` is hand-edited — possibly the very file the lock covers. These report
`UNSUPPORTED:` through `RuleValidationState.Unrecognized`, so they warn and never block.

The write path is where lock syntax is actually enforced: `AgentFileService` rejects
lock-shaped text it cannot parse, so the UI cannot author a lock that will only warn later. A
lock pointing at a path that does not exist yet is legal — it simply never matches until
something at that path is staged.

All three are surfaced. None is silently swallowed — a rule that quietly does nothing is worse
than one that complains.

## Why discovery is shared

There used to be two readers with different contracts, and they disagreed in every direction:

- **The Rules page** (`AgentFileService`) required the exact `## Vibe Rails Rules` heading, stopped
  at the next `##`, and dropped rule text it did not recognize.
- **The Git hook** (`RulesTool.ParseRules`) regex-scanned the **entire file**, with no concept of
  headings, sections, or code fences.

On this repository's own rules file (then `AGENTS.md`, before the `vc.rules.md` rename) that
produced a commit that could not be made and could not be explained. A fenced example under `**Rule Format**:` —

````markdown
```markdown
## Rules
- Cyclomatic complexity < 20 (COMMIT)
- Require test coverage minimum 80% (STOP)
- Log all file changes (WARN)
```
````

— was read by the hook as three live rules. The `STOP` one demanded a coverage report the hook
cannot produce, so it blocked, and `STOP` cannot be acknowledged. Meanwhile the Rules page showed
**"No agent files have rules yet"**, because its reader wanted a heading the file did not have. A
second fenced example in a "how to add a rule" tutorial contributed a fourth phantom rule.

Any future change here must preserve the property that made that debuggable only in hindsight:
**the Rules page can always account for what the hook does**, because they ask the same reader.
Splitting them again — even "temporarily", even for one caller — reintroduces the whole class.

The corresponding rule for the other direction: writes stay validated. `AddRulesAsync` and
`AddRuleWithEnforcementAsync` still refuse rule text `RulesService` does not know, so the UI cannot
author junk. Reads no longer filter, so hand-edited junk is shown rather than hidden.

## Layout

| Path | Role |
| --- | --- |
| `AgentRuleSectionReader.cs` | Rule discovery. The contract above, and nothing else. |
| `Validators/` | Per-rule validators used by the older `ValidationService` path. |
| `ValidationService.cs`, `FileAndRuleParser.cs` | Legacy working-tree validation (registered in DI, unused in production — only exercised by `ValidationServiceIntegrationTests.cs`). |
| `../RuleValidationService.cs` | Active working-tree validation for the Rules page (`/api/v1/agents/validate`). |
| `Hooks/` | Git-hook host, runner, console presenter. See `Hooks/` for the console UI. |
| `../Mcp/Tools/RulesTool.cs` | `ValidateVcaReportAsync` — the validation the hooks actually run. |
| `../AgentFileService.cs` | Rules-page CRUD over `vc.rules.md` files. |
| `PathLockRule.cs` | Shared File Lock / Directory Lock syntax, safe path resolution, and matching. |
| `HumanSignatureRule.cs` | Human verified / Signed Approval syntax, the `vibe-signature:` trailer and the signed payload. |
| `CommitSignatureVerifier.cs` | Commit-signature verification through viberails.ai's public verify endpoint. |
| `Hooks/HumanSignaturePopup.cs`, `Hooks/HumanSignaturePrompt.cs` | The signing popup and the launcher that decides where it may run. |
| `Hooks/ReviewSignaturePopup.cs`, `Hooks/SigningKeyPrompt.cs` | The review approval popup (`--vca-hook sign-review --review <rvw_…>`, VB-50 slice D: fetches the request, proves the tree in the local clone, then signs) and the key-and-password prompt both popups share. Contract: [Services/ReviewRequests/README.md](../ReviewRequests/README.md). |
| `Hooks/HumanSignatureBoardCards.cs` | The Board card lines in the popup summary (read-only, bounded). |
| `StopBypassService.cs`, `Hooks/StopBypassPopup.cs`, `Hooks/StopBypassHookPrompt.cs` | Signed STOP exceptions: requests and verification, the approval popup, and the offer Git Guard makes at a blocked commit (VIBE-331). |
| `Hooks/PreCommitPass.cs`, `Hooks/SkippedChecksGate.cs` | The note a passing pre-commit check leaves, and the prepare-commit-msg check that refuses a commit made with the checks skipped (VB-Q61EO-462). |
| `../GitPreflight/` | Step pipeline (VCA → MintLint → decoy credentials → automated workflows) and its event stream. The decoy step (VIBE-399) refuses a staged decoy value; [Decoys README](../Decoys/README.md#git-guard). |

## Testing

Rules-page file operations use `RuleFilePath` through `AgentFileService.ResolvePathAsync`:
only absolute `vc.rules.md` paths within the current repository are accepted. Check before
existence probes or metadata writes as well as before content I/O. Reject linked components
and Git metadata, and preserve CreateNew semantics when creating a file. Discovery omits
linked files/directories. `RuleFilePathSecurityTests` and `AgentRoutesSecurityTests` pin this
boundary, including rejection with valid API credentials.

| Area | Tests |
| --- | --- |
| Discovery contract | `Tests/Services/VCA/AgentRuleSectionReaderTests.cs` |
| Validation + parsing | `Tests/Services/Mcp/RulesToolTests.cs` |
| Real hooks, real repos | `Tests/Services/VCA/VcaHookEndToEndTests.cs` |
| Every catalog rule × every level, real repos | `Tests/VcaRegression/` (fixture scenarios under `Fixtures/`; see its README) |
| Rules-page CRUD | `Tests/AgentFileServiceTests.cs` |
| Signed commits | `Tests/VcaRegression/HumanSignatureRuleTests.cs` (real hook, fake verifier and popup), `Tests/Services/VCA/HumanSignature*Tests.cs`, `CommitSignatureVerifierTests.cs` |
| Stored review approvals | `Tests/VcaRegression/StoredReviewApprovalTests.cs` (real hook, seeded ledger, popup that never signs) |

`VcaHookEndToEndTests` builds throwaway Git repositories and runs the real hook host against them.
Prefer adding cases there for anything that touches what blocks a commit — it is the only layer
that exercises staging, scoping, and exit codes together.

As of 2026-09-07, these tests use the host's internal `RunCoreAsync` service override to point the
real `JobStore` at a per-test database under the throwaway repository's `.git` directory. Keep this
isolation: using the default live user database caused SQLite lock contention with a running app
and made the popup's 20-second completion test time out. Production `RunAsync` retains its normal
service registrations.

## Commit-message trailer cleanup

Git Guard always removes co-author attribution and `Claude-Session:` trailers during `commit-msg`,
before chained hooks and VCA validation read the message. Cleanup is independent of settings;
the legacy `RemoveCoAuthorTrailers` field stays stored for older versions but has no effect here.
Matching is case-insensitive and accepts `Co-authored-by`, `Coauthored-by`, `Co-authored by`,
`Coauthored by`, `Co-author`, and `Coauthor`, regardless of the agent name or email. Only the
terminal trailer block is cleaned; body prose, comments, unrelated trailers, scissors/diff content,
and the existing byte-preservation protections remain in place.

Pull request descriptions never pass through a hook. Claude launches from VibeRails therefore start
with Claude Code's attribution turned off, so the "Generated with Claude Code" PR line is never
written ([launchers](../LlmClis/Launchers/AGENTS.md#claudellmclilauncher)); this cleanup remains the
backstop for commits from sessions VibeRails did not start.

With a chained commit-msg hook, the script cleans the message in its own `--vca-hook
clean-commit-msg` launch before that hook, then passes `--co-authors-cleaned` to validation.
Without one, the script skips that launch and the validation launch cleans the message before
anything reads it (VIBE-327), one VibeRails start less on every commit. Either way a cleanup failure
leaves the message unchanged with a warning and never blocks the commit. One validation strips
each distinct message text with `git stripspace` once; it used to spawn it four times.

The line that reports a removal ends with `CommitMessageCoAuthorCleaner.PolicyNote`: Git Guard
removes these on purpose, leave them off and do not amend them back. An agent that read the bare
"Removed 1 trailer" line took the removal for a side effect and amended the trailer back in with
the checks skipped (VB-Q61EO-462).

## Commits made with the checks skipped (VB-Q61EO-462)

`git commit --no-verify` (also `-n`, and a Git client's "skip hooks" box) skips pre-commit and
commit-msg together, and those are where Git Guard checks a commit and removes trailers. Git
still runs prepare-commit-msg for such a commit, and a failure there stops it. Git Guard installs
that hook to refuse a commit whose checks were skipped.

- **The note.** A pre-commit check that passes writes one line to
  `.git/viberails-pre-commit-pass` (`PreCommitPassFile`, called from
  `VcaHookRunner.RecordPreCommitOutcome`). A check that does not pass removes it. Only the
  installed hook writes it (the run that passes `--enqueue-automations`), never the Rules page.
  The note is used once.
- **The hook.** `prepare-commit-msg-hook.sh` accepts a note for staged changes and empties it,
  with shell builtins only: an ordinary commit starts no program here
  (`PrepareCommitMsgHookScriptTests`). Anything else goes to `vb --vca-hook prepare-commit-msg`
  (`SkippedChecksGate`, no service graph). It accepts a note that is under 30 minutes old and
  names the current HEAD, and otherwise refuses with exit code 3. The script stops the commit on
  that code and no other, so a vb that crashes, is missing, or is an older version never blocks
  a commit here.
- **A note for nothing staged** (a message-only amend, an empty commit) is judged by vb, which
  also compares the staged tree. Git runs pre-commit and then stops for a commit with nothing
  to commit; that note must not cover changes staged afterwards.
- **Left alone:** a rebase, cherry-pick, revert, merge or squash. Git runs prepare-commit-msg
  without pre-commit for those. The script and the gate recognize them by the message source
  (`merge`, `squash`) or by what Git leaves in the git directory while it works (`MERGE_MSG`,
  `MERGE_HEAD`, `CHERRY_PICK_HEAD`, `REVERT_HEAD`, `rebase-merge/`, `rebase-apply/`,
  `sequencer/`). The script tests for them first, so a rebase does not start vb for every pick.
  Trailer cleanup does not run for these either, as before.
- **Only Git's own commit message file.** Git hands the hook `COMMIT_EDITMSG` when it commits. A
  run on another file is a tool preparing a message outside a commit and is left alone: Git GUI
  runs the hook on `PREPARE_COMMIT_MSG` when it opens, with no pre-commit check before it, and
  quits if the hook fails. The script tests the name before it reads the note, so that run starts
  nothing and does not use up the note of a commit that is under way
  (`SkippedChecksGate.IsCommitMessageFile`).
- **Never a false block.** A missing note proves the checks were skipped only when pre-commit
  would have left one. The gate refuses only while the pre-commit hook has a live VibeRails
  section that starts the same program as the prepare-commit-msg hook
  (`HookInstallationService.PreCommitStartsTheSameVibeRailsAsync`); otherwise it says the hook
  needs repair and lets the commit through. An error, or a repository git cannot read, also
  lets it through.
- **The tree is not compared for staged changes.** A chained pre-commit hook may restage the
  files it reformats, and commit-msg checks the final tree anyway.

What it does not stop: a commit made with every hook switched off
(`git -c core.hooksPath=… commit`), edited or deleted hook files, a hand-written note, or a
commit built from plumbing commands. A rule that must hold needs a required check on the pull
request.

One gap is left inside the design. A note for staged changes is taken by the script as it is,
without its age or HEAD being checked. So a commit that passed pre-commit and then never reached
this hook leaves a note that lets the next plain commit through once. `pre-commit-hook.sh`
empties the note when a chained (sidecar) pre-commit hook fails; a third-party hook body composed
into the same file, or Git stopping for a reason of its own, is not covered.

The scripts' `${GIT_DIR:-.git}` is a guess used only to accept or empty a note early. Git exports
`GIT_DIR` to a hook whenever the git directory is not `./.git` (a linked worktree, a submodule).
vb asks git for the directory.

Tests: `SkippedChecksGateTests` (the gate, the real host and installer, and what Git shows the
hook during a rebase, cherry-pick, revert and merge), `PrepareCommitMsgHookScriptTests` (the
real script, including a real `git commit --amend --no-verify` that is refused).

## The Git Guard window opens only when needed (VIBE-374)

A commit's pre-commit and commit-msg checks (the runs that pass `--enqueue-automations`) first run
in the hook's own process, with no window and nobody asked anything
(`VcaHookProcessHost.RunWithoutWindowAsync`). A clean pass prints one line, `VibeRails Git Guard:
pre-commit checks passed.`; a pass with something to read (a WARN finding, a COMMIT acknowledgment,
a queued rule response or Automation, a trailer cleanup) hands Git the whole transcript, which a
terminal shows and a Git GUI keeps in its log. Only a failure opens the window, which checks again
there so the person reads the result and can answer it: a STOP exception, a signature, an
acknowledgment. Before this, every Windows commit outside CI opened two console windows that closed
again at once. Running the check twice on a failure is safe: rule responses are queued once per
staged snapshot, before-commit Automations start only on a pass, and cleanup, stored approvals and
STOP evidence change the message only when it lacks them. The Rules page's Git Guard console button
(`VcaHookConsoleLauncher`) passes no `--enqueue-automations`, so its window still opens on a pass.
Tests: `GitGuardWindowTests`.

What the hook hands Git is UTF-8 without a byte-order mark (VIBE-375,
`VcaHookProcessHost.RedirectedUtf8Writer`): Git GUIs, VS Code's Git output and Git for Windows'
terminal relay all read hook output as UTF-8. A redirected `Console.Out` encoded with the console's
OEM code page, so `·` and `─` in a pass's transcript arrived garbled. Only a redirected stream gets
the writer; the console's code page is never changed, because that would change the person's
terminal too. A real console keeps `Console.Out`, switched to UTF-8 only for the styled window.

## What a commit starts (VIBE-327, VIBE-374)

Each git launch costs 35-45 ms on Windows and a `vb` start 70-90 ms, so the hooks keep both few:

- The scripts start no git of their own and pass no `--workdir`: Git runs hooks from the top of the
  work tree and `vb` resolves the repository from its working directory, which the console respawn
  keeps. They read the platform from `OSTYPE`, set by Git for Windows' shell, instead of starting
  `uname`. `HookScriptLaunchTests` and `CommitMsgHookScriptTests` run the real scripts with stub
  `vb`, `git` and `uname` and count what starts.
- Commit-msg reuses pre-commit's staged capture (`StagedSnapshotShare`,
  `.git/viberails-staged-snapshot.json`). Both checks resolve HEAD and `git write-tree` themselves
  and use a saved capture only when the base commit, base tree, staged tree, repository path and
  VibeRails build all match and it is under 30 minutes old. Diff settings and `.gitattributes` are
  not in the key; Git changes neither between its hooks. Commit-msg drops from 12 git launches to 5.
  Tests: `StagedSnapshotShareTests`.
- HEAD's commit and tree come from one `git rev-parse HEAD^{commit} HEAD^{tree} --`.
- The STOP exception read uses the git directory the shared capture's first `rev-parse` already
  returned (`GitStagedSnapshot.GitDirectory`, runtime only, never saved in the share), instead of
  its own `git rev-parse --absolute-git-dir`: one launch fewer in each of pre-commit and commit-msg
  (VIBE-375). Captures without it (MCP `request_stop_bypass`, the status tool) still ask git.
- The prepare-commit-msg script starts nothing for an ordinary commit: it reads the note
  pre-commit left and empties it with shell builtins (VB-Q61EO-462). A message-only amend or an
  empty commit starts vb once there, with up to three git launches.
- The post-commit script reads HEAD, then starts `vb --job-trigger post-commit` in the background
  with no terminal streams, so Git returns without waiting for Automation queueing or card commit
  links (VIBE-338). Redirect the background subshell, not just the function call: POSIX `dash`
  otherwise retains Git's output pipe while saving the function's original streams.

## Hook removal

Removing Git Guard strips only the VibeRails-managed sections from `pre-commit`,
`prepare-commit-msg`, `commit-msg` and `post-commit`; third-party hook content and preserved
sidecars are restored. A repository-local
`.git/.viberails-git-guard-disabled` marker prevents startup auto-install from putting the hooks
back. An explicit Install or Repair action removes that marker and re-enables startup installation.

---

*Last checked: 2026-08-06T17:22:10Z by opencode (glm-5.2)*
