using Serilog;
using VibeRails.Services.Setup;
using Screen = TerminalEmulator.Terminal;

namespace VibeRails.Services.Terminal;

/// <summary>An update notice found on screen: the catalog operation it names and any versions it shows.</summary>
internal readonly record struct CliUpdateMatch(SetupTool Tool, SetupInstallMethod Method,
    string? CurrentVersion = null, string? LatestVersion = null);

/// <summary>
/// How one CLI announces its own update on screen. <see cref="CliUpdateObserver"/> does the
/// watching; a recognizer only says what the notice looks like. To cover another CLI, add a
/// recognizer, list it in <see cref="For"/> and give its commands an update route in
/// <see cref="SetupToolCatalog"/>: the notice, the status field, the event and the popup are
/// shared.
/// </summary>
internal abstract class CliUpdateRecognizer
{
    /// <summary>The recognizer for a CLI, or null when VibeRails does not read that CLI's notice.</summary>
    public static CliUpdateRecognizer? For(LLM llm) => llm switch
    {
        LLM.Codex => CodexUpdateBanner.Instance,
        LLM.Claude => ClaudeUpdateNotice.Instance,
        _ => null
    };

    /// <summary>
    /// The recognizer to watch a new session with, or null when there is nothing to watch for:
    /// VibeRails does not read that CLI's notice, or no copy of the CLI on this machine can
    /// announce an update it offers (<see cref="SetupToolCatalog.MayAnnounceUpdate"/>), as with
    /// a build that updates itself. <paramref name="findInstalls"/> defaults to this machine.
    /// </summary>
    public static CliUpdateRecognizer? ForNewSession(LLM llm, SetupPlatform platform,
        Func<SetupTool, IReadOnlyCollection<string>>? findInstalls = null)
    {
        if (For(llm) is not { } recognizer) return null;
        try
        {
            findInstalls ??= tool => SetupToolProbe.FindInstalls(tool, SetupProbeEnvironment.ForCurrentMachine());
            return SetupToolCatalog.MayAnnounceUpdate(platform, recognizer.ToolId, findInstalls) ? recognizer : null;
        }
        catch (Exception ex)
        {
            // Looking only saves a short watch. A PATH or link that cannot be read leaves the
            // answer unknown, so the session is watched; it never costs the session itself.
            Log.Warning(ex, "[Terminal] Could not tell how {Tool} is installed; watching for its update notice", recognizer.ToolId);
            return recognizer;
        }
    }

    /// <summary>The Setup catalog tool whose update routes the notice may name.</summary>
    public abstract string ToolId { get; }

    /// <summary>
    /// Looks for the notice on the rows the last write changed (<paramref name="changedRows"/>,
    /// ascending). A match needs the whole notice and a command with an update route on
    /// <paramref name="platform"/>. Called inside the emulator's write, on the PTY read loop:
    /// read the rows involved and nothing else.
    /// </summary>
    public abstract CliUpdateMatch? Find(Screen screen, SetupPlatform platform, ReadOnlySpan<int> changedRows);
}
