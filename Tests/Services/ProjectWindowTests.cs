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
    private static readonly string Ready = $"{ProjectWindow.ReadyLinePrefix}http://localhost:1";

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

        await ProjectWindow.StartAsync(StandIn(lingerSeconds: 3, Ready), TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        // It returned on the line, not when the stand-in finished or the wait ran out.
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(25), started.Elapsed.ToString());
    }

    [Fact]
    public async Task AProcessThatExitsBeforeItIsReadyIsAFailure()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ProjectWindow.StartAsync(
            StandIn(lingerSeconds: 0, "not the line"), TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        Assert.Contains("stopped before it finished starting", error.Message);
    }

    [Fact]
    public async Task AProcessThatNeverReportsReadyTimesOutAndIsStopped()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => ProjectWindow.StartAsync(
            StandIn(lingerSeconds: 20, "still starting"), TimeSpan.FromMilliseconds(750), TestContext.Current.CancellationToken));

        await AssertStandInStoppedAsync();
    }

    // Code review of d3ef570e, finding 2: `vb --web` prints the ready line even when it could not
    // open a browser. Such a dashboard has no tab and nobody can reach it, so it is a failed start:
    // the one that asked keeps its own window, and the unreachable one is stopped.
    [Fact]
    public async Task ADashboardThatOpenedNoBrowserTabIsAFailureEvenThoughItIsReady()
    {
        var error = await Assert.ThrowsAsync<BrowserNotOpenedException>(() => ProjectWindow.StartAsync(
            StandIn(lingerSeconds: 20, ProjectWindow.BrowserNotOpenedLine, Ready),
            TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken));

        // What is reported names no address: the sign-in link never leaves the new process.
        Assert.DoesNotContain("http", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http", ProjectWindow.BrowserNotOpenedLine, StringComparison.OrdinalIgnoreCase);
        await AssertStandInStoppedAsync();
    }

    /// <summary>A shell that prints the lines, then stays alive for a while as a dashboard would.</summary>
    private ProcessStartInfo StandIn(int lingerSeconds, params string[] lines)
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
            var script = string.Join("& ", lines.Select(line => $"echo {line}")) + linger;
            foreach (var argument in new[] { "/d", "/c", script }) info.ArgumentList.Add(argument);
        }
        else
        {
            var script = string.Join("; ", lines.Select(line => $"echo '{line}'")) + $"; sleep {lingerSeconds}";
            foreach (var argument in new[] { "-c", script }) info.ArgumentList.Add(argument);
        }

        return info;
    }

    /// <summary>
    /// Windows will not delete a folder that is a running process's current directory, so the
    /// stand-in's folder going away shows the stand-in and its child are gone. Elsewhere the
    /// folder can always be deleted, which proves nothing, so the check is skipped.
    /// </summary>
    private async Task AssertStandInStoppedAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        for (var attempt = 0; attempt < 40 && Directory.Exists(_directory); attempt++)
        {
            try { Directory.Delete(_directory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
        }

        Assert.False(Directory.Exists(_directory), "the stand-in is still running in its folder");
    }
}
