using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Tests.Services.Integrations;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Services.Terminal;
using VibeRails.Utils;
using Xunit;
using static VibeRails.Services.Terminal.RemoteTerminalConnection;

namespace Tests.Services.Terminal;

/// <summary>
/// VIBE-157: after a server recycle the relay had reaped this session's registration, and every
/// reconnect got 404 forever (attempts 32–65 across four terminals). These run the real client
/// against a local stand-in for /ws/v1/terminal.
/// </summary>
[Collection("ProcessEnvIsolation")]
public sealed class RemoteTerminalConnectionTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _originalUrl = ParserConfigs.GetFrontendUrl();
    private readonly string _originalKey = ParserConfigs.GetApiKey();
    private readonly FakeRelay _relay = new();
    private readonly string _safetyDirectory = Path.Combine(Path.GetTempPath(), "terminal-safety-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(404, "SessionMissing")]
    [InlineData(400, "Rejected")]
    [InlineData(401, "Rejected")]
    [InlineData(403, "Rejected")]
    [InlineData(0, "HostUnavailable")]
    [InlineData(429, "HostUnavailable")]
    [InlineData(500, "HostUnavailable")]
    [InlineData(503, "HostUnavailable")]
    public void HandshakeStatusesAreClassified(int status, string expected)
    {
        Assert.Equal(expected, ClassifyFailure(status).ToString());
    }

    [Fact]
    public void RetryAfterAcceptsSecondsAndDates()
    {
        var now = new DateTimeOffset(2026, 10, 14, 5, 0, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromSeconds(120), ParseRetryAfter(Headers("retry-after", "120"), now));
        Assert.Equal(TimeSpan.FromMinutes(2), ParseRetryAfter(Headers("Retry-After", "Wed, 14 Oct 2026 05:02:00 GMT"), now));
        Assert.Equal(TimeSpan.Zero, ParseRetryAfter(Headers("Retry-After", "Wed, 14 Oct 2026 04:00:00 GMT"), now));
        Assert.Null(ParseRetryAfter(Headers("Retry-After", "soon"), now));
        Assert.Null(ParseRetryAfter(null, now));
    }

    [Fact]
    public async Task RelayThatLostTheSession_IsRegisteredAgain_AndConnects()
    {
        await StartRelayAsync();
        var reregistered = 0;
        await using var connection = new RemoteTerminalConnection(_ =>
        {
            Interlocked.Increment(ref reregistered);
            _relay.Registered = true;
            return Task.FromResult(true);
        }, new RemoteRelayBackoff(), _safetyDirectory);

        await connection.ConnectAsync(SessionId, Ct);

        Assert.True(connection.IsConnected);
        Assert.Equal(1, reregistered);
        Assert.Equal(2, _relay.Handshakes);
    }

    [Fact]
    public async Task ReconnectAfterTheRelayReapedTheSession_ReregistersInsteadOfLoopingOn404()
    {
        await StartRelayAsync(registered: true);
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reregistered = 0;
        await using var connection = new RemoteTerminalConnection(_ =>
        {
            Interlocked.Increment(ref reregistered);
            _relay.Registered = true;
            return Task.FromResult(true);
        }, new RemoteRelayBackoff(), _safetyDirectory);
        connection.OnReconnected += () => reconnected.TrySetResult();
        await connection.ConnectAsync(SessionId, Ct);
        Assert.True(connection.IsConnected);

        // The server restarts: its row for this session is gone and the socket drops.
        _relay.Registered = false;
        await _relay.DropCurrentSocketAsync();

        await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.True(connection.IsConnected);
        Assert.Equal(1, reregistered);
        // First connect, one 404 after the drop, then the handshake after re-registering.
        Assert.Equal(3, _relay.Handshakes);
    }

    [Fact]
    public async Task SessionThatWasNeverRegistered_IsNotRegisteredByAReconnect()
    {
        // Job sessions are never exposed remotely; TerminalStateService answers false for them.
        await StartRelayAsync();
        await using var connection = new RemoteTerminalConnection(_ => Task.FromResult(false), new RemoteRelayBackoff(), _safetyDirectory);

        await connection.ConnectAsync(SessionId, Ct);

        Assert.False(connection.IsConnected);
        Assert.Equal(1, _relay.Handshakes);
    }

    [Fact]
    public async Task RejectedKey_DoesNotReregister()
    {
        await StartRelayAsync();
        _relay.Status = StatusCodes.Status401Unauthorized;
        var reregistered = 0;
        var backoff = new RemoteRelayBackoff();
        backoff.ReportHostFailure();
        await using var connection = new RemoteTerminalConnection(_ =>
        {
            Interlocked.Increment(ref reregistered);
            return Task.FromResult(true);
        }, backoff, _safetyDirectory);

        await connection.ConnectAsync(SessionId, Ct);

        Assert.False(connection.IsConnected);
        Assert.Equal(0, reregistered);
        // A 401 is still an answer: the host is up, so the shared outage is cleared.
        Assert.False(backoff.IsInOutage);
    }

    [Fact]
    public async Task ServerError_RecordsAHostOutage()
    {
        await StartRelayAsync();
        _relay.Status = StatusCodes.Status503ServiceUnavailable;
        var backoff = new RemoteRelayBackoff();
        await using var connection = new RemoteTerminalConnection(_ => Task.FromResult(true), backoff, _safetyDirectory);

        await connection.ConnectAsync(SessionId, Ct);

        Assert.False(connection.IsConnected);
        Assert.True(backoff.IsInOutage);
        Assert.Equal(1, _relay.Handshakes);
    }

    // ------------------------------------------------------------------ Pro plan denials

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHandshakeRefusedByThePlan_IsNotedAndNeverRetried_WhileAPlain403IsOnlyARejection(bool denialHeader)
    {
        await StartRelayAsync(registered: true);
        _relay.Status = StatusCodes.Status403Forbidden;
        _relay.ProRequired = denialHeader;
        var entitlements = new FakeAccountEntitlements();
        var reregistered = 0;
        await using var connection = new RemoteTerminalConnection(_ =>
        {
            Interlocked.Increment(ref reregistered);
            return Task.FromResult(true);
        }, new RemoteRelayBackoff(), _safetyDirectory, entitlements);

        await connection.ConnectAsync(SessionId, Ct);

        Assert.False(connection.IsConnected);
        Assert.Equal(1, _relay.Handshakes);
        Assert.Equal(0, reregistered);
        // The body of a refused handshake is unreadable, so the header alone carries the denial.
        Assert.Equal(denialHeader ? new[] { ProFeatures.RemoteTerminals } : [], entitlements.Noted);
    }

    [Theory]
    [InlineData("Vibe Rails Pro required", true)]
    [InlineData("Remote access is paused", false)]
    public async Task ALiveRelayClosedForPolicy_NeverReconnects_AndOnlyTheProReasonIsNoted(string reason, bool noted)
    {
        await StartRelayAsync(registered: true);
        var entitlements = new FakeAccountEntitlements();
        await using var connection = new RemoteTerminalConnection(_ => Task.FromResult(true), new RemoteRelayBackoff(), _safetyDirectory, entitlements);
        await connection.ConnectAsync(SessionId, Ct);
        Assert.True(connection.IsConnected);

        _relay.CloseStatus = WebSocketCloseStatus.PolicyViolation;
        _relay.CloseReason = reason;
        await _relay.DropCurrentSocketAsync();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (connection.IsConnected && DateTime.UtcNow < deadline)
            await Task.Delay(20, Ct);
        Assert.False(connection.IsConnected);
        // Longer than the first reconnect delay: a retry would show up as a second handshake.
        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        Assert.Equal(1, _relay.Handshakes);
        Assert.Equal(noted ? new[] { ProFeatures.RemoteTerminals } : [], entitlements.Noted);
    }

    [Fact]
    public async Task ReconnectStopsWhenThePlanRefusesTheReregistration_InsteadOfLoopingOn404()
    {
        await StartRelayAsync(registered: true);
        var entitlements = new FakeAccountEntitlements();
        var reregistered = 0;
        await using var connection = new RemoteTerminalConnection(_ =>
        {
            Interlocked.Increment(ref reregistered);
            // What the registration does when the relay answers pro_required.
            entitlements.NoteDenied(ProFeatures.RemoteTerminals);
            return Task.FromResult(false);
        }, new RemoteRelayBackoff(), _safetyDirectory, entitlements);
        await connection.ConnectAsync(SessionId, Ct);
        Assert.True(connection.IsConnected);

        // The server restarts and the account is no longer Pro: the row is gone, registering is refused.
        _relay.Registered = false;
        await _relay.DropCurrentSocketAsync();

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref reregistered) == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20, Ct);
        Assert.Equal(1, Volatile.Read(ref reregistered));
        // Past the second reconnect delay: nothing further is attempted for this terminal.
        await Task.Delay(TimeSpan.FromSeconds(4), Ct);
        Assert.Equal(1, Volatile.Read(ref reregistered));
        Assert.Equal(2, _relay.Handshakes); // the first connect and the one 404
        Assert.False(connection.IsConnected);
    }

    // ---- VIBE-88: linking, switching or removing the account ----------------------------------

    [Fact]
    public async Task RemovingTheKeyDropsTheSocket_AndTheTerminalStaysLocal()
    {
        await StartRelayAsync(registered: true);
        var reconnected = 0;
        await using var connection = new RemoteTerminalConnection(_ => Task.FromResult(true), new RemoteRelayBackoff(), _safetyDirectory);
        connection.OnReconnected += () => Interlocked.Increment(ref reconnected);
        await connection.ConnectAsync(SessionId, Ct);
        Assert.True(connection.IsConnected);

        ParserConfigs.SetApiKey("");
        connection.DropForAccountChange();

        await WaitUntilAsync(() => !connection.IsConnected);
        // Past the first reconnect delay (at most 1.25 s): no handshake is attempted without a key.
        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        Assert.False(connection.IsConnected);
        Assert.Equal(0, reconnected);
        Assert.Equal(1, _relay.Handshakes);
    }

    [Fact]
    public async Task ANewKeyForTheSameAccountReconnects()
    {
        await StartRelayAsync(registered: true);
        _relay.Accounts["relinked-key"] = 1;
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new RemoteTerminalConnection(_ => Task.FromResult(true), new RemoteRelayBackoff(), _safetyDirectory);
        connection.OnReconnected += () => reconnected.TrySetResult();
        await connection.ConnectAsync(SessionId, Ct);

        ParserConfigs.SetApiKey("relinked-key");
        connection.DropForAccountChange();

        await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.True(connection.IsConnected);
        Assert.Equal(2, _relay.Handshakes);
    }

    [Fact]
    public async Task AnotherAccountNeverTakesOverARunningTerminal()
    {
        await StartRelayAsync(registered: true);
        _relay.Accounts["someone-else"] = 2;
        var reregistered = 0;
        var reconnected = 0;
        await using var connection = new RemoteTerminalConnection(_ =>
        {
            Interlocked.Increment(ref reregistered);
            return Task.FromResult(true);
        }, new RemoteRelayBackoff(), _safetyDirectory);
        connection.OnReconnected += () => Interlocked.Increment(ref reconnected);
        await connection.ConnectAsync(SessionId, Ct);

        ParserConfigs.SetApiKey("someone-else");
        connection.DropForAccountChange();

        await WaitUntilAsync(() => !connection.IsConnected);
        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        Assert.False(connection.IsConnected);
        Assert.Equal(0, reconnected);
        Assert.Equal(0, reregistered);
        // Refused at the account check, before any handshake as the other account.
        Assert.Equal(1, _relay.Handshakes);
    }

    [Fact]
    public async Task EveryKeyChangeTellsTheTrackedConnections_AndTheSameKeyTellsNone()
    {
        ParserConfigs.SetApiKey("synthetic-relay-key");
        var tracked = new Moq.Mock<IRemoteTerminalConnection>();
        using var state = new TerminalStateService(Moq.Mock.Of<VibeRails.DB.IRepository>(), Moq.Mock.Of<VibeRails.Services.IGitService>(),
            Moq.Mock.Of<IRemoteStateService>(), Moq.Mock.Of<ITerminalIoObserverService>(), isRemoteEnabled: () => true);
        var session = Guid.NewGuid().ToString("D");
        state.TrackRemoteConnection(session, tracked.Object);
        try
        {
            ParserConfigs.SetApiKey("synthetic-relay-key");
            tracked.Verify(c => c.DropForAccountChange(), Moq.Times.Never);
            ParserConfigs.SetApiKey("relinked-key");
            tracked.Verify(c => c.DropForAccountChange(), Moq.Times.Once);
            ParserConfigs.SetApiKey("");
            tracked.Verify(c => c.DropForAccountChange(), Moq.Times.Exactly(2));
        }
        finally
        {
            await state.CompleteSessionAsync(session, 0);
        }
    }

    // ---- VIBE-316: remote access ended, sockets dropped, redirected handshakes ---------------------

    // ClientWebSocket's own transport follows a 3xx and sends the handshake's headers, the API key
    // included, to the new location (checked on .NET 11 before this fix).
    [Fact]
    public async Task ARedirectedHandshakeIsNotFollowed_AndTheKeyNeverReachesItsTarget()
    {
        await StartRelayAsync(registered: true);
        _relay.RedirectHandshake = true;
        await using var connection = new RemoteTerminalConnection(_ => Task.FromResult(true), new RemoteRelayBackoff(), _safetyDirectory);

        await connection.ConnectAsync(SessionId, Ct);

        Assert.False(connection.IsConnected);
        Assert.Equal(1, _relay.Handshakes);
        Assert.Equal(0, _relay.RedirectTargetHits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisabledRemoteAccessPreventsTheFirstHandshake(bool readFails)
    {
        await StartRelayAsync(registered: true);
        await using var connection = new RemoteTerminalConnection(_ => Task.FromResult(true), new RemoteRelayBackoff(), _safetyDirectory)
        {
            IsRemoteEnabled = () => readFails ? throw new IOException() : false
        };
        await connection.ConnectAsync(SessionId, Ct);

        Assert.False(connection.IsConnected);
        Assert.Equal(0, _relay.SafetyChecks);
        Assert.Equal(0, _relay.Handshakes);
    }

    [Fact]
    public async Task EndingAccessBeforeStartupPreventsEvenTheSafetyLookup()
    {
        await StartRelayAsync(registered: true);
        await using var connection = new RemoteTerminalConnection(null, new RemoteRelayBackoff(), _safetyDirectory);
        connection.EndRemoteAccess();
        await connection.ConnectAsync(SessionId, Ct);
        Assert.False(connection.IsConnected);
        Assert.Equal(0, _relay.SafetyChecks);
        Assert.Equal(0, _relay.Handshakes);
    }

    [Fact]
    public async Task DisablingAccessDuringTheSafetyLookupPreventsTheUpgrade()
    {
        await StartRelayAsync(registered: true);
        await using var connection = new RemoteTerminalConnection(null, new RemoteRelayBackoff(), _safetyDirectory)
        {
            IsRemoteEnabled = () => _relay.SafetyChecks == 0
        };
        await connection.ConnectAsync(SessionId, Ct);

        Assert.False(connection.IsConnected);
        Assert.Equal(1, _relay.SafetyChecks);
        Assert.Equal(0, _relay.Handshakes);
    }

    [Fact]
    public async Task AKeyChangeBeforeTrackingDropsTheOldAccountsSocket()
    {
        await StartRelayAsync(registered: true);
        _relay.Accounts["other-account"] = 2;
        await using var connection = new RemoteTerminalConnection(null, new RemoteRelayBackoff(), _safetyDirectory);
        await connection.ConnectAsync(SessionId, Ct);
        Assert.True(connection.IsConnected);
        ParserConfigs.SetApiKey("other-account");
        connection.DropIfKeyChanged();
        Assert.False(connection.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrackingAfterRemoteAccessWasDisabledEndsTheMissedConnection(bool readFails)
    {
        var tracked = new Moq.Mock<IRemoteTerminalConnection>();
        using var state = new TerminalStateService(Moq.Mock.Of<VibeRails.DB.IRepository>(), Moq.Mock.Of<VibeRails.Services.IGitService>(),
            Moq.Mock.Of<IRemoteStateService>(), Moq.Mock.Of<ITerminalIoObserverService>(),
            isRemoteEnabled: () => readFails ? throw new IOException() : false);
        var session = Guid.NewGuid().ToString("D");
        try
        {
            state.TrackRemoteConnection(session, tracked.Object);
            tracked.Verify(c => c.EndRemoteAccess(), Moq.Times.Once);
        }
        finally { await state.CompleteSessionAsync(session, 0); }
    }

    [Fact]
    public async Task ImmediateShutdownNotifiesExactlyOnceForEveryOpenedSocket()
    {
        await StartRelayAsync(registered: true);
        // ConnectAsync can return before the supervisor starts. End and dispose without
        // yielding the caller's thread or waiting for a first frame.
        for (var i = 0; i < 10; i++)
        {
            var disconnected = 0;
            await using (var connection = new RemoteTerminalConnection(_ => Task.FromResult(true), new RemoteRelayBackoff(), _safetyDirectory))
            {
                connection.OnDisconnected += () => Interlocked.Increment(ref disconnected);
                await connection.ConnectAsync(SessionId, Ct);
                Assert.True(connection.IsConnected);
                connection.EndRemoteAccess();
                connection.EndRemoteAccess();
            }
            Assert.Equal(1, Volatile.Read(ref disconnected));
        }
        Assert.Equal(10, _relay.Handshakes);
    }

    [Fact]
    public async Task EndingRemoteAccessClosesTheSocket_AndItNeverReconnects()
    {
        await StartRelayAsync(registered: true);
        var disconnected = 0;
        var reconnected = 0;
        await using var connection = new RemoteTerminalConnection(_ => Task.FromResult(true), new RemoteRelayBackoff(), _safetyDirectory);
        connection.OnDisconnected += () => Interlocked.Increment(ref disconnected);
        connection.OnReconnected += () => Interlocked.Increment(ref reconnected);
        await connection.ConnectAsync(SessionId, Ct);
        Assert.True(connection.IsConnected);

        connection.EndRemoteAccess();

        await WaitUntilAsync(() => !connection.IsConnected && Volatile.Read(ref disconnected) == 1);
        // Past the first reconnect delay (at most 1.25 s): nothing is attempted.
        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        Assert.False(connection.IsConnected);
        Assert.Equal(0, reconnected);
        Assert.Equal(1, _relay.Handshakes);
    }

    // The socket dropped on its own after Remote Access was turned off elsewhere, before this
    // process's settings follower noticed.
    [Fact]
    public async Task ADroppedSocketDoesNotReconnectOnceRemoteAccessIsOff()
    {
        await StartRelayAsync(registered: true);
        var enabled = true;
        var reconnected = 0;
        await using var connection = new RemoteTerminalConnection(_ => Task.FromResult(true), new RemoteRelayBackoff(), _safetyDirectory)
        {
            IsRemoteEnabled = () => Volatile.Read(ref enabled),
        };
        connection.OnReconnected += () => Interlocked.Increment(ref reconnected);
        await connection.ConnectAsync(SessionId, Ct);

        Volatile.Write(ref enabled, false);
        await _relay.DropCurrentSocketAsync();

        await WaitUntilAsync(() => !connection.IsConnected);
        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        Assert.Equal(0, reconnected);
        Assert.Equal(1, _relay.Handshakes);
    }

    // The viewer behind a dropped socket is told gone before anything is sent on the next one.
    [Fact]
    public async Task ADropIsReportedBeforeTheReconnect()
    {
        await StartRelayAsync(registered: true);
        var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new RemoteTerminalConnection(_ => Task.FromResult(true), new RemoteRelayBackoff(), _safetyDirectory)
        {
            IsRemoteEnabled = () => true,
        };
        connection.OnDisconnected += () => events.Enqueue("disconnected");
        connection.OnReconnected += () => { events.Enqueue("reconnected"); reconnected.TrySetResult(); };
        await connection.ConnectAsync(SessionId, Ct);

        await _relay.DropCurrentSocketAsync();

        await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal(["disconnected", "reconnected"], events.ToArray());
        Assert.True(connection.IsConnected);
    }

    [Fact]
    public async Task RemoteAccessEndingTellsEveryTrackedConnection()
    {
        var originalRemote = ParserConfigs.GetRemoteAccess();
        var tracked = new Moq.Mock<IRemoteTerminalConnection>();
        using var state = new TerminalStateService(Moq.Mock.Of<VibeRails.DB.IRepository>(), Moq.Mock.Of<VibeRails.Services.IGitService>(),
            Moq.Mock.Of<IRemoteStateService>(), Moq.Mock.Of<ITerminalIoObserverService>(), isRemoteEnabled: () => true);
        var session = Guid.NewGuid().ToString("D");
        state.TrackRemoteConnection(session, tracked.Object);
        try
        {
            // What the settings follower does in every process once the saved settings change.
            VibeRails.Services.RemoteConfig.ApplySaved(new Settings { RemoteAccess = true, ApiKey = "key", PinHash = "hash", PinSalt = "salt" });
            tracked.Verify(c => c.EndRemoteAccess(), Moq.Times.Never);
            VibeRails.Services.RemoteConfig.ApplySaved(new Settings { RemoteAccess = false, ApiKey = "key", PinHash = "hash", PinSalt = "salt" });
            tracked.Verify(c => c.EndRemoteAccess(), Moq.Times.Once);
            VibeRails.Services.RemoteConfig.ApplySaved(new Settings { RemoteAccess = true, ApiKey = "key" });
            tracked.Verify(c => c.EndRemoteAccess(), Moq.Times.Exactly(2));
        }
        finally
        {
            ParserConfigs.SetRemoteAccess(originalRemote);
            await state.CompleteSessionAsync(session, 0);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(20, Ct);
        Assert.True(condition());
    }

    private const string SessionId = "3648c893-6634-42b3-8692-8988da904090";

    private async Task StartRelayAsync(bool registered = false)
    {
        _relay.Registered = registered;
        await _relay.StartAsync(Ct);
        ParserConfigs.SetFrontendUrl(_relay.Url);
        ParserConfigs.SetApiKey("synthetic-relay-key");
    }

    private static Dictionary<string, IEnumerable<string>> Headers(string name, string value) => new() { [name] = [value] };

    public async ValueTask DisposeAsync()
    {
        ParserConfigs.SetFrontendUrl(_originalUrl);
        ParserConfigs.SetApiKey(_originalKey);
        await _relay.DisposeAsync();
        if (Directory.Exists(_safetyDirectory)) Directory.Delete(_safetyDirectory, true);
    }

    /// <summary>Answers /ws/v1/terminal like the hosted relay: 404 while the session has no row.</summary>
    private sealed class FakeRelay : IAsyncDisposable
    {
        private WebApplication? _app;
        private WebSocket? _current;
        private TaskCompletionSource? _release;
        private int _handshakes;
        private int _safetyChecks;

        public volatile bool Registered;
        /// <summary>The keys the relay accepts and the hosted account each belongs to (VIBE-88).</summary>
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Accounts = new() { ["synthetic-relay-key"] = 1 };
        public int? Status;
        /// <summary>Adds the plan's denial header to a refused handshake.</summary>
        public bool ProRequired;
        /// <summary>Answers the handshake with a 302 to another path, which counts the requests that carry a key.</summary>
        public volatile bool RedirectHandshake;
        private int _redirectTargetHits;
        public int RedirectTargetHits => Volatile.Read(ref _redirectTargetHits);
        public WebSocketCloseStatus CloseStatus = WebSocketCloseStatus.EndpointUnavailable;
        public string CloseReason = "restart";
        public int Handshakes => Volatile.Read(ref _handshakes);
        public int SafetyChecks => Volatile.Read(ref _safetyChecks);
        public string Url => _app!.Urls.First();

        public async Task StartAsync(CancellationToken ct)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            _app = builder.Build();
            _app.UseWebSockets();
            _app.MapGet("/api/v1/terminal/remote-access", (HttpContext context) =>
            {
                Interlocked.Increment(ref _safetyChecks);
                return Accounts.TryGetValue(context.Request.Headers["X-Api-Key"].ToString(), out var account)
                    ? Results.Text($$"""
                        {"accountId":{{account}},"generation":"0","remoteWork":{"state":"enabled","unlockUtc":null},"uploadsBlocked":false}
                        """, "application/json")
                    : Results.Json(new { error = "Access denied.", code = "api_key_revoked" }, statusCode: StatusCodes.Status401Unauthorized);
            });
            _app.Map("/elsewhere", context =>
            {
                if (!string.IsNullOrEmpty(context.Request.Headers["X-Api-Key"].ToString()))
                    Interlocked.Increment(ref _redirectTargetHits);
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            });
            _app.Map("/ws/v1/terminal", async context =>
            {
                Interlocked.Increment(ref _handshakes);
                if (RedirectHandshake)
                {
                    // Absolute, http: the scheme the default transport would follow to.
                    context.Response.Redirect($"http://{context.Request.Host}/elsewhere");
                    return;
                }
                if (!Accounts.ContainsKey(context.Request.Headers["X-Api-Key"].ToString()))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                if (Status is { } status)
                {
                    if (ProRequired) context.Response.Headers["X-VibeRails-Denial"] = "pro_required";
                    context.Response.StatusCode = status;
                    return;
                }
                if (!Registered || !context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _current = socket;
                _release = release;
                // Keep reading like the real relay, so the client's close handshake completes.
                var reading = ReadUntilClosedAsync(socket);
                await Task.WhenAny(reading, release.Task);
                if (socket.State == WebSocketState.Open)
                {
                    try { await socket.CloseOutputAsync(CloseStatus, CloseReason, CancellationToken.None); }
                    catch (WebSocketException) { }
                }
                await reading;
            });
            await _app.StartAsync(ct);
        }

        private static async Task ReadUntilClosedAsync(WebSocket socket)
        {
            var buffer = new byte[4096];
            try
            {
                while (true)
                {
                    var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType != WebSocketMessageType.Close)
                        continue;
                    if (socket.State == WebSocketState.CloseReceived)
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    return;
                }
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
            {
                // The client went away without a close frame.
            }
        }

        public async Task DropCurrentSocketAsync()
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (_release is null && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            Interlocked.Exchange(ref _release, null)?.TrySetResult();
        }

        public async ValueTask DisposeAsync()
        {
            _release?.TrySetResult();
            _current?.Abort();
            if (_app is not null)
            {
                await _app.StopAsync(CancellationToken.None);
                await _app.DisposeAsync();
            }
        }
    }
}
