using System.Collections;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using VibeRails.DB;
using VibeRails.DTOs;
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
[Collection("ProcessEnvIsolation")]
public sealed class TabHostReplacementTests : IAsyncDisposable
{
    private readonly DesktopClose _desktop = new();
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

    [Theory]
    [InlineData(Idle, "idle")]
    [InlineData("{\"hasActiveSession\":true}", "busy")]
    [InlineData("{\"hasActiveSession\":false,\"canReclaim\":false}", "busy")]
    [InlineData("{\"hasActiveSession\":false}", "busy")]
    public async Task StudioHoldsRootAndAllTabsUntilMatchingCancellation(string status, string expected)
    {
        var host = Host();
        AddChild("visible");
        AddChild("owned");
        var child = Registry(host)["owned"]!;
        child.GetType().GetProperty("Owner")!.SetValue(child, "workbench");
        var respond = _child;
        _child = (request, ct) => request.RequestUri!.Port == 10002 ? Task.FromResult(status) : respond(request, ct);
        var token = TestContext.Current.CancellationToken;

        await CheckDesktopCloseAsync(expected, async root =>
        {
            Assert.Equal(2, _requests.Count);
            Assert.False(await root.StartSessionAsync(LLM.Codex, "/project"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.CreateTabAsync(token));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                host.StartSessionAsync("visible", new(Cli: "codex"), token));
            Assert.DoesNotContain(_requests, path => path.EndsWith("/start", StringComparison.Ordinal));
        });
        Assert.Equal("started", (await host.StartSessionAsync("visible", new(Cli: "codex"), token)).SessionId);
    }

    [Fact]
    public async Task StudioReportsAStartAlreadyPastTheGateAndRefusesOneRacingTheCheck()
    {
        var host = Host();
        AddChild("starting");
        AddChild("idle");
        AddChild("contender");
        var token = TestContext.Current.CancellationToken;
        Task<TerminalStatusResponse>? racingStart = null;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _child = async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/start", StringComparison.Ordinal))
            {
                started.TrySetResult();
                await finish.Task.WaitAsync(ct);
                return "{\"hasActiveSession\":true,\"sessionId\":\"started\"}";
            }
            // Race the close while the second child is still being inspected.
            if (request.RequestUri.Port == 10002)
                racingStart ??= host.StartSessionAsync("contender", new(Cli: "codex"), token);
            return Idle;
        };
        var start = host.StartSessionAsync("starting", new(Cli: "codex"), token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            await CheckDesktopCloseAsync("busy", async _ =>
            {
                Assert.False(start.IsCompleted);
                Assert.NotNull(racingStart);
                await Assert.ThrowsAsync<InvalidOperationException>(() => racingStart.WaitAsync(TimeSpan.FromSeconds(3), token));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    host.StartSessionAsync("idle", new(Cli: "codex"), token));
            });
        }
        finally { finish.TrySetResult(); }
        Assert.Equal("started", (await start).SessionId);
    }

    [Fact]
    public async Task StudioSeesAClosingTabUntilItsGracefulStopFinishes()
    {
        var host = Host();
        AddChild("finishing");
        var token = TestContext.Current.CancellationToken;
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _child = async (_, ct) =>
        {
            await stop.Task.WaitAsync(ct);
            return Idle;
        };
        var closing = host.DeleteTabAsync("finishing", token);
        try
        {
            Assert.Empty(Registry(host));
            await CheckDesktopCloseAsync("busy", _ =>
            {
                Assert.False(closing.IsCompleted);
                return Task.CompletedTask;
            });
        }
        finally { stop.TrySetResult(); }
        Assert.True(await closing);
        Assert.True(await host.AreAllTabsIdleAsync(token));
    }

    [Fact]
    public async Task StudioChecksTheRootEvenWhenThereAreNoTabs()
    {
        Host();
        var root = new TerminalSessionService(Mock.Of<ITerminalStateService>(), null!, Mock.Of<ILocalClientTracker>(), _desktop);
        var token = TestContext.Current.CancellationToken;
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = root.StartSessionAsync(LLM.Codex, "/project", resolveInitialPrompt: async () =>
        {
            await finish.Task.WaitAsync(token);
            throw new OperationCanceledException(token);
        });
        try
        {
            Assert.False(root.HasActiveSession);
            await CheckDesktopCloseAsync("busy", _ => Task.CompletedTask);
        }
        finally { finish.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.True(root.CanReclaim);
    }

    private async Task CheckDesktopCloseAsync(string expected, Func<TerminalSessionService, Task> duringClose)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var root = new TerminalSessionService(Mock.Of<ITerminalStateService>(), null!, Mock.Of<ILocalClientTracker>(), _desktop);
        await using var services = new ServiceCollection()
            .AddSingleton<ITerminalSessionService>(root)
            .AddSingleton<ITerminalTabHostService>(_host!)
            .BuildServiceProvider();
        var commands = new Pipe();
        var replies = new Pipe();
        using var input = new StreamReader(commands.Reader.AsStream());
        await using var writer = new StreamWriter(commands.Writer.AsStream()) { AutoFlush = true };
        using var reader = new StreamReader(replies.Reader.AsStream());
        await using var output = new StreamWriter(replies.Writer.AsStream());
        var watch = _desktop.WatchAsync(input, output, services.GetRequiredService<IServiceScopeFactory>(), timeout.Token);
        var id = Guid.NewGuid();
        await writer.WriteLineAsync($"prepare-close {id}");
        Assert.Equal($"studio-close {id} {expected}", await reader.ReadLineAsync(timeout.Token));
        Assert.True(_desktop.IsClosing);
        await duringClose(root);
        // Only the matching cancellation can admit the next check. Send a stale
        // cancellation first and verify that the extra prepare is ignored.
        await writer.WriteLineAsync($"cancel-close {Guid.NewGuid()}");
        await writer.WriteLineAsync($"prepare-close {Guid.NewGuid()}");
        await writer.WriteLineAsync($"cancel-close {id}");
        var next = Guid.NewGuid();
        await writer.WriteLineAsync($"prepare-close {next}");
        Assert.Equal($"studio-close {next} {expected}", await reader.ReadLineAsync(timeout.Token));
        await writer.WriteLineAsync($"cancel-close {next}");
        writer.Close();
        await watch.WaitAsync(timeout.Token);
        Assert.False(_desktop.IsClosing);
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
            Mock.Of<ILocalToolApiContext>(), Mock.Of<ITokenSavingsStore>(), _services.GetRequiredService<IServiceScopeFactory>(), _desktop);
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
