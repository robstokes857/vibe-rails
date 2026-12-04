namespace VibeRails.Services.Terminal;

public interface ITerminalStateService
{
    /// <param name="makeRemote">
    /// The runner shares this session through the relay. Only then is it registered there, and
    /// only while remote access is fully configured (VIBE-316).
    /// </param>
    /// <param name="consoleHost">
    /// The console host the terminal is about to be started on, as the relay registration names
    /// it: "bundled" or null. Known before the PTY exists, so the first registration carries it.
    /// </param>
    Task<string> CreateSessionAsync(
        string cli,
        string workDir,
        string? envName,
        bool makeRemote = false,
        CancellationToken ct = default,
        string? initialUserInput = null,
        string? jobRunId = null,
        int initialCols = Terminal.DefaultCols,
        int initialRows = Terminal.DefaultRows,
        string? consoleHost = null,
        VibeRails.DB.SessionStart? start = null);
    void PublishSessionStart(string sessionId, string cli, string workDir, string? envName, IReadOnlyList<string> setupCommands, string launchCommand);
    void LogOutput(string sessionId, ReadOnlyMemory<byte> data, TerminalIoSource source = TerminalIoSource.Pty);
    void RecordInput(string sessionId, string input, TerminalIoSource source = TerminalIoSource.Unknown);
    void RecordResize(string sessionId, int cols, int rows, TerminalIoSource source);
    void RecordRemoteCommand(string sessionId, string command, string? payload, TerminalIoSource source = TerminalIoSource.RemoteWebUi);
    void TrackRemoteConnection(string sessionId, IRemoteTerminalConnection connection);
    /// <summary>
    /// Registers a session with the relay again after the relay lost it (a 404 on reconnect).
    /// False, without contacting the relay, for a session that was never registered remotely
    /// (Job sessions included) or once remote access is no longer fully configured.
    /// </summary>
    Task<bool> ReregisterRemoteSessionAsync(string sessionId, CancellationToken ct = default);
    Task<bool> SendRemoteCommandAsync(string sessionId, string command, string? payload = null, CancellationToken ct = default);
    Task RequestRemoteViewerDisconnectAsync(string sessionId, string reason);
    Task CompleteSessionAsync(string sessionId, int exitCode);
    /// <summary>Set the recording-only footer after the PTY has closed and drained.</summary>
    void RecordAgentSessionEnd(string sessionId, string reason = DTOs.AgentSessionClosedPayload.Reason);
}
