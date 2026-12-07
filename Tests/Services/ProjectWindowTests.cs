using System.Diagnostics;
using VibeRails.Services;
using Xunit;

namespace Tests.Services;

/// <summary>
/// VB-0JWK0-467: a dashboard for another folder is a separate <c>vb --web</c> that opens its own
/// browser tab and signs itself in. The process that starts it waits for the ready line and
/// takes nothing else from it. A shell stands in for <c>vb</c> here: no test starts a dashboard.
/// </summary>
public sealed class ProjectWindowTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"viberails-window-{Guid.NewGuid():N}");

    public ProjectWindowTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { /* a stand-in may still hold it */ }
    }

    [Fact]
    public void TheNewDashboardIsAPlainWebLaunchInThatFolderWithNoShellAndNoConsole()
    {
        var info = ProjectWindow.CreateStartInfo(@"C:\apps\vb.exe", _directory);

        Assert.Equal(@"C:\apps\vb.exe", info.FileName);
        Assert.Equal(new[] { "--web" }, info.ArgumentList.ToArray());
        Assert.Equal(string.Empty, info.Arguments);
        Assert.Equal(_directory, info.WorkingDirectory);
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.True(info.RedirectStandardInput && info.RedirectStandardOutput && info.RedirectStandardError);
    }

    [Fact]
    public async Task ReturnsOnceTheReadyLineIsPrinted()
    {
        var started = Stopwatch.StartNew();

        await ProjectWindow.StartAsync(
            StandIn($"echo {ProjectWindow.ReadyLinePrefix}http://localhost:1", lingerSeconds: 3),
            TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken);

        // It returned on the line, not when the stand-in finished or the wait ran out.
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(25), started.Elapsed.ToString());
    }

    [Fact]
    public async Task AProcessThatExitsBeforeItIsReadyIsAFailure()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ProjectWindow.StartAsync(
            StandIn("echo not the line", lingerSeconds: 0),
            TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken));

        Assert.Contains("stopped before it finished starting", error.Message);
    }

    [Fact]
    public async Task AProcessThatNeverReportsReadyTimesOut()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => ProjectWindow.StartAsync(
            StandIn("echo still starting", lingerSeconds: 20),
            TimeSpan.FromMilliseconds(750),
            TestContext.Current.CancellationToken));
    }

    /// <summary>A shell that runs one command, then stays alive for a while as a dashboard would.</summary>
    private ProcessStartInfo StandIn(string command, int lingerSeconds)
    {
        var windows = OperatingSystem.IsWindows();
        // Absolute system paths: a bare name would be looked up in the current directory first.
        var info = ProjectWindow.CreateStartInfo(
            windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh", _directory);
        info.ArgumentList.Clear();
        if (windows)
        {
            // ping waits a second between echoes: n echoes keep it alive for about n - 1 seconds.
            var linger = lingerSeconds > 0 ? $"& %SystemRoot%\\System32\\ping.exe -n {lingerSeconds + 1} 127.0.0.1 >nul" : string.Empty;
            foreach (var argument in new[] { "/d", "/c", $"{command}{linger}" }) info.ArgumentList.Add(argument);
        }
        else
        {
            foreach (var argument in new[] { "-c", $"{command}; sleep {lingerSeconds}" }) info.ArgumentList.Add(argument);
        }

        return info;
    }
}
