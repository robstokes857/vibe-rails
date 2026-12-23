using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using VibeRails.DB;
using VibeRails.Interfaces;
using VibeRails.Services;
using VibeRails.Services.AgentTools;
using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Services.Terminal;

/// <summary>
/// VB-0JWK0-467, second code review, finding 1. Another dashboard may replace this one, and this
/// process then stops with every tab. Looking at the tabs once is not enough: the new dashboard
/// takes seconds to start, and a session that began in that time was ended by the stop. The tab
/// host therefore admits a replacement itself, and from its yes until the replacement is
/// cancelled no tab is created and no session starts. Either the session wins or the replacement
/// does, never both.
/// </summary>
public sealed class TabHostReplacementTests : IAsyncDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
    private readonly List<Process> _processes = [];
    private readonly List<string> _requests = [];
    private TerminalTabHostService? _host;

    /// <summary>A tab with no session and nothing left to do, in its own words.</summary>
    private const string Idle = "{\"hasActiveSession\":false,\"canReclaim\":true}";

    /// <summary>What each tab's process answers: its status, and a start that succeeds.</summary>
    private Func<HttpRequestMessage, CancellationToken, Task<string>> _child =
        (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/start", StringComparison.Ordinal)
            ? "{\"hasActiveSession\":true,\"sessionId\":\"started\"}"
            : Idle);

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            Registry(_host).Clear();
            await _host.DisposeAsync();
        }

        foreach (var process in _processes)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.Dispose();
        }

        await _services.DisposeAsync();
    }

    [Fact]
    public async Task OnceAdmittedNoTabIsCreatedAndNoSessionStartsUntilItIsCancelled()
    {
        var host = Host();
        AddChild("idle");

        Assert.True(await host.TryBeginReplacementAsync(TestContext.Current.CancellationToken));

        // The interleaving from the review: the tabs were idle when asked, and a session arrives
        // while the new dashboard is still starting. It is refused, so the stop ends nothing.
        var start = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.StartSessionAsync("idle", new(Cli: "codex"), TestContext.Current.CancellationToken));
        Assert.Contains("another one replaced it", start.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.CreateTabAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.CreateAutomationTabAsync("run", "Agent", TestContext.Current.CancellationToken));
        Assert.DoesNotContain(_requests, path => path.EndsWith("/start", StringComparison.Ordinal));

        // The new dashboard did not start after all: this one works again.
        host.CancelReplacement();
        var session = await host.StartSessionAsync("idle", new(Cli: "codex"), TestContext.Current.CancellationToken);
        Assert.Equal("started", session.SessionId);
    }

    [Fact]
    public async Task ARunningSessionRefusesAndLeavesTheHostUsable()
    {
        var host = Host();
        _child = (_, _) => Task.FromResult("{\"hasActiveSession\":true,\"sessionId\":\"working\"}");
        AddChild("idle");
        AddChild("working");

        Assert.False(await host.TryBeginReplacementAsync(TestContext.Current.CancellationToken));

        // A refusal changes nothing: sessions start as before.
        var session = await host.StartSessionAsync("idle", new(Cli: "codex"), TestContext.Current.CancellationToken);
        Assert.Equal("working", session.SessionId);
    }

    [Fact]
    public async Task ASessionThatIsStartingRefusesAlthoughNoTabReportsOneYet()
    {
        var host = Host();
        var reachedChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _child = async (request, ct) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/start", StringComparison.Ordinal))
                return Idle;
            reachedChild.TrySetResult();
            await release.Task.WaitAsync(ct);
            return "{\"hasActiveSession\":true,\"sessionId\":\"started\"}";
        };
        AddChild("starting");

        var start = host.StartSessionAsync("starting", new(Cli: "codex"), TestContext.Current.CancellationToken);
        await reachedChild.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // The child would still answer "no session": only the start in flight says otherwise.
        Assert.False(await host.TryBeginReplacementAsync(TestContext.Current.CancellationToken));

        release.TrySetResult();
        Assert.Equal("started", (await start).SessionId);
    }

    // Fourth code review: after a session ends, its tab's process still finalizes the recording
    // and runs the environment's post-exit steps. It reports no active session all that while,
    // and canReclaim false until both are done (CompletedTerminalOutputTests covers the child's
    // side). Stopping the backend then would cut that work short.
    [Fact]
    public async Task ATabStillFinishingASessionThatEndedRefusesUntilItIsDone()
    {
        var host = Host();
        _child = (_, _) => Task.FromResult("{\"hasActiveSession\":false,\"canReclaim\":false}");
        AddChild("ended");

        Assert.False(await host.TryBeginReplacementAsync(TestContext.Current.CancellationToken));
        // A tab process that says nothing about it is not taken at its word either.
        _child = (_, _) => Task.FromResult("{\"hasActiveSession\":false}");
        Assert.False(await host.TryBeginReplacementAsync(TestContext.Current.CancellationToken));

        // The recording is closed and the steps have run: now it can go.
        _child = (_, _) => Task.FromResult(Idle);
        Assert.True(await host.TryBeginReplacementAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ATabWhoseProcessIsGoneHasNothingLeftToLose()
    {
        var host = Host();
        _child = (_, _) => throw new HttpRequestException("nobody is listening");
        var gone = AddChild("gone");
        gone.Kill(entireProcessTree: true);
        await gone.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.True(await host.TryBeginReplacementAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ATabThatCannotSayWhatItIsDoingRefuses()
    {
        var host = Host();
        _child = (_, _) => throw new HttpRequestException("tab process is not answering");
        AddChild("silent");

        Assert.False(await host.TryBeginReplacementAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnAutomationHostBetweenCreationAndItsStartRefuses()
    {
        var host = Host();
        // A launcher creates the host, then starts its session. Between the two the child reports
        // no session, and the launch is already under way.
        AddChild("launching", new AutomationTabState("run", "Agent"));

        Assert.False(await host.TryBeginReplacementAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OnlyOneReplacementIsAdmittedAtATime()
    {
        var host = Host();

        Assert.True(await host.TryBeginReplacementAsync(TestContext.Current.CancellationToken));
        Assert.False(await host.TryBeginReplacementAsync(TestContext.Current.CancellationToken));

        // The refused second request must not undo the first one's admission.
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.CreateTabAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARejectedHostStartShowsOnlyTheSafeRepairMessage(bool fromBoard)
    {
        var host = Host(HttpStatusCode.BadRequest);
        _child = (_, _) => Task.FromResult(System.Text.Json.JsonSerializer.Serialize(
            new { error = Pty.Net.BundledConsoleHostException.RepairMessage }));
        AddChild("broken");
        var failure = await Record.ExceptionAsync(() => host.StartSessionAsync("broken",
            new(Cli: "codex") { Start = fromBoard ? SessionStart.Board(null) : SessionStart.TerminalCli },
            TestContext.Current.CancellationToken));
        Assert.NotNull(failure);
        if (fromBoard) Assert.IsType<VibeRails.Services.Board.BoardValidationException>(failure);
        else Assert.IsType<InvalidOperationException>(failure);
        Assert.Equal(Pty.Net.BundledConsoleHostException.RepairMessage, failure.Message);
    }

    private TerminalTabHostService Host(HttpStatusCode responseStatus = HttpStatusCode.OK)
    {
        var handler = new ChildHandler(async (request, ct) =>
        {
            lock (_requests) _requests.Add(request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(responseStatus) { Content = new StringContent(await _child(request, ct)) };
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        return _host = new TerminalTabHostService(factory.Object, Mock.Of<ILocalClientTracker>(), Mock.Of<IAppEventBus>(),
            Mock.Of<ILocalToolApiContext>(), Mock.Of<ITokenSavingsStore>(), _services.GetRequiredService<IServiceScopeFactory>());
    }

    private static IDictionary Registry(TerminalTabHostService host) => (IDictionary)typeof(TerminalTabHostService)
        .GetField("_tabs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;

    /// <summary>Registers a tab whose process is a real, harmless one, as the host's own tests do.</summary>
    private Process AddChild(string id, AutomationTabState? automation = null)
    {
        var start = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? VibeRails.Utils.PathExecutable.Resolve("powershell.exe") : "/bin/sh",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in OperatingSystem.IsWindows()
            ? new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 120" }
            : new[] { "-c", "sleep 120" })
            start.ArgumentList.Add(argument);
        var process = Process.Start(start)!;
        _processes.Add(process);

        var childType = typeof(TerminalTabHostService).GetNestedType("TerminalChildProcess", BindingFlags.NonPublic)!;
        var child = Activator.CreateInstance(childType,
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
            [id, process, 10000 + _processes.Count, "", "session-token", "tab-token", DateTime.UnixEpoch.AddSeconds(_processes.Count), automation], null)!;
        Registry(_host!).Add(id, child);
        return process;
    }

    private sealed class ChildHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request, cancellationToken);
    }
}
