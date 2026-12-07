using System.Diagnostics;
using System.Text;

namespace VibeRails.Services;

/// <summary>
/// Starts the dashboard for another folder the way the Start menu shortcut does: a separate
/// <c>vb --web</c> whose own startup opens the browser tab and signs it in. The process that
/// asked takes no part in that sign-in. It waits for the line saying the server is up and keeps
/// nothing else the new process prints (VB-0JWK0-467).
/// </summary>
public static class ProjectWindow
{
    /// <summary>
    /// What <c>vb --web</c> prints once it listens and has asked the browser for its tab.
    /// Program.cs writes it from this constant.
    /// </summary>
    public const string ReadyLinePrefix = "Vibe Rails server running on ";

    /// <summary>A cold start plus Git detection in a large repository.</summary>
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    public static ProcessStartInfo CreateStartInfo(string executable, string directory)
    {
        var info = new ProcessStartInfo
        {
            FileName = executable,
            // The folder is the launch directory of the new dashboard, as for a shortcut.
            WorkingDirectory = directory,
            UseShellExecute = false,
            // Pipes and no console: the new dashboard shares nothing with this one's console
            // window, so closing that window does not end it. Input is closed at once.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        info.ArgumentList.Add("--web");
        return info;
    }

    /// <summary>
    /// Starts the process and returns once it reports ready. It is left running: it stops by
    /// itself when its browser tab closes. A start that fails, exits or passes
    /// <paramref name="timeout"/> throws, and a process still running then is stopped.
    /// </summary>
    public static async Task StartAsync(ProcessStartInfo info, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Not disposed here: it has to outlive this request. Watching for its exit keeps it
        // referenced, and both pipes are read until then, so its console writes never block.
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };

        // This output carries the new dashboard's one-time sign-in link. Match the ready line;
        // never keep or log a line.
        process.OutputDataReceived += (_, line) =>
        {
            if (line.Data?.StartsWith(ReadyLinePrefix, StringComparison.Ordinal) == true)
                ready.TrySetResult();
        };
        process.ErrorDataReceived += (_, _) => { };
        process.Exited += (_, _) => ready.TrySetException(
            new InvalidOperationException("Vibe Rails stopped before it finished starting in that folder."));

        if (!process.Start())
            throw new InvalidOperationException("Vibe Rails could not be started in that folder.");

        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await ready.Task.WaitAsync(timeout, cancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw;
        }
    }
}
