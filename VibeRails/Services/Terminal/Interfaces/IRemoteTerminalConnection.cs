namespace VibeRails.Services.Terminal;

/// <summary>
/// Contract for a remote WebSocket connection to the VibeRails server.
/// The CLI sends PTY output through this, and receives browser input back.
/// Designed as a seam for adding signing/command filtering later.
/// </summary>
public interface IRemoteTerminalConnection : IAsyncDisposable
{
    Task ConnectAsync(string sessionId, CancellationToken ct);
    Task SendOutputAsync(ReadOnlyMemory<byte> data);
    Task SendControlAsync(string message);
    Task SendCommandAsync(string command, string? payload = null);
    event Action<byte[]> OnInputReceived;
    event Action? OnReplayRequested;
    event Action? OnBrowserDisconnected;

    /// <summary>
    /// Raised after the connection drops and is automatically re-established.
    /// Handlers should treat the remote viewer as fresh (re-lock / re-snapshot)
    /// since browser state was lost during the gap.
    /// </summary>
    event Action? OnReconnected;
    event Action<int, int>? OnResizeRequested;
    event Action<string, string?>? OnCommandReceived;
    bool IsConnected { get; }

    /// <summary>
    /// VIBE-88: the viberails.ai key changed or was removed. Drops the open socket, which authenticated
    /// with the previous key, so the connection reconnects with the current one or stays off.
    /// </summary>
    void DropForAccountChange() { }
}
