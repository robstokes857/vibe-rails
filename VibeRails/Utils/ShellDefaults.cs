namespace VibeRails.Utils;

internal static class ShellDefaults
{
    public const string WindowsPtyShell = "pwsh.exe";
    public const string WindowsCommandShell = "pwsh";
    public const string MacOSShell = "/bin/zsh";
    public const string LinuxShell = "bash";

    /// <summary>
    /// PowerShell for a process this one starts, by absolute path: CreateProcess looks in the
    /// current directory (the opened project) before PATH, so a bare <c>pwsh</c> could start a
    /// file committed to the repository (VIBE-319). The PTY's <see cref="WindowsPtyShell"/> is
    /// resolved by Pty.Net on absolute PATH entries.
    /// </summary>
    public static string WindowsCommandShellPath => PathExecutable.Resolve(WindowsCommandShell);

    /// <summary>bash by absolute path, for the same reason: .NET on Unix also searches the current
    /// directory first (VIBE-319). <c>/bin/bash</c> is not used because NixOS has none.</summary>
    public static string LinuxShellPath => PathExecutable.Resolve(LinuxShell);

    /// <summary>Finds PowerShell without letting ShellExecute search a request-selected directory.</summary>
    public static string ResolveWindowsCommandShellPath() =>
        ResolveWindowsCommandShellPath(Environment.GetEnvironmentVariable("PATH") ?? "");

    internal static string ResolveWindowsCommandShellPath(string searchPath)
    {
        foreach (var directory in searchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var absoluteDirectory = directory.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(absoluteDirectory)) continue;
            var candidate = Path.Combine(absoluteDirectory, "pwsh.exe");
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        throw new InvalidOperationException("PowerShell Core (pwsh.exe) was not found in an absolute PATH directory.");
    }

    public static string GetDefaultPtyShellPath() =>
        GetDefaultPtyShellPath(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());

    internal static string GetDefaultPtyShellPath(bool isWindows, bool isMacOS)
    {
        if (isWindows)
            return WindowsPtyShell;

        return isMacOS ? MacOSShell : LinuxShellPath;
    }

    public static string GetUnixCommandShellPath() =>
        GetUnixCommandShellPath(OperatingSystem.IsMacOS());

    internal static string GetUnixCommandShellPath(bool isMacOS) =>
        isMacOS ? MacOSShell : LinuxShellPath;
}
