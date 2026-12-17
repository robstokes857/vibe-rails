using System.Collections.Concurrent;
using Serilog;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Interfaces;
using VibeRails.Services.Terminal.Consumers;
using VibeRails.Services.AgentTools;
using VibeRails.Services.Environments.Steps;
using VibeRails.Services.LlmClis;
using VibeRails.Services.LlmProxy;
using VibeRails.Services.Setup;
using VibeRails.Services.Workspaces;

using VibeRails.Utils;

namespace VibeRails.Services.Terminal;

public class TerminalRunner
{
    /// <summary>
    /// What a finished session needs in order to run its post-exit steps. Static because the
    /// instance that ends a session is frequently not the instance that created it — TerminalRunner
    /// is scoped, and the browser-tab path finalizes from a background task long after its request
    /// scope is gone. Same reasoning as <see cref="TerminalResizeCoordinator"/>'s static state.
    ///
    /// Only populated when the environment actually has enabled post-exit steps, so an ordinary
    /// session adds nothing to it.
    /// </summary>
    private static readonly ConcurrentDictionary<string, PostStepContext> s_postStepContexts = new();
    private static readonly ConcurrentDictionary<string, IDisposable> s_worktreeLeases = new();
    // A session's hold on its project's decoy credentials (VIBE-399), released with the worktree lease.
    private static readonly ConcurrentDictionary<string, IDisposable> s_decoyLeases = new();
    // Guards the hand-off from a registered context to its single in-flight run, so a caller that
    // arrives while another owns the run waits for it instead of finding nothing to do.
    private static readonly Lock s_postStepLock = new();
    private static readonly Dictionary<string, Task> s_postStepRuns = new(StringComparer.Ordinal);

    internal static bool HasPendingPostSteps
    {
        get { lock (s_postStepLock) return !s_postStepContexts.IsEmpty || s_postStepRuns.Count != 0; }
    }

    private sealed record PostStepContext(int EnvironmentId, string? EnvironmentName, string WorkingDirectory);

    /// <summary>
    /// How often the native console's geometry is re-read while a CLI session runs. Matches the
    /// idle key-poll delay, so an idle loop probes exactly as often as it did before the interval
    /// was made explicit — only a loop busy with input stops probing on every keystroke.
    /// </summary>
    private static readonly TimeSpan GeometryPollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// How long resizes must stop before the remote viewer is sent the new screen (VIBE-172).
    /// A slowly dragged window still arrives as a series of resizes; this waits until they stop.
    /// </summary>
    internal static readonly TimeSpan RemoteResizeSnapshotDelay = TimeSpan.FromMilliseconds(250);

    private readonly ITerminalStateService _stateService;
    private readonly ICommandService _commandService;
    private readonly ILocalToolApiContext _toolApiContext;
    private readonly ILlmProxySessionState _llmProxySessionState;
    private readonly IAutomationConsumer _automationConsumer;
    private readonly IRepository _repository;
    private readonly IEnvironmentStepRunner _stepRunner;
    private readonly IAppEventBus _appEventBus;
    private readonly IManagedWorktreeService? _worktrees;
    private readonly VibeRails.Auth.AgentCredentialService? _agentCredentials;
    private readonly VibeRails.Services.Board.IBoardStore? _boardStore;
    private readonly VibeRails.Services.Integrations.VibeCodeRemote.IAccountEntitlements? _entitlements;
    private readonly VibeRails.Services.Decoys.IDecoyService? _decoys;
    private readonly IAgentMessageStore? _messages;
    // Read when a terminal starts, never cached: the console host choice follows the shared
    // settings file, which another window may have changed since this process started.
    private readonly Func<Settings> _loadSettings;

    public TerminalRunner(
        ITerminalStateService stateService,
        ICommandService commandService,
        ILocalToolApiContext toolApiContext,
        ILlmProxySessionState llmProxySessionState,
        IAutomationConsumer automationConsumer,
        IRepository repository,
        IEnvironmentStepRunner stepRunner,
        IAppEventBus appEventBus,
        IManagedWorktreeService? worktrees = null,
        VibeRails.Auth.AgentCredentialService? agentCredentials = null,
        VibeRails.Services.Board.IBoardStore? boardStore = null,
        VibeRails.Services.Integrations.VibeCodeRemote.IAccountEntitlements? entitlements = null,
        Func<Settings>? loadSettings = null,
        VibeRails.Services.Decoys.IDecoyService? decoys = null,
        IAgentMessageStore? messages = null)
    {
        _loadSettings = loadSettings ?? Config.LoadFresh;
        _messages = messages;
        _stateService = stateService;
        _commandService = commandService;
        _toolApiContext = toolApiContext;
        _llmProxySessionState = llmProxySessionState;
        _automationConsumer = automationConsumer;
        _repository = repository;
        _stepRunner = stepRunner;
        _appEventBus = appEventBus;
        _worktrees = worktrees;
        _agentCredentials = agentCredentials;
        _boardStore = boardStore;
        _entitlements = entitlements;
        _decoys = decoys;
    }

    /// <summary>
    /// Create a Terminal + DB session with DbLoggingConsumer already wired.
    /// Used by both CLI and Web paths. Returns the remote connection if one was established.
    /// </summary>
    public async Task<(Terminal terminal, string sessionId, IRemoteTerminalConnection? remoteConnection)> CreateSessionAsync(
        LLM llm,
        string workDir,
        string? envName,
        string[]? extraArgs,
        CancellationToken ct,
        string? title = null,
        bool keepLocal = false,
        string? initialPrompt = null,
        SessionHandoff? handoff = null,
        Func<string, Task>? onRemoteTakeoverAuthorized = null,
        bool isNativeCli = false,
        string? initialUserInput = null,
        string? jobRunId = null,
        bool requireDirectCli = false,
        bool authorizeBoardTools = false,
        string? contextBoardId = null,
        string? contextProjectPath = null,
        bool contextIncluded = false,
        VibeRails.Services.Launches.LaunchExecution? launch = null,
        VibeRails.DB.SessionStart? start = null,
        bool closeWhenIdle = false)
    {
        // Where the session started (VIBE-51). A saved launch carries it in its run snapshot, so a
        // tab run, a native run and a retry all record the same value; other callers pass theirs.
        if (launch is not null) start = VibeRails.DB.SessionStart.ForLaunch(launch.Run.Snapshot);
        // Plain shell sessions are shared remotely like any other session when remote is
        // enabled. A remote viewer of an agent session can already Ctrl+C out of the prompt
        // into the underlying shell, so a dedicated shell tab is no more sensitive to share.
        var shouldEnableRemote = jobRunId is null && ShouldEnableRemote(keepLocal, isNativeCli);
        // Both flows pass the env's (already placeholder-resolved) CustomPrompt as
        // initialPrompt — the web flow via TerminalRoutes, the spawned-vb flow via
        // CliLoop → RunCliWithWebAsync — so the recorded seq-1 text and the prompt
        // PrepareSessionAsync bakes into the launch are the same string.
        // initialUserInput remains for callers that record something other than the
        // launched prompt.
        string? ruleContextPath = null;
        if (launch is not null)
        {
            ruleContextPath = await VibeRails.Services.Launches.RuleLaunchDelivery.WriteContextAsync(launch.Run, ct);
            if (ruleContextPath is not null)
                initialPrompt = VibeRails.Services.Launches.RuleLaunchDelivery.AppendPrompt(initialPrompt, ruleContextPath);
        }
        var userInputToRecord = initialUserInput ?? initialPrompt;
        var initialSize = isNativeCli && NativeConsoleGeometry.TryGetSize(out var nativeSize)
            ? nativeSize
            : new NativeConsoleSize(Terminal.DefaultCols, Terminal.DefaultRows);
        // The bundled console host unless App settings > Windows built-in console host is on, or
        // this is a native console session. Null keeps the ConPTY built into Windows.
        // Resolved before the session exists because creating it sends the relay registration,
        // and a remote viewer has to know the host before it reads any output (VIBE-171). If
        // Windows then falls back to the built-in host, the registration still says "bundled":
        // the viewer stays silent and loses nothing, because that host answers queries itself.
        var bundledConsoleHostPath = ResolveBundledConsoleHost(isNativeCli);
        var sessionId = await _stateService.CreateSessionAsync(
            LlmParser.ToWireName(llm),
            workDir,
            envName,
            shouldEnableRemote,
            ct,
            initialUserInput: userInputToRecord,
            jobRunId: jobRunId,
            initialCols: initialSize.Cols,
            initialRows: initialSize.Rows,
            consoleHost: bundledConsoleHostPath is null ? null : TerminalSessionService.BundledConsoleHostWireName,
            start: start);
        Terminal? terminal = null;
        AgentSessionPresence? presence = null;
        IRemoteTerminalConnection? activeRemoteConn = null;
        IDisposable? openCodeProxyLease = null;

        try
        {
            if (_worktrees is not null)
            {
                var lease = await _worktrees.AcquireUsageAsync(workDir, ct);
                if (lease is not null) s_worktreeLeases[sessionId] = lease;
            }
            if (isNativeCli)
            {
                Log.Information(
                    "[Terminal] Starting native PTY at host console geometry {Cols}x{Rows}",
                    initialSize.Cols,
                    initialSize.Rows);
            }

            var sessionTitle = ResolveSessionTitle(workDir, title);
            var launchProject = contextProjectPath ?? launch?.Run.Snapshot.Context.Root;
            _agentCredentials?.BeginSession(sessionId);
            var boardProject = contextProjectPath;
            if (string.IsNullOrWhiteSpace(boardProject)) boardProject = ParserConfigs.GetRootPath();
            if (string.IsNullOrWhiteSpace(boardProject)) boardProject = workDir;
            Func<bool, Task<IReadOnlyList<ContextLevels.Level>>>? resolveContext = _boardStore is null || contextIncluded
                ? null : async nudge =>
                {
                    var project = contextProjectPath ?? await ContextLevels.FindLaunchRepositoryAsync(workDir, ct);
                    launchProject ??= project;
                    return await ContextLevels.ResolveForLaunchAsync(_boardStore, project, contextBoardId, nudge, ct, boardProject);
                };
            var preparedSession = launch is null
                ? await _commandService.PrepareSessionAsync(llm, envName, extraArgs, initialPrompt, handoff, sessionId,
                    authorizeBoardTools, resolveContext)
                // A launch snapshot normally carries its composed nudge and context. One queued
                // without them (ContextIncluded off: git-hook enqueue, VIBE-296) gets them here.
                : await _commandService.PrepareLaunchSessionAsync(llm, envName, extraArgs, initialPrompt, handoff, sessionId,
                    authorizeBoardTools, resolveContext, contextIncluded);
            // A CLI can request the original as soon as it starts. Fail the launch if we cannot
            // keep that promise, even when the entire text happened to fit on the command line.
            if (handoff is not null)
                await _repository.SaveSessionHandoffAsync(sessionId, handoff.SourceSessionId, handoff.Text, ct);
            if (launch is not null)
                await launch.BeforeSpawnAsync(sessionId, preparedSession.InitialPrompt, workDir, ct);
            foreach (var kvp in _toolApiContext.BuildEnvironment(sessionId))
            {
                preparedSession.Environment[kvp.Key] = kvp.Value;
            }
            if (launch is not null)
                foreach (var kvp in VibeRails.Services.Launches.RuleLaunchDelivery.EnvironmentFor(launch.Run, ruleContextPath))
                    preparedSession.Environment[kvp.Key] = kvp.Value!;
            await PlantDecoysAsync(sessionId, llm, workDir, preparedSession, ct);
            _stateService.PublishSessionStart(sessionId, LlmParser.ToWireName(llm), workDir, envName, preparedSession.SetupCommands, preparedSession.LaunchCommand);

            // Environment Steps run here — after the session row exists (so a failure is recorded
            // against a real session) and BEFORE Terminal.CreateAsync. It has to be before rather
            // than after: on the Job path spawnCliDirectly makes the PTY process *be* the CLI, so
            // there is no "PTY exists, LLM hasn't started yet" window to slot them into.
            //
            // workDir is the already-workspace-resolved directory, so a Persistent/PerRun
            // environment runs its steps inside the clone rather than the project root.
            var environmentId = await ResolveEnvironmentIdAsync(llm, envName, ct);
            if (environmentId is int preStepEnvId)
            {
                var preSteps = await _stepRunner.RunPhaseAsync(
                    preStepEnvId,
                    EnvironmentStepPhase.PreLaunch,
                    workDir,
                    cancellationToken: ct);

                if (!preSteps.Success)
                {
                    PublishStepFailure(sessionId, envName, EnvironmentStepPhase.PreLaunch, preSteps);
                    throw new EnvironmentStepFailedException(preSteps, envName);
                }

                // Remembered only when there is something to run, and consumed exactly once by
                // RunPostStepsAsync. Registered after the pre-steps pass so an aborted launch never
                // leaves an entry behind (the rollback catch clears it either way).
                if (await _repository.HasEnabledStepsAsync(preStepEnvId, EnvironmentStepPhase.PostExit, ct))
                {
                    s_postStepContexts[sessionId] = new PostStepContext(preStepEnvId, envName, workDir);
                }
            }

            // A Job's PTY runs the CLI itself rather than an interactive shell we type into. The run
            // is over when the CLI exits, and a shell would simply return to its prompt — keeping
            // the PTY, and therefore the run, alive with nothing left to end it. Falls back to the
            // shell path when there is no program to spawn (a plain Shell session, or the fake-CLI
            // test harness, both of which are shell programs rather than program + argv).
            if (requireDirectCli && preparedSession.Executable is null)
                throw new InvalidOperationException("This CLI cannot accept a startup mode safely.");
            var spawnCliDirectly = (launch is not null || jobRunId is not null || requireDirectCli) && preparedSession.Executable is not null;
            // macOS starts in canonical tty mode. Sending a long command before zsh enters its
            // line editor can lose input/Enter; shell parsing also used a flattened prompt. Pass
            // the real argv at spawn instead. Jobs retain their exit-with-CLI semantics, while
            // ordinary macOS tabs return to an interactive shell as before.
            var spawnInteractiveMac = OperatingSystem.IsMacOS() && preparedSession.Executable is not null;
            // Direct launches can start their stdio child before Terminal.CreateAsync returns.
            // A Send to title may be the source chat's first input preview.
            var label = new AgentLaunchLabel(llm, launchProject ?? workDir,
                launch?.Run.Snapshot.Preset?.Name ?? envName, handoff is null ? title : null);
            presence = await AgentSessionPresence.LaunchAsync(_repository, sessionId, label, ct);
            if (_messages is not null) presence?.StartMessaging(_messages, _appEventBus, preparedSession.Environment);
            var shellCommand = PrepareShellCommand(preparedSession, presence, spawnCliDirectly, spawnInteractiveMac);
            if (spawnCliDirectly || spawnInteractiveMac)
            {
                var (app, argv) = spawnCliDirectly
                    ? CliSpawnCommandBuilder.Build(preparedSession.Executable!, preparedSession.Argv ?? [], preparedSession.SetupCommands)
                    : CliSpawnCommandBuilder.BuildInteractivePosix(preparedSession.Executable!, preparedSession.Argv ?? [],
                        preparedSession.SetupCommands, trackAgent: presence is not null);
                terminal = await Terminal.CreateAsync(
                    workDir,
                    preparedSession.Environment,
                    cols: initialSize.Cols,
                    rows: initialSize.Rows,
                    title: sessionTitle,
                    ct: ct,
                    app: app,
                    argv: argv,
                    bundledConsoleHostPath: bundledConsoleHostPath);
            }
            else
            {
                terminal = await Terminal.CreateAsync(
                    workDir,
                    preparedSession.Environment,
                    cols: initialSize.Cols,
                    rows: initialSize.Rows,
                    title: sessionTitle,
                    ct: ct,
                    bundledConsoleHostPath: bundledConsoleHostPath);
            }
            presence?.Attach(terminal);
            terminal.EncodeBareLineFeedAsWin32ShiftEnter = CodexWindowsInputRewriter.ShouldRewrite(llm);
            terminal.Exited += (_, _) => _agentCredentials?.Revoke(sessionId);
            if (terminal.HasExited) _agentCredentials?.Revoke(sessionId);
            if (preparedSession.OpenCodeProxyActive)
            {
                var lease = _llmProxySessionState.ActivateOpenCodeProxy();
                openCodeProxyLease = lease;
                terminal.Exited += (_, _) => lease.Dispose();
            }

            // Always wire up DB logging
            terminal.Subscribe(new DbLoggingConsumer(_stateService, sessionId));

            // Publish title changes on the output path rather than PTY stdin.
            if (!string.IsNullOrWhiteSpace(sessionTitle))
            {
                terminal.PublishOutput(System.Text.Encoding.UTF8.GetBytes($"\u001b]0;{sessionTitle}\u0007"));
            }

            // Every session is shared remotely while Remote Access is fully set up, except one the
            // caller keeps local (keepLocal: an Automation tab) and native console sessions.
            // Remote terminals are a Pro feature of the hosted relay. When the account's plan is
            // known not to include them, no relay socket is opened and the session carries on as
            // it would with remote access off. Asked here, after the PTY exists, so the local
            // terminal never waits on the plan; an unknown plan (offline, older server) changes nothing.
            if (shouldEnableRemote && (_entitlements is null || await _entitlements.AllowsAsync(
                    VibeRails.Services.Integrations.VibeCodeRemote.ProFeatures.RemoteTerminals, ct)))
            {
                var remoteConn = new RemoteTerminalConnection(
                    reregisterCt => _stateService.ReregisterRemoteSessionAsync(sessionId, reregisterCt),
                    entitlements: _entitlements)
                {
                    IsRemoteEnabled = static () => RemoteConfig.IsEnabled,
                };
                await remoteConn.ConnectAsync(sessionId, ct);

                if (remoteConn.IsConnected)
                {
                    activeRemoteConn = remoteConn;
                    _stateService.TrackRemoteConnection(sessionId, remoteConn);
                    remoteConn.DropIfKeyChanged();
                    AttachRemoteViewer(terminal, remoteConn, sessionId, sessionTitle,
                        onRemoteTakeoverAuthorized, static () => RemoteConfig.IsEnabled,
                        RemoteConfig.VerifyPin, RemotePinLockout.Shared);
                }
                else
                {
                    await remoteConn.DisposeAsync();
                }
            }

            if (shellCommand is not null)
                await terminal.SendCommandAsync(shellCommand, ct);

            // Both native and tab launches come through here. Quick Launches and ordinary
            // interactive terminals stay open; only a snapshotted Agent owns an idle deadline, and a
            // session nobody watches (closeWhenIdle: a reviewer an agent started, VIBE-386).
            // Attach after startup's synthetic output and before either caller starts the PTY reader.
            AgentIdleConsumer.Attach(terminal, launch?.Run.Snapshot.Preset,
                interactive: launch?.Run.Snapshot.IsInteractiveTerminal == true, unattended: closeWhenIdle);
            AttachCliUpdateObserver(terminal, sessionId, llm, isNativeCli);
            return (terminal, sessionId, activeRemoteConn);
        }
        catch
        {
            // The session never started, so its post-exit steps must not fire when the DB session
            // is closed a few lines below.
            presence?.Dispose();
            s_postStepContexts.TryRemove(sessionId, out _);

            if (activeRemoteConn != null)
            {
                try
                {
                    await activeRemoteConn.DisposeAsync();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[Terminal] Failed to dispose remote connection during startup rollback");
                }
            }

            if (terminal != null)
            {
                try
                {
                    await terminal.DisposeAsync();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[Terminal] Failed to dispose terminal during startup rollback");
                }
            }

            openCodeProxyLease?.Dispose();
            _agentCredentials?.Revoke(sessionId);
            ReleaseWorktreeLease(sessionId);

            await _stateService.CompleteSessionAsync(sessionId, -1);
            await VibeRails.Services.Launches.LaunchExecution.CompleteSessionAsync(sessionId, -1);
            throw;
        }
    }

    // Only typed launches need PTY input. The macOS login shell receives argv at spawn and
    // shares the interactive exit signal. A direct launch ends with its CLI.
    private static string? PrepareShellCommand(PreparedTerminalSession session, AgentSessionPresence? presence,
        bool spawnCliDirectly, bool spawnInteractiveMac)
    {
        if (spawnCliDirectly) return null;
        presence?.PrepareShell(session.Environment);
        if (spawnInteractiveMac || string.IsNullOrWhiteSpace(session.Command)) return null;
        if (presence is null) return session.Command;
        return session.ShellLaunchCommand is { } launch
            ? AgentLaunchLifetime.TrackLaunch(session.SetupCommands, launch, OperatingSystem.IsWindows())
            : AgentLaunchLifetime.TrackCommand(session.Command, OperatingSystem.IsWindows());
    }

    /// <summary>
    /// The bundled console host for a new terminal, or null for the one built into Windows.
    /// A settings file that cannot be read means the default (the bundled host), never a failed
    /// launch.
    /// </summary>
    internal string? ResolveBundledConsoleHost(bool isNativeCli)
    {
        if (!BundledConsoleHost.IsSupportedPlatform)
            return null;

        try
        {
            return BundledConsoleHost.ResolveForNewTerminal(_loadSettings(), isNativeCli);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Terminal] Could not read the console host setting; using the default console host");
            return BundledConsoleHost.ResolveForNewTerminal(new Settings(), isNativeCli);
        }
    }

    /// <summary>Every eligible tab watches for an update notice. Native consoles have no popup.</summary>
    internal void AttachCliUpdateObserver(Terminal terminal, string sessionId, LLM llm, bool isNativeCli)
    {
        if (isNativeCli || CliUpdateRecognizer.ForNewSession(llm, SetupToolCatalog.Current) is not { } recognizer)
            return;

        terminal.WatchForCliUpdate(sessionId, recognizer, notice => _appEventBus.Publish(
            CliUpdateObserver.AvailableEvent, notice, AppJsonSerializerContext.Default.CliUpdateNotice));
    }

    /// <summary>One attachment per terminal session, not per socket.</summary>
    /// <param name="isRemoteAccessEnabled">
    /// Remote Access on, a key and a PIN, in the saved settings (<c>RemoteConfig.IsEnabled</c>).
    /// Asked on every remote frame: turned off in any VibeRails process, it locks this viewer at
    /// once (VIBE-316).
    /// </param>
    /// <param name="pinLockout">
    /// The machine-wide password budget (<see cref="RemotePinLockout.Shared"/>). It outlives this
    /// session, its reconnects and this process, so neither a new session nor a forced reconnect
    /// refills it. A spent budget turns the viewer away; it never stops the terminal.
    /// </param>
    internal void AttachRemoteViewer(
        Terminal terminal,
        IRemoteTerminalConnection remoteConn,
        string sessionId,
        string sessionTitle,
        Func<string, Task>? onRemoteTakeoverAuthorized,
        Func<bool> isRemoteAccessEnabled,
        Func<string, bool> verifyPin,
        RemotePinLockout pinLockout)
    {
        var takeoverGate = new SemaphoreSlim(1, 1);
        var remoteViewerAuthorized = RemoteViewerLock.Initial;
        // VIBE-316: which viewer a frame came from. A socket drop, a browser disconnect and a
        // reconnect each end the viewer: ForgetViewer bumps this and locks at once, before any
        // handler waits for the gate. A password the previous viewer sent is then neither
        // charged nor checked, and one checked while its viewer left does not unlock the next.
        var viewerEpoch = 0;
        // Disconnect cannot wait for the async gate. Serialize just the identity change and
        // the verified unlock, never password checks, settings reads or network operations.
        var viewerIdentity = new Lock();
        var remoteTakeoverNotified = false;
        var lockPromptSent = false;
        var remoteOutputConsumer = new RemoteOutputConsumer(
            remoteConn,
            canForward: () => System.Threading.Volatile.Read(ref remoteViewerAuthorized) == 1);
        terminal.Subscribe(remoteOutputConsumer);

        // VIBE-172. A viewer that takes its grid from snapshots asks, after each one, for the
        // screen whenever the PTY is resized by anyone but itself; without it that viewer keeps
        // the old grid and wraps or clamps what is drawn for the new one. Only a viewer that asks
        // gets it: the snapshot prologue clears a viewer's scrollback. remoteGrid is the grid of
        // the last snapshot the viewer was sent, so a burst that ends where it began sends nothing.
        // Both are read and written only under takeoverGate.
        var resizeSnapshotsRequested = false;
        (int Cols, int Rows) remoteGrid = default;
        // Trailing debounce: re-armed by every resize, so a burst sends one screen once it settles.
        var resizeSnapshotTimer = new Timer(_ => _ = PushResizeSnapshotAsync());
        void ScheduleResizeSnapshot() => resizeSnapshotTimer.Change(RemoteResizeSnapshotDelay, Timeout.InfiniteTimeSpan);
        terminal.Resized += source =>
        {
            // The remote viewer's own resize: that viewer keeps its own grid.
            if (source != TerminalIoSource.RemoteWebUi)
                ScheduleResizeSnapshot();
        };

        async Task NotifyRemoteTakeoverAsync(string trigger)
        {
            if (remoteTakeoverNotified)
                return;

            remoteTakeoverNotified = true;

            Log.Information("[VibeRails] Remote viewer connected");

            // Update the native terminal's title bar so the local user knows someone is watching.
            // Published via the output path (not PTY stdin) so ConPTY/the terminal emulator
            // interprets the OSC title sequence rather than passing it to the shell as input.
            terminal.PublishOutput(
                System.Text.Encoding.UTF8.GetBytes("\u001b]0;\u26a0 REMOTE USER CONNECTED TO THIS SESSION\u0007"));

            await InvokeTakeoverCallbackAsync(onRemoteTakeoverAuthorized, trigger);
        }

        async Task SendLockedAsync(bool force = false)
        {
            if (!force && lockPromptSent)
                return;

            lockPromptSent = true;
            // Once per lock prompt, not once per dropped frame: a locked viewer cannot fill the log
            // (VIBE-316). Replay and resize are logged only once authorized.
            Log.Information("[Remote] The viewer of session {SessionId} is locked until the password is entered; its frames are dropped",
                sessionId);
            await remoteConn.SendControlAsync(TerminalControlProtocol.Locked);
        }

        // The viewer behind the socket is gone. Synchronous and outside the gate: from here no
        // output is forwarded, and a frame it sent that is still waiting for the gate is dropped.
        // The handlers that follow reset the rest of the viewer state under the gate (VIBE-316).
        void ForgetViewer()
        {
            lock (viewerIdentity)
            {
                Volatile.Write(ref remoteViewerAuthorized, RemoteViewerLock.Locked);
                Interlocked.Increment(ref viewerEpoch);
            }
        }

        // Single authorization gate for every remote-triggered handler.
        // Call only while holding takeoverGate. Re-reads the saved Remote Access settings
        // each time (VIBE-316): turned off, the key removed or the PIN cleared, in this
        // process or another, the viewer is locked. No PIN means locked, never open:
        // clearing the PIN re-locks a live session instead of unlocking it
        // (RemoteViewerLock). Anything a remote frame can cause — input, replay,
        // resize, __cmd__ — must pass this first: a locked viewer's frames are
        // dropped, never acted on.
        bool IsRemoteViewerAuthorized(out bool remoteAccessEnabled)
        {
            remoteAccessEnabled = RemoteConfig.SafeIsRemoteEnabled(isRemoteAccessEnabled);
            var state = RemoteViewerLock.Current(
                System.Threading.Volatile.Read(ref remoteViewerAuthorized), remoteAccessEnabled);
            // Never write an observed unlock back over a concurrent disconnect.
            if (state == RemoteViewerLock.Locked)
                Volatile.Write(ref remoteViewerAuthorized, RemoteViewerLock.Locked);
            return state == RemoteViewerLock.Unlocked;
        }

        async Task HandleRemoteInputAsync(byte[] bytes, int epoch)
        {
            // Failures are logged by LogIfFailedAsync, where this handler is subscribed.
            await takeoverGate.WaitAsync(CancellationToken.None);
            try
            {
                // A frame from a viewer that has gone since finds the viewer locked by
                // ForgetViewer, so it is never typed; a password from it is never checked.
                var authorized = IsRemoteViewerAuthorized(out var remoteAccessEnabled);
                if (epoch != Volatile.Read(ref viewerEpoch)) return;
                if (!authorized)
                {
                    // Remote access off, or no PIN: there is nothing to verify. Stay
                    // locked, and do not charge the frame to the password budget.
                    if (!remoteAccessEnabled)
                    {
                        await SendLockedAsync();
                        return;
                    }

                    if (TerminalControlProtocol.IsPinResponseFrame(bytes))
                    {
                        var (check, lockedFor) = CheckRemotePassword(bytes, verifyPin, pinLockout);
                        if (epoch != Volatile.Read(ref viewerEpoch)) return;
                        var verified = check == RemotePasswordCheck.Verified;

                        if (verified)
                        {
                            if (!RemoteConfig.SafeIsRemoteEnabled(isRemoteAccessEnabled)) return;
                            lock (viewerIdentity)
                            {
                                if (epoch != viewerEpoch) return;
                                Volatile.Write(ref remoteViewerAuthorized, 1);
                            }
                            lockPromptSent = false;
                            Log.Information("[PIN] Remote PIN verified successfully");

                            await remoteConn.SendControlAsync(TerminalControlProtocol.Unlocked);
                            await NotifyRemoteTakeoverAsync("pin");
                            // Atomic snapshot delivery: the remote consumer is already
                            // subscribed, so PushSnapshotTo hands it a fresh state dump
                            // under the subscriber lock — no live bytes interleave, no
                            // TUI poking required. Only the newest history that fits
                            // under the relay's message limit is sent (VIBE-177).
                            resizeSnapshotsRequested = false;
                            remoteGrid = terminal.PushSnapshotTo(remoteOutputConsumer, TerminalControlProtocol.MaxMessageBytes);
                            return;
                        }

                        if (check == RemotePasswordCheck.LockedOut)
                        {
                            await TurnAwayLockedOutViewerAsync(remoteConn, sessionId, lockedFor);
                            return;
                        }

                        await SendLockedAsync(force: true);
                        return;
                    }

                    await SendLockedAsync();
                    return;
                }

                // The receive loop forwards __PIN__: frames so the verifier
                // above can consume them while locked. Once authorized, a
                // stray one must be dropped here — routing it would type the
                // user's PIN into the TUI as keystrokes.
                if (TerminalControlProtocol.IsPinResponseFrame(bytes))
                {
                    Log.Warning("[PIN] Dropped stray PIN frame after authorization");
                    return;
                }

                await NotifyRemoteTakeoverAsync("input");
                await TerminalIoRouter.RouteInputAsync(
                    _stateService,
                    terminal,
                    sessionId,
                    bytes,
                    TerminalIoSource.RemoteWebUi,
                    CancellationToken.None);
            }
            finally
            {
                takeoverGate.Release();
            }
        }

        async Task HandleRemoteReplayRequestAsync()
        {
            try
            {
                await takeoverGate.WaitAsync(CancellationToken.None);
                try
                {
                    // A replay request is a new viewer (or an overflow resync of this one): it
                    // asks for resize snapshots again once it has this snapshot, if it wants them.
                    resizeSnapshotsRequested = false;
                    if (!IsRemoteViewerAuthorized(out _))
                    {
                        await SendLockedAsync();
                        return;
                    }

                    // A replay request is the "a remote viewer attached / woke up" marker. Logged
                    // once authorized: a locked viewer's requests cause nothing, and logging each
                    // one would let it fill the log (VIBE-316).
                    Log.Information(
                        "[Remote] Replay requested by remote viewer for session {SessionId}",
                        sessionId);
                    await NotifyRemoteTakeoverAsync("replay");
                    // Atomic snapshot delivery: PushSnapshotTo captures emulator state
                    // and hands it to the already-subscribed remote consumer under the
                    // terminal's subscriber lock, so no live bytes can interleave. The
                    // snapshot begins with ED2 + ED3 + cursor home so whatever the remote
                    // had on screen is wiped and rebuilt from ground truth. Only the newest
                    // history that fits under the relay's message limit is sent (VIBE-177).
                    remoteGrid = terminal.PushSnapshotTo(remoteOutputConsumer, TerminalControlProtocol.MaxMessageBytes);
                }
                finally
                {
                    takeoverGate.Release();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[Remote] Failed to handle replay request");
            }
        }

        async Task HandleRemoteResizeAsync(int cols, int rows)
        {
            try
            {
                await takeoverGate.WaitAsync(CancellationToken.None);
                try
                {
                    // Resize reaches the real PTY (reflow, and the child sees
                    // the new dimensions) just like input does, so it rides
                    // the same authorization gate.
                    if (!IsRemoteViewerAuthorized(out _))
                    {
                        await SendLockedAsync();
                        return;
                    }

                    // Logged once authorized, but before the same-size early-return and the
                    // local-viewer authority gate, both of which can swallow it silently.
                    // Session b92fb476 was resized over this path with zero log evidence;
                    // "did anything remote touch this session" must be answerable from the
                    // log alone. A locked viewer's resize touches nothing (VIBE-316).
                    Log.Information(
                        "[Remote] Resize request from remote viewer: {Cols}x{Rows} for session {SessionId}",
                        cols, rows, sessionId);
                    TerminalResizeCoordinator.ApplyResize(
                        terminal,
                        _stateService,
                        sessionId,
                        cols,
                        rows,
                        TerminalIoSource.RemoteWebUi);
                }
                finally
                {
                    takeoverGate.Release();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[Remote] Failed to resize PTY to {Cols}x{Rows}", cols, rows);
            }
        }

        async Task HandleRemoteCommandAsync(string command, string? payload)
        {
            try
            {
                await takeoverGate.WaitAsync(CancellationToken.None);
                try
                {
                    // __cmd__ frames feed session activity state and the
                    // ITerminalIoObserver hook pipeline — same trust boundary
                    // as input, so same gate. The command/payload are NOT
                    // logged here: they're attacker-controlled while locked.
                    if (!IsRemoteViewerAuthorized(out _))
                    {
                        await SendLockedAsync();
                        return;
                    }

                    if (string.Equals(command, TerminalControlProtocol.EscapeCommandName, StringComparison.Ordinal))
                    {
                        if (!TerminalControlProtocol.IsEscapeCommand(command, payload))
                            return;

                        await NotifyRemoteTakeoverAsync("input");
                        await TerminalIoRouter.RouteEscapeKeyAsync(
                            _stateService, terminal, sessionId, TerminalIoSource.RemoteWebUi);
                        return;
                    }

                    // Viewer protocol, not something the user did: not recorded as a command.
                    if (string.Equals(command, TerminalControlProtocol.ResizeSnapshotsCommandName, StringComparison.Ordinal))
                    {
                        if (payload is not null)
                            return;

                        resizeSnapshotsRequested = true;
                        // A resize between the viewer's last snapshot and this request was not sent.
                        if (remoteGrid != (terminal.Cols, terminal.Rows))
                            ScheduleResizeSnapshot();
                        return;
                    }

                    _stateService.RecordRemoteCommand(sessionId, command, payload, TerminalIoSource.RemoteWebUi);
                }
                finally
                {
                    takeoverGate.Release();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[Remote] Failed to handle custom command {Command}", command);
            }
        }

        async Task HandleRemoteBrowserDisconnectedAsync()
        {
            // Failures are logged by LogIfFailedAsync, where this handler is subscribed.
            await takeoverGate.WaitAsync(CancellationToken.None);
            try
            {
                System.Threading.Volatile.Write(
                    ref remoteViewerAuthorized,
                    RemoteViewerLock.Initial);
                remoteTakeoverNotified = false;
                lockPromptSent = false;
                resizeSnapshotsRequested = false;
                // The password budget is machine-wide (RemotePinLockout): a disconnect
                // cannot refill it.
            }
            finally
            {
                takeoverGate.Release();
            }

            Log.Information("[VibeRails] Remote viewer disconnected");

            // Restore the native terminal title bar now that the remote viewer is gone.
            terminal.PublishOutput(
                System.Text.Encoding.UTF8.GetBytes($"\u001b]0;{sessionTitle}\u0007"));
        }

        async Task HandleRemoteReconnectedAsync()
        {
            try
            {
                // The relay socket dropped and was re-established. The browser
                // viewer (if any) lost its pairing during the gap, so treat the
                // reconnect as a brand-new viewer: re-lock behind the PIN and
                // force a fresh lock prompt. A correct PIN re-pushes the snapshot
                // via the normal input path.
                await takeoverGate.WaitAsync(CancellationToken.None);
                try
                {
                    System.Threading.Volatile.Write(
                        ref remoteViewerAuthorized,
                        RemoteViewerLock.Initial);
                    remoteTakeoverNotified = false;
                    lockPromptSent = false;
                    resizeSnapshotsRequested = false;
                    // The password budget is machine-wide (RemotePinLockout): forcing the
                    // relay socket to drop and re-establish cannot refill it.
                }
                finally
                {
                    takeoverGate.Release();
                }

                // Always the lock prompt, never an unprompted snapshot: without a
                // PIN the viewer simply stays locked.
                await SendLockedAsync(force: true);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[Remote] Failed to handle reconnect");
            }
        }

        // The screen only, without history: the asking viewer keeps none, and a full snapshot
        // repeated after every resize would grow with the scrollback.
        async Task PushResizeSnapshotAsync()
        {
            try
            {
                if (terminal.HasExited)
                    return;

                // A program repaints inside a synchronized-output frame after a resize; never
                // send half of one. Waited for outside the gate, so input is not held up.
                await TerminalResizeCoordinator.WaitForSyncOutputToEndAsync(terminal, CancellationToken.None);
                await takeoverGate.WaitAsync(CancellationToken.None);
                try
                {
                    // Re-checked under the gate: while the burst settled the viewer may have
                    // been replaced, locked or sent a replay snapshot at the new size.
                    if (terminal.HasExited || !resizeSnapshotsRequested || !IsRemoteViewerAuthorized(out _)
                        || remoteGrid == (terminal.Cols, terminal.Rows))
                        return;

                    var previous = remoteGrid;
                    remoteGrid = terminal.PushScreenSnapshotTo(remoteOutputConsumer);
                    Log.Information(
                        "[Remote] Sent the remote viewer the screen at {Cols}x{Rows} after a resize (it had {OldCols}x{OldRows}) for session {SessionId}",
                        remoteGrid.Cols, remoteGrid.Rows, previous.Cols, previous.Rows, sessionId);
                }
                finally
                {
                    takeoverGate.Release();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[Remote] Failed to send the remote viewer the resized screen");
            }
        }

        remoteConn.OnInputReceived += bytes =>
        {
            // Which viewer sent it, read now: by the time its handler holds the gate that
            // viewer may be gone (VIBE-316).
            var epoch = System.Threading.Volatile.Read(ref viewerEpoch);
            _ = LogIfFailedAsync(HandleRemoteInputAsync(bytes, epoch), "[Remote] Failed to handle remote input");
        };
        remoteConn.OnResizeRequested += (cols, rows) =>
            _ = HandleRemoteResizeAsync(cols, rows);
        remoteConn.OnCommandReceived += (command, payload) =>
            _ = HandleRemoteCommandAsync(command, payload);
        remoteConn.OnReplayRequested += () =>
        {
            _ = HandleRemoteReplayRequestAsync();
        };
        // Each of these ends the viewer. ForgetViewer runs on the relay's own thread before
        // anything else (VIBE-316): the viewer used to stay unlocked until its handler got the
        // gate, and output produced meanwhile was forwarded, also to the next socket.
        remoteConn.OnBrowserDisconnected += () =>
        {
            ForgetViewer();
            _ = LogIfFailedAsync(HandleRemoteBrowserDisconnectedAsync(), "[Remote] Failed to process remote browser disconnect");
        };
        remoteConn.OnDisconnected += ForgetViewer;
        remoteConn.OnReconnected += () =>
        {
            ForgetViewer();
            _ = HandleRemoteReconnectedAsync();
        };
    }

    private enum RemotePasswordCheck { Verified, Wrong, LockedOut }

    /// <summary>
    /// Charges the machine-wide budget, then checks the password (VIBE-316). LockedOut: the budget
    /// was already spent and nothing was checked, or this was the last guess and it was wrong;
    /// <c>LockedFor</c> says how long remote unlocking stays locked. The caller drops frames
    /// queued by a departed viewer before calling this method.
    /// </summary>
    private static (RemotePasswordCheck Check, TimeSpan LockedFor) CheckRemotePassword(
        byte[] frame, Func<string, bool> verifyPin, RemotePinLockout pinLockout)
    {
        var guess = pinLockout.TryBeginGuess();
        if (!guess.Allowed)
            return (RemotePasswordCheck.LockedOut, guess.LockedFor);
        if (VerifyRemoteCredential(frame, verifyPin))
        {
            pinLockout.Succeeded();
            return (RemotePasswordCheck.Verified, TimeSpan.Zero);
        }
        if (guess.LockedFor > TimeSpan.Zero)
            return (RemotePasswordCheck.LockedOut, guess.LockedFor);
        Log.Warning("[PIN] Remote PIN rejected");
        return (RemotePasswordCheck.Wrong, TimeSpan.Zero);
    }

    /// <summary>
    /// The machine-wide password budget is spent: no guess is checked until the lockout ends. The
    /// viewer is sent away; the terminal and its relay socket stay, so the owner can come back once
    /// it is over (VIBE-316).
    /// </summary>
    private static async Task TurnAwayLockedOutViewerAsync(IRemoteTerminalConnection remoteConn, string sessionId, TimeSpan remaining)
    {
        var wait = remaining.TotalMinutes <= 90
            ? $"{Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes))} minutes"
            : $"{(int)Math.Ceiling(remaining.TotalHours)} hours";
        Log.Warning("[PIN] Remote unlocking is locked out on this computer for {Wait}; turned the viewer of session {SessionId} away",
            wait, sessionId);
        await remoteConn.SendControlAsync(TerminalControlProtocol.BuildDisconnectBrowserCommand(
            $"Too many failed password attempts. Try again in {wait}"));
    }

    private static async Task LogIfFailedAsync(Task handler, string failure)
    {
        try
        {
            await handler;
        }
        catch (Exception ex)
        {
            Log.Error(ex, failure);
        }
    }

    private static async Task InvokeTakeoverCallbackAsync(Func<string, Task>? onRemoteTakeoverAuthorized, string trigger)
    {
        if (onRemoteTakeoverAuthorized == null)
            return;

        try
        {
            await onRemoteTakeoverAuthorized(trigger);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Terminal] Remote takeover callback failed");
        }
    }

    private static bool VerifyRemoteCredential(byte[] frame, Func<string, bool> verifyPin)
    {
        var payload = frame.AsSpan(TerminalControlProtocol.PinResponse.Length);
        // A UTF-16 character occupies at most three UTF-8 bytes. Check before decoding;
        // malformed and oversized responses still consume an attempt, but never reach hashing.
        if (payload.Length is 0 or > RemoteConfig.MaxCredentialLength * 3) return false;
        try
        {
            var credential = new System.Text.UTF8Encoding(false, true).GetString(payload);
            return RemoteConfig.IsCredentialWithinBounds(credential) && verifyPin(credential);
        }
        catch (System.Text.DecoderFallbackException)
        {
            return false;
        }
    }

    internal void PublishAgentSessionClosed(string sessionId) => _appEventBus.Publish(
        "agent_session_closed", new AgentSessionClosedPayload(sessionId),
        AppJsonSerializerContext.Default.AgentSessionClosedPayload);

    /// <summary>
    /// Finalizes a session created by <see cref="CreateSessionAsync"/> when the caller owns the
    /// terminal's lifetime (the CLI and Job paths, which never register with
    /// <c>TerminalSessionService</c>). Drains and disposes the session's output writer and input
    /// accumulator, stamps EndedUTC / exit code, drops the shared per-session state, and tears down
    /// remote bookkeeping. Skipping this leaks process-lifetime state for every session created.
    /// </summary>
    public async Task CompleteSessionAsync(string sessionId, int exitCode)
    {
        TerminalResizeCoordinator.ClearSession(sessionId);
        // Before the session is stamped complete: on the Job path this is the last thing that runs
        // inside the run, so "the agent finished" steps must land before the run is marked done.
        await RunPostStepsAsync(sessionId, exitCode, CancellationToken.None);
        await _stateService.CompleteSessionAsync(sessionId, exitCode);
        await VibeRails.Services.Launches.LaunchExecution.CompleteSessionAsync(sessionId, exitCode);
    }

    /// <summary>
    /// Runs the environment's post-exit steps for a session that has ended, if it registered any.
    /// Idempotent, and every caller waits for the same run: the first call removes the context and
    /// owns the run; a call that arrives while it is in flight awaits that run instead of returning
    /// at once. The two callers that own a session's end (exit cleanup, and an explicit stop or
    /// agent completion) can therefore both call it without double-firing, and neither announces
    /// the session closed while its steps are still running.
    ///
    /// Deliberately NOT hung off <c>terminal.Exited</c>. That is a synchronous
    /// <c>EventHandler&lt;int&gt;</c>, and on the Job path JobRunner finishes and the process exits
    /// immediately after it fires — async work started there would be killed mid-flight.
    /// </summary>
    public async Task RunPostStepsAsync(string sessionId, int exitCode, CancellationToken ct = default)
    {
        PostStepContext? context;
        Task? inFlight = null;
        TaskCompletionSource? owned = null;
        lock (s_postStepLock)
        {
            if (s_postStepContexts.TryRemove(sessionId, out context))
            {
                owned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                s_postStepRuns[sessionId] = owned.Task;
            }
            else
            {
                s_postStepRuns.TryGetValue(sessionId, out inFlight);
            }
        }

        if (owned is null)
        {
            if (inFlight is not null) await inFlight;
            ReleaseWorktreeLease(sessionId);
            return;
        }

        try
        {
            await RunPostStepsCoreAsync(sessionId, exitCode, context!, ct);
        }
        finally
        {
            ReleaseWorktreeLease(sessionId);
            lock (s_postStepLock) s_postStepRuns.Remove(sessionId);
            owned.SetResult();
        }
    }

    private static void ReleaseWorktreeLease(string sessionId)
    {
        if (s_worktreeLeases.TryRemove(sessionId, out var lease)) lease.Dispose();
        if (s_decoyLeases.TryRemove(sessionId, out var decoys)) decoys.Dispose();
    }

    private async Task PlantDecoysAsync(
        string sessionId, LLM llm, string workDir, PreparedTerminalSession prepared, CancellationToken ct)
    {
        if (_decoys is null || llm == LLM.Shell || !PlantsDecoys()) return;
        try
        {
            // A direct OpenCode model (including Kimi) can only plant after its hook loads.
            var lease = prepared.ModelProxied ? await _decoys.AcquireAsync(workDir, ct, sessionId)
                : prepared.OpenCodeStandalone ? _decoys.WatchOpenCode(prepared.Environment, sessionId,
                    workDir, LlmParser.ToWireName(llm), _appEventBus)
                : null;
            if (lease is not null) s_decoyLeases[sessionId] = lease;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "[Decoys] Could not plant decoy credentials for {WorkDir}; the session starts without them", workDir);
        }
    }

    /// <summary>
    /// Whether a new terminal gets decoy credentials (<see cref="Settings.DecoyCredentials"/>, default
    /// off). Read per start, never cached. A file that cannot be read means the default.
    /// </summary>
    internal bool PlantsDecoys()
    {
        try
        {
            return _loadSettings().DecoyCredentials;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Terminal] Could not read the decoy credentials setting; not planting decoys");
            return false;
        }
    }

    private async Task RunPostStepsCoreAsync(string sessionId, int exitCode, PostStepContext context, CancellationToken ct)
    {
        Log.Information(
            "[Steps] Running post-exit steps for session {SessionId} (environment {EnvironmentId}, exit code {ExitCode})",
            sessionId,
            context.EnvironmentId,
            exitCode);

        try
        {
            var summary = await _stepRunner.RunPhaseAsync(
                context.EnvironmentId,
                EnvironmentStepPhase.PostExit,
                context.WorkingDirectory,
                cancellationToken: ct);

            if (!summary.Success)
            {
                // Nothing is left to abort — the session is already over — so a failed post-step is
                // reported and nothing more. The step's own window stays open with the error.
                PublishStepFailure(sessionId, context.EnvironmentName, EnvironmentStepPhase.PostExit, summary);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Steps] Post-exit steps failed for session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// CreateSessionAsync is handed an environment <em>name</em>, so the id the steps are keyed by
    /// has to be resolved here. The exact (name, LLM) unique key first; a name-only fallback covers
    /// launches that name an environment belonging to a different CLI row, which is what every
    /// other environment lookup in the app does.
    /// </summary>
    private async Task<int?> ResolveEnvironmentIdAsync(LLM llm, string? envName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(envName))
            return null;

        try
        {
            var environment = await _repository.GetEnvironmentByNameAndLlmAsync(envName, llm, ct)
                ?? await _repository.FindEnvironmentByNameAsync(envName, ct);
            return environment?.Id;
        }
        catch (Exception ex)
        {
            // A launch must not die because the steps lookup did. No id means no steps, which is
            // exactly the behaviour every environment had before steps existed.
            Log.Warning(ex, "[Steps] Could not resolve environment '{EnvironmentName}' for step lookup", envName);
            return null;
        }
    }

    /// <summary>
    /// Every step already opens a visible window, so the user can see what happened. What they
    /// cannot see is why the tab never started — that is what this event is for. It rides
    /// IAppEventBus, which TerminalTabHostService already relays from tab children to the parent
    /// and on to the browser.
    /// </summary>
    private void PublishStepFailure(
        string sessionId,
        string? environmentName,
        EnvironmentStepPhase phase,
        StepRunSummary summary)
    {
        try
        {
            _appEventBus.Publish(
                "environment_step_failed",
                new EnvironmentStepFailedPayload(
                    sessionId,
                    environmentName,
                    (int)phase,
                    summary.FailedStep?.DisplayName ?? "(unknown step)",
                    summary.FailedResult?.ExitCode ?? -1,
                    summary.FailedResult?.TimedOut ?? false,
                    summary.FailureMessage),
                AppJsonSerializerContext.Default.EnvironmentStepFailedPayload);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Steps] Could not publish the step-failure event for session {SessionId}", sessionId);
        }
    }

    // TODO: re-enable once the interactive alerting layer is in place to notify
    // the local user when a remote viewer connects. Until then, remote access
    // for native CLI sessions is disabled regardless of config.
    // Web terminal sessions are unaffected — they pass isNativeCli: false.
    private const bool _nativeRemoteEnabled = false;

    private static bool ShouldEnableRemote(bool keepLocal, bool isNativeCli)
    {
        if (isNativeCli && !_nativeRemoteEnabled)
            return false;

        // An Automation tab asks for this (JobTerminalTabLauncher, StartTerminalRequest.MakeRemote
        // false): nobody watches it, so nobody may attach to it remotely (VIBE-316).
        if (keepLocal)
            return false;

        // RemoteConfig.IsEnabled is the single source of truth: remote access on, an API key
        // set, AND a PIN configured. Gate session enablement on the PIN here too — not just at
        // settings-save time. Otherwise clearing the PIN (DELETE /settings/pin leaves
        // RemoteAccess on) would keep serving remote sessions with remoteViewerAuthorized == 1,
        // i.e. no lock screen at all.
        return RemoteConfig.SafeIsRemoteEnabled(static () => RemoteConfig.IsEnabled);
    }

    /// <summary>
    /// CLI path: creates terminal, wires Console I/O, blocks until exit.
    /// </summary>
    public async Task<int> RunCliAsync(LLM llm, string workDir, string? envName, string[]? extraArgs, CancellationToken ct)
    {
        var (terminal, sessionId, _) = await CreateSessionAsync(llm, workDir, envName, extraArgs, ct, isNativeCli: true);
        var exitCode = 0;

        await using (terminal)
        {
            // Set input mode before the CLI can enable mouse/focus/paste reporting on the console.
            using var rawInput = UnixConsoleInput.OpenConsole();
            // Wire up console output
            terminal.Subscribe(new ConsoleOutputConsumer());

            // Start the read loop
            terminal.StartReadLoop();

            // Console input loop (blocks until cancelled or PTY exits)
            try
            {
                await ConsoleInputLoopAsync(
                    terminal,
                    sessionId,
                    rawInput,
                    modifiedEnterAsLineFeed: llm is LLM.Codex or LLM.Antigravity,
                    ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Error(ex, "[Terminal] Terminal error");
                exitCode = 1;
            }

            try { exitCode = terminal.ExitCode; } catch { }
        }

        if (terminal.AgentCompletionReason is { } completionReason)
            _stateService.RecordAgentSessionEnd(sessionId, completionReason);
        await CompleteSessionAsync(sessionId, exitCode);
        return exitCode;
    }

    /// <summary>
    /// CLI + Web concurrent path: creates terminal, wires Console I/O,
    /// registers with TerminalSessionService so web viewers can connect.
    /// </summary>
    public async Task<int> RunCliWithWebAsync(
        LLM llm, string workDir, string? envName, string[]? extraArgs,
        ITerminalSessionService sessionService, bool keepLocal = false, CancellationToken ct = default,
        string? initialUserInput = null, string? initialPrompt = null, string? jobRunId = null,
        Action<string>? onSessionCreated = null, bool authorizeBoardTools = false,
        string? contextBoardId = null, string? contextProjectPath = null, bool contextIncluded = false,
        VibeRails.Services.Launches.LaunchExecution? launch = null, VibeRails.DB.SessionStart? start = null)
    {
        var (terminal, sessionId, remoteConn) = await CreateSessionAsync(
            llm,
            workDir,
            envName,
            extraArgs,
            ct,
            keepLocal: keepLocal,
            isNativeCli: true,
            initialPrompt: initialPrompt,
            initialUserInput: initialUserInput,
            jobRunId: jobRunId,
            authorizeBoardTools: authorizeBoardTools,
            contextBoardId: contextBoardId,
            contextProjectPath: contextProjectPath,
            contextIncluded: contextIncluded,
            title: launch?.Run.Snapshot.Context.SessionTitle ?? launch?.Run.Snapshot.Preset?.Name,
            launch: launch,
            start: start,
            onRemoteTakeoverAuthorized: trigger =>
            {
                // Native CLI coexists with remote viewer — both can run concurrently.
                // The connect/disconnect notifications are published to the PTY via
                // NotifyRemoteTakeoverAsync / HandleRemoteBrowserDisconnectedAsync.
                // Only the local web UI viewer (if any) is disconnected so the remote
                // browser gets exclusive web access.
                Log.Information(
                    "[Terminal] Remote viewer authorized via {Trigger} — disconnecting local web viewer",
                    trigger);
                return sessionService.DisconnectLocalViewerAsync("Session taken over by remote viewer");
            });
        var exitCode = 0;
        // Job runs need the session id to link the run to its recording; surfaced here rather than
        // via a return value so the CLI path's signature stays unchanged for every other caller.
        onSessionCreated?.Invoke(sessionId);

        await using (terminal)
        {
            using var rawInput = UnixConsoleInput.OpenConsole();
            // This path is always a real Environment/Automation window, so the PTY renders into
            // its own host console.
            terminal.Subscribe(new ConsoleOutputConsumer());

            // Automation inactivity is deliberately based only on bytes read from the PTY. This
            // subscription happens after CreateSessionAsync's synthetic title publication and
            // before StartReadLoop, so title/snapshot output cannot keep a Job alive while every
            // real PTY byte is observed.
            if (jobRunId is not null)
                terminal.Subscribe(_automationConsumer.RegisterSession(sessionId));

            if (remoteConn != null)
            {
                Log.Information("[Terminal] Remote connection established — native CLI coexists with remote viewer");
            }
            else
            {
                Log.Information("[Terminal] No remote connection — local disconnect handler NOT wired");
            }

            terminal.StartReadLoop();

            // Register so web UI can find this terminal
            sessionService.RegisterExternalTerminal(terminal, sessionId, workDir);
            launch?.Watch(() =>
            {
                terminal.KillProcessTree();
                return Task.CompletedTask;
            });

            try
            {
                await ConsoleInputLoopAsync(
                    terminal,
                    sessionId,
                    rawInput,
                    modifiedEnterAsLineFeed: llm is LLM.Codex or LLM.Antigravity,
                    ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Error(ex, "[Terminal] Terminal error");
                exitCode = 1;
            }
            finally
            {
                if (jobRunId is not null && _automationConsumer.IdleShutdownRequested)
                    KillAutomationTerminalProcessTree(terminal);

                await sessionService.UnregisterTerminalAsync();
            }

            try { exitCode = terminal.ExitCode; } catch { }
        }

        if (terminal.AgentCompletionReason is { } completionReason)
            _stateService.RecordAgentSessionEnd(sessionId, completionReason);
        await CompleteSessionAsync(sessionId, exitCode);
        return exitCode;
    }

    private static void KillAutomationTerminalProcessTree(Terminal terminal)
    {
        // Idle completion owns this PTY. On Windows its nested process job includes the CLI,
        // MCP and git descendants, but excludes the reusable tab host. Stop that exact group
        // before finalizing the session; other platforms retain their existing PTY semantics.
        try
        {
            terminal.KillProcessTree();
        }
        catch (InvalidOperationException)
        {
            // The PTY process exited naturally between the idle signal and teardown.
        }
        catch (Exception ex)
        {
            // JobRunner's bounded idle fallback still kills the host tree if cooperative teardown
            // cannot finish. Keep this path non-throwing so session finalization can proceed.
            Log.Warning(ex, "[Jobs] Could not terminate idle Automation terminal process tree");
        }
    }

    /// <summary>
    /// Native console → PTY write loop. macOS and Linux preserve raw terminal bytes; Windows
    /// retains Console.ReadKey and semantic key translation.
    /// </summary>
    private async Task ConsoleInputLoopAsync(
        Terminal terminal,
        string sessionId,
        UnixConsoleInput? rawInput,
        bool modifiedEnterAsLineFeed,
        CancellationToken ct)
    {
        // Seeded from the geometry the PTY was actually created at, not from null. An unseeded
        // first comparison always differs, so every native session opened with a resize it did not
        // need: the same size re-applied to the PTY, a resize frame pushed at any web viewer, and a
        // SIGWINCH landing on a CLI that has only just started drawing. Reading it from the terminal
        // once is safe — the loop compares host-console reads from here on, so a web viewer resizing
        // this PTY still cannot pull the native window's tracked size with it.
        NativeConsoleSize? lastObservedSize = new(terminal.Cols, terminal.Rows);

        // The key loop only waits when no key is pending, so a paste or a held-down key drives it as
        // fast as the console yields characters. The geometry probe is a syscall, and a window
        // cannot be dragged faster than a person can drag it, so it keeps its own cadence instead of
        // riding the input rate.
        var geometryClock = System.Diagnostics.Stopwatch.StartNew();
        var nextGeometryCheck = TimeSpan.Zero;
        var inputBuffer = rawInput is null ? null : new byte[4096];

        while (!ct.IsCancellationRequested && !terminal.HasExited)
        {
            if (geometryClock.Elapsed >= nextGeometryCheck)
            {
                nextGeometryCheck = geometryClock.Elapsed + GeometryPollInterval;

                if (NativeConsoleGeometry.TryGetSize(out var currentSize)
                    && currentSize != lastObservedSize)
                {
                    // Track only real host-console changes. A web viewer may resize this externally
                    // owned PTY while the native window remains unchanged; repeatedly comparing the
                    // PTY size itself would make the two viewers fight over geometry every 50 ms.
                    lastObservedSize = currentSize;
                    try
                    {
                        TerminalResizeCoordinator.ApplyResize(
                            terminal,
                            _stateService,
                            sessionId,
                            currentSize.Cols,
                            currentSize.Rows,
                            TerminalIoSource.LocalCli);
                        Log.Debug(
                            "[Terminal] Synchronized native console resize to {Cols}x{Rows}",
                            currentSize.Cols,
                            currentSize.Rows);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(
                            ex,
                            "[Terminal] Failed to synchronize native console resize to {Cols}x{Rows}",
                            currentSize.Cols,
                            currentSize.Rows);
                    }
                }
            }

            if (rawInput is not null)
            {
                var count = rawInput.ReadAvailable(inputBuffer!);
                if (count == 0)
                    await Task.Delay(50, ct);
                else
                    await TerminalIoRouter.RouteInputAsync(
                        _stateService, terminal, sessionId, inputBuffer!.AsMemory(0, count),
                        TerminalIoSource.LocalCli, ct);
                continue;
            }

            if (Console.IsInputRedirected || !Console.KeyAvailable)
            {
                await Task.Delay(50, ct);
                continue;
            }

            var key = Console.ReadKey(intercept: true);
            if (modifiedEnterAsLineFeed && KeyTranslator.IsUnmodifiedEscape(key))
            {
                await TerminalIoRouter.RouteEscapeKeyAsync(
                    _stateService, terminal, sessionId, TerminalIoSource.LocalCli, ct);
                continue;
            }
            var input = KeyTranslator.TranslateKey(key, modifiedEnterAsLineFeed);
            if (!string.IsNullOrEmpty(input))
            {
                await TerminalIoRouter.RouteInputAsync(
                    _stateService,
                    terminal,
                    sessionId,
                    input,
                    TerminalIoSource.LocalCli,
                    ct);
            }
        }
    }

    private static string ResolveSessionTitle(string workingDirectory, string? requestedTitle)
    {
        var title = string.IsNullOrWhiteSpace(requestedTitle)
            ? GetFolderName(workingDirectory)
            : requestedTitle.Trim();

        return StripTitleControlChars(title);
    }

    private static string GetFolderName(string workingDirectory)
    {
        try
        {
            var trimmed = Path.TrimEndingDirectorySeparator(workingDirectory);
            var name = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(name) ? workingDirectory : name;
        }
        catch
        {
            return string.IsNullOrWhiteSpace(workingDirectory) ? "Terminal" : workingDirectory;
        }
    }

    private static string StripTitleControlChars(string title)
    {
        var clean = new string(title.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(clean) ? "Terminal" : clean;
    }
}
