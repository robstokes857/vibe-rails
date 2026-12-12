using Serilog;
using VibeRails.DB;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Services.UserInOut;
using VibeRails.Utils;

namespace VibeRails.Services.Terminal;

public class TerminalStateService : ITerminalStateService, IDisposable
{
    private readonly IRepository _repository;
    private readonly IGitService _gitService;
    private readonly UserInputRecordingService _inputRecordingService;
    private readonly IRemoteStateService _remoteStateService;
    private readonly ITerminalIoObserverService _ioObserverService;
    private readonly IAccountEntitlements? _entitlements;
    private readonly Func<bool> _isRemoteEnabled;

    // Shared across scoped TerminalStateService instances so terminal state remains
    // consistent across start/WS/reconnect/stop requests.
    private static readonly Dictionary<string, InputAccumulator> s_inputAccumulators = new();
    private static readonly Dictionary<string, ISessionOutputWriter> s_outputWriters = new();
    private static readonly Dictionary<string, IRemoteTerminalConnection> s_remoteConnections = new();
    private static readonly Dictionary<string, SessionActivityState> s_sessionActivity = new();
    // What each remotely registered session was registered with, so a reconnect can register it
    // again after the relay loses it. Only sessions that passed ShouldRegisterRemoteSession appear.
    private static readonly Dictionary<string, RemoteRegistration> s_remoteRegistrations = new();
    private static readonly Lock s_stateLock = new();
    private static readonly TimeSpan s_idleThreshold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_idleCheckInterval = TimeSpan.FromSeconds(2);

    // VIBE-88 and VIBE-316: one subscription each per process, made before any remote connection
    // can be tracked.
    static TerminalStateService()
    {
        ParserConfigs.ApiKeyChanged += () => DropRemoteConnectionsForAccountChange();
        RemoteConfig.RemoteAccessEnded += () => EndRemoteConnections();
    }

    /// <summary>
    /// VIBE-316: Remote Access was turned off, the key removed or the PIN cleared, in this process or
    /// another one. Every relay socket of this process closes and stays closed; the terminals keep
    /// running locally. Returns how many connections were told.
    /// </summary>
    internal static int EndRemoteConnections()
    {
        IRemoteTerminalConnection[] open;
        lock (s_stateLock)
            open = [.. s_remoteConnections.Values];
        foreach (var connection in open)
            EndRemoteConnection(connection);
        return open.Length;
    }

    private static void EndRemoteConnection(IRemoteTerminalConnection connection)
    {
        try { connection.EndRemoteAccess(); }
        catch (Exception ex)
        {
            Log.Warning("[Remote] Could not close a relay connection after remote access ended ({ExceptionType})", ex.GetType().Name);
        }
    }

    /// <summary>
    /// VIBE-88: each remote terminal socket authenticated with the key in use at its handshake. Removing
    /// the key, switching accounts or linking again replaces it, and the previous account's viewer must
    /// not go on watching or typing into these terminals. Every open socket is dropped; each reconnects
    /// with the current key when it belongs to the same account, and otherwise stays off remotely.
    /// Returns how many connections were told.
    /// </summary>
    internal static int DropRemoteConnectionsForAccountChange()
    {
        IRemoteTerminalConnection[] open;
        lock (s_stateLock)
            open = [.. s_remoteConnections.Values];
        foreach (var connection in open)
        {
            try { connection.DropForAccountChange(); }
            catch (Exception ex)
            {
                Log.Warning("[Remote] Could not drop a relay connection after an account change ({ExceptionType})", ex.GetType().Name);
            }
        }
        return open.Length;
    }

    public TerminalStateService(
        IRepository repository,
        IGitService gitService,
        IRemoteStateService remoteStateService,
        ITerminalIoObserverService ioObserverService,
        UserInputRecordingService? inputRecordingService = null,
        IAccountEntitlements? entitlements = null,
        Func<bool>? isRemoteEnabled = null)
    {
        _repository = repository;
        _inputRecordingService = inputRecordingService ?? new UserInputRecordingService(repository);
        _gitService = gitService;
        _remoteStateService = remoteStateService;
        _ioObserverService = ioObserverService;
        _entitlements = entitlements;
        // The app always asks RemoteConfig, which reads the shared settings file. Tests pass
        // their own answer instead of writing a PIN into that file.
        _isRemoteEnabled = isRemoteEnabled ?? (() => RemoteConfig.IsEnabled);
    }

    public async Task<string> CreateSessionAsync(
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
        VibeRails.DB.SessionStart? start = null)
    {
        var sessionId = Guid.NewGuid().ToString();
        await _repository.CreateSessionAsync(sessionId, cli, envName, workDir, Environment.ProcessId, jobRunId, start);

        // Record the env's initial message (if any) as the session's first user input,
        // so it shows up in UserInputs at sequence=1 alongside subsequent typed inputs
        // and anchors the git-diff capture window for file activity attribution.
        // Must run before InputAccumulator is wired so the sequence number is unambiguous.
        if (!string.IsNullOrWhiteSpace(initialUserInput))
        {
            await _inputRecordingService.RecordAsync(sessionId, initialUserInput, _gitService, ct);
        }

        var now = DateTimeOffset.UtcNow;
        var outputWriter = new SessionOutputWriter(_repository);
        outputWriter.Initialize(sessionId, initialCols, initialRows);
        lock (s_stateLock)
        {
            s_inputAccumulators[sessionId] = new InputAccumulator(
                async inputText =>
                {
                    await _inputRecordingService.RecordAsync(sessionId, inputText, _gitService, ct);
                },
                // VibeRails records Codex and Antigravity modified-Enter as LF and plain Enter as CR.
                // Keep LF buffered until CR so a multiline prompt is one history row.
                // This is session-specific; every other TUI retains its existing
                // input-recording semantics.
                lineFeedInsertsNewline: LlmParser.ParseValue(cli) is LLM.Codex or LLM.Antigravity);
            s_outputWriters[sessionId] = outputWriter;
            s_sessionActivity[sessionId] = new SessionActivityState(now, cli);
        }
        StartIdleMonitor(sessionId);

        // makeRemote is the runner's decision (TerminalRunner.ShouldEnableRemote), so the relay
        // never lists a session that opens no relay socket: an Automation tab, a native console.
        // Automated Job sessions (jobRunId set) are NEVER exposed to the viberails.ai relay,
        // regardless of RemoteConfig — an unattended job must not be remotely attachable.
        if (ShouldRegisterRemoteSession(makeRemote, jobRunId))
        {
            lock (s_stateLock)
            {
                s_remoteRegistrations[sessionId] = new RemoteRegistration(cli, workDir, envName, consoleHost);
            }
            _ = RegisterRemoteSessionAsync(sessionId, cli, workDir, envName, consoleHost);
        }

        return sessionId;
    }

    /// <summary>
    /// Fire-and-forget like the registration it wraps, so the local terminal never waits on the
    /// relay or on the plan. Remote terminals are a Pro feature of the hosted service: an account
    /// known not to have it sends no registration at all.
    /// </summary>
    internal async Task RegisterRemoteSessionAsync(string sessionId, string cli, string workDir, string? envName,
        string? consoleHost = null)
    {
        if (await RemoteTerminalsAllowedAsync(CancellationToken.None) && RemoteConfig.SafeIsRemoteEnabled(_isRemoteEnabled))
            await _remoteStateService.RegisterTerminalAsync(sessionId, cli, workDir, envName, consoleHost: consoleHost);
    }

    private async Task<bool> RemoteTerminalsAllowedAsync(CancellationToken ct) =>
        _entitlements is null || await _entitlements.AllowsAsync(ProFeatures.RemoteTerminals, ct);

    public void PublishSessionStart(string sessionId, string cli, string workDir, string? envName, IReadOnlyList<string> setupCommands, string launchCommand)
    {
        _ioObserverService.PublishSessionStart(new TerminalSessionStartEvent(
            sessionId, cli, workDir, envName, setupCommands, launchCommand, DateTimeOffset.UtcNow));
    }

    public void LogOutput(string sessionId, ReadOnlyMemory<byte> data, TerminalIoSource source = TerminalIoSource.Pty)
    {
        var __lagSw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
        var now = DateTimeOffset.UtcNow;
        // Observer gets a string (for PlainText/HasControl analysis) — UTF8 decode here is fine
        // because observers are for tracing/analysis, not for terminal state reconstruction.
        var text = System.Text.Encoding.UTF8.GetString(data.Span);
        _ioObserverService.Publish(new TerminalIoEvent(
            sessionId,
            TerminalIoDirection.Output,
            source,
            text,
            now));

        if (!Utils.TerminalOutputFilter.IsSpinnerNoise(text))
        {
            var busyOutputEvent = MarkOutputActivity(sessionId, now);
            if (busyOutputEvent.HasValue)
                _ioObserverService.PublishSessionBusy(busyOutputEvent.Value);
        }

        ISessionOutputWriter? outputWriter;
        lock (s_stateLock)
        {
            s_outputWriters.TryGetValue(sessionId, out outputWriter);
        }

        if (outputWriter == null)
        {
            Log.Warning("[TerminalState] Dropping PTY output for unknown or completed session {SessionId}", sessionId);
            return;
        }

        // DB gets the raw bytes — no encoding loss, no filtering. The per-session writer
        // serializes inserts so output order matches PTY order and shutdown can drain cleanly.
        outputWriter.Enqueue(data.ToArray());
        }
        finally
        {
            __lagSw.Stop();
            Log.Debug("[TypingLag] LogOutput bytes={Bytes} elapsedMs={ElapsedMs:F3}",
                data.Length, __lagSw.Elapsed.TotalMilliseconds);
        }
    }

    public void RecordInput(string sessionId, string input, TerminalIoSource source = TerminalIoSource.Unknown)
    {
        var __lagSw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
        InputAccumulator? accumulator;
        string? cli;
        lock (s_stateLock)
        {
            s_inputAccumulators.TryGetValue(sessionId, out accumulator);
            cli = s_sessionActivity.TryGetValue(sessionId, out var activity)
                ? activity.Cli
                : null;
        }

        var now = DateTimeOffset.UtcNow;
        _ioObserverService.Publish(new TerminalIoEvent(
            sessionId,
            TerminalIoDirection.Input,
            source,
            input,
            now,
            cli));
        var busyInputEvent = MarkInputActivity(sessionId, now);
        if (busyInputEvent.HasValue)
            _ioObserverService.PublishSessionBusy(busyInputEvent.Value);

        if (accumulator != null)
            accumulator.Append(input);
        }
        finally
        {
            __lagSw.Stop();
            Log.Debug("[TypingLag] RecordInput chars={Chars} elapsedMs={ElapsedMs:F3}",
                input.Length, __lagSw.Elapsed.TotalMilliseconds);
        }
    }

    public void RecordResize(string sessionId, int cols, int rows, TerminalIoSource source)
    {
        var now = DateTimeOffset.UtcNow;
        MarkGenericActivity(sessionId, now);

        ISessionOutputWriter? outputWriter;
        lock (s_stateLock)
        {
            s_outputWriters.TryGetValue(sessionId, out outputWriter);
        }
        outputWriter?.NotifyResize(cols, rows);

        _ioObserverService.PublishResize(new TerminalResizeEvent(
            sessionId,
            source,
            cols,
            rows,
            now));
    }

    public void RecordRemoteCommand(string sessionId, string command, string? payload, TerminalIoSource source = TerminalIoSource.RemoteWebUi)
    {
        var now = DateTimeOffset.UtcNow;
        MarkGenericActivity(sessionId, now);
        _ioObserverService.PublishRemoteCommand(new TerminalRemoteCommandEvent(
            sessionId,
            source,
            command,
            payload,
            now));
    }

    public void TrackRemoteConnection(string sessionId, IRemoteTerminalConnection connection)
    {
        lock (s_stateLock)
        {
            s_remoteConnections[sessionId] = connection;
        }

        // A settings change before insertion missed this connection. From here on the
        // process-wide subscriber sees it. Never read settings or close a socket under the lock.
        if (!RemoteConfig.SafeIsRemoteEnabled(_isRemoteEnabled))
            EndRemoteConnection(connection);
    }

    /// <inheritdoc />
    public async Task<bool> ReregisterRemoteSessionAsync(string sessionId, CancellationToken ct = default)
    {
        RemoteRegistration? registration;
        lock (s_stateLock)
        {
            s_remoteRegistrations.TryGetValue(sessionId, out registration);
        }

        // Never registers anything that was not registered at creation (Job sessions, sessions
        // started without remote), and stops once remote access or its PIN has been turned off,
        // or the account's plan is known not to include remote terminals.
        if (registration is null || !RemoteConfig.SafeIsRemoteEnabled(_isRemoteEnabled)
            || !await RemoteTerminalsAllowedAsync(ct) || !RemoteConfig.SafeIsRemoteEnabled(_isRemoteEnabled))
            return false;

        // With the console host it was first registered with: the relay replaces the whole row,
        // and a row without it would give a bundled-host terminal a viewer that answers queries.
        return await _remoteStateService.RegisterTerminalAsync(
            sessionId, registration.Cli, registration.WorkDir, registration.EnvName,
            consoleHost: registration.ConsoleHost, ct: ct);
    }

    public async Task<bool> SendRemoteCommandAsync(string sessionId, string command, string? payload = null, CancellationToken ct = default)
    {
        IRemoteTerminalConnection? remoteConn;
        lock (s_stateLock)
        {
            s_remoteConnections.TryGetValue(sessionId, out remoteConn);
        }

        if (remoteConn?.IsConnected != true)
            return false;

        await remoteConn.SendCommandAsync(command, payload);
        return true;
    }

    public async Task RequestRemoteViewerDisconnectAsync(string sessionId, string reason)
    {
        IRemoteTerminalConnection? remoteConn;
        lock (s_stateLock)
        {
            s_remoteConnections.TryGetValue(sessionId, out remoteConn);
        }

        if (remoteConn?.IsConnected != true)
            return;

        await remoteConn.SendControlAsync(TerminalControlProtocol.BuildDisconnectBrowserCommand(reason));
    }

    /// <inheritdoc />
    public void RecordAgentSessionEnd(string sessionId, string reason = DTOs.AgentSessionClosedPayload.Reason)
    {
        lock (s_stateLock)
        {
            if (s_outputWriters.TryGetValue(sessionId, out var writer))
                writer.SetCompletionMessage(reason);
        }
    }

    public async Task CompleteSessionAsync(string sessionId, int exitCode)
    {
        ISessionOutputWriter? outputWriter;
        InputAccumulator? accumulatorToDispose;
        SessionActivityState? activityState;
        lock (s_stateLock)
        {
            s_outputWriters.TryGetValue(sessionId, out outputWriter);
            s_outputWriters.Remove(sessionId);
            s_inputAccumulators.TryGetValue(sessionId, out accumulatorToDispose);
            s_inputAccumulators.Remove(sessionId);
            s_sessionActivity.TryGetValue(sessionId, out activityState);
            s_sessionActivity.Remove(sessionId);
        }

        if (outputWriter != null)
        {
            await outputWriter.DisposeAsync();
        }

        if (accumulatorToDispose != null)
        {
            await accumulatorToDispose.DisposeAsync();
        }

        await _repository.CompleteSessionAsync(sessionId, exitCode);

        activityState?.Dispose();

        // Disconnect remote WebSocket if active
        IRemoteTerminalConnection? remoteConn;
        bool wasRegistered;
        lock (s_stateLock)
        {
            s_remoteConnections.TryGetValue(sessionId, out remoteConn);
            s_remoteConnections.Remove(sessionId);
            wasRegistered = s_remoteRegistrations.Remove(sessionId);
        }

        // Disposal waits for the reconnect loop, including an in-flight re-registration, so the
        // deregistration below cannot be overtaken by it.
        if (remoteConn != null)
        {
            await remoteConn.DisposeAsync();
        }

        // Deregister a session that was registered, whatever the settings say now: Remote Access
        // turned off or the PIN cleared mid-session still leaves its row on the relay (VIBE-316).
        if (wasRegistered && !string.IsNullOrWhiteSpace(ParserConfigs.GetApiKey()))
        {
            _ = _remoteStateService.DeregisterTerminalAsync(sessionId);
        }

        if (activityState != null)
        {
            _ioObserverService.PublishSessionComplete(new TerminalSessionCompleteEvent(
                sessionId, activityState.Cli, exitCode, DateTimeOffset.UtcNow));
        }
    }

    public void Dispose()
    {
        // Shared state is session-managed via CompleteSessionAsync.
    }

    private sealed record RemoteRegistration(string Cli, string WorkDir, string? EnvName, string? ConsoleHost);

    private bool ShouldRegisterRemoteSession(bool makeRemote, string? jobRunId = null)
    {
        // The runner decided this session stays local (an Automation tab, a native console):
        // registering it would list a terminal the relay can never reach (VIBE-316).
        if (!makeRemote)
            return false;
        // Automated Job sessions are never remotely attachable, even when remote is fully configured.
        if (jobRunId is not null)
            return false;
        // Must match TerminalRunner.ShouldEnableRemote: only register a session remotely when
        // remote access is fully configured INCLUDING a PIN. (Deregistration in
        // CompleteSessionAsync follows the registration, so cleanup still runs if the PIN was
        // cleared mid-session.)
        return RemoteConfig.SafeIsRemoteEnabled(_isRemoteEnabled);
    }

    private void StartIdleMonitor(string sessionId)
    {
        CancellationToken token;
        lock (s_stateLock)
        {
            if (!s_sessionActivity.TryGetValue(sessionId, out var activity))
                return;

            token = activity.Token;
        }

        _ = Task.Run(async () => await IdleMonitorLoopAsync(sessionId, token));
    }

    private async Task IdleMonitorLoopAsync(string sessionId, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(s_idleCheckInterval, ct);

                TerminalIdleEvent idleEvent = default;
                var shouldPublish = false;
                var now = DateTimeOffset.UtcNow;

                lock (s_stateLock)
                {
                    if (!s_sessionActivity.TryGetValue(sessionId, out var activity))
                        return;

                    var idleFor = now - activity.LastActivityUtc;
                    if (idleFor >= s_idleThreshold)
                    {
                        if (!activity.IdleNotified)
                        {
                            activity.IdleNotified = true;
                            shouldPublish = true;
                            idleEvent = new TerminalIdleEvent(
                                sessionId,
                                activity.Cli,
                                idleFor,
                                s_idleThreshold,
                                activity.LastInputUtc,
                                activity.LastOutputUtc,
                                now);
                        }
                    }
                    else if (activity.IdleNotified)
                    {
                        activity.IdleNotified = false;
                    }
                }

                if (shouldPublish)
                {
                    _ioObserverService.PublishIdle(idleEvent);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session ended.
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[TerminalState] Idle monitor loop failed for session {SessionId}", sessionId);
        }
    }

    private static TerminalSessionBusyEvent? MarkInputActivity(string sessionId, DateTimeOffset now)
    {
        lock (s_stateLock)
        {
            if (!s_sessionActivity.TryGetValue(sessionId, out var activity))
                return null;

            activity.LastInputUtc = now;
            activity.LastActivityUtc = now;

            if (!activity.IdleNotified)
                return null;

            activity.IdleNotified = false;
            return new TerminalSessionBusyEvent(sessionId, activity.Cli, now);
        }
    }

    private static TerminalSessionBusyEvent? MarkOutputActivity(string sessionId, DateTimeOffset now)
    {
        lock (s_stateLock)
        {
            if (!s_sessionActivity.TryGetValue(sessionId, out var activity))
                return null;

            activity.LastOutputUtc = now;
            activity.LastActivityUtc = now;

            if (!activity.IdleNotified)
                return null;

            activity.IdleNotified = false;
            return new TerminalSessionBusyEvent(sessionId, activity.Cli, now);
        }
    }

    private static void MarkGenericActivity(string sessionId, DateTimeOffset now)
    {
        lock (s_stateLock)
        {
            if (!s_sessionActivity.TryGetValue(sessionId, out var activity))
                return;

            activity.LastActivityUtc = now;
            activity.IdleNotified = false;
        }
    }
}
