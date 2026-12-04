using Serilog;
using VibeRails.DTOs;
using VibeRails.Services.Setup;
using Screen = TerminalEmulator.Terminal;

namespace VibeRails.Services.Terminal;

/// <summary>
/// Watches a session's backend emulator for the CLI's own update notice and reports the first
/// one. It reads the screen the emulator already keeps; no PTY byte is read, changed or added.
/// It stops at the first notice, at the end of <see cref="StartupWindow"/>, or on any failure.
/// </summary>
internal sealed class CliUpdateObserver
{
    /// <summary>
    /// How long after the session starts a notice is looked for. A CLI announces an update when
    /// it starts; one it first shows later is found the next time that CLI is launched. Startup
    /// is not fast everywhere: on Windows and Linux the shell loads its profile and runs the MCP
    /// registration before the CLI draws anything.
    /// </summary>
    internal static readonly TimeSpan StartupWindow = TimeSpan.FromMinutes(2);

    /// <summary>The app event that carries a <see cref="CliUpdateNotice"/> to the browser.</summary>
    internal const string AvailableEvent = "cli_update_available";

    private readonly Screen _screen;
    private readonly string _sessionId;
    private readonly CliUpdateRecognizer _recognizer;
    private readonly SetupPlatform _platform;
    private readonly Action<CliUpdateNotice> _onUpdate;
    private readonly TimeProvider _clock;
    private readonly long _started;
    private readonly DateTimeOffset _startedUtc;

    /// <summary>Subscribes to <paramref name="screen"/>. Create it under the emulator's lock.</summary>
    internal CliUpdateObserver(Screen screen, string sessionId, CliUpdateRecognizer recognizer, SetupPlatform platform,
        Action<CliUpdateNotice> onUpdate, TimeProvider? clock = null)
    {
        _screen = screen;
        _sessionId = sessionId;
        _recognizer = recognizer;
        _platform = platform;
        _onUpdate = onUpdate;
        _clock = clock ?? TimeProvider.System;
        _started = _clock.GetTimestamp();
        _startedUtc = _clock.GetUtcNow();
        _screen.OnRender += OnRender;
    }

    private void OnRender(int[] changedRows)
    {
        // This runs inside the emulator's write. An exception here would leave the rest of the
        // PTY chunk unparsed and, on the bundled console host, its device queries unanswered,
        // so a failure costs the notice and never the terminal.
        try
        {
            if (_clock.GetElapsedTime(_started) >= StartupWindow)
            {
                _screen.OnRender -= OnRender;
                return;
            }

            if (_recognizer.Find(_screen, _platform, changedRows) is not { } match) return;
            _screen.OnRender -= OnRender;
            _onUpdate(new CliUpdateNotice(_sessionId, match.Tool.Id, match.Tool.Name,
                match.Method.Id, match.Method.Label, match.Method.Command, _startedUtc,
                match.CurrentVersion, match.LatestVersion));
        }
        catch (Exception ex)
        {
            _screen.OnRender -= OnRender;
            Log.Warning(ex, "[Terminal] Stopped watching session {SessionId} for a {Tool} update notice",
                _sessionId, _recognizer.ToolId);
        }
    }
}
