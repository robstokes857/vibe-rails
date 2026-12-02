# Python Scripts

This folder owns VibeRails' signed single-file script library. The names still say Python (the
classes, `/api/v1/python-scripts`, `--run-python-script`), but since VIBE-56 a script is pwsh
(`.ps1`), bash (`.sh`) or python (`.py`), and the extension picks the interpreter.

## User workflow

**Where the library is listed (VIBE-311).** The library is its own store, not the launch catalog
that the AI Agents page, Quick actions and the VS Code Launch view were rebuilt on (VIBE-292/294).
Those three read it as well: AI Agents lists every visible registration in its **Scripts**
section (Run when signed, Sign otherwise, Edit, Remove), and Quick actions and the VS Code
Launch view list the signed ones. When one of them stops reading `GET /api/v1/python-scripts`,
adding a script still succeeds and reports "Script added", but the script appears nowhere.
The retired Automations page's New › Script and Import › Script from disk entries are gone;
the dashboard's own script button, **Create script**, makes a launch script Action instead.

1. In VS Code, right-click a local `.ps1`, `.sh` or `.py` file and choose
   **Add to VibeRails Scripts…** to register it. The form offers a display name, Global/Repo
   scope and PIN on every run, and registers the original path without copying. The service's
   create path (a runtime and a destination, UI default `~/.vibe_rails/scripts/UserScripts/{project_name}/`,
   using the current repository folder name,
   or a folder inside the current repository) remains for Duplicate and missing-file restore.
   Existing visible registrations open instead of
   being added twice. Repo scope is offered for files in the dashboard's project or managed
   UserScripts folder; other files offer Global scope.
2. Sign the exact script version with the user's Python signing PIN.
3. Choose **Run** for a private xterm window with interactive stdin. **Minimize** keeps the
   script running while the app stays usable; restoring resumes the same terminal. **Stop** or
   **Close** terminates its process tree. No inputs or output are saved by this runner.
4. Edit scripts in the workbench, which pairs Monaco with an agent terminal. Changed bytes need
   signing again before another launch can execute them.

Only explicit registrations in `~/.vibe_rails/user_script_library.json` appear. No folder is scanned;
legacy scripts and approvals are not imported, moved or deleted. `scripts` outside `UserScripts`
is reserved for internal app scripts and cannot be registered. Removing a library entry preserves
its file. Repo scope uses the same server-derived canonical project root as the Automation page;
external Repo files must live in that root, while managed UserScripts files can belong to it.
Global entries appear in all instances. Metadata uses a separate atomic file so older versions
writing the signing document cannot erase it; the existing cross-process signing lock serializes
both documents. No state DB schema changes or backfill are required.

Each registration has a stable ID. APIs accept it in the legacy `name` field; list responses retain
`name` as the actual filename and add `id`, `displayName`, `scope`, `projectPath`. A unique visible
filename is accepted by local callers for convenience. The frontend normalizes the ID into its
internal `name` key and retains `fileName` for runtime and display. The nav launcher uses the ID,
not the display label. Display/scope changes do not grant approval.

Scripts run with their own folder as working directory, from a verified cached copy in the
install directory: `~/.vibe_rails/script-cache/{signed SHA-256 hash}.{extension}` (VIBE-319).
Copies used to go to a `.vb-scripts` folder beside the script, often inside a repository an
agent can write to; nothing is written beside the script now, and an older `.vb-scripts`
folder is left as it is. The run holds the copy open, sharing reading only, until the
interpreter exits: on Windows nothing can write, replace or delete it in the meantime (bash
reads as it goes, so that covers the whole run). Unix has no such lock; there the private
location is the protection. The private terminal hands the handle to `PrivatePtySession`.
Both captured and interactive runs reuse the same signed version. The original must still pass
the signing/PIN checks on every launch; cache filenames grant no trust. Cached bytes are checked
against the verified executable bytes with bounded reads and repaired atomically if changed,
including oversized regular cache files. The original script retains its 5 MB limit; links and
reparse points are rejected before cache repair. Publication uses the
existing cross-process signing lock, released before execution. Completed and cancelled runs
retain cached versions; no automatic pruning or historical-file cleanup occurs.
`$PSScriptRoot` and Python `__file__` point into the script cache; ordinary working-directory-relative
paths still use the original folder. Approved Python scripts (library and repository Automation
scripts) run with `-I`: script/cache directories, cwd, PYTHON* overrides and user site packages
are excluded from import discovery. Scripts must be self-contained; do not add repository paths
to `sys.path` or load unsigned sibling code. Standard-library and trusted interpreter-installed
packages remain available. Library runs explicitly retain unbuffered UTF-8 IO with `-u -X utf8`.
Imported code, installed packages and invoked programs are not covered by the single-file
signature. Every path component, including the staging directory, is checked for links/reparse
points on authoring, signing and execution.

## Runtimes

`PythonScriptService.RuntimeFor` maps the lower-case extension to `JobScriptRuntime`; the name rule
accepts only `.py`, `.ps1` and `.sh`, and the frontend mirrors it in `script-runtimes.js` (a node
test compares the two patterns). Python uses `DiscoverPythonRunnerOptions` from the installed
scripts directory, excluding active-venv/PYBRIDGE_PYTHON overrides from the open repository and any
`.venv`/`venv` above the install directory, such as a `C:\venv` another user created (VIBE-319). pwsh and
bash resolve through `JobExecutableResolver`, the same lookup repository Automation scripts use
(Git Bash on Windows, never the System32 WSL bridge), and the missing-interpreter wording comes
from `AutomationScriptService.MissingRuntimeMessage`.

- **Captured runs** reuse the PyBridge runner with the interpreter path swapped in, so argv,
  stdin, the ten-minute timeout and output capture are identical for all three. pwsh gets
  `-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File <copy>`; the terminal path
  drops `-NonInteractive` so `Read-Host` works there.
- **The verified copy keeps the extension** (pwsh refuses `-File` on anything but `.ps1`). Bash
  gets the canonical text the approval was computed over (BOM removed, LF line endings), because
  bash reads every `\r` as part of a command; it is passed as a relative slash path
  (`AutomationScriptService.ToBashPath`). pwsh and python run the signed bytes unchanged.
- New approvals mix in the registration ID and absolute path; a rename needs signing again.
  Legacy approvals are retained but never matched to new registrations.

## Architecture and invariants

- `PythonScriptService.cs` owns files, canonical hashing, PIN approvals, and verified execution.
- `PythonScriptSignProcessHost.cs` implements the interactive `vb --sign-script` helper.
- `PythonScriptRunProcessHost.cs` executes verified bytes inside an inherited console/PTY.
- `Routes/PythonScriptRoutes.cs` provides the authenticated list, authoring, signing, and run API.
- `wwwroot/js/modules/python-scripts-controller.js` owns shared lifecycle and signing flows.
- `PythonScriptTerminalSession.cs` owns the private socket/PTY lifetime. The initial bounded
  message verifies the script and optional PIN before launching the interpreter with argv.
  Binary frames carry raw input, text frames carry Stop/resize/status. No terminal tab, observer,
  session recorder or sharing connection is registered. Disconnect kills the process tree.
- `python-run-window.js` renders that PTY in a floating, minimizable xterm window. No input or
  output is persisted; the terminal lives across SPA navigation until closed or disconnected.
- `python-script-workbench.js` owns the editor and docked agent terminal.

Signing pins the canonical SHA-256 of strict UTF-8 bytes (BOM removed, line endings normalized,
registration ID and absolute file path included). Execution rechecks that hash and runs a verified copy (canonical text for bash). An edit, rename,
or revoke must never silently approve different code. PINs are never stored as plaintext.
The workbench's Sign sends the content version it showed (`ExpectedVersion`), and approval
refuses a file that changed since, so a PIN never approves text nobody saw (VIBE-319). Callers
without an editor omit it.
Arguments use PyBridge arrays / `ProcessStartInfo.ArgumentList`, never shell concatenation.

Run PIN requirements are optional globally and per script. New entries can require a PIN before any approval exists; changing an existing requirement requires the signing PIN through settings or the existing run-pin API. Every signing-document mutation,
including changing either requirement, takes the existing cross-process write lock before its
instance semaphore and read/modify/write. Captured and interactive dashboard runs collect a
required signing PIN for each launch; cancellation starts nothing. PINs are never remembered
with arguments/stdin or retained in controller/window state. New request DTOs require an
`AppJsonSerializerContext` registration and a real HTTP binding regression.

The first signing PIN requires a fresh dashboard presence proof (the remote access PIN, or a
single-use two-minute dashboard code if none exists). The local signing helper requires initial
setup in the dashboard. Every signing-PIN verification shares a process-wide counter per signing
document: five failures cause a five-minute cooldown, including across service instances and
approval, revocation, PIN changes, run requirements, runs and external authoring. A successful
check resets failures; a correct PIN cannot bypass an active cooldown. Restarting the process
resets this in-memory throttle; separate backend processes have separate counters.

Authoring never creates approvals. Create (including missing-file restore) stays inside UserScripts
or the current server-derived repository. Import may register other local paths without writing
them; saving or renaming those external files requires the signing PIN, regardless of Global/Repo
metadata. The list's `requiresWritePin` drives transient UI prompts; the service rechecks the
boundary on every write. Saves require the raw-content version read by
the editor; stale saves must not overwrite newer bytes. Import paths reject network/device paths
and links. Runtime discovery is lazy: listing and signing need no interpreter, and only a `.py`
run probes for Python.

## Removed MCP integration — 2026-09-18

Custom Python MCP tools and `python_script_signing_help` were removed at the owner's request
because agents already have their own code-execution tools. Neither HTTP nor stdio registers
Python tools or a dynamic call handler. The three `/api/v1/python-scripts/mcp` configuration
routes, exposure switch, and MCP parameter editor are gone.

Legacy `~/.vibe_rails/python_script_mcp.json` files are ignored, not deleted. Ordinary script
files, signatures, automations, and human-initiated runs remain. The run window uses interactive PTY input only and ignores all legacy remembered input fields.

## Tests

Keep the Python signing, script service, shell runtime (`PythonScriptShellRuntimeTests`, which
also runs real pwsh and bash when they are installed), process-host, route, workbench, and
run-window suites green. `PythonScriptTerminalTests` runs real PTYs for input(), getpass,
Stop/Close cleanup and signature/PIN rejection; `VIBERAILS_TEST_PYTHON` can select a test interpreter. MCP transport tests verify that removed Python tool names are unavailable.
