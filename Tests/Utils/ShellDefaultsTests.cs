using VibeRails.Utils;
using Xunit;

namespace Tests.Utils;

public class ShellDefaultsTests
{
    [Fact]
    public void WindowsShellResolutionSkipsRelativeSearchEntriesAndReturnsAnAbsoluteExecutable()
    {
        var directory = Path.Combine(Path.GetTempPath(), "viberails-shell-path-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var executable = Path.Combine(directory, "pwsh.exe");
            File.WriteAllText(executable, "test fixture, never executed");
            Assert.Equal(executable, ShellDefaults.ResolveWindowsCommandShellPath(
                string.Join(Path.PathSeparator, ".", "relative", $"\"{directory}\"")));
            Assert.Throws<InvalidOperationException>(() => ShellDefaults.ResolveWindowsCommandShellPath(
                string.Join(Path.PathSeparator, ".", "relative", "")));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void GetDefaultPtyShellPath_MacOS_UsesZsh()
    {
        Assert.Equal("/bin/zsh", ShellDefaults.GetDefaultPtyShellPath(isWindows: false, isMacOS: true));
    }

    [Fact]
    public void GetDefaultPtyShellPath_Linux_UsesBashByAbsolutePath()
    {
        AssertResolvedBash(ShellDefaults.GetDefaultPtyShellPath(isWindows: false, isMacOS: false));
    }

    [Fact]
    public void GetDefaultPtyShellPath_Windows_UsesPwshExe()
    {
        Assert.Equal("pwsh.exe", ShellDefaults.GetDefaultPtyShellPath(isWindows: true, isMacOS: false));
    }

    [Fact]
    public void GetUnixCommandShellPath_MacOS_UsesZsh()
    {
        Assert.Equal("/bin/zsh", ShellDefaults.GetUnixCommandShellPath(isMacOS: true));
    }

    [Fact]
    public void GetUnixCommandShellPath_Linux_UsesBashByAbsolutePath()
    {
        AssertResolvedBash(ShellDefaults.GetUnixCommandShellPath(isMacOS: false));
    }

    [Fact]
    public void ProcessShellsAreStartedByAbsolutePath()
    {
        // A bare name is looked up in the current directory (the opened project) first (VIBE-319).
        AssertResolvedBash(ShellDefaults.LinuxShellPath);
        Assert.True(Path.IsPathFullyQualified(ShellDefaults.WindowsCommandShellPath), ShellDefaults.WindowsCommandShellPath);
        Assert.Equal("pwsh", Path.GetFileNameWithoutExtension(ShellDefaults.WindowsCommandShellPath));
    }

    /// <summary>
    /// PATH's bash, or a rooted path that does not exist when there is none. Never the bare name.
    /// On a Windows test host this finds Git's or WSL's bash.exe, which is fine for the check.
    /// </summary>
    private static void AssertResolvedBash(string shell)
    {
        Assert.True(Path.IsPathFullyQualified(shell), shell);
        Assert.Equal("bash", Path.GetFileNameWithoutExtension(shell));
    }
}
