using System.Net.WebSockets;
using VibeRails.DTOs;
using VibeRails.Services.Environments;

namespace VibeRails.Services.Terminal;

public interface ITerminalSessionService
{
    bool HasActiveSession { get; }
    /// <summary>Whether lifecycle work and environment post-exit steps have finished.</summary>
    bool CanReclaim => false;
    /// <summary>
    /// This process's own session in the replacement of a dashboard by another one
    /// (VB-0JWK0-467; the tabs answer through <see cref="ITerminalTabHostService.TryBeginReplacementAsync"/>).
    /// True when no session runs here, none is starting or stopping, and no post-exit step is
    /// pending. From then on a start is refused until <see cref="CancelReplacement"/>, so nothing
    /// can begin that the stop of this process would end. False changes nothing.
    /// </summary>
    bool TryBeginReplacement() => false;
    /// <summary>Lets a session start here again after an admitted replacement fell through.</summary>
    void CancelReplacement() { }
    string? ActiveSessionId { get; }
    string? ActiveCli { get; }
    /// <summary>
    /// "bundled" while the active session's PTY runs under the bundled Windows console host, else
    /// null. The viewer uses it to leave device queries to the server (VIBE-354).
    /// </summary>
    string? ActiveConsoleHost => null;
    /// <summary>The update the CLI of the specified live session announced on its own screen, once seen.</summary>
    CliUpdateNotice? GetCliUpdate(string? sessionId) => null;
    string? ActiveWorkingDirectory { get; }
    bool IsExternallyOwned { get; }
    /// <param name="resolveInitialPrompt">
    /// Produces the Initial Message and working directory, invoked only once this call owns the single-session slot.
    /// A delegate rather than a string because resolving one has side effects — {{step:&lt;id&gt;}}
    /// runs a shell command — and two concurrent start requests must not both run them when only
    /// one of them can go on to own a terminal. Null when there is no Initial Message.
    /// </param>
    Task<bool> StartSessionAsync(LLM llm, string workingDirectory, string? environmentName = null, string[]? extraArgs = null, string? title = null, bool keepLocal = false, Func<Task<ResolvedPrompt>>? resolveInitialPrompt = null, SessionHandoff? handoff = null, bool authorizeBoardTools = false, string? contextBoardId = null, bool contextIncluded = false, VibeRails.DB.SessionStart? start = null, bool closeWhenIdle = false);
    Task<bool> StartLaunchSessionAsync(VibeRails.Services.Launches.LaunchExecution launch,
        Func<Task<ResolvedPrompt>> resolvePrompt) => throw new NotSupportedException();
    Task HandleWebSocketAsync(WebSocket webSocket, CancellationToken cancellationToken, int? cols = null, int? rows = null);
    Task<TerminalInputResponse> SendInputAsync(TerminalInputRequest request, CancellationToken cancellationToken = default);
    Task StopSessionAsync();
    /// <summary>End only the expected current agent PTY as an intentional completion, including native Workers.</summary>
    Task<bool> CompleteAgentSessionAsync(string expectedSessionId);
    void RegisterExternalTerminal(Terminal terminal, string sessionId, string workingDirectory);
    Task UnregisterTerminalAsync();
    Task DisconnectLocalViewerAsync(string reason);
    Task<bool> SendRemoteCommandAsync(string command, string? payload = null, CancellationToken cancellationToken = default);
    Task<TerminalSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken = default);
    Task<TerminalImageCaptureResult> CaptureImageSnapshotAsync(CancellationToken cancellationToken = default);
}
