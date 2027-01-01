using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Serilog;
using Pty.Net.Windows;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Interfaces;
using VibeRails.Services.AgentTools;
using VibeRails.Services.PythonScripts;
using VibeRails.Services.Workspaces;
using VibeRails.Utils;

namespace VibeRails.Services.Terminal;

public sealed class TerminalTabHostService : ITerminalTabHostService, IAsyncDisposable
{
    private const int StartupTimeoutSeconds = 30;
    private const int HealthAttempts = 30;
    private const int HealthDelayMs = 500;

    // Teardown runs without the caller's token (see TerminateChildAsync), so the graceful stop
    // needs a bound of its own rather than HttpClient's 100-second default. A child that cannot
    // answer within this is one the hard kill below is for.
    private static readonly TimeSpan GracefulStopRequestTimeout = TimeSpan.FromSeconds(5);

    private sealed record TerminalChildProcess(
        string TabId,
        Process Process,
        int Port,
        string BootstrapUrl,
        string SessionToken,
        string TabToken,
        DateTime CreatedUtc,
        AutomationTabState? Automation = null)
    {
        /// <summary>The view that draws this tab itself (VIBE-159); null for an ordinary tab.</summary>
        public string? Owner { get; init; }
        public WindowsProcessJob? Job { get; init; }
        public AutomationTabState? Automation { get; set; } = Automation;
        public SemaphoreSlim SessionGate { get; } = new(1, 1);
        public string? LastStartedSessionId { get; set; }
        public bool HasUnconfirmedStart { get; set; }
        public bool StartRequested { get; set; }
        public HashSet<string> PendingAgentClosures { get; } = new(StringComparer.Ordinal);
    }

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILocalClientTracker _localClientTracker;
    private readonly IAppEventBus _appEventBus;
    private readonly ILocalToolApiContext _toolApiContext;
    private readonly ITokenSavingsStore _tokenSavings;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DesktopClose? _desktopClose;
    private readonly SemaphoreSlim _createGate = new(1, 1);
    private readonly CancellationTokenSource _agentCloseRetriesCts = new();
    private readonly Lock _lock = new();
    private readonly Dictionary<string, TerminalChildProcess> _tabs = new(StringComparer.Ordinal);
    // Delete removes a host from the registry before its child finishes the graceful stop.
    private int _tabsStopping;
    private readonly Dictionary<string, CancellationTokenSource> _tabRelayCts = new(StringComparer.Ordinal);
    private readonly string _launchDirectory;
    private readonly string _tabsOwnerId;
    private bool _tabsOwnerAcquired;
    /// <summary>Under <see cref="_lock"/>: another dashboard is replacing this one (TryBeginReplacementAsync).</summary>
    private bool _replacementAdmitted;

    public int MaxTabs => 100;

    /// <summary>
    /// The client for every request to a tab's process. Those requests go to 127.0.0.1 and carry
    /// the child's session and tab tokens and the root's tool contact, so they never use a proxy:
    /// with <c>HTTP_PROXY</c> set and no loopback <c>NO_PROXY</c>, .NET would send them to it
    /// (VIBE-316). No redirects and no cookies, as for every credential client.
    /// </summary>
    internal const string ChildHttpClientName = "terminal-tab-child";

    internal static HttpMessageHandler CreateChildHttpMessageHandler() => new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
    };

    public TerminalTabHostService(
        IHttpClientFactory httpClientFactory,
        ILocalClientTracker localClientTracker,
        IAppEventBus appEventBus,
        ILocalToolApiContext toolApiContext,
        ITokenSavingsStore tokenSavings,
        IServiceScopeFactory scopeFactory,
        DesktopClose? desktopClose = null)
    {
        _httpClientFactory = httpClientFactory;
        _localClientTracker = localClientTracker;
        _appEventBus = appEventBus;
        _toolApiContext = toolApiContext;
        _tokenSavings = tokenSavings;
        _scopeFactory = scopeFactory;
        _desktopClose = desktopClose;
        _launchDirectory = Directory.GetCurrentDirectory();
        _tabsOwnerId = $"terminal-tabs:{Environment.ProcessId}";
    }

    public async Task<IReadOnlyList<TerminalTabStatusResponse>> ListTabsAsync(CancellationToken cancellationToken = default)
    {
        TerminalChildProcess[] snapshot;
        lock (_lock)
        {
            snapshot = _tabs.Values.OrderBy(t => t.CreatedUtc).ToArray();
        }

        if (snapshot.Length == 0)
        {
            return [];
        }

        var tasks = snapshot.Select(child => BuildTabStatusAsync(child, cancellationToken)).ToArray();
        var statuses = await Task.WhenAll(tasks);
        return statuses.OrderBy(t => t.CreatedUTC).ToArray();
    }

    public async Task<TerminalTabStatusResponse> CreateTabAsync(CancellationToken cancellationToken = default)
        => await CreateTabCoreAsync(cancellationToken);

    /// <inheritdoc />
    public Task<TerminalTabStatusResponse> CreateLaunchTabAsync(
        string runId, string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return CreateTabCoreAsync(cancellationToken, new AutomationTabState(runId, name, savedLaunch: true));
    }

    public async Task<TerminalTabStatusResponse> CreateTabAsync(string? owner, CancellationToken cancellationToken = default)
        => await CreateTabCoreAsync(cancellationToken, owner: NormalizeOwner(owner));

    /// <summary>The longest owner label a view may attach to its tab.</summary>
    internal const int MaxOwnerLength = 200;

    /// <summary>
    /// An owner is a label the browser chose, echoed back in the tab list and never interpreted
    /// by the server. Bound it and refuse control characters so it cannot carry anything else.
    /// </summary>
    internal static string? NormalizeOwner(string? owner)
    {
        if (string.IsNullOrWhiteSpace(owner)) return null;
        var trimmed = owner.Trim();
        if (trimmed.Length > MaxOwnerLength)
            throw new ArgumentException($"A terminal tab owner is at most {MaxOwnerLength} characters.", nameof(owner));
        if (trimmed.Any(char.IsControl))
            throw new ArgumentException("A terminal tab owner cannot contain control characters.", nameof(owner));
        return trimmed;
    }

    public Task<TerminalTabStatusResponse> CreateAutomationTabAsync(
        string runId, string automationName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(automationName);
        return CreateTabCoreAsync(cancellationToken, new AutomationTabState(runId, automationName));
    }

    /// <inheritdoc />
    public Task<TerminalTabStatusResponse> CreateAgentReviewTabAsync(
        string reviewId, string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        // The state is attached before the host is listed, so no tab list ever shows it as an ordinary tab.
        return CreateTabCoreAsync(cancellationToken, new AutomationTabState(reviewId, name, sessionOnly: true));
    }

    /// <summary>
    /// Opens a plain shell tab and starts VibeRails' narrowly scoped interactive-script helper
    /// inside it. The helper performs the final signature/hash check and launches the verified
    /// bytes attached to the PTY; no generic command text crosses the browser API.
    /// </summary>
    public async Task<TerminalTabStatusResponse> CreatePythonScriptTabAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var scripts = scope.ServiceProvider.GetRequiredService<IPythonScriptService>();
        var canonicalName = await scripts.ValidateRunnableAsync(name, cancellationToken);
        var script = (await scripts.GetStatusAsync(cancellationToken)).Scripts
            .FirstOrDefault(item => item.Id == canonicalName || item.Name == canonicalName);
        var scriptsDirectory = script != null ? Path.GetDirectoryName(script.Path)! : scripts.GetScriptsDirectory();
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
            throw new InvalidOperationException("Unable to determine the VibeRails executable path.");

        TerminalTabStatusResponse? tab = null;
        try
        {
            tab = await CreateTabCoreAsync(cancellationToken);

            var session = await StartSessionAsync(
                tab.TabId,
                new StartTerminalRequest(
                    WorkingDirectory: scriptsDirectory,
                    Cli: "shell",
                    Title: $"{script?.DisplayName ?? script?.Name ?? canonicalName} · {PythonScriptService.RuntimeDisplayName(script?.Name ?? canonicalName)}"),
                cancellationToken);

            await SendInputAsync(
                tab.TabId,
                new TerminalInputRequest(
                    BuildPythonScriptRunCommand(executable, canonicalName),
                    Submit: true),
                cancellationToken);

            return new TerminalTabStatusResponse(
                tab.TabId,
                tab.CreatedUTC,
                session.HasActiveSession,
                session.SessionId,
                session.Cli,
                session.WorkingDirectory);
        }
        catch
        {
            if (tab is not null)
            {
                try { await DeleteTabAsync(tab.TabId, CancellationToken.None); }
                catch (Exception ex)
                {
                    Log.Debug(ex, "[TerminalTabs] Failed to clean up script tab {TabId}", tab.TabId);
                }
            }
            throw;
        }
    }

    internal static string BuildPythonScriptRunCommand(string executable, string name)
    {
        if (OperatingSystem.IsWindows())
        {
            static string QuotePowerShell(string value) => ShellArgSanitizer.DecodedPowerShellLiteral(value);
            return $"& {QuotePowerShell(executable)} {PythonScriptRunProcessHost.Flag} {QuotePowerShell(name)}";
        }

        static string QuotePosix(string value) => $"'{value.Replace("'", "'\"'\"'", StringComparison.Ordinal)}'";
        return $"{QuotePosix(executable)} {PythonScriptRunProcessHost.Flag} {QuotePosix(name)}";
    }

    private async Task<TerminalTabStatusResponse> CreateTabCoreAsync(
        CancellationToken cancellationToken, AutomationTabState? automation = null, string? owner = null)
    {
        await _createGate.WaitAsync(cancellationToken);
        var gateHeld = true;

        TerminalChildProcess? child = null;
        try
        {
            ThrowIfClosing();
            // One host per owner: a view that asks again (a second window, a Start that raced its
            // own discovery) gets the host it already has, running agent included.
            if (owner is not null && FindLiveOwnedChild(owner) is { } existing)
            {
                _createGate.Release();
                gateHeld = false;
                return await BuildTabStatusAsync(existing, cancellationToken);
            }

            await ReclaimCompletedAutomationTabIfFullAsync(cancellationToken);
            await ReclaimIdleOwnedTabIfFullAsync(cancellationToken);
            lock (_lock)
            {
                if (_tabs.Count >= MaxTabs)
                {
                    throw new InvalidOperationException($"Maximum of {MaxTabs} terminal tabs reached.");
                }
            }

            child = (await SpawnChildAsync(cancellationToken)) with { Automation = automation, Owner = owner };

            CancellationToken relayToken;
            lock (_lock)
            {
                _tabs[child.TabId] = child;
                var relayCts = new CancellationTokenSource();
                _tabRelayCts[child.TabId] = relayCts;
                // Read the token here, not after the lock. DeleteTabAsync removes and disposes
                // this CTS under the same lock, so a later lookup can miss the entry or touch a
                // disposed source if the tab is closed while this method is still setting up.
                relayToken = relayCts.Token;
                EnsureTabsOwnerLocked();
            }

            // A Worker's pre-launch steps can run for minutes before its PTY becomes active. Tab
            // capacity is reserved now, so no reason remains to serialize every other new-tab
            // request behind that wait.
            _createGate.Release();
            gateHeld = false;

            _ = RelayChildAppEventsAsync(child, relayToken);
            return await BuildTabStatusAsync(child, cancellationToken);
        }
        catch
        {
            if (child != null)
            {
                await TerminateChildAsync(child, stopSessionFirst: false);
            }
            throw;
        }
        finally
        {
            if (gateHeld)
                _createGate.Release();
        }
    }

    private TerminalChildProcess? FindLiveOwnedChild(string owner)
    {
        TerminalChildProcess[] owned;
        lock (_lock)
        {
            owned = _tabs.Values.Where(child => string.Equals(child.Owner, owner, StringComparison.Ordinal))
                .OrderByDescending(child => child.CreatedUtc).ToArray();
        }

        return owned.FirstOrDefault(child =>
        {
            // An exited host is replaced; one whose state cannot be read is kept, as it is everywhere else.
            try { return !child.Process.HasExited; }
            catch (InvalidOperationException) { return true; }
        });
    }

    /// <inheritdoc />
    // No _createGate: TryReserveForReclamation already makes each close exclusive, and holding the gate
    // across the probes and terminations would stall POST /terminal/tabs and Automation launches every cycle.
    public Task CloseCompletedAutomationTabsAsync(CancellationToken cancellationToken = default) =>
        ReclaimCompletedAutomationTabIfFullAsync(cancellationToken, onlyWhenFull: false);

    private async Task ReclaimCompletedAutomationTabIfFullAsync(CancellationToken cancellationToken, bool onlyWhenFull = true)
    {
        TerminalChildProcess[] candidates;
        lock (_lock)
        {
            if (onlyWhenFull && _tabs.Count < MaxTabs)
                return;
            candidates = _tabs.Values.Where(child => child.Automation is not null)
                .OrderBy(child => child.CreatedUtc).ToArray();
        }

        if (candidates.Length == 0)
            return;

        // The scheduler closes every confirmed finished Automation; creation only needs one slot.
        // Recordings remain in session history. Ordinary terminals are never candidates.
        await using var scope = _scopeFactory.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        // Probe concurrently so an unavailable oldest child cannot repeatedly starve healthy
        // completed tabs behind it. Probes do not reserve hosts; only the selected one is closed.
        var checkedVersions = await Task.WhenAll(candidates.Select(CheckCandidateAsync));
        lock (_lock)
        {
            if (onlyWhenFull && _tabs.Count < MaxTabs)
                return;
        }
        var closing = new List<Task>();
        for (var i = 0; i < candidates.Length; i++)
        {
            if (checkedVersions[i] is { } version && candidates[i].Automation!.TryReserveForReclamation(version))
            {
                if (onlyWhenFull)
                {
                    await DeleteTabAsync(candidates[i].TabId, CancellationToken.None);
                    return;
                }
                closing.Add(CloseFinishedAsync(candidates[i]));
            }
        }
        // Each close can take a graceful stop plus a kill; finished hosts are stopped together, and one
        // failure neither aborts the others nor escapes into the scheduler cycle.
        await Task.WhenAll(closing);

        async Task CloseFinishedAsync(TerminalChildProcess child)
        {
            try { await DeleteTabAsync(child.TabId, CancellationToken.None); }
            catch (Exception ex)
            {
                Log.Warning(ex, "[TerminalTabs] Closing finished Automation tab {TabId} failed", child.TabId);
            }
        }

        async Task<long?> CheckCandidateAsync(TerminalChildProcess child)
        {
            using var candidateTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            candidateTimeout.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                if (child.Automation!.SessionOnly)
                    return await child.Automation.CheckReclamationAsync(sessions,
                        token => GetTerminalStatusFromChildAsync(child, token), candidateTimeout.Token);
                if (child.Automation.SavedLaunch)
                    return await child.Automation.CheckReclamationAsync(scope.ServiceProvider.GetRequiredService<VibeRails.Launches.ILaunchStore>(), sessions,
                        token => GetTerminalStatusFromChildAsync(child, token), candidateTimeout.Token);
                return await child.Automation.CheckReclamationAsync(scope.ServiceProvider.GetRequiredService<IJobStore>(), sessions,
                    token => GetTerminalStatusFromChildAsync(child, token), candidateTimeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "[TerminalTabs] Keeping Automation tab {TabId}; completion could not be confirmed", child.TabId);
                return null;
            }
        }
    }

    private async Task ReclaimIdleOwnedTabIfFullAsync(CancellationToken cancellationToken)
    {
        TerminalChildProcess[] candidates;
        lock (_lock)
        {
            if (_tabs.Count < MaxTabs) return;
            candidates = _tabs.Values.Where(child => child.Owner is not null && child.Automation is null).ToArray();
        }

        var selected = false;
        await Task.WhenAll(candidates.Select(TryCloseAsync));

        async Task TryCloseAsync(TerminalChildProcess child)
        {
            // A Start already holding the gate is not idle. Probe in parallel so an unavailable
            // host cannot starve reclaimable ones, or multiply the deadline by the tab count.
            if (!await child.SessionGate.WaitAsync(0, cancellationToken)) return;
            try
            {
                if (!ReferenceEquals(GetChildOrNull(child.TabId), child) || child.HasUnconfirmedStart) return;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                try
                {
                    var status = await GetTerminalStatusFromChildAsync(child, timeout.Token);
                    if (status is not { HasActiveSession: false, CanReclaim: true }) return;
                    if (status.SessionId is not null && status.SessionId != child.LastStartedSessionId) return;
                    if (child.LastStartedSessionId is { } sessionId)
                    {
                        // The child clears its active slot before draining the output writer.
                        // The ended row is published only after recording finalization finishes.
                        await using var scope = _scopeFactory.CreateAsyncScope();
                        var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
                        var recording = await sessions.GetSessionByIdAsync(sessionId, timeout.Token);
                        if (recording?.EndedUTC is null) return;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warning(ex, "[TerminalTabs] Keeping owned tab {TabId}; idle status could not be confirmed", child.TabId);
                    return;
                }
                cancellationToken.ThrowIfCancellationRequested();
                lock (_lock)
                {
                    if (selected || _tabs.Count < MaxTabs ||
                        !ReferenceEquals(GetChildOrNull(child.TabId), child)) return;
                    selected = true;
                }
                // Keep the gate through removal: a waiting Start rechecks registry identity and
                // fails without launching into the host that we have just confirmed idle.
                await DeleteTabAsync(child.TabId, CancellationToken.None);
            }
            finally { child.SessionGate.Release(); }
        }
    }

    /// <inheritdoc />
    public async Task<bool> PruneUnusedTabAsync(string tabId, CancellationToken cancellationToken = default)
    {
        var child = GetChildOrNull(tabId);
        if (child is null || child.Owner is not null || child.Automation is not null
            || !await child.SessionGate.WaitAsync(0, cancellationToken)) return false;
        try
        {
            if (!ReferenceEquals(GetChildOrNull(tabId), child) || child.StartRequested
                || child.LastStartedSessionId is not null || child.HasUnconfirmedStart) return false;
            try
            {
                var status = await GetTerminalStatusFromChildAsync(child, cancellationToken);
                if (status is not { HasActiveSession: false, SessionId: null, CanReclaim: true }) return false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Log.Debug(ex, "[TerminalTabs] Keeping tab {TabId}; unused status could not be confirmed", tabId);
                return false;
            }
            // StartSessionAsync must acquire this same gate and recheck registry identity.
            // Never turn a stale browser snapshot into permission to stop a session.
            cancellationToken.ThrowIfCancellationRequested();
            return await DeleteTabAsync(tabId, CancellationToken.None);
        }
        finally { child.SessionGate.Release(); }
    }

    /// <inheritdoc />
    public async Task<bool> TryBeginReplacementAsync(CancellationToken cancellationToken = default)
    {
        // A tab being created holds this gate until it is registered, so none is half made here.
        await _createGate.WaitAsync(cancellationToken);
        var claimed = false;
        var admitted = false;
        try
        {
            TerminalChildProcess[] children;
            lock (_lock)
            {
                // One at a time. The request that was refused here must leave the other's claim alone.
                if (_replacementAdmitted) return false;
                // Set before looking. A start that takes a tab's gate after this refuses itself;
                // one that already holds the gate makes the look below fail. Either way a session
                // and the stop never both go ahead.
                _replacementAdmitted = claimed = true;
                children = _tabs.Values.ToArray();
            }

            admitted = await AllIdleAsync(children, cancellationToken);
            return admitted;
        }
        finally
        {
            if (claimed && !admitted) CancelReplacement();
            _createGate.Release();
        }
    }

    /// <inheritdoc />
    public void CancelReplacement()
    {
        lock (_lock) _replacementAdmitted = false;
    }

    /// <inheritdoc />
    public async Task<bool> AreAllTabsIdleAsync(CancellationToken cancellationToken)
    {
        // A half-created tab is busy. Once this gate is free the registry includes
        // every host, including Automation and owned tabs hidden from the tab strip.
        if (!await _createGate.WaitAsync(0, cancellationToken)) return false;
        try
        {
            TerminalChildProcess[] children;
            lock (_lock) children = _tabs.Values.ToArray();
            return await AllIdleAsync(children, cancellationToken);
        }
        finally { _createGate.Release(); }
    }

    private async Task<bool> AllIdleAsync(TerminalChildProcess[] children, CancellationToken cancellationToken)
    {
        var idle = await Task.WhenAll(children.Select(child => IsIdleForReplacementAsync(child, cancellationToken)));
        lock (_lock) return _tabsStopping == 0 && idle.All(isIdle => isIdle);
    }

    private void ThrowIfClosing()
    {
        lock (_lock)
        {
            if (_desktopClose?.IsClosing == true)
                throw new InvalidOperationException("This project is closing. Cancel closing to start a terminal.");
            if (_replacementAdmitted)
                throw new InvalidOperationException(
                    "This dashboard is closing because another one replaced it. Start the terminal in the dashboard that is open.");
        }
    }

    /// <summary>
    /// True when stopping this host now ends nothing: no session, no start on its way, and no
    /// work left over from a session that ended.
    /// </summary>
    private async Task<bool> IsIdleForReplacementAsync(TerminalChildProcess child, CancellationToken cancellationToken)
    {
        // A session start holds this gate from before it asks the child until the child answered.
        if (!await child.SessionGate.WaitAsync(0, cancellationToken)) return false;
        try
        {
            // A start whose outcome is unknown may still be running in the child, and an
            // Automation host that has not started is a launch between its two steps.
            if (child.HasUnconfirmedStart || (child.Automation is not null && !child.StartRequested)) return false;
            return await ChildHasNothingLeftToDoAsync(child, cancellationToken);
        }
        finally { child.SessionGate.Release(); }
    }

    /// <summary>
    /// The child's own word that it can go, as for reclaiming a host: "no active session" is not
    /// enough. After a session ends the child still finalizes its recording and runs the
    /// environment's post-exit steps, and reports <c>canReclaim</c> false until both are done.
    /// A child that does not answer may be doing either. One that has exited has nothing left.
    /// </summary>
    private async Task<bool> ChildHasNothingLeftToDoAsync(TerminalChildProcess child, CancellationToken cancellationToken)
    {
        if (child.Process.HasExited) return true;
        try
        {
            return await GetTerminalStatusFromChildAsync(child, cancellationToken) is { HasActiveSession: false, CanReclaim: true };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Log.Debug(ex, "[TerminalTabs] Tab {TabId} could not confirm it is idle; replacement refused", child.TabId);
            return false;
        }
    }

    public async Task<bool> DeleteTabAsync(string tabId, CancellationToken cancellationToken = default)
    {
        TerminalChildProcess? child;
        lock (_lock)
        {
            if (!_tabs.TryGetValue(tabId, out child))
            {
                return false;
            }
            _tabs.Remove(tabId);
            _toolApiContext.RevokeTab(tabId);
            if (_tabRelayCts.Remove(tabId, out var relayCts))
            {
                relayCts.Cancel();
                relayCts.Dispose();
            }
            ReleaseTabsOwnerIfNeededLocked();
            _tabsStopping++;
        }

        try { await TerminateChildAsync(child, stopSessionFirst: true); }
        finally
        {
            lock (_lock) _tabsStopping--;
            if (child.Automation is not null) AnnounceAutomationClosed(tabId);
        }
        return true;
    }

    public async Task<TerminalStatusResponse?> GetStatusAsync(string tabId, CancellationToken cancellationToken = default)
    {
        var child = GetChildOrNull(tabId);
        if (child == null)
        {
            return null;
        }

        if (child.Process.HasExited)
        {
            RemoveChild(tabId, child.Process.Id);
            return null;
        }

        return await GetTerminalStatusFromChildAsync(child, cancellationToken);
    }

    public async Task<TerminalStatusResponse> StartSessionAsync(string tabId, StartTerminalRequest request, CancellationToken cancellationToken = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Cli))
        {
            throw new InvalidOperationException("CLI type is required.");
        }

        // Resolve the tab BEFORE provisioning. Workspace resolution can clone a whole
        // repository, and doing that for a tab id that turns out not to exist would burn
        // minutes and disk on a request that was always going to 404.
        var child = GetChildOrThrow(tabId);

        // Resolved here rather than in the browser: the frontend always sends the project root,
        // and an environment's workspace mode is server state. Doing the swap at this seam keeps
        // in-app tabs consistent with external launches without the client knowing about clones.
        await child.SessionGate.WaitAsync(cancellationToken);
        TerminalStatusResponse? session = null;
        var startBegan = false;
        try
        {
            if (!ReferenceEquals(GetChildOrNull(tabId), child))
                throw new InvalidOperationException("Terminal tab has closed.");
            ThrowIfClosing();
            child.StartRequested = true; // Monotonic: even a stopped or failed launch is not a blank placeholder.
            child.LastStartedSessionId = null; // An uncertain start must never inherit an old close.
            child.Automation?.BeginSessionStart();
            startBegan = true;
            request = await ApplyWorkspaceAsync(request, cancellationToken);
            session = await SendTerminalStatusRequestAsync(
                child,
                HttpMethod.Post,
                "/api/v1/terminal/start",
                request,
                cancellationToken,
                // HttpClient's default 100 s would fail a tab start whose Environment Steps ran longer
                // than that, even though the steps themselves succeeded. The real bound belongs to the
                // work being waited on: each step carries its own TimeoutSeconds, and the browser's
                // RequestAborted still cancels the whole thing.
                timeout: System.Threading.Timeout.InfiniteTimeSpan);
            child.LastStartedSessionId = session.SessionId;
            if (session.SessionId is not null) _toolApiContext.BindSession(tabId, session.SessionId);
            return session;
        }
        finally
        {
            // A failed HTTP request does not cancel startup in the child. Even a later successful
            // request cannot prove that earlier work is gone, so retain this host conservatively.
            if (startBegan && string.IsNullOrWhiteSpace(session?.SessionId)) child.HasUnconfirmedStart = true;
            if (startBegan) child.Automation?.EndSessionStart(session);
            child.SessionGate.Release();
        }
    }

    /// <summary>
    /// Redirects a start request into the environment's workspace when it has one. Returns the
    /// request unchanged for a plain CLI, an unknown environment, or Project mode — the common
    /// case pays one environment lookup and nothing else.
    /// </summary>
    private async Task<StartTerminalRequest> ApplyWorkspaceAsync(
        StartTerminalRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.EnvironmentName) && !request.EnvironmentId.HasValue)
            return request;

        await Task.CompletedTask;
        throw new InvalidOperationException("Custom environments are retired. Choose a launch preset.");
    }

    public async Task<TerminalStatusResponse> StopSessionAsync(string tabId, CancellationToken cancellationToken = default)
    {
        var child = GetChildOrThrow(tabId);
        return await SendTerminalStatusRequestAsync(
            child,
            HttpMethod.Post,
            "/api/v1/terminal/stop",
            payload: null,
            cancellationToken);
    }

    public async Task<TerminalInputResponse> SendInputAsync(string tabId, TerminalInputRequest request, CancellationToken cancellationToken = default)
    {
        if (request == null || string.IsNullOrEmpty(request.Text))
        {
            throw new InvalidOperationException("Input text is required.");
        }

        var child = GetChildOrThrow(tabId);
        var response = await SendTerminalInputRequestAsync(
            child,
            HttpMethod.Post,
            "/api/v1/terminal/input",
            request,
            cancellationToken);

        return response with { TabId = tabId };
    }

    public async Task<TerminalSnapshotResponse?> CaptureSnapshotAsync(string tabId, CancellationToken cancellationToken = default)
    {
        var child = GetChildOrThrow(tabId);
        var response = await SendTerminalSnapshotRequestAsync(
            child,
            HttpMethod.Get,
            "/api/v1/terminal/snapshot",
            cancellationToken);

        return response == null ? null : response with { TabId = tabId };
    }

    public async Task HandleWebSocketProxyAsync(string tabId, WebSocket browserSocket, int? cols = null, int? rows = null, CancellationToken cancellationToken = default)
    {
        var child = GetChildOrThrow(tabId);
        var pid = -1;
        try { pid = child.Process.Id; } catch { }

        Log.Information(
            "[TerminalTabs] WS proxy opening. tabId={TabId} pid={Pid} port={Port} cols={Cols} rows={Rows}",
            tabId, pid, child.Port, cols, rows);

        using var upstream = new ClientWebSocket();
        // Loopback: the tokens below must never be sent to a configured proxy (VIBE-316).
        upstream.Options.Proxy = null;
        upstream.Options.AddSubProtocol(child.SessionToken);
        upstream.Options.AddSubProtocol(child.TabToken);

        // Forward client dimensions so the child process can resize the PTY
        // before sending the replay buffer, preventing double-draw on reconnect.
        var query = (cols.HasValue && rows.HasValue) ? $"?cols={cols}&rows={rows}" : string.Empty;
        var upstreamUri = new Uri($"ws://127.0.0.1:{child.Port}/api/v1/terminal/ws{query}");
        await upstream.ConnectAsync(upstreamUri, cancellationToken);
        Log.Information("[TerminalTabs] WS proxy connected to child. tabId={TabId} pid={Pid}", tabId, pid);

        var childToBrowser = RelayWebSocketAsync(upstream, browserSocket, cancellationToken);
        var browserToChild = RelayWebSocketAsync(browserSocket, upstream, cancellationToken);

        var completed = await Task.WhenAny(childToBrowser, browserToChild);
        var direction = completed == childToBrowser ? "child→browser" : "browser→child";
        Exception? relayError = null;
        try { await completed; } catch (Exception ex) { relayError = ex; }

        Log.Information(
            "[TerminalTabs] WS proxy relay completed (one side closed). tabId={TabId} pid={Pid} firstClosed={Direction} childAlive={ChildAlive} upstreamState={UpstreamState} browserState={BrowserState} error={Error}",
            tabId, pid, direction,
            !child.Process.HasExited,
            upstream.State,
            browserSocket.State,
            relayError?.GetType().Name);

        await CloseWebSocketAsync(upstream, cancellationToken);
        await CloseWebSocketAsync(browserSocket, cancellationToken);

        Log.Information("[TerminalTabs] WS proxy closed. tabId={TabId} pid={Pid} childAlive={ChildAlive}", tabId, pid, !child.Process.HasExited);
    }

    /// <summary>
    /// Relays AppEvent messages from a child process to the parent's IAppEventBus,
    /// enriching each event payload with the child's tabId.
    /// </summary>
    private async Task RelayChildAppEventsAsync(TerminalChildProcess child, CancellationToken ct)
    {
        var reconnects = 0;
        while (!ct.IsCancellationRequested && !child.Process.HasExited)
        {
            var attemptStart = DateTime.UtcNow;
            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.Proxy = null;
                ws.Options.AddSubProtocol(child.SessionToken);
                ws.Options.AddSubProtocol(child.TabToken);

                var uri = new Uri($"ws://127.0.0.1:{child.Port}/api/v1/events/ws");
                await ws.ConnectAsync(uri, ct);
                Log.Information(
                    "[TerminalTabs] AppEvent relay connected to child. tabId={TabId} pid={Pid} port={Port} reconnectAttempt={Reconnects}",
                    child.TabId, TryGetPid(child), child.Port, reconnects);

                var buffer = new byte[8192];
                using var frameAccumulator = new MemoryStream();
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var result = await ws.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        break;
                    if (result.MessageType != WebSocketMessageType.Text)
                        continue;

                    frameAccumulator.Write(buffer, 0, result.Count);

                    if (!result.EndOfMessage)
                        continue;

                    var json = Encoding.UTF8.GetString(frameAccumulator.GetBuffer(), 0, (int)frameAccumulator.Length);
                    frameAccumulator.SetLength(0);

                    try
                    {
                        var appEvent = JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.AppEvent);
                        if (appEvent != null)
                        {
                            if (appEvent.Type == "agent_session_closed")
                            {
                                var closure = appEvent.Payload.Deserialize(AppJsonSerializerContext.Default.AgentSessionClosedPayload);
                                if (closure is not null)
                                    await CloseAgentTabAsync(child, closure.SessionId);
                                continue;
                            }
                            var savings = appEvent.Type == ActivityEventBusExtensions.ProxyActivityEventType
                                ? await ReadAppWideSavingsAsync()
                                : null;
                            var enriched = EnrichPayload(appEvent, child.TabId, savings);
                            _appEventBus.Publish(enriched);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "[TerminalTabs] AppEvent deserialize failed. tabId={TabId} snippet={Snippet}",
                            child.TabId, json.Length > 200 ? json[..200] : json);
                    }
                }

                Log.Information(
                    "[TerminalTabs] AppEvent relay inner loop exited. tabId={TabId} pid={Pid} wsState={WsState} childAlive={ChildAlive} sessionDuration={Duration}",
                    child.TabId, TryGetPid(child), ws.State, !child.Process.HasExited, DateTime.UtcNow - attemptStart);
            }
            catch (OperationCanceledException)
            {
                Log.Information("[TerminalTabs] AppEvent relay cancelled. tabId={TabId} pid={Pid}", child.TabId, TryGetPid(child));
                return;
            }
            catch (Exception ex)
            {
                Log.Warning(ex,
                    "[TerminalTabs] AppEvent relay errored; will retry. tabId={TabId} pid={Pid} childAlive={ChildAlive} attemptDuration={Duration} reconnects={Reconnects}",
                    child.TabId, TryGetPid(child), !child.Process.HasExited, DateTime.UtcNow - attemptStart, reconnects);
            }
            reconnects++;
        }

        Log.Warning(
            "[TerminalTabs] AppEvent relay loop exited. tabId={TabId} pid={Pid} childAlive={ChildAlive} cancelled={Cancelled} reconnects={Reconnects}",
            child.TabId, TryGetPid(child), !child.Process.HasExited, ct.IsCancellationRequested, reconnects);
    }

    // The completion event is emitted only after the child's PTY drain, recording flush and
    // post-exit steps. Serialize validation/removal with every parent-mediated session start.
    internal Task<bool> CloseAgentTabAsync(string tabId, string sessionId)
    {
        var child = GetChildOrNull(tabId);
        return child is null ? Task.FromResult(false) : CloseAgentTabAsync(child, sessionId);
    }

    private async Task<bool> CloseAgentTabAsync(TerminalChildProcess child, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        var result = await TryCloseAgentTabAsync(child, sessionId, CancellationToken.None);
        if (result == AgentTabCloseResult.Retry)
        {
            lock (_lock)
            {
                if (!_agentCloseRetriesCts.IsCancellationRequested && child.PendingAgentClosures.Add(sessionId))
                    _ = RetryAgentTabCloseAsync(child, sessionId, _agentCloseRetriesCts.Token);
            }
        }
        return result == AgentTabCloseResult.Closed;
    }

    private enum AgentTabCloseResult { Closed, Stale, Retry }

    private async Task<AgentTabCloseResult> TryCloseAgentTabAsync(
        TerminalChildProcess child, string sessionId, CancellationToken ct)
    {
        await child.SessionGate.WaitAsync(ct);
        try
        {
            if (!ReferenceEquals(GetChildOrNull(child.TabId), child) || child.LastStartedSessionId != sessionId)
                return AgentTabCloseResult.Stale;
            TerminalStatusResponse? status;
            try { status = await GetTerminalStatusFromChildAsync(child, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Warning(ex, "[TerminalTabs] Agent closure status unavailable; will retry {TabId}", child.TabId);
                return AgentTabCloseResult.Retry;
            }
            if (status is null) return AgentTabCloseResult.Retry;
            if (status.HasActiveSession || status.SessionId is not null)
                return AgentTabCloseResult.Stale;
            if (!await DeleteTabAsync(child.TabId)) return AgentTabCloseResult.Stale;
            _appEventBus.Publish("agent_terminal_closed", new AgentSessionClosedPayload(sessionId, child.TabId),
                AppJsonSerializerContext.Default.AgentSessionClosedPayload);
            return AgentTabCloseResult.Closed;
        }
        finally { child.SessionGate.Release(); }
    }

    private async Task RetryAgentTabCloseAsync(TerminalChildProcess child, string sessionId, CancellationToken ct)
    {
        try
        {
            // Retain the one-shot event across transient HTTP failures without blocking the relay
            // or holding SessionGate during backoff. Every attempt validates the original child
            // object and session, including after a failed/uncertain replacement start. The delay
            // doubles to a 30-second cap so a live child whose status endpoint stays broken is not
            // polled every second for the life of the tab.
            var delay = TimeSpan.FromSeconds(1);
            do
            {
                await Task.Delay(delay, ct);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
            while (await TryCloseAgentTabAsync(child, sessionId, ct) == AgentTabCloseResult.Retry);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Log.Warning(ex, "[TerminalTabs] Agent closure retry failed {TabId}", child.TabId); }
        finally { lock (_lock) child.PendingAgentClosures.Remove(sessionId); }
    }

    private static int TryGetPid(TerminalChildProcess child)
    {
        try { return child.Process.Id; } catch { return -1; }
    }

    /// <summary>
    /// Re-reads the shared savings table for the tally the browser should see. Each terminal tab
    /// proxies through its own child process and therefore tallies only its own traffic — relaying
    /// those numbers untouched is what made the meter jump between tabs and read zero for every
    /// freshly spawned one. The wait is bounded because state.db is shared with background
    /// embedding work, and a display counter must never be why this relay stops pumping events.
    /// </summary>
    private async Task<TokenSavingsTotals> ReadAppWideSavingsAsync()
    {
        // The timeout is cancelled rather than abandoned. WhenAny leaves the loser running, and the
        // refresh wins nearly every time, so an uncancelled Task.Delay would park a live timer for
        // the full 250 ms on every proxy event — one per LLM request per tab, forever.
        using var timeout = new CancellationTokenSource();
        var refresh = _tokenSavings.RefreshAsync();
        var completed = await Task.WhenAny(
            refresh, Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token));
        timeout.Cancel();

        // WhenAny does not observe the winner's exception. The refresh swallows its own failures
        // today, so this only guards the day that changes — a faulted display refresh must not
        // surface as an unobserved task exception in an unrelated part of the process.
        if (completed == refresh && refresh.IsFaulted)
        {
            Log.Warning(
                refresh.Exception,
                "[TerminalTabs] Savings refresh faulted; reporting the last known tally.");
        }

        return _tokenSavings.GetTotals();
    }

    private static AppEvent EnrichPayload(AppEvent appEvent, string tabId, TokenSavingsTotals? savings)
    {
        var node = JsonNode.Parse(appEvent.Payload.GetRawText());
        if (node is JsonObject obj)
        {
            obj["tabId"] = tabId;
            if (savings is not null)
            {
                // Names must match the camelCase wire form of ProxyActivityPingPayload.
                obj["tokensSavedTotal"] = savings.TokensSaved;
                obj["tokensSavedSession"] = savings.SessionTokensSaved;
                obj["tokensSavedMonth"] = savings.MonthTokensSaved;
            }

            var enrichedJson = obj.ToJsonString();
            using var doc = JsonDocument.Parse(enrichedJson);
            return new AppEvent(appEvent.Type, doc.RootElement.Clone());
        }

        return appEvent;
    }

    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        TerminalChildProcess[] snapshot;
        lock (_lock)
        {
            snapshot = _tabs.Values.ToArray();
            foreach (var child in snapshot) _toolApiContext.RevokeTab(child.TabId);
            _tabs.Clear();
            foreach (var cts in _tabRelayCts.Values)
            {
                cts.Cancel();
                cts.Dispose();
            }
            _tabRelayCts.Clear();
            ReleaseTabsOwnerIfNeededLocked();
        }

        if (snapshot.Length == 0)
        {
            return;
        }

        var stopTasks = snapshot.Select(child => TerminateChildAsync(child, stopSessionFirst: true));
        await Task.WhenAll(stopTasks);
    }

    public async ValueTask DisposeAsync()
    {
        await _agentCloseRetriesCts.CancelAsync();
        try
        {
            await StopAllAsync(CancellationToken.None);
        }
        finally
        {
            ReleaseTabsOwner();
            _createGate.Dispose();
            _agentCloseRetriesCts.Dispose();
        }
    }

    private TerminalChildProcess GetChildOrThrow(string tabId)
    {
        var child = GetChildOrNull(tabId);
        if (child == null)
        {
            throw new KeyNotFoundException($"Terminal tab '{tabId}' was not found.");
        }
        return child;
    }

    private TerminalChildProcess? GetChildOrNull(string tabId)
    {
        lock (_lock)
        {
            return _tabs.TryGetValue(tabId, out var child) ? child : null;
        }
    }

    private async Task<TerminalTabStatusResponse> BuildTabStatusAsync(TerminalChildProcess child, CancellationToken cancellationToken)
    {
        TerminalStatusResponse? status = null;
        try
        {
            status = await GetTerminalStatusFromChildAsync(child, cancellationToken);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[TerminalTabs] Failed to fetch status for tab {TabId}", child.TabId);
        }

        var hasActiveSession = status?.HasActiveSession ?? false;
        var lastSession = child.Automation?.LastSession;
        var sessionId = status?.SessionId ?? lastSession?.SessionId;
        var automationCompleted = false;
        if (child.Automation is { } automation && status is not null)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                automationCompleted = automation.SessionOnly ? automation.HasEndedSession(status)
                    : automation.SavedLaunch
                    ? await automation.HasCompletedRunAsync(scope.ServiceProvider.GetRequiredService<VibeRails.Launches.ILaunchStore>(), status, cancellationToken)
                    : await automation.HasCompletedRunAsync(scope.ServiceProvider.GetRequiredService<IJobStore>(), status, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "[TerminalTabs] Could not read Automation completion for {TabId}", child.TabId);
            }
        }

        return new TerminalTabStatusResponse(
            child.TabId,
            child.CreatedUtc,
            hasActiveSession,
            sessionId,
            status?.Cli ?? lastSession?.Cli,
            status?.WorkingDirectory ?? lastSession?.WorkingDirectory,
            child.Automation?.RunId,
            child.Automation?.Name,
            StatusAvailable: status is not null,
            AutomationCompleted: automationCompleted,
            Owner: child.Owner,
            ConsoleHost: status?.ConsoleHost,
            CliUpdate: hasActiveSession ? status?.CliUpdate : null);
    }

    private async Task<TerminalChildProcess> SpawnChildAsync(CancellationToken cancellationToken)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            throw new InvalidOperationException("Unable to determine executable path for spawning terminal tabs.");
        }

        var tabId = Guid.NewGuid().ToString("N");
        var bootstrapTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = OperatingSystem.IsWindows() ? new WindowsProcessJob() : null;
        int enrolled = job is null ? 1 : 0;

        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = _launchDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = OperatingSystem.IsWindows(),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            },
            EnableRaisingEvents = true
        };

        // Every tab child is a plain terminal host. ArgumentList (not a joined Arguments string)
        // keeps the parent pid a single argv entry regardless of how the value renders.
        string[] arguments =
            ["--vs-code-v1", "--parent-pid", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)];
        foreach (var argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);

        foreach (var kvp in _toolApiContext.BuildEnvironmentForTab(tabId))
        {
            process.StartInfo.Environment[kvp.Key] = kvp.Value;
        }
        process.StartInfo.Environment[LocalToolApiContext.CurrentTabIdVariable] = tabId;
        if (job is not null) process.StartInfo.Environment[WindowsJobBootstrap.EnvironmentVariable] = "1";

        process.OutputDataReceived += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(args.Data))
            {
                return;
            }

            var line = args.Data.Trim();
            Log.Debug("[TerminalTabs:{TabId}] {Line}", tabId, line);
            if (line == "terminal-job-enrolled")
            {
                Volatile.Write(ref enrolled, 1);
                return;
            }

            if (!line.StartsWith("vs-code-v1=", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var bootstrapUrl = line["vs-code-v1=".Length..].Trim();
            if (Volatile.Read(ref enrolled) == 0)
            {
                bootstrapTcs.TrySetException(new InvalidOperationException("Terminal host did not confirm job enrollment"));
                return;
            }
            if (!string.IsNullOrWhiteSpace(bootstrapUrl))
            {
                bootstrapTcs.TrySetResult(bootstrapUrl);
            }
        };

        process.ErrorDataReceived += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(args.Data))
            {
                return;
            }

            Log.Information("[TerminalTabs:{TabId}][stderr] {Line}", tabId, args.Data.Trim());
        };

            process.Exited += (_, _) =>
            {
                int? exitCode = null;
                string? exitCodeHex = null;
                DateTime? exitTime = null;
                TimeSpan? uptime = null;
                try { exitCode = process.ExitCode; exitCodeHex = $"0x{(uint)exitCode:X8}"; } catch { }
                try { exitTime = process.ExitTime; } catch { }
                try { uptime = process.ExitTime - process.StartTime; } catch { }

                Log.Warning(
                    "[TerminalTabs] Child process exited. tabId={TabId} pid={Pid} exitCode={ExitCode} exitCodeHex={ExitCodeHex} exitTimeUtc={ExitTimeUtc} uptime={Uptime} bootstrapCompleted={BootstrapCompleted}",
                    tabId,
                    process.Id,
                    exitCode,
                    exitCodeHex,
                    exitTime?.ToUniversalTime().ToString("O"),
                    uptime,
                    bootstrapTcs.Task.IsCompleted);

                // Retain containment after an exited host; descendants can still hold ConPTY open.
                job?.Dispose();
                RemoveChild(tabId, process.Id);
                if (!bootstrapTcs.Task.IsCompleted)
                {
                    bootstrapTcs.TrySetException(new InvalidOperationException($"Terminal tab process exited before startup handshake ({tabId})."));
            }
        };

        Log.Information(
            "[TerminalTabs] Spawning child process. selfPid={SelfPid} exePath={ExePath} launchDir={LaunchDir}",
            Environment.ProcessId,
            exePath,
            _launchDirectory);

        bool started = false;
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Failed to start terminal tab process.");
            started = true;
            if (job is not null)
            {
                // The child is blocked before application startup and cannot spawn workloads.
                long duplicate = job.DuplicateInto(process.SafeHandle);
                await process.StandardInput.WriteLineAsync(duplicate.ToString(System.Globalization.CultureInfo.InvariantCulture));
                process.StandardInput.Close();
            }

            Log.Information(
                "[TerminalTabs] Child process started. pid={Pid} selfPid={SelfPid}",
                process.Id,
                Environment.ProcessId);

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            string bootstrapUrl;
            try
            {
                using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                startupCts.CancelAfter(TimeSpan.FromSeconds(StartupTimeoutSeconds));
                bootstrapUrl = await bootstrapTcs.Task.WaitAsync(startupCts.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("Timed out waiting for child terminal server bootstrap URL.");
            }

            if (!Uri.TryCreate(bootstrapUrl, UriKind.Absolute, out var bootstrapUri) || bootstrapUri.Port <= 0)
            {
                throw new InvalidOperationException($"Invalid bootstrap URL from child process: {bootstrapUrl}");
            }

            await WaitForHealthyChildAsync(bootstrapUri.Port, cancellationToken);
            var (sessionToken, tabToken) = await BootstrapChildAndGetTokenAsync(bootstrapUrl, cancellationToken);

            return new TerminalChildProcess(
                tabId,
                process,
                bootstrapUri.Port,
                bootstrapUrl,
                sessionToken,
                tabToken,
                DateTime.UtcNow) { Job = job };
        }
        catch
        {
            // Ensure failed handshakes never leave orphaned vb child processes.
            _toolApiContext.RevokeTab(tabId);
            if (started && job is not null && Volatile.Read(ref enrolled) == 0)
            {
                // It never passed the startup barrier, so there is no workload tree to discover.
                process.StandardInput.Close();
                int error = WindowsProcessCleanup.TerminateUnstarted(process.SafeHandle);
                if (error != 0 && !process.HasExited)
                    Log.Error("[TerminalTabs] Failed to abort unenrolled host. pid={Pid} error={Error}", process.Id, error);
                await WaitForExitAsync(process, 3000);
            }
            else if (started) await TerminateRawProcessAsync(process, job);
            job?.Dispose();
            throw;
        }
    }

    private async Task WaitForHealthyChildAsync(int port, CancellationToken cancellationToken)
    {
        var http = _httpClientFactory.CreateClient(ChildHttpClientName);
        http.Timeout = TimeSpan.FromSeconds(2);

        // The bare /health probe is the only unauthenticated endpoint: this poll runs BEFORE the
        // child's bootstrap code is consumed, so no token exists yet to authenticate with.
        var healthUrl = $"http://127.0.0.1:{port}/health";
        for (var attempt = 0; attempt < HealthAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var response = await http.GetAsync(healthUrl, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch
            {
                // Retry until timeout.
            }

            await Task.Delay(HealthDelayMs, cancellationToken);
        }

        throw new TimeoutException($"Child terminal server on port {port} did not become healthy.");
    }

    private static async Task<(string SessionToken, string TabToken)> BootstrapChildAndGetTokenAsync(string bootstrapUrl, CancellationToken cancellationToken)
    {
        // Loopback, carrying the bootstrap code: never through a proxy (VIBE-316).
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        using var response = await http.GetAsync(bootstrapUrl, cancellationToken);

        if (response.StatusCode != HttpStatusCode.OK && response.StatusCode != HttpStatusCode.Found)
        {
            throw new InvalidOperationException(
                $"Child bootstrap failed with status {(int)response.StatusCode} ({response.ReasonPhrase}).");
        }

        if (!response.Headers.TryGetValues("Set-Cookie", out var cookieHeaders))
        {
            throw new InvalidOperationException("Child bootstrap response did not set a session cookie.");
        }

        string? sessionToken = null;
        foreach (var cookieHeader in cookieHeaders)
        {
            if (!cookieHeader.StartsWith("viberails_session=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var firstPart = cookieHeader.Split(';', 2)[0];
            var token = firstPart["viberails_session=".Length..].Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(token))
            {
                // ASP.NET encodes cookie values in Set-Cookie (%2F, %2B, %3D).
                // Header-based auth expects the raw token value.
                try
                {
                    sessionToken = Uri.UnescapeDataString(token);
                }
                catch
                {
                    sessionToken = token;
                }
                break;
            }
        }

        if (sessionToken == null)
            throw new InvalidOperationException("Unable to parse child session token from bootstrap response.");

        var tabToken = response.Headers.TryGetValues("viberails_tab", out var tabTokenValues)
            ? tabTokenValues.FirstOrDefault()
            : null;

        if (string.IsNullOrWhiteSpace(tabToken))
            throw new InvalidOperationException("Child bootstrap response did not include a tab token.");

        return (sessionToken, tabToken);
    }

    private async Task<TerminalStatusResponse> SendTerminalStatusRequestAsync(
        TerminalChildProcess child,
        HttpMethod method,
        string path,
        StartTerminalRequest? payload,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        if (child.Process.HasExited)
        {
            RemoveChild(child.TabId, child.Process.Id);
            throw new InvalidOperationException($"Terminal tab process has exited (tab {child.TabId[..Math.Min(8, child.TabId.Length)]}).");
        }

        using var request = CreateChildRequest(child, method, path, payload);
        var http = _httpClientFactory.CreateClient(ChildHttpClientName);
        if (timeout.HasValue)
        {
            // Safe on a factory client: CreateClient hands back a fresh HttpClient over a pooled
            // handler, and Timeout is only immutable once a request has been sent on it.
            http.Timeout = timeout.Value;
        }
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"Could not reach terminal tab on port {child.Port}: {ex.Message}", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                if (payload is not null) _toolApiContext.CancelTabLaunch(child.TabId);
                var errorText = await ReadErrorTextAsync(response, cancellationToken);
                // The child's repair guidance is already safe to show. Do not prefix it with
                // an internal HTTP route or pass installation details through the Board.
                if (payload is not null && response.StatusCode == HttpStatusCode.BadRequest
                    && errorText == Pty.Net.BundledConsoleHostException.RepairMessage)
                {
                    if (payload.Start?.Source == SessionStart.BoardSource)
                        throw new Board.BoardValidationException(errorText);
                    throw new InvalidOperationException(errorText);
                }
                throw new InvalidOperationException(
                    $"Child request {path} failed ({(int)response.StatusCode}): {errorText}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var status = await JsonSerializer.DeserializeAsync(
                stream,
                AppJsonSerializerContext.Default.TerminalStatusResponse,
                cancellationToken);

            return status ?? new TerminalStatusResponse(false, null);
        }
    }

    private async Task<TerminalInputResponse> SendTerminalInputRequestAsync(
        TerminalChildProcess child,
        HttpMethod method,
        string path,
        TerminalInputRequest payload,
        CancellationToken cancellationToken)
    {
        if (child.Process.HasExited)
        {
            RemoveChild(child.TabId, child.Process.Id);
            throw new InvalidOperationException($"Terminal tab process has exited (tab {child.TabId[..Math.Min(8, child.TabId.Length)]}).");
        }

        using var request = CreateChildRequest(child, method, path, payload);
        var http = _httpClientFactory.CreateClient(ChildHttpClientName);
        using var response = await http.SendAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var errorText = await ReadErrorTextAsync(response, cancellationToken);
            throw new InvalidOperationException(
                $"Child request {path} failed ({(int)response.StatusCode}): {errorText}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var inputResponse = await JsonSerializer.DeserializeAsync(
            stream,
            AppJsonSerializerContext.Default.TerminalInputResponse,
            cancellationToken);

        return inputResponse ?? new TerminalInputResponse(false, "Child did not return an input response.");
    }

    private async Task<TerminalSnapshotResponse?> SendTerminalSnapshotRequestAsync(
        TerminalChildProcess child,
        HttpMethod method,
        string path,
        CancellationToken cancellationToken)
    {
        if (child.Process.HasExited)
        {
            RemoveChild(child.TabId, child.Process.Id);
            return null;
        }

        using var request = NewChildRequest(child, method, path);
        var http = _httpClientFactory.CreateClient(ChildHttpClientName);
        using var response = await http.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorText = await ReadErrorTextAsync(response, cancellationToken);
            throw new InvalidOperationException(
                $"Child request {path} failed ({(int)response.StatusCode}): {errorText}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync(
            stream,
            AppJsonSerializerContext.Default.TerminalSnapshotResponse,
            cancellationToken);
    }

    private async Task<TerminalStatusResponse?> GetTerminalStatusFromChildAsync(
        TerminalChildProcess child,
        CancellationToken cancellationToken)
    {
        if (child.Process.HasExited)
        {
            RemoveChild(child.TabId, child.Process.Id);
            return null;
        }

        using var request = NewChildRequest(child, HttpMethod.Get, "/api/v1/terminal/status");
        var http = _httpClientFactory.CreateClient(ChildHttpClientName);
        // One stalled child must not freeze the whole menu at its last Running snapshot.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        using var response = await http.SendAsync(request, timeout.Token);

        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        return await JsonSerializer.DeserializeAsync(
            stream,
            AppJsonSerializerContext.Default.TerminalStatusResponse,
            timeout.Token);
    }

    /// <summary>Private headers from the root process to a terminal tab's process carrying
    /// <see cref="StartTerminalRequest.Start"/>; the tab's process honours only fixed values.</summary>
    internal const string StartSourceHeader = "X-VibeRails-Start-Source";
    internal const string StartIntentHeader = "X-VibeRails-Start-Intent";
    /// <summary>Private header from the root process carrying <see cref="StartTerminalRequest.CloseWhenIdle"/>.</summary>
    internal const string CloseWhenIdleHeader = "X-VibeRails-Close-When-Idle";

    // Header-only base. No payload overload participates in its resolution, so — unlike the old
    // pattern where a typed overload reached the base by passing a (StartTerminalRequest?)null cast —
    // no overload can accidentally recurse into itself if that argument is ever changed.
    private static HttpRequestMessage NewChildRequest(
        TerminalChildProcess child,
        HttpMethod method,
        string path)
    {
        var request = new HttpRequestMessage(method, $"http://127.0.0.1:{child.Port}{path}");
        request.Headers.TryAddWithoutValidation("viberails_session", child.SessionToken);
        request.Headers.TryAddWithoutValidation("viberails_tab", child.TabToken);
        return request;
    }

    private HttpRequestMessage CreateChildRequest(
        TerminalChildProcess child,
        HttpMethod method,
        string path,
        StartTerminalRequest? payload)
    {
        var request = NewChildRequest(child, method, path);
        if (payload != null)
        {
            var contact = _toolApiContext.BuildEnvironmentForTab(child.TabId);
            if (contact is not null)
            {
                request.Headers.Add("X-VibeRails-Tool-Session", contact[LocalToolApiContext.SessionTokenVariable]);
                request.Headers.Add("X-VibeRails-Tool-Tab", contact[LocalToolApiContext.TabTokenVariable]);
            }
            if (payload.AuthorizeBoardTools)
                request.Headers.Add("X-VibeRails-Board-Authorization", "true");
            if (payload.Start is { } start)
            {
                request.Headers.Add(StartSourceHeader, start.Source);
                if (start.Intent is not null) request.Headers.Add(StartIntentHeader, start.Intent);
            }
            if (payload.CloseWhenIdle)
                request.Headers.Add(CloseWhenIdleHeader, "true");
            if (payload.LaunchClaim is { } claim)
            {
                request.Headers.Add("X-VibeRails-Launch-Run", claim.RunId);
                request.Headers.Add("X-VibeRails-Launch-Claim", claim.Token);
            }
            var json = JsonSerializer.Serialize(payload, AppJsonSerializerContext.Default.StartTerminalRequest);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static HttpRequestMessage CreateChildRequest(
        TerminalChildProcess child,
        HttpMethod method,
        string path,
        TerminalInputRequest payload)
    {
        var request = NewChildRequest(child, method, path);
        var json = JsonSerializer.Serialize(payload, AppJsonSerializerContext.Default.TerminalInputRequest);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return request;
    }

    private static async Task<string> ReadErrorTextAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(content))
            {
                return response.ReasonPhrase ?? "Unknown error";
            }

            try
            {
                var parsed = JsonSerializer.Deserialize(content, AppJsonSerializerContext.Default.ErrorResponse);
                if (!string.IsNullOrWhiteSpace(parsed?.Error))
                {
                    return parsed.Error;
                }
            }
            catch
            {
                // Not JSON, return raw content below.
            }

            return content;
        }
        catch
        {
            return response.ReasonPhrase ?? "Unknown error";
        }
    }

    /// <summary>
    /// Tears a tab's child process down.
    ///
    /// Deliberately takes no <see cref="CancellationToken"/>. Every wait below is already bounded
    /// by an explicit timeout, so a token could only ever cut teardown short — and the callers hold
    /// the aborting request's own token. Threading it through meant a browser that cancelled its
    /// DELETE skipped the graceful-stop window immediately below, turning a deliberate Automation
    /// stop into an Interrupted run: the exact outcome that window exists to prevent.
    /// </summary>
    private async Task TerminateChildAsync(TerminalChildProcess child, bool stopSessionFirst)
    {
        var pid = -1;
        try { pid = child.Process.Id; } catch { }

        Log.Warning(
            "[TerminalTabs] TerminateChildAsync invoked. tabId={TabId} pid={Pid} stopSessionFirst={StopSessionFirst} alreadyExited={AlreadyExited} caller={Caller}",
            child.TabId,
            pid,
            stopSessionFirst,
            child.Process.HasExited,
            new System.Diagnostics.StackTrace(1, fNeedFileInfo: false).ToString());

        if (stopSessionFirst && !child.Process.HasExited)
        {
            try
            {
                Log.Information("[TerminalTabs] Sending graceful /terminal/stop before kill. tabId={TabId} pid={Pid}", child.TabId, pid);
                await SendTerminalStatusRequestAsync(
                    child,
                    HttpMethod.Post,
                    "/api/v1/terminal/stop",
                    payload: null,
                    CancellationToken.None,
                    timeout: GracefulStopRequestTimeout);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[TerminalTabs] Graceful stop request failed (best-effort). tabId={TabId} pid={Pid}", child.TabId, pid);
            }
        }

        await TerminateRawProcessAsync(child.Process, child.Job);
    }

    private static async Task TerminateRawProcessAsync(Process process, WindowsProcessJob? job = null)
    {
        var pid = -1;
        try { pid = process.Id; } catch { }

        if (OperatingSystem.IsWindows())
        {
            // Do this even when the host exited: its owned descendants may still be alive.
            int error = job?.TryTerminate() ?? -1;
            if (error != 0)
            {
                var fallback = WindowsProcessCleanup.TerminateTree(process.SafeHandle, pid);
                Log.Warning("[TerminalTabs] Job cleanup unavailable/failed; bounded best-effort cleanup cannot certify all descendants exited. pid={Pid} jobError={JobError} result={Result}", pid, error, fallback);
            }
            if (!await WaitForExitAsync(process, 3000))
                Log.Error("[TerminalTabs] Terminal host remained alive after cleanup. pid={Pid}", pid);
            job?.Dispose();
            return;
        }

        if (process.HasExited)
        {
            Log.Information("[TerminalTabs] TerminateRawProcessAsync: process already exited. pid={Pid}", pid);
            return;
        }

        Log.Warning("[TerminalTabs] Hard-killing child process tree. pid={Pid}", pid);
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[TerminalTabs] process.Kill(entireProcessTree) failed. pid={Pid}", pid);
        }

        if (await WaitForExitAsync(process, 3000))
        {
            Log.Information("[TerminalTabs] Child exited after process.Kill. pid={Pid}", pid);
            return;
        }

    }

    private static async Task<bool> WaitForExitAsync(Process process, int timeoutMs)
    {
        if (process.HasExited)
        {
            return true;
        }

        try
        {
            return await Task.Run(() => process.WaitForExit(timeoutMs));
        }
        catch
        {
            return process.HasExited;
        }
    }

    private static async Task RelayWebSocketAsync(WebSocket source, WebSocket destination, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        try
        {
            while (!cancellationToken.IsCancellationRequested &&
                   source.State == WebSocketState.Open &&
                   destination.State == WebSocketState.Open)
            {
                var result = await source.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await ForwardCloseFrameAsync(destination, result, cancellationToken);
                    break;
                }

                if (destination.State != WebSocketState.Open)
                {
                    break;
                }

                await destination.SendAsync(
                    new ArraySegment<byte>(buffer, 0, result.Count),
                    result.MessageType,
                    result.EndOfMessage,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
    }

    private static async Task ForwardCloseFrameAsync(
        WebSocket destination,
        WebSocketReceiveResult closeResult,
        CancellationToken cancellationToken)
    {
        if (destination.State != WebSocketState.Open && destination.State != WebSocketState.CloseReceived)
        {
            return;
        }

        var closeStatus = closeResult.CloseStatus ?? WebSocketCloseStatus.NormalClosure;
        var closeReason = SanitizeCloseReason(closeResult.CloseStatusDescription, "Peer disconnected");

        try
        {
            await destination.CloseAsync(closeStatus, closeReason, cancellationToken);
        }
        catch
        {
            // Best-effort only.
        }
    }

    private static string SanitizeCloseReason(string? reason, string fallback)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return fallback;
        }

        var trimmed = reason.Trim();
        var sb = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            if (!char.IsControl(ch))
            {
                sb.Append(ch);
            }
        }

        var sanitized = sb.ToString();
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return fallback;
        }

        const int maxReasonLength = 120;
        if (sanitized.Length > maxReasonLength)
        {
            sanitized = sanitized[..maxReasonLength];
        }

        return sanitized;
    }

    private static async Task CloseWebSocketAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        if (socket.State != WebSocketState.Open && socket.State != WebSocketState.CloseReceived)
        {
            return;
        }

        try
        {
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", cancellationToken);
        }
        catch
        {
            // Best-effort only.
        }
    }

    private void RemoveChild(string tabId, int processId)
    {
        CancellationTokenSource? relayCts = null;
        var removed = false;
        var automation = false;
        var remainingTabs = 0;
        lock (_lock)
        {
            if (_tabs.TryGetValue(tabId, out var child) && child.Process.Id == processId)
            {
                automation = child.Automation is not null;
                _tabs.Remove(tabId);
                _toolApiContext.RevokeTab(tabId);
                _tabRelayCts.Remove(tabId, out relayCts);
                ReleaseTabsOwnerIfNeededLocked();
                removed = true;
            }
            remainingTabs = _tabs.Count;
        }

        Log.Information(
            "[TerminalTabs] RemoveChild. tabId={TabId} pid={Pid} removed={Removed} remainingTabs={RemainingTabs}",
            tabId,
            processId,
            removed,
            remainingTabs);

        if (relayCts != null)
        {
            relayCts.Cancel();
            relayCts.Dispose();
        }
        if (removed && automation) AnnounceAutomationClosed(tabId);
    }

    private void AnnounceAutomationClosed(string tabId)
    {
        try
        {
            _appEventBus.Publish("automation_terminal_closed", new AutomationTerminalClosedPayload(tabId),
                AppJsonSerializerContext.Default.AutomationTerminalClosedPayload);
        }
        catch (Exception ex) { Log.Warning(ex, "[TerminalTabs] Could not announce Automation close {TabId}", tabId); }
    }

    private void EnsureTabsOwnerLocked()
    {
        if (_tabsOwnerAcquired)
            return;

        _tabsOwnerAcquired = true;
        _localClientTracker.AcquireOwner(_tabsOwnerId);
    }

    private void ReleaseTabsOwnerIfNeededLocked()
    {
        if (!_tabsOwnerAcquired || _tabs.Count > 0)
            return;

        _tabsOwnerAcquired = false;
        _localClientTracker.ReleaseOwner(_tabsOwnerId);
    }

    private void ReleaseTabsOwner()
    {
        var shouldRelease = false;
        lock (_lock)
        {
            if (_tabsOwnerAcquired)
            {
                _tabsOwnerAcquired = false;
                shouldRelease = true;
            }
        }

        if (shouldRelease)
        {
            _localClientTracker.ReleaseOwner(_tabsOwnerId);
        }
    }
}
