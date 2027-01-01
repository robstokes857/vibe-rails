using System.Net.WebSockets;
using Serilog;
using VibeRails.DTOs;
using VibeRails.Services.Environments;
using VibeRails.Services.Terminal.Consumers;
using VibeRails.Utils;


namespace VibeRails.Services.Terminal;

public sealed record TerminalSnapshot(
    string SessionId,
    DateTimeOffset CapturedUtc,
    int Cols,
    int Rows,
    string[] ScreenText,
    TerminalXtermUiBytes? XtermUiBytes = null,
    string? XtermPngString = null);

public sealed record TerminalImageCaptureResult(
    bool Success,
    byte[]? PngBytes,
    string Message);

public class TerminalSessionService : ITerminalSessionService
{
    private readonly TerminalRunner _runner;
    private readonly ITerminalStateService _stateService;
    private readonly ILocalClientTracker _localClientTracker;
    private readonly DesktopClose? _desktopClose;

    private static readonly Lock s_lock = new();
    private static readonly SemaphoreSlim s_lifecycleGate = new(1, 1);
    private static Terminal? s_terminal;
    private static string? s_sessionId;
    private static string? s_cli;
    private static string? s_workingDirectory;
    private static WebSocket? s_activeWebSocket;
    private static string? s_sessionOwnerId;
    private static bool s_externallyOwned;
    private static TerminalSnapshot? s_completedSnapshot;
    /// <summary>Under <see cref="s_lock"/>: another dashboard is replacing this process (TryBeginReplacement).</summary>
    private static bool s_replacementAdmitted;

    public bool HasActiveSession
    {
        get
        {
            lock (s_lock)
                return s_terminal != null;
        }
    }

    /// <summary>
    /// True only between lifecycle operations, with no live terminal or pending post-exit work.
    /// The parent must still serialize this observation with its session starts before removal.
    /// </summary>
    public bool CanReclaim
    {
        get
        {
            if (!s_lifecycleGate.Wait(0)) return false;
            try
            {
                lock (s_lock) return s_terminal is null && !TerminalRunner.HasPendingPostSteps;
            }
            finally { s_lifecycleGate.Release(); }
        }
    }

    /// <inheritdoc />
    public bool TryBeginReplacement()
    {
        // A start holds this gate from before it takes the slot until its PTY is published, and
        // a stop holds it until the session is gone: a busy gate is work in progress.
        if (!s_lifecycleGate.Wait(0)) return false;
        try
        {
            lock (s_lock)
            {
                if (s_replacementAdmitted || s_terminal is not null || TerminalRunner.HasPendingPostSteps)
                    return false;
                // Set under the gate a start needs: the next start sees it and refuses itself.
                s_replacementAdmitted = true;
                return true;
            }
        }
        finally { s_lifecycleGate.Release(); }
    }

    /// <inheritdoc />
    public void CancelReplacement()
    {
        lock (s_lock) s_replacementAdmitted = false;
    }

    public string? ActiveSessionId
    {
        get
        {
            lock (s_lock)
                return s_sessionId;
        }
    }

    // CLI of the active session ("Claude", "Codex", ...). Null for externally
    // owned sessions. The web client uses this to apply per-CLI rendering
    // behavior (Codex-only cursor suppression) after a reconnect, when the
    // launch request that carried the CLI is no longer in hand.
    public string? ActiveCli
    {
        get
        {
            lock (s_lock)
                return s_cli;
        }
    }

    public string? ActiveWorkingDirectory
    {
        get
        {
            lock (s_lock)
                return s_workingDirectory;
        }
    }

    // Read from the live terminal rather than remembered at start: an externally owned (native)
    // session must also tell viewers when the server owns query replies.
    public string? ActiveConsoleHost
    {
        get
        {
            lock (s_lock)
                return ConsoleHostWireName(s_terminal);
        }
    }

    public CliUpdateNotice? GetCliUpdate(string? sessionId)
    {
        lock (s_lock)
            return s_sessionId == sessionId && s_terminal is { HasExited: false } terminal ? terminal.CliUpdate : null;
    }

    /// <summary>The wire value of a terminal's console host; only the bundled host has one.</summary>
    internal static string? ConsoleHostWireName(Terminal? terminal) =>
        terminal?.ConsoleHost == Pty.Net.PtyConsoleHost.Bundled ? BundledConsoleHostWireName : null;

    internal const string BundledConsoleHostWireName = "bundled";

    public bool IsExternallyOwned { get { lock (s_lock) return s_externallyOwned; } }

    public TerminalSessionService(
        ITerminalStateService stateService,
        TerminalRunner runner,
        ILocalClientTracker localClientTracker,
        DesktopClose? desktopClose = null)
    {
        _stateService = stateService;
        _runner = runner;
        _localClientTracker = localClientTracker;
        _desktopClose = desktopClose;
    }

    public async Task<bool> StartSessionAsync(LLM llm, string workingDirectory, string? environmentName = null, string[]? extraArgs = null, string? title = null, bool keepLocal = false, Func<Task<ResolvedPrompt>>? resolveInitialPrompt = null, SessionHandoff? handoff = null, bool authorizeBoardTools = false, string? contextBoardId = null, bool contextIncluded = false, VibeRails.DB.SessionStart? start = null, bool closeWhenIdle = false)
        => await StartCoreAsync(llm, workingDirectory, environmentName, extraArgs, title, keepLocal, resolveInitialPrompt,
            handoff, authorizeBoardTools, contextBoardId, contextIncluded, start: start, closeWhenIdle: closeWhenIdle);

    public Task<bool> StartLaunchSessionAsync(VibeRails.Services.Launches.LaunchExecution launch, Func<Task<ResolvedPrompt>> resolvePrompt)
    {
        var snapshot = launch.Run.Snapshot;
        var preset = snapshot.Preset!;
        // A Board launch names its tab after the card; other launches after the preset. A snapshot
        // queued by an enqueue-only host (git hooks never open board.db) leaves ContextIncluded off,
        // so the nudge and App/Board context are added here, for the run's own project (VIBE-296).
        return StartCoreAsync(preset.Cli, snapshot.Context.WorkingDirectory, null,
            VibeRails.Services.Launches.LaunchOptionBuilder.Build(preset), snapshot.Context.SessionTitle ?? preset.Name, false, resolvePrompt, null,
            snapshot.Context.AuthorizeBoardTools, snapshot.Context.BoardId, snapshot.Context.ContextIncluded, launch,
            contextProjectPath: snapshot.Context.Root);
    }

    private async Task<bool> StartCoreAsync(LLM llm, string workingDirectory, string? environmentName, string[]? extraArgs,
        string? title, bool keepLocal, Func<Task<ResolvedPrompt>>? resolveInitialPrompt, SessionHandoff? handoff,
        bool authorizeBoardTools, string? contextBoardId, bool contextIncluded,
        VibeRails.Services.Launches.LaunchExecution? launch = null, string? contextProjectPath = null,
        VibeRails.DB.SessionStart? start = null, bool closeWhenIdle = false)
    {
        await s_lifecycleGate.WaitAsync();

        try
        {
            lock (s_lock)
            {
                // Another dashboard is replacing this process, which is about to stop (VB-0JWK0-467).
                if (s_terminal != null || s_replacementAdmitted || _desktopClose?.IsClosing == true)
                    return false;
                s_completedSnapshot = null;
            }

            // Resolve once after owning the slot; rejected starts have no prompt side effects.
            var resolved = resolveInitialPrompt is null ? null : await resolveInitialPrompt();
            var initialPrompt = resolved?.Prompt;
            // A worktree requested by the starting prompt inherits the originating repository's context.
            if (!contextIncluded && contextProjectPath is null && resolved is not null &&
                !ProjectPathComparer.Matches(resolved.WorkingDirectory, workingDirectory))
                contextProjectPath = await ContextLevels.FindLaunchRepositoryAsync(workingDirectory, CancellationToken.None);
            workingDirectory = resolved?.WorkingDirectory ?? workingDirectory;

            var (terminal, sessionId, _) = await _runner.CreateSessionAsync(
                llm,
                workingDirectory,
                environmentName,
                extraArgs,
                CancellationToken.None,
                title,
                keepLocal,
                initialPrompt,
                handoff: handoff,
                authorizeBoardTools: authorizeBoardTools,
                contextBoardId: contextBoardId,
                contextProjectPath: contextProjectPath,
                contextIncluded: contextIncluded,
                launch: launch,
                start: start,
                closeWhenIdle: closeWhenIdle,
                onRemoteTakeoverAuthorized: trigger =>
                {
                    Log.Information(
                        "[Terminal] Remote viewer authorized via {Trigger} - disconnecting local viewer",
                        trigger);
                    return DisconnectLocalViewerAsync("Session taken over by remote viewer");
                });

            terminal.Exited += (_, exitCode) => ScheduleExitCleanup(terminal, sessionId, exitCode);

            // Start the read loop (DB logging consumer is already wired by CreateSessionAsync)
            terminal.StartReadLoop();

            lock (s_lock)
            {
                s_terminal = terminal;
                s_sessionId = sessionId;
                s_cli = LlmParser.ToWireName(llm);
                s_workingDirectory = workingDirectory;
                s_sessionOwnerId = BuildSessionOwnerId(sessionId);
            }
            _localClientTracker.AcquireOwner(BuildSessionOwnerId(sessionId));
            // A CLI can exit during the startup handshake, before its slot was published.
            // Cleanup is identity-guarded, so covering that gap is safe even if Exited also fired.
            if (terminal.HasExited)
            {
                // Pipe EOF can precede the process exit-code publication.
                var exitCode = -1;
                try { exitCode = terminal.ExitCode; } catch (InvalidOperationException) { }
                ScheduleExitCleanup(terminal, sessionId, exitCode);
            }

            if (launch is not null) launch.Watch(async () =>
                await ShutdownActiveSessionAsync(terminal, -1, "Launch cancelled or timed out", requireExternalOwnership: false));

            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Terminal] Failed to start session");
            throw;
        }
        finally
        {
            s_lifecycleGate.Release();
        }
    }

    public async Task HandleWebSocketAsync(WebSocket webSocket, CancellationToken cancellationToken, int? cols = null, int? rows = null)
    {
        Terminal? terminal;
        string? sessionId;
        string? ownerId = null;

        lock (s_lock)
        {
            terminal = s_terminal;
            sessionId = s_sessionId;
        }

        if (terminal == null || sessionId == null)
        {
            await webSocket.CloseAsync(WebSocketCloseStatus.InvalidPayloadData, "No active terminal session", cancellationToken);
            return;
        }

        // Handle WebSocket takeover
        await HandleTakeoverAsync(webSocket);

        // Local viewer connected: enforce single-viewer mode by disconnecting any
        // remote browser currently attached through the relay.
        try
        {
            await _stateService.RequestRemoteViewerDisconnectAsync(sessionId, "Session taken over by local viewer");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Terminal] Failed to disconnect remote viewer");
        }

        // If the client told us its current dimensions, resize the PTY *before*
        // subscribing so the snapshot and any subsequent live output are already
        // at the correct size. Without this, the snapshot arrives at the old size
        // and the subsequent SIGWINCH-triggered redraw writes content a second time.
        if (cols.HasValue && rows.HasValue)
        {
            try
            {
                TerminalResizeCoordinator.ApplyResize(
                    terminal,
                    _stateService,
                    sessionId,
                    cols.Value,
                    rows.Value,
                    TerminalIoSource.LocalWebUi);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Terminal] Failed to pre-resize PTY ({Cols}x{Rows}) before attach", cols, rows);
            }
        }

        // Atomic attach: the snapshot is captured + delivered + the consumer is
        // subscribed, all under the terminal's subscriber lock. The consumer sees
        // the snapshot first and every live PTY byte after that, in order, with
        // no gap and no duplication. No CLI-specific branches, no Ctrl+L poke —
        // we behave like a correct PTY/VT100 terminal.
        using var wsConsumer = new WebSocketConsumer(webSocket, cancellationToken, () => terminal.IsSyncOutputActive);
        using var subscription = terminal.SubscribeWithSnapshot(wsConsumer);
        ownerId = $"terminal-ws:{sessionId}:{Guid.NewGuid():N}";
        _localClientTracker.AcquireOwner(ownerId);

        // Run WebSocket input loop (blocks until WebSocket closes or cancellation)
        try
        {
            await WebSocketInputLoopAsync(terminal, webSocket, wsConsumer, _stateService, sessionId, cancellationToken);
        }
        finally
        {
            // subscription.Dispose() auto-unsubscribes the WebSocketConsumer
            lock (s_lock)
            {
                if (ReferenceEquals(s_activeWebSocket, webSocket))
                {
                    s_activeWebSocket = null;
                }
            }
            if (!string.IsNullOrEmpty(ownerId))
            {
                _localClientTracker.ReleaseOwner(ownerId);
            }
            // Don't call CleanupAsync() here - PTY should survive WebSocket disconnects
        }
    }

    public async Task<TerminalInputResponse> SendInputAsync(TerminalInputRequest request, CancellationToken cancellationToken = default)
    {
        string input;
        try
        {
            if (request is null) return new TerminalInputResponse(false, "Input text is required.");
            input = TerminalInputSequence.Prepare(request);
        }
        catch (ArgumentException ex)
        {
            return new TerminalInputResponse(false, ex.Message);
        }
        // Reserve the current session for the whole escape/paste/submit sequence. Other API
        // sends serialize here, and a concurrent stop/start cannot redirect it to another CLI.
        await s_lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            Terminal? terminal;
            string? sessionId;
            lock (s_lock)
            {
                terminal = s_terminal;
                sessionId = s_sessionId;
            }

            if (terminal == null || terminal.HasExited || string.IsNullOrWhiteSpace(sessionId))
                return new TerminalInputResponse(false, "No active terminal session.");
            if (request.ExpectedSessionId is not null && !string.Equals(request.ExpectedSessionId, sessionId, StringComparison.Ordinal))
                return new TerminalInputResponse(false, "The terminal session has changed; input was not sent.");

            await TerminalIoRouter.RouteInputBatchAsync(_stateService, terminal, sessionId, TerminalIoSource.AgentTool,
                (send, escape, ct) => TerminalInputSequence.SendAsync(request, input, escape, send, ct), cancellationToken);

            return new TerminalInputResponse(true, "Input sent.", SessionId: sessionId);
        }
        finally { s_lifecycleGate.Release(); }
    }

    public void RegisterExternalTerminal(Terminal terminal, string sessionId, string workingDirectory)
    {
        s_lifecycleGate.Wait();
        try
        {
            lock (s_lock)
            {
                if (s_terminal != null)
                    throw new InvalidOperationException("A terminal session is already active");
                s_completedSnapshot = null;
                s_terminal = terminal;
                s_sessionId = sessionId;
                s_cli = null; // external sessions don't report a CLI; web-side per-CLI behavior stays off
                s_workingDirectory = workingDirectory;
                s_sessionOwnerId = BuildSessionOwnerId(sessionId);
                s_externallyOwned = true;
            }
        }
        finally
        {
            s_lifecycleGate.Release();
        }
        _localClientTracker.AcquireOwner(BuildSessionOwnerId(sessionId));
    }

    public async Task UnregisterTerminalAsync()
    {
        await DetachExternalSessionAsync("CLI session ended");
    }

    public async Task StopSessionAsync()
    {
        lock (s_lock)
        {
            if (s_externallyOwned)
                return;
        }

        await ShutdownActiveSessionAsync(
            expectedTerminal: null,
            exitCode: 0,
            closeReason: "Terminal session stopped",
            requireExternalOwnership: false);
    }

    public async Task DisconnectLocalViewerAsync(string reason)
    {
        WebSocket? wsToClose;
        lock (s_lock)
        {
            wsToClose = s_activeWebSocket;
            s_activeWebSocket = null;
        }

        Log.Information("[Terminal] DisconnectLocalViewerAsync called: reason={Reason}, hasWebSocket={HasWs}, state={State}", reason, wsToClose != null, wsToClose?.State);

        if (wsToClose?.State == WebSocketState.Open)
        {
            try
            {
                await wsToClose.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, CancellationToken.None);
                Log.Information("[Terminal] Local viewer disconnected successfully");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[Terminal] Error disconnecting local viewer");
            }
        }
    }

    public async Task<bool> SendRemoteCommandAsync(string command, string? payload = null, CancellationToken cancellationToken = default)
    {
        string? sessionId;
        lock (s_lock)
        {
            sessionId = s_sessionId;
        }

        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        return await _stateService.SendRemoteCommandAsync(sessionId, command, payload, cancellationToken);
    }

    public Task<TerminalSnapshot?> CaptureSnapshotAsync(CancellationToken cancellationToken = default)
    {
        Terminal? terminal;
        string? sessionId;
        lock (s_lock)
        {
            terminal = s_terminal;
            sessionId = s_sessionId;
            if (terminal == null || sessionId == null)
                return Task.FromResult(s_completedSnapshot);
        }

        return Task.FromResult<TerminalSnapshot?>(CreateSnapshot(sessionId, terminal.CaptureSnapshotData(), false));
    }

    public async Task<bool> CompleteAgentSessionAsync(string expectedSessionId)
    {
        await s_lifecycleGate.WaitAsync();
        try
        {
            lock (s_lock)
            {
                if (s_sessionId != expectedSessionId || s_terminal is null || s_terminal.HasExited) return false;
                s_terminal.CompleteByAgent();
                return true;
            }
        }
        finally { s_lifecycleGate.Release(); }
    }

    internal static TerminalSnapshot CreateSnapshot(string sessionId, TerminalSnapshotData capture, bool includesScrollback) =>
        new(
            sessionId,
            DateTimeOffset.UtcNow,
            capture.Cols,
            capture.Rows,
            capture.ScreenText,
            new TerminalXtermUiBytes(
                ContentType: "application/vnd.viberails.xterm-ui-bytes",
                Encoding: "base64",
                Format: "ansi-replay",
                Base64: Convert.ToBase64String(capture.XtermReplayBytes),
                ByteLength: capture.XtermReplayBytes.Length,
                Cols: capture.Cols,
                Rows: capture.Rows,
                IncludesScrollback: includesScrollback,
                RendererHint: "xterm.js"),
            XtermPngString: null);

    public Task<TerminalImageCaptureResult> CaptureImageSnapshotAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new TerminalImageCaptureResult(
            Success: false,
            PngBytes: null,
            Message: "Server-side terminal image capture is not implemented yet. Use replay text/ANSI snapshot for now."));
    }

    private static async Task WebSocketInputLoopAsync(
        Terminal terminal,
        WebSocket webSocket,
        ITerminalConsumer snapshotConsumer,
        ITerminalStateService stateService,
        string sessionId,
        CancellationToken ct)
    {
        var buffer = new byte[4096];
        var lastReplayUtc = DateTimeOffset.MinValue;
        var minReplayInterval = TimeSpan.FromMilliseconds(250);
        try
        {
            while (!ct.IsCancellationRequested && webSocket.State == WebSocketState.Open)
            {
                var result = await webSocket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (result.Count <= 0) continue;

                byte[] inputBytes;
                if (result.EndOfMessage)
                {
                    if (result.Count > TerminalControlProtocol.MaxMessageBytes)
                    {
                        Log.Warning("[Terminal] Viewer message exceeded limit ({Bytes} bytes)", result.Count);
                        break;
                    }
                    inputBytes = buffer[..result.Count].ToArray();
                }
                else
                {
                    using var ms = new MemoryStream();
                    ms.Write(buffer, 0, result.Count);
                    if (ms.Length > TerminalControlProtocol.MaxMessageBytes)
                    {
                        Log.Warning("[Terminal] Viewer fragmented message exceeded limit ({Bytes} bytes)", ms.Length);
                        break;
                    }
                    while (!result.EndOfMessage)
                    {
                        result = await webSocket.ReceiveAsync(buffer, ct);
                        ms.Write(buffer, 0, result.Count);
                        if (ms.Length > TerminalControlProtocol.MaxMessageBytes)
                        {
                            Log.Warning("[Terminal] Viewer fragmented message exceeded limit ({Bytes} bytes)", ms.Length);
                            break;
                        }
                    }
                    if (ms.Length > TerminalControlProtocol.MaxMessageBytes)
                        break;
                    inputBytes = ms.ToArray();
                }

                var input = System.Text.Encoding.UTF8.GetString(inputBytes);

                // Reserved control message from browser to keep PTY dimensions in sync.
                if (result.MessageType == WebSocketMessageType.Text &&
                    TerminalControlProtocol.TryParseResizeCommand(input, out var cols, out var rows))
                {
                    try
                    {
                        TerminalResizeCoordinator.ApplyResize(
                            terminal,
                            stateService,
                            sessionId,
                            cols,
                            rows,
                            TerminalIoSource.LocalWebUi);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "[Terminal] Failed to resize PTY to {Cols}x{Rows}", cols, rows);
                    }
                    continue;
                }

                // Reserved browser command: refresh the viewer from the server-side
                // emulator snapshot without sending anything to the PTY. This avoids
                // SIGWINCH/Ctrl+L redraws that make full-screen TUIs print duplicate
                // frames after reconnect. Throttled per-socket so a runaway client
                // can't spin the subscriber lock.
                if (result.MessageType == WebSocketMessageType.Text &&
                    TerminalControlProtocol.IsReplayCommand(input))
                {
                    var now = DateTimeOffset.UtcNow;
                    if (now - lastReplayUtc >= minReplayInterval)
                    {
                        lastReplayUtc = now;
                        terminal.PushSnapshotTo(snapshotConsumer);
                    }
                    continue;
                }

                if (result.MessageType == WebSocketMessageType.Text &&
                    TerminalControlProtocol.IsEscapeCommand(input))
                {
                    await TerminalIoRouter.RouteEscapeKeyAsync(
                        stateService, terminal, sessionId, TerminalIoSource.LocalWebUi, ct);
                    continue;
                }

                // A reserved control frame that reached this point failed to parse —
                // a bug on the sending side, not something the user typed. Dropping
                // it is the only safe move: routing would write the literal frame to
                // PTY stdin as keystrokes.
                if (result.MessageType == WebSocketMessageType.Text &&
                    TerminalControlProtocol.IsReservedControlFrame(input))
                {
                    Log.Warning(
                        "[Terminal] Dropped malformed control frame from viewer: {Frame}",
                        TerminalControlProtocol.SanitizeFrameForLog(input));
                    continue;
                }

                await TerminalIoRouter.RouteInputAsync(
                    stateService,
                    terminal,
                    sessionId,
                    inputBytes,
                    TerminalIoSource.LocalWebUi,
                    ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            if (webSocket.State == WebSocketState.Open)
                try { await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None); } catch { }
        }
    }

    private static async Task HandleTakeoverAsync(WebSocket newWebSocket)
    {
        WebSocket? oldWebSocket;
        lock (s_lock)
        {
            oldWebSocket = (s_activeWebSocket != null && s_activeWebSocket != newWebSocket)
                ? s_activeWebSocket
                : null;
            s_activeWebSocket = newWebSocket;
        }

        if (oldWebSocket == null) return;

        try
        {
            if (oldWebSocket.State == WebSocketState.Open)
            {
                Log.Information("[Terminal] WebSocket takeover - disconnecting previous viewer");
                await oldWebSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Session taken over", CancellationToken.None);
                Log.Information("[Terminal] Old WebSocket closed successfully");
            }
            else
            {
                Log.Information("[Terminal] Old WebSocket was already in state: {State}", oldWebSocket.State);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Terminal] Error closing old WebSocket");
        }
    }

    private async Task ShutdownActiveSessionAsync(
        Terminal? expectedTerminal,
        int exitCode,
        string closeReason,
        bool requireExternalOwnership)
    {
        string? agentClosedSessionId = null;
        await s_lifecycleGate.WaitAsync();
        try
        {
            var teardown = CaptureSessionForTeardown(expectedTerminal, requireExternalOwnership, detachOnly: false);
            if (teardown == null)
                return;

            if (!string.IsNullOrEmpty(teardown.OwnerId))
            {
                _localClientTracker.ReleaseOwner(teardown.OwnerId);
            }

            await CloseWebSocketAsync(teardown.ActiveWebSocket, closeReason);

            if (teardown.TerminalToDispose != null)
            {
                await teardown.TerminalToDispose.DisposeAsync();
                // Disposal gives the read loop a bounded drain before capturing. Publish before the completed
                // event, so a viewer opened from that event can immediately read the final bytes.
                try
                {
                    var snapshot = CreateSnapshot(teardown.SessionId,
                        teardown.TerminalToDispose.CaptureCompletedSnapshotData(), true);
                    lock (s_lock) s_completedSnapshot = snapshot;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[Terminal] Could not retain completed output for {SessionId}", teardown.SessionId);
                }
            }

            TerminalResizeCoordinator.ClearSession(teardown.SessionId);
            if (teardown.TerminalToDispose?.AgentCompletionReason is { } completionReason)
                _stateService.RecordAgentSessionEnd(teardown.SessionId, completionReason);
            await _stateService.CompleteSessionAsync(teardown.SessionId, exitCode);
            await VibeRails.Services.Launches.LaunchExecution.CompleteSessionAsync(teardown.SessionId, exitCode);
            if (teardown.TerminalToDispose?.AgentCompletionReason is not null)
                agentClosedSessionId = teardown.SessionId;
        }
        finally
        {
            s_lifecycleGate.Release();
        }

        if (agentClosedSessionId is not null)
        {
            // A parent may remove this host as soon as it receives the event. Finish
            // environment post-exit steps first, outside the session lifecycle gate.
            try { await _runner.RunPostStepsAsync(agentClosedSessionId, exitCode, CancellationToken.None); }
            finally { _runner.PublishAgentSessionClosed(agentClosedSessionId); }
        }
    }

    private async Task DetachExternalSessionAsync(string closeReason)
    {
        await s_lifecycleGate.WaitAsync();
        try
        {
            var teardown = CaptureSessionForTeardown(expectedTerminal: null, requireExternalOwnership: true, detachOnly: true);
            if (teardown == null)
                return;

            if (!string.IsNullOrEmpty(teardown.OwnerId))
            {
                _localClientTracker.ReleaseOwner(teardown.OwnerId);
            }

            TerminalResizeCoordinator.ClearSession(teardown.SessionId);
            await CloseWebSocketAsync(teardown.ActiveWebSocket, closeReason);
        }
        finally
        {
            s_lifecycleGate.Release();
        }
    }

    private void ScheduleExitCleanup(Terminal terminal, string sessionId, int exitCode)
    {
        Log.Information(
            "[Terminal] Session exit detected. sessionId={SessionId} exitCode={ExitCode} exitCodeHex=0x{ExitCodeHex:X8} pid={Pid}",
            sessionId, exitCode, (uint)exitCode, Environment.ProcessId);
        _ = Task.Run(async () =>
        {
            try
            {
                await ShutdownActiveSessionAsync(
                    expectedTerminal: terminal,
                    exitCode: exitCode,
                    closeReason: "Terminal session exited",
                    requireExternalOwnership: false);

                // The browser-tab path's end of a session. Deliberately outside
                // ShutdownActiveSessionAsync: that method holds s_lifecycleGate, and a post-exit
                // step can legitimately run for minutes. No-ops unless the environment registered
                // post-exit steps, and is idempotent with TerminalRunner.CompleteSessionAsync.
                await _runner.RunPostStepsAsync(sessionId, exitCode, CancellationToken.None);

                Log.Information("[Terminal] Session exit cleanup complete. sessionId={SessionId}", sessionId);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[Terminal] Exit cleanup failed for session {SessionId}", sessionId);
            }
        });
    }

    private SessionTeardownState? CaptureSessionForTeardown(
        Terminal? expectedTerminal,
        bool requireExternalOwnership,
        bool detachOnly)
    {
        lock (s_lock)
        {
            if (s_terminal == null || s_sessionId == null)
                return null;

            if (expectedTerminal != null && !ReferenceEquals(s_terminal, expectedTerminal))
                return null;

            if (requireExternalOwnership && !s_externallyOwned)
                return null;

            var teardown = new SessionTeardownState(
                SessionId: s_sessionId,
                OwnerId: s_sessionOwnerId,
                ActiveWebSocket: s_activeWebSocket,
                TerminalToDispose: (!detachOnly && !s_externallyOwned) ? s_terminal : null);

            s_terminal = null;
            s_sessionId = null;
            s_cli = null;
            s_workingDirectory = null;
            s_sessionOwnerId = null;
            s_activeWebSocket = null;
            s_externallyOwned = false;
            return teardown;
        }
    }

    private static async Task CloseWebSocketAsync(WebSocket? webSocket, string reason)
    {
        if (webSocket?.State != WebSocketState.Open)
            return;

        try
        {
            await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, CancellationToken.None);
        }
        catch (Exception)
        {
            // Best-effort close only.
        }
    }

    private static string BuildSessionOwnerId(string sessionId)
        => $"terminal-session:{sessionId}";

    private sealed record SessionTeardownState(
        string SessionId,
        string? OwnerId,
        WebSocket? ActiveWebSocket,
        Terminal? TerminalToDispose);

}
