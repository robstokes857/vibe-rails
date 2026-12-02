using VibeRails.Utils;
using Xunit;

namespace Tests.Utils;

/// <summary>
/// The sandbox "open shell" launch on Linux. The directory used to be interpolated into an
/// <c>Arguments</c> string with shell execution on (VIBE-194, scan finding L-24).
/// </summary>
public class LinuxTerminalCommandBuilderTests
{
    private const string HostileDirectory = "/home/rob/sandboxes/a\" --command=\"touch /tmp/pwned";

    [Fact]
    public void GnomeTerminalReceivesTheDirectoryAsOneArgvElement()
    {
        var startInfo = LinuxTerminalCommandBuilder.BuildOpenDirectoryStartInfo("gnome-terminal", HostileDirectory);

        AssertResolved("gnome-terminal", startInfo.FileName);
        Assert.False(startInfo.UseShellExecute);
        Assert.Empty(startInfo.Arguments);
        Assert.Equal(["--working-directory=" + HostileDirectory], startInfo.ArgumentList);
        Assert.Equal(HostileDirectory, startInfo.WorkingDirectory);
    }

    [Theory]
    [InlineData("konsole")]
    [InlineData("xfce4-terminal")]
    [InlineData("xterm")]
    public void OtherEmulatorsStartInTheDirectoryWithNoArguments(string terminal)
    {
        var startInfo = LinuxTerminalCommandBuilder.BuildOpenDirectoryStartInfo(terminal, HostileDirectory);

        AssertResolved(terminal, startInfo.FileName);
        Assert.False(startInfo.UseShellExecute);
        Assert.Empty(startInfo.Arguments);
        Assert.Empty(startInfo.ArgumentList);
        Assert.Equal(HostileDirectory, startInfo.WorkingDirectory);
    }

    [Theory]
    [InlineData("gnome-terminal", "--")]
    [InlineData("konsole", "-e")]
    [InlineData("xterm", "-e")]
    public void RunStartInfoPassesTheCommandAsArgv(string terminal, string separator)
    {
        var startInfo = LinuxTerminalCommandBuilder.BuildRunStartInfo(terminal, ["/usr/bin/bash", "-c", HostileDirectory]);

        AssertResolved(terminal, startInfo.FileName);
        Assert.False(startInfo.UseShellExecute);
        Assert.Empty(startInfo.Arguments);
        Assert.Equal([separator, "/usr/bin/bash", "-c", HostileDirectory], startInfo.ArgumentList);
    }

    /// <summary>
    /// Started by its absolute path from PATH (or a rooted path that does not exist), never by
    /// name: .NET on Unix looks in the current directory, the opened project, first (VIBE-319).
    /// </summary>
    private static void AssertResolved(string terminal, string fileName)
    {
        Assert.True(Path.IsPathFullyQualified(fileName), fileName);
        Assert.Equal(terminal, Path.GetFileNameWithoutExtension(fileName));
    }
}
