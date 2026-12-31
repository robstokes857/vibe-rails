using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Moq;
using VibeRails.Services;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services;

public sealed class DesktopOwnerTests
{
    [Fact]
    public void MissingOrSelfOwnershipCannotStartADetachedBackend()
    {
        Assert.Null(DesktopOwner.TryOpen(0));
        Assert.Null(DesktopOwner.TryOpen(int.MaxValue));
        Assert.Null(DesktopOwner.TryOpen(Environment.ProcessId));
    }

    [Fact]
    public async Task OrdinaryShutdownCancelsTheWatchWithoutAnotherStop()
    {
        using var process = Process.GetCurrentProcess();
        using var stopping = new CancellationTokenSource();
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(x => x.ApplicationStopping).Returns(stopping.Token);

        var watch = DesktopOwner.WatchAsync(process, lifetime.Object);
        Assert.False(watch.IsCompleted);
        await stopping.CancelAsync();
        await watch.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        lifetime.Verify(x => x.StopApplication(), Times.Never);
    }

    [Fact]
    public async Task LossOfTheDesktopProcessRequestsGracefulHostShutdown()
    {
        // A process waiting for stdin gives the test control of the exact exit point.
        var windows = OperatingSystem.IsWindows();
        var start = new ProcessStartInfo(windows
            ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : PathExecutable.Resolve("cat"))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        if (windows) start.ArgumentList.Add("/d");
        using var child = Process.Start(start)!;
        using var owner = Process.GetProcessById(child.Id);
        var lifetime = new Mock<IHostApplicationLifetime>();
        try
        {
            var watch = DesktopOwner.WatchAsync(owner, lifetime.Object);
            Assert.False(watch.IsCompleted);
            child.StandardInput.Close();
            await watch.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            lifetime.Verify(x => x.StopApplication(), Times.Once);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }
}
