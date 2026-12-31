using System.ComponentModel;
using System.Diagnostics;
using VibeRails.Utils;

namespace VibeRails.Services;

/// <summary>
/// A desktop window owns a full root backend. Losing the application must take the same
/// graceful shutdown path as closing the window, including terminal and recording cleanup.
/// </summary>
internal static class DesktopOwner
{
    internal static Process? TryOpen(int pid)
    {
        if (pid <= 0 || pid == Environment.ProcessId) return null;

        Process? owner = null;
        try
        {
            using var backend = Process.GetCurrentProcess();
            owner = Process.GetProcessById(pid);
            // A newer process has already recycled the PID. Keep the original process for
            // the rest of the watch, instead of repeatedly looking up the numeric PID.
            if (!owner.HasExited && owner.StartTime.ToUniversalTime() <= backend.StartTime.ToUniversalTime())
                return owner;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // The desktop process exited during startup or is inaccessible.
        }
        owner?.Dispose();
        return null;
    }

    internal static async Task WatchAsync(Process owner, IHostApplicationLifetime lifetime)
    {
        var stopping = lifetime.ApplicationStopping;
        try
        {
            await owner.WaitForExitAsync(stopping);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[Lifecycle] Lost desktop owner {OwnerPid}", owner.Id);
        }

        if (stopping.IsCancellationRequested) return;
        ShutdownDiagnostics.RecordStopRequest("DesktopOwner", $"ownerPid={owner.Id}");
        lifetime.StopApplication();
    }
}
