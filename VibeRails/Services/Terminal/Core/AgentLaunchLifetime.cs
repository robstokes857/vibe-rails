using Microsoft.Win32.SafeHandles;
using VibeRails.Utils;

namespace VibeRails.Services.Terminal;

/// <summary>
/// The terminal owns this empty file beside state.db. Its length can only increase. First stdio
/// writes at offset zero, CLI exit extends it to at least two bytes. Neither signal has to wait
/// for a SQLite writer or read the screen. A file alone is never evidence of a live terminal.
/// </summary>
internal sealed class AgentLaunchLifetime(Guid id) : IDisposable
{
    internal enum Phase { BeforeStdio, NeedsStdio, Exited }

    internal const string Variable = "VIBERAILS_AGENT_LIFETIME";
    private const FileShare Sharing = FileShare.ReadWrite | FileShare.Delete;
    private readonly SafeFileHandle handle = File.OpenHandle(FileName(id), FileMode.CreateNew,
        FileAccess.ReadWrite, Sharing, FileOptions.DeleteOnClose);

    private static string FileName(Guid id) =>
        Path.Combine(Path.GetDirectoryName(PathConstants.GetStateFilePath())!, $"agent-{id:N}.live");

    internal void PrepareShell(IDictionary<string, string> environment) => environment[Variable] = FileName(id);

    internal static void MarkConnected(Guid id)
    {
        using var file = File.OpenHandle(FileName(id), FileMode.Open, FileAccess.Write, Sharing);
        RandomAccess.Write(file, [1], 0);
    }

    internal static Phase Read(Guid id)
    {
        var file = new FileInfo(FileName(id));
        // An older terminal has no file. Only an actual stdio connection proves it is still running.
        if (!file.Exists) return Phase.NeedsStdio;
        return file.Length switch
        {
            0 => Phase.BeforeStdio,
            1 => Phase.NeedsStdio,
            _ => Phase.Exited
        };
    }

    // The shell receives only fixed code around the already prepared command. The path stays
    // in the launch environment and never enters the typed command, argv or a recording.
    private const string PowerShellExit =
        "try { $f = [IO.File]::Open($env:VIBERAILS_AGENT_LIFETIME,'Open','Write','ReadWrite,Delete'); "
        + "try { if ($f.Length -lt 2) { $f.SetLength(2) } } finally { $f.Dispose() } } catch {}";

    internal const string PosixExit =
        """if [ -f "$VIBERAILS_AGENT_LIFETIME" ]; then printf xx >> "$VIBERAILS_AGENT_LIFETIME"; fi""";

    internal static string TrackCommand(string command, bool windows) => windows
        ? "try { " + command + " } finally { & { " + PowerShellExit + " } }"
        : "( trap '" + PosixExit + "' EXIT; " + command + " )";

    /// <summary>
    /// Wraps only the CLI. The setup commands run before the tracked part: inside a PowerShell
    /// try block a failing statement (a setup CLI that is not installed) skips the rest of the
    /// block, and a setup failure must never stop the CLI (<see cref="ShellCommandBuilder"/>).
    /// </summary>
    internal static string TrackLaunch(IReadOnlyList<string> setupCommands, string launchCommand, bool windows)
    {
        var builder = new ShellCommandBuilder().SetLaunchCommand(TrackCommand(launchCommand, windows));
        foreach (var setupCommand in setupCommands) builder.AddSetup(setupCommand);
        return builder.Build();
    }

    public void Dispose() => handle.Dispose();
}
