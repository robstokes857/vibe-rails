# VibeRails Rules

Rules VibeRails enforces on every commit. Each rule is a list item under the rules heading
below; the optional Files section lists files covered by this policy.

## Vibe Rails Rules
- Log all file changes (STOP)
- Package file changes (STOP)

## Files
- [Windows/WindowsProcessJob.cs](Windows/WindowsProcessJob.cs): non-inheritable job lifetime, pre-workload enrollment, native termination and temporary bootstrap handle transfer (VIBE-302).
- [Windows/WindowsJobBootstrap.cs](Windows/WindowsJobBootstrap.cs): fail-closed tab enrollment barrier before services start (VIBE-302).
- [Windows/WindowsProcessCleanup.cs](Windows/WindowsProcessCleanup.cs): bounded Toolhelp fallback with pinned process identities and native error results (VIBE-302).
- [Windows/NativeMethods.cs](Windows/NativeMethods.cs): Remove built-in pseudoconsole imports. Bind each safe handle to the creating DLL for its lifetime. (VIBE-438)
- [Windows/PseudoConsoleConnection.cs](Windows/PseudoConsoleConnection.cs): Own the PTY job through disposal and report the required bundled host. (VIBE-438)
- [Mac/PtyConnection.cs](Mac/PtyConnection.cs): hang up the spawned process directly instead of using Darwin's variadic signal ioctl, and tolerate an already-exited child during disposal.
- [Windows/WindowsArguments.cs](Windows/WindowsArguments.cs): quote each argument so CommandLineToArgvW returns it unchanged (backslashes before quotes, empty arguments kept), matching VcaHookProcessLaunch.QuoteArgument (VIBE-194).
- [Windows/PtyProvider.cs](Windows/PtyProvider.cs): Resolve programs before creating pipes, enroll suspended children before resuming, and fail fast with repair instructions on any bundled host failure. Never retry through kernel32. (VIBE-438)
- [Linux/NativeMethods.cs](Linux/NativeMethods.cs): document that the child environment can only be extended, never reduced (VIBE-194).
- [Properties/AssemblyInfo.cs](Properties/AssemblyInfo.cs): expose internals to the Tests assembly for the quoting and PATH lookup regressions (VIBE-194).
- [PtyConsoleHost.cs](PtyConsoleHost.cs): Retain the legacy host value only to identify old sessions. (VIBE-438)
- [PtyOptions.cs](PtyOptions.cs): Use the installed bundled host by default and allow an absolute library path for tests. (VIBE-438)
- [IPtyConnection.cs](IPtyConnection.cs): Report the host in use and remove the obsolete fallback reason. (VIBE-438)
- [Windows/ConPtyApi.cs](Windows/ConPtyApi.cs): Require the adjacent OpenConsole.exe and hold it open through creation. Bind only bundled exports by absolute path. (VIBE-438)
- [Pty.Net.csproj](Pty.Net.csproj): Honor the publishing application's runtime identifier and copy the pinned Microsoft.Windows.Console.ConPTY pair only into Windows build and publish outputs. (VIBE-438)
- [BundledConsoleHostException.cs](BundledConsoleHostException.cs): Provide repair guidance without exposing local paths to viewers. (VIBE-438)
