using System.Diagnostics;
using VibeRails.Services.Terminal;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services.Terminal;

/// <summary>
/// The tracked launch wraps only the CLI. A PowerShell try block skips the rest of its body after a
/// failing statement, so a setup command inside it (an MCP registration for a CLI installed under
/// another name) used to stop the CLI from starting and marked the agent Stopped.
/// </summary>
public class AgentLaunchLifetimeTests
{
    private const string MissingSetup = "viberails-missing-setup-command-7f3a";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailingSetupCommandStillStartsTheTrackedCli(bool windows)
    {
        var shell = ShellFor(windows);
        var file = Path.GetTempFileName();
        try
        {
            var launch = windows ? "'cli ran'" : "echo 'cli ran'";
            var command = AgentLaunchLifetime.TrackLaunch([MissingSetup], launch, windows);
            var info = new ProcessStartInfo(shell)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            if (windows)
            {
                info.ArgumentList.Add("-NoProfile");
                info.ArgumentList.Add("-NonInteractive");
                info.ArgumentList.Add("-Command");
            }
            else info.ArgumentList.Add("-c");
            info.ArgumentList.Add(command);
            info.Environment[AgentLaunchLifetime.Variable] = windows ? file : ToPosixPath(file);
            info.Environment.Remove("BASH_ENV");

            using var child = Process.Start(info)!;
            var output = child.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var errors = child.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await child.WaitForExitAsync(TestContext.Current.CancellationToken);

            Assert.Contains("cli ran", await output);
            Assert.Contains(MissingSetup, await errors); // the setup really failed
            Assert.True(new FileInfo(file).Length >= 2, "The CLI exit was not recorded.");
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void SetupCommandsStayOutsideTheTrackedBlock()
    {
        var command = AgentLaunchLifetime.TrackLaunch(["setup one", "setup two"], "cli --flag", windows: true);

        Assert.StartsWith("setup one; setup two; try { cli --flag }", command);
        Assert.Equal(AgentLaunchLifetime.TrackCommand("cli", windows: false),
            AgentLaunchLifetime.TrackLaunch([], "cli", windows: false));
    }

    private static string ShellFor(bool windows)
    {
        if (windows)
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "PowerShell launches are Windows only.");
            return ShellDefaults.WindowsCommandShellPath;
        }
        var shell = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe")
            : ShellDefaults.GetUnixCommandShellPath();
        Assert.SkipUnless(File.Exists(shell), "Requires a POSIX shell.");
        return shell;
    }

    private static string ToPosixPath(string path) => OperatingSystem.IsWindows()
        ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
        : path;
}
