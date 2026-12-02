using System.ComponentModel;
using System.Diagnostics;

namespace VibeRails.Utils;

/// <summary>
/// Starts a Linux terminal emulator, in a directory or running a command. The directory and the
/// command travel as argv elements (or as the child's working directory), never inside a command
/// string, and nothing goes through shell execution. Every emulator is started by its absolute
/// path from PATH: .NET on Unix looks in the current directory (the opened project) first, so a
/// bare name could start a file committed to the repository (VIBE-319).
/// </summary>
internal static class LinuxTerminalCommandBuilder
{
    /// <summary>Emulators tried in order until one starts.</summary>
    public static readonly IReadOnlyList<string> Terminals =
        ["gnome-terminal", "konsole", "xfce4-terminal", "xterm"];

    /// <summary>The message for a caller that found none of <see cref="Terminals"/>.</summary>
    public const string NoTerminalMessage =
        "No supported terminal emulator found (tried gnome-terminal, konsole, xfce4-terminal, xterm)";

    public static ProcessStartInfo BuildOpenDirectoryStartInfo(string terminal, string directory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = PathExecutable.Resolve(terminal),
            WorkingDirectory = directory,
            UseShellExecute = false,
        };

        // gnome-terminal hands the window to its server process, which ignores the launcher's
        // working directory, so it needs the explicit flag. The others start in the child cwd.
        if (terminal == "gnome-terminal")
        {
            startInfo.ArgumentList.Add($"--working-directory={directory}");
        }

        return startInfo;
    }

    /// <summary>
    /// Starts <paramref name="terminal"/> running <paramref name="command"/> (a program and its
    /// arguments): gnome-terminal takes it after <c>--</c>, the others after <c>-e</c>.
    /// </summary>
    public static ProcessStartInfo BuildRunStartInfo(string terminal, IReadOnlyList<string> command)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = PathExecutable.Resolve(terminal),
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(terminal == "gnome-terminal" ? "--" : "-e");
        foreach (var argument in command)
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    /// <summary>
    /// Runs <paramref name="command"/> in the first of <see cref="Terminals"/> that starts and
    /// returns its name, or null when none is installed. Several of them fork and exit at once, so
    /// a started launcher says nothing about the command itself.
    /// </summary>
    public static string? StartFirstAvailable(IReadOnlyList<string> command)
    {
        foreach (var terminal in Terminals)
        {
            try
            {
                using var launcher = Process.Start(BuildRunStartInfo(terminal, command));
                return terminal;
            }
            catch (Win32Exception)
            {
                // Not installed (an unresolved name points at a file that does not exist).
            }
        }
        return null;
    }
}
