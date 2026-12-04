# Git hook installation

Moved verbatim from the root `AGENTS.md` on 2026-09-27; last reviewed 2026-08-06 (v1.9.11).
Check `VibeRails/Services/HookInstallationService.cs` and its tests before relying on the
details below. The rule contract that the hooks enforce is in
[Services/VCA/AGENTS.md](../VibeRails/Services/VCA/AGENTS.md).

## Git Hook Installation System

### Overview

VibeRails includes a sophisticated git hook installation system that automatically enforces VCA (Vibe Control Architecture) rules at commit time. The system has been completely refactored from hardcoded scripts to a modular, testable, and maintainable architecture.

### Architecture

#### HookInstallationService ([Services/HookInstallationService.cs](../VibeRails/Services/HookInstallationService.cs))

**Purpose**: Manage installation and uninstallation of git hooks for VCA enforcement

**Key Improvements (Refactored 2026-02-06)**:
- ✅ **Extracted scripts to files** - Hook scripts moved from C# strings to [scripts/](../VibeRails/scripts/) directory
- ✅ **Proper error handling** - Returns detailed `HookInstallationResult` with specific error types
- ✅ **Structured logging** - Integrated with `ILogger<T>` for comprehensive diagnostics
- ✅ **Atomic operations** - Rollback support if installation partially fails
- ✅ **Configuration support** - Respects `app_config.json` settings for auto-install behavior
- ✅ **Cross-platform safe** - Handles Windows, Linux, and macOS correctly
- ✅ **Comprehensive tests** - Full test coverage in [Tests/Services/HookInstallationServiceTests.cs](../Tests/Services/HookInstallationServiceTests.cs)

**Hook Scripts**:
1. **pre-commit-hook.sh** - Validates VCA rules before commit
   - Runs the standalone `vb --vca-hook pre-commit` host against the Git index snapshot (not unstaged working-tree edits)
   - On Windows outside CI, opens a dedicated console only when the check fails; a clean pass prints
     one line (VIBE-374, [VCA guide](../VibeRails/Services/VCA/AGENTS.md#the-git-guard-window-opens-only-when-needed-vibe-374))
   - Blocks STOP violations and validation errors; COMMIT violations continue to commit-msg
   - For a deliberate change blocked only by STOP, asks a person for a reason and a signed exception (VIBE-331, [STOP_BYPASS.md](../VibeRails/Services/VCA/STOP_BYPASS.md))

2. **prepare-commit-msg-hook.sh** - Refuses a commit made with the checks skipped (VB-Q61EO-462)
   - Git runs this hook even for `git commit --no-verify`, which skips pre-commit and commit-msg
   - A passing pre-commit check leaves a one-use note; a plain commit or amend without it is refused
   - An ordinary commit starts no program here; rebase, cherry-pick, revert and merge are left alone
   - Contract and limits: [VCA guide](../VibeRails/Services/VCA/AGENTS.md#commits-made-with-the-checks-skipped-vb-q61eo-462)

3. **commit-msg-hook.sh** - Validates COMMIT-level acknowledgments
   - Runs `vb --vca-hook commit-msg` through the same validation engine
   - Ensures required acknowledgment tokens include a non-empty reason
   - Enforces COMMIT-level rule compliance

4. **post-commit-hook.sh** - Queues after-commit Automations and links the commit to its card
   - Starts `vb --job-trigger post-commit` in the background; Git does not wait for it

**Installation Behavior**:
- **Auto-install on startup** - Hooks installed automatically when VibeRails starts (configurable)
- **Preserves existing hooks** - Inserts VCA ahead of existing shell-hook exits and chains non-shell/binary/symlink hooks through a preserved sidecar
- **App-versioned health checks** - Installed hooks carry the running VibeRails version (for example `1.9.8`); startup detects missing, disabled, stale/older-version, partial, missing-launcher, or mismatched-launcher hooks and replaces them
- **Install-tracking launcher** - Hooks record the per-user install (`~/.vibe_rails/vb[.exe]`) whenever it exists, through `InstalledVibeRails.ExecutableForCallbacks`, so a commit from a plain terminal keeps working after an extension update removes the directory the backend ran from; the hook simply runs whatever is installed. Without an install the running binary is recorded, and a framework-dependent build records its dotnet host and entry dll (VB-K5SCD-210)
- **Git-aware path resolution** - Honors linked worktrees and `core.hooksPath`
- **Hooks directory ownership** - Writes without asking only inside the repository's common git directory (`git rev-parse --git-common-dir`), and not through a symlink or junction below it. A `core.hooksPath` anywhere else, such as a global hooks folder shared by every repository or a checked-in `.githooks`, is never written on startup; the Rules page asks the user to confirm that exact directory, and `POST /api/v1/hooks/install?confirmHooksPath=<dir>` installs only while Git still reports it (VIBE-194)
- **Safe hook chaining** - Runs before existing shell hooks and preserves non-shell hooks as executable sidecars
- **Safe uninstallation** - Removes only VibeRails sections, keeps other hooks intact

**Key Methods**:

```csharp
// Install all four hooks (pre-commit, prepare-commit-msg, commit-msg, post-commit)
Task<HookInstallationResult> InstallHooksAsync(string repoPath, CancellationToken ct);

// Same, also writing into a core.hooksPath outside the git directory when it equals confirmedHooksPath
Task<HookInstallationResult> InstallHooksAsync(string repoPath, string? confirmedHooksPath, CancellationToken ct);

// Uninstall both hooks
Task<HookInstallationResult> UninstallHooksAsync(string repoPath, CancellationToken ct);

// Install individual hooks
Task<HookInstallationResult> InstallPreCommitHookAsync(string repoPath, CancellationToken ct);
Task<HookInstallationResult> UninstallPreCommitHookAsync(string repoPath, CancellationToken ct);

// Resolve Git's effective hook path and inspect both hooks
Task<GitHooksStatus> GetStatusAsync(string repoPath, CancellationToken ct);
```

**Error Handling**:

The service returns detailed error information via `HookInstallationResult`:

```csharp
public enum HookInstallationError
{
    HooksDirectoryNotFound,
    HooksDirectoryCreationFailed,
    PermissionDenied,
    FileReadError,
    FileWriteError,
    ChmodExecutionFailed,
    ScriptResourceNotFound,
    PartialInstallationFailure,
    UnknownError
}
```

**Configuration** ([appsettings.json](../VibeRails/appsettings.json)):

```json
{
  "VibeRails": {
    "Hooks": {
      "AutoInstall": true,
      "InstallOnStartup": true
    }
  }
}
```

**Usage Examples**:

```csharp
// Install hooks
var result = await hookService.InstallHooksAsync(repoPath, cancellationToken);
if (!result.Success)
{
    Console.Error.WriteLine($"Installation failed: {result.ErrorMessage}");
    if (result.Details != null)
    {
        Console.Error.WriteLine($"Details: {result.Details}");
    }
}

// Check if installed
if ((await hookService.GetStatusAsync(repoPath, cancellationToken)).IsInstalled)
{
    Console.WriteLine("Hooks are installed");
}

// Uninstall hooks
var uninstallResult = await hookService.UninstallHooksAsync(repoPath, cancellationToken);
```

**API Endpoints**:

```
GET  /api/v1/hooks/status        # Check if hooks are installed
POST /api/v1/hooks/install       # Install hooks via API
DELETE /api/v1/hooks             # Uninstall hooks via API
POST /api/v1/hooks/preview       # Run the real pre-commit pipeline and capture its console
```

**Testing**:

Comprehensive test suite covers:
- ✅ Fresh installation in empty repository
- ✅ Creating hooks directory if it doesn't exist
- ✅ Appending to existing hooks from other tools
- ✅ Replacing old VibeRails hook versions
- ✅ Uninstalling while preserving other hooks
- ✅ Permission error handling
- ✅ Logging verification
- ✅ Atomic rollback on partial failures

Run tests:
```bash
cd Tests
dotnet test --filter "HookInstallationServiceTests"
```

**Design Patterns**:
- **Dependency Injection** - `ILogger<T>` injected for structured logging
- **Result Pattern** - Methods return `HookInstallationResult` instead of bool
- **Template Method** - Common installation logic extracted to `InstallHookAsync()`
- **Atomic Operations** - Rollback on failure ensures consistent state

**File Locations**:
```
VibeRails/
├── scripts/                          # Hook script templates
│   ├── pre-commit-hook.sh           # Pre-commit validation script
│   ├── prepare-commit-msg-hook.sh   # Refuses a commit made with the checks skipped
│   ├── commit-msg-hook.sh           # Commit message validation script
│   └── post-commit-hook.sh          # Post-commit (job trigger) script; runs vb in the background
├── Services/
│   ├── HookInstallationService.cs   # Main service implementation
│   └── HookInstallationResult.cs    # Result types
└──appsettings.json                   # Application configuration

.git/hooks/                           # Git hooks directory (per repo)
├── pre-commit                        # Installed pre-commit hook
├── prepare-commit-msg                # Installed prepare-commit-msg hook
├── commit-msg                        # Installed commit-msg hook
└── post-commit                       # Installed post-commit hook
```

**Logging Output**:

The service provides comprehensive logging:
- Information: Hook installation start/completion
- Debug: Script loading, file operations, hook content details
- Warning: Missing end markers, partial content
- Error: Permission issues, file I/O failures, chmod failures

**Cross-Platform Behavior**:
- **Windows**: Hooks work via Git Bash (no chmod needed)
- **Linux/macOS**: Hooks made executable via `chmod +x`
- **All platforms**: Scripts use `#!/bin/sh` shebang for POSIX compatibility

**Security Considerations**:
- Scripts loaded from application directory, not user input
- File paths validated to prevent directory traversal
- Markers prevent accidental corruption of other hooks
- No shell injection vulnerabilities in hook execution

**Migration Notes**:

Previous implementation had these issues (fixed):
❌ Scripts hardcoded as C# strings (hard to maintain)
❌ Returns bool only (no error context)
❌ No logging (silent failures)
❌ No configuration support
❌ chmod failures ignored
❌ No tests
❌ No rollback on partial failure

Current implementation:
✅ Scripts in separate files (easy to edit and test)
✅ Detailed error results with error types
✅ Structured logging throughout
✅ Configurable auto-install behavior
✅ chmod failures reported
✅ Comprehensive test coverage
✅ Atomic operations with rollback
