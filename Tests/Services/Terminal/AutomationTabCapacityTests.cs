using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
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
using VibeRails.Auth;

namespace Tests.Services.Terminal;

public sealed class AutomationTabCapacityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedDuplicateStartPreservesLiveContactAndAcceptedReplacementRotatesIt(bool concurrent)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var credentials = new AgentCredentialService();
        var context = new LocalToolApiContext("http://127.0.0.1:12345", new AuthService(), credentials);
        var attempts = new List<(string Session, string Tab)>();
        using var http = new StatusHandler(async (request, ct) =>
        {
            Assert.EndsWith("/start", request.RequestUri!.AbsolutePath);
            attempts.Add((request.Headers.GetValues("X-VibeRails-Tool-Session").Single(),
                request.Headers.GetValues("X-VibeRails-Tool-Tab").Single()));
            if (attempts.Count == 1) await Task.Delay(25, ct);
            if (attempts.Count == 2)
            {
                Assert.Equal("first", credentials.Authenticate(attempts[0].Session, attempts[0].Tab)?.SessionId);
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("A terminal session is already active.") };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                attempts.Count == 1 ? "{\"hasActiveSession\":true,\"sessionId\":\"first\"}" : "{\"hasActiveSession\":true,\"sessionId\":\"replacement\"}") };
        });
        var host = Host(services, http, toolContext: context);
        var registry = Registry(host);
        using var child = StartHarmlessProcess();
        try
        {
            AddChild(registry, "caller", child, 1, null);
            var first = host.StartSessionAsync("caller", new(Cli: "codex"), TestContext.Current.CancellationToken);
            if (!concurrent) await first;
            var duplicate = host.StartSessionAsync("caller", new(Cli: "codex"), TestContext.Current.CancellationToken);
            await first;
            await Assert.ThrowsAsync<InvalidOperationException>(() => duplicate);
            Assert.Equal("first", credentials.Authenticate(attempts[0].Session, attempts[0].Tab)?.SessionId);
            Assert.Null(credentials.Authenticate(attempts[1].Session, attempts[1].Tab));
            await host.StartSessionAsync("caller", new(Cli: "codex"), TestContext.Current.CancellationToken);
            Assert.Null(credentials.Authenticate(attempts[0].Session, attempts[0].Tab));
            Assert.Equal("replacement", credentials.Authenticate(attempts[2].Session, attempts[2].Tab)?.SessionId);
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    /// <summary>
    /// Where a session started reaches the tab's process only in private headers (VIBE-51), never in
    /// the JSON body the tab's route reads, and only when the root process set it.
    /// </summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData("terminal_cli", null)]
    [InlineData("board", "worker")]
    public async Task TheStartTravelsToTheTabProcessOnlyInPrivateHeaders(string? source, string? intent)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        string[] sentSource = [], sentIntent = [];
        string? body = null;
        using var http = new StatusHandler(async (request, ct) =>
        {
            sentSource = request.Headers.TryGetValues("X-VibeRails-Start-Source", out var sources) ? [.. sources] : [];
            sentIntent = request.Headers.TryGetValues("X-VibeRails-Start-Intent", out var intents) ? [.. intents] : [];
            body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"hasActiveSession\":true,\"sessionId\":\"started\"}") };
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var child = StartHarmlessProcess();
        try
        {
            AddChild(registry, "tab", child, 1, null);
            var start = source is null ? null : SessionStart.Parse(source, intent);
            await host.StartSessionAsync("tab", new(Cli: "codex") { Start = start }, TestContext.Current.CancellationToken);
            Assert.Equal(source is null ? [] : [source], sentSource);
            Assert.Equal(intent is null ? [] : [intent], sentIntent);
            Assert.DoesNotContain("\"start", body!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    /// <summary>
    /// The idle rule for a session nobody watches (VIBE-386) reaches the tab's process only in a
    /// private header, never in the JSON body, and only when the root process set it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloseWhenIdleTravelsToTheTabProcessOnlyInAPrivateHeader(bool closeWhenIdle)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        string[] sent = [];
        string? body = null;
        using var http = new StatusHandler(async (request, ct) =>
        {
            sent = request.Headers.TryGetValues("X-VibeRails-Close-When-Idle", out var values) ? [.. values] : [];
            body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"hasActiveSession\":true,\"sessionId\":\"started\"}") };
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var child = StartHarmlessProcess();
        try
        {
            AddChild(registry, "tab", child, 1, null);
            await host.StartSessionAsync("tab", new(Cli: "codex") { CloseWhenIdle = closeWhenIdle }, TestContext.Current.CancellationToken);
            Assert.Equal(closeWhenIdle ? ["true"] : [], sent);
            Assert.DoesNotContain("idle", body!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    /// <summary>
    /// VIBE-386: a reviewer an agent started is an Automation entry under its review id. It is listed
    /// as finished once its session has ended, and the scheduler closes it then; a running one stays.
    /// Neither a Job nor a launch store exists here, so the host must not ask one.
    /// </summary>
    [Fact]
    public async Task AgentReviewHostIsListedByItsReviewAndClosedOnceItsSessionEnded()
    {
        var sessions = new Mock<ISessionStore>(MockBehavior.Strict);
        sessions.Setup(s => s.GetSessionByIdAsync("outer", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionResponse("outer", "claude", null, "/project", DateTime.UtcNow, DateTime.UtcNow, 0));
        using var services = new ServiceCollection().AddSingleton(sessions.Object).BuildServiceProvider();
        // Port 10001 is the reviewer still working; 10002 has ended.
        using var http = new StatusHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.Port == 10001
                ? "{\"hasActiveSession\":true,\"sessionId\":\"outer\"}" : "{\"hasActiveSession\":false}")
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var placeholder = new Process();
        using var running = StartHarmlessProcess();
        using var ended = StartHarmlessProcess();
        try
        {
            AddChild(registry, "ordinary", placeholder, 0, null);
            AddChild(registry, "running", running, 1, StartedReview("review_running"));
            AddChild(registry, "ended", ended, 2, StartedReview("review_ended"));

            var tabs = await host.ListTabsAsync(TestContext.Current.CancellationToken);
            var listed = tabs.Single(t => t.TabId == "ended");
            Assert.Equal(("review_ended", "Code review · VIBE-1", true), (listed.JobRunId, listed.AutomationName, listed.AutomationCompleted));
            Assert.False(tabs.Single(t => t.TabId == "running").AutomationCompleted);
            Assert.Equal("review_running", tabs.Single(t => t.TabId == "running").JobRunId);

            await host.CloseCompletedAutomationTabsAsync(TestContext.Current.CancellationToken);
            Assert.False(registry.Contains("ended"));
            Assert.True(ended.HasExited);
            Assert.True(registry.Contains("running"));
            Assert.False(running.HasExited);
            Assert.True(registry.Contains("ordinary"));
            sessions.VerifyAll();
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            foreach (var process in new[] { running, ended })
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    private static AutomationTabState StartedReview(string reviewId)
    {
        var state = new AutomationTabState(reviewId, "Code review · VIBE-1", sessionOnly: true);
        state.BeginSessionStart();
        state.EndSessionStart(new(true, "outer", "claude", "/project"));
        return state;
    }

    [Theory]
    [InlineData("503")]
    [InlineData("timeout")]
    [InlineData("transport")]
    [InlineData("json")]
    public async Task AgentCloseRetriesTransientStatusFailureWithoutAnotherEvent(string failure)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var probes = 0;
        using var http = new StatusHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/status") && Interlocked.Increment(ref probes) <= 2)
            {
                if (failure == "timeout") throw new TaskCanceledException("status deadline");
                if (failure == "transport") throw new HttpRequestException("connection reset");
                return new HttpResponseMessage(failure == "503" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                    { Content = new StringContent("invalid json") };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                request.RequestUri.AbsolutePath.EndsWith("/start") ? "{\"hasActiveSession\":true,\"sessionId\":\"agent\"}" : "{\"hasActiveSession\":false}") };
        });
        var bus = new AppEventBus();
        var closed = new TaskCompletionSource<AppEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new ConcurrentQueue<AppEvent>();
        using var subscription = bus.Subscribe(e => { events.Enqueue(e); closed.TrySetResult(e); });
        var host = Host(services, http, bus);
        var registry = Registry(host);
        using var child = StartHarmlessProcess();
        try
        {
            AddChild(registry, "caller", child, 1, null);
            await host.StartSessionAsync("caller", new(Cli: "codex"), TestContext.Current.CancellationToken);
            Assert.False(await host.CloseAgentTabAsync("caller", "agent"));
            // A duplicate notification must not lose the pending request or remove twice.
            Assert.False(await host.CloseAgentTabAsync("caller", "agent"));
            var result = await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal("agent_terminal_closed", result.Type);
            Assert.Equal("agent", result.Payload.GetProperty("sessionId").GetString());
            Assert.Single(events);
            Assert.False(registry.Contains("caller"));
            Assert.True(child.HasExited);
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingAgentCloseDoesNotFollowAReplacementOrUncertainStart(bool startFails)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var starts = 0;
        var probes = 0;
        using var http = new StatusHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/start"))
            {
                if (++starts == 2 && startFails) throw new HttpRequestException("unknown start result");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                    starts == 1 ? "{\"hasActiveSession\":true,\"sessionId\":\"agent\"}" : "{\"hasActiveSession\":true,\"sessionId\":\"replacement\"}") };
            }
            Assert.EndsWith("/status", request.RequestUri.AbsolutePath);
            Interlocked.Increment(ref probes);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var child = StartHarmlessProcess();
        try
        {
            AddChild(registry, "caller", child, 1, null);
            await host.StartSessionAsync("caller", new(Cli: "codex"), TestContext.Current.CancellationToken);
            Assert.False(await host.CloseAgentTabAsync("caller", "agent"));
            var replacement = host.StartSessionAsync("caller", new(Cli: "codex"), TestContext.Current.CancellationToken);
            if (startFails) await Assert.ThrowsAsync<InvalidOperationException>(() => replacement);
            else await replacement;
            var pending = (HashSet<string>)registry["caller"]!.GetType().GetProperty("PendingAgentClosures")!.GetValue(registry["caller"])!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (pending.Count != 0) await Task.Delay(20, timeout.Token);
            Assert.Equal(1, probes); // A stale retry cannot probe or close the replacement.
            Assert.True(registry.Contains("caller"));
            Assert.False(child.HasExited);
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Fact]
    public async Task AgentCloseRemovesOnlyItsHostOnceAndAnnouncesRetainedSessionIdentity()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var requests = new List<string>();
        using var http = new StatusHandler(request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                request.RequestUri.AbsolutePath.EndsWith("/start") ? "{\"hasActiveSession\":true,\"sessionId\":\"agent\"}" : "{\"hasActiveSession\":false}") };
        });
        var bus = new AppEventBus();
        var events = new List<AppEvent>();
        using var subscription = bus.Subscribe(events.Add);
        var host = Host(services, http, bus);
        var registry = Registry(host);
        using var child = StartHarmlessProcess();
        using var unrelated = new Process();
        try
        {
            AddChild(registry, "caller", child, 1, null);
            AddChild(registry, "ordinary", unrelated, 2, null);
            await host.StartSessionAsync("caller", new(Cli: "codex"), TestContext.Current.CancellationToken);
            Assert.False(await host.CloseAgentTabAsync("caller", "old-agent"));
            Assert.False(child.HasExited);
            Assert.True(await host.CloseAgentTabAsync("caller", "agent"));
            Assert.False(await host.CloseAgentTabAsync("caller", "agent"));
            Assert.True(child.HasExited);
            Assert.True(registry.Contains("ordinary"));
            Assert.False(registry.Contains("caller"));
            var closed = Assert.Single(events);
            Assert.Equal("agent_terminal_closed", closed.Type);
            Assert.Equal("caller", closed.Payload.GetProperty("tabId").GetString());
            Assert.Equal("agent", closed.Payload.GetProperty("sessionId").GetString());
            Assert.Equal(new[] { "/api/v1/terminal/start", "/api/v1/terminal/status", "/api/v1/terminal/stop" }, requests);
            // No session/Board store is registered: removal never deletes recordings or links.
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedAgentCloseCannotKillAReplacementOrAnUncertainStart(bool startFails)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        using var http = new StatusHandler(async (request, _) =>
        {
            Assert.EndsWith("/start", request.RequestUri!.AbsolutePath); // Stale close must not even query/stop it.
            if (++starts == 2)
            {
                started.TrySetResult();
                await release.Task;
                if (startFails) throw new HttpRequestException("start result unknown");
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                starts == 1 ? "{\"hasActiveSession\":true,\"sessionId\":\"old\"}" : "{\"hasActiveSession\":true,\"sessionId\":\"replacement\"}") };
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var child = StartHarmlessProcess();
        try
        {
            AddChild(registry, "caller", child, 1, null);
            await host.StartSessionAsync("caller", new(Cli: "codex"), TestContext.Current.CancellationToken);
            var replacement = host.StartSessionAsync("caller", new(Cli: "codex"), TestContext.Current.CancellationToken);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var close = host.CloseAgentTabAsync("caller", "old");
            Assert.False(close.IsCompleted);
            release.TrySetResult();
            if (startFails) await Assert.ThrowsAsync<InvalidOperationException>(() => replacement);
            else await replacement;
            Assert.False(await close);
            Assert.False(await host.CloseAgentTabAsync("caller", "old"));
            Assert.True(registry.Contains("caller"));
            Assert.False(child.HasExited);
        }
        finally
        {
            release.TrySetResult();
            registry.Clear();
            await host.DisposeAsync();
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Fact]
    public async Task SessionStartCannotSlipBetweenAgentCloseValidationAndHostRemoval()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        using var http = new StatusHandler(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/start"))
            {
                starts++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"hasActiveSession\":true,\"sessionId\":\"agent\"}") };
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/status"))
            {
                checking.TrySetResult();
                await release.Task;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"hasActiveSession\":false}") };
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var child = StartHarmlessProcess();
        try
        {
            AddChild(registry, "caller", child, 1, null);
            await host.StartSessionAsync("caller", new(Cli: "codex"), TestContext.Current.CancellationToken);
            var close = host.CloseAgentTabAsync("caller", "agent");
            await checking.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var start = host.StartSessionAsync("caller", new(Cli: "codex"), TestContext.Current.CancellationToken);
            Assert.False(start.IsCompleted);
            release.TrySetResult();
            Assert.True(await close);
            await Assert.ThrowsAsync<InvalidOperationException>(() => start);
            Assert.Equal(1, starts);
            Assert.True(child.HasExited);
        }
        finally
        {
            release.TrySetResult();
            registry.Clear();
            await host.DisposeAsync();
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AgentCloseKeepsAnActiveOrUnavailableChild(bool active)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var http = new StatusHandler(request => new HttpResponseMessage(
            request.RequestUri!.AbsolutePath.EndsWith("/start") || active ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable)
        { Content = new StringContent("{\"hasActiveSession\":true,\"sessionId\":\"agent\"}") });
        var host = Host(services, http);
        var registry = Registry(host);
        using var child = StartHarmlessProcess();
        try
        {
            AddChild(registry, "caller", child, 1, null);
            await host.StartSessionAsync("caller", new(Cli: "codex"), TestContext.Current.CancellationToken);
            Assert.False(await host.CloseAgentTabAsync("caller", "agent"));
            Assert.True(registry.Contains("caller"));
            Assert.False(child.HasExited);
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Fact]
    public async Task TabListReportsFinishedWorkflowAndBoundsAnUnresponsiveChild()
    {
        var jobs = new Mock<IJobStore>(MockBehavior.Strict);
        jobs.Setup(s => s.GetRunAsync("finished", It.IsAny<CancellationToken>())).ReturnsAsync(Run("finished", JobRunStatus.Succeeded));
        using var services = new ServiceCollection().AddSingleton(jobs.Object).BuildServiceProvider();
        using var http = new StatusHandler(async (request, token) =>
        {
            if (request.RequestUri!.Port == 10002) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"hasActiveSession\":true,\"sessionId\":\"outer\"}") };
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var child = StartHarmlessProcess();
        try
        {
            AddChild(registry, "finished", child, 1, Started("finished"));
            AddChild(registry, "stalled", child, 2, Started("stalled"));
            var tabs = await host.ListTabsAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
            Assert.True(tabs.Single(t => t.TabId == "finished").AutomationCompleted);
            Assert.True(tabs.Single(t => t.TabId == "finished").HasActiveSession);
            Assert.False(tabs.Single(t => t.TabId == "stalled").AutomationCompleted);
            Assert.False(tabs.Single(t => t.TabId == "stalled").StatusAvailable);
            Assert.False(child.HasExited);
            jobs.VerifyAll();
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullHostReclaimsOnlyOldestConfirmedFinishedAutomation(bool unresponsiveOldest)
    {
        var jobs = new Mock<IJobStore>(MockBehavior.Strict);
        foreach (var (id, status) in new[] { ("running", JobRunStatus.Running), ("unavailable", JobRunStatus.Succeeded), ("oldest", JobRunStatus.Succeeded), ("newer", JobRunStatus.Succeeded) })
            jobs.Setup(store => store.GetRunAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(Run(id, status));
        var sessions = new Mock<ISessionStore>(MockBehavior.Strict);
        sessions.Setup(store => store.GetSessionByIdAsync("outer", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionResponse("outer", "shell", null, "/project", DateTime.UtcNow, DateTime.UtcNow, 0));
        using var services = new ServiceCollection().AddSingleton(jobs.Object).AddSingleton(sessions.Object).BuildServiceProvider();
        var requests = new ConcurrentQueue<string>();
        using var http = new StatusHandler(async (request, token) =>
        {
            requests.Enqueue($"{request.Method} {request.RequestUri!.Port}{request.RequestUri.AbsolutePath}");
            if (request.RequestUri.Port == 10003 && unresponsiveOldest)
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(request.RequestUri.Port == 10003 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            {
                Content = new StringContent("{\"hasActiveSession\":false}")
            };
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var placeholder = new Process();
        using var childProcess = StartHarmlessProcess();
        try
        {
            for (var i = 0; i < 95; i++)
                AddChild(registry, $"ordinary-{i}", placeholder, i, null);
            AddChild(registry, "starting", childProcess, 1, new AutomationTabState("starting", "Starting"));
            AddChild(registry, "running", childProcess, 2, Started("running"));
            AddChild(registry, "unavailable", childProcess, 3, Started("unavailable"));
            AddChild(registry, "oldest", childProcess, 4, Started("oldest"));
            var newer = Started("newer");
            AddChild(registry, "newer", childProcess, 5, newer);
            Assert.Equal(host.MaxTabs, registry.Count);

            await ReclaimIfFullAsync(host);

            Assert.Equal(99, registry.Count);
            Assert.False(registry.Contains("oldest"));
            Assert.True(registry.Contains("newer"));
            Assert.True(registry.Contains("running"));
            Assert.True(registry.Contains("unavailable"));
            Assert.True(registry.Contains("starting"));
            Assert.All(Enumerable.Range(0, 95), i => Assert.True(registry.Contains($"ordinary-{i}")));
            Assert.True(childProcess.HasExited);
            Assert.Equal(["GET 10003/api/v1/terminal/status", "GET 10004/api/v1/terminal/status", "GET 10005/api/v1/terminal/status", "POST 10004/api/v1/terminal/stop"], requests.Order());
            newer.BeginSessionStart(); // Probing multiple finished hosts reserves only the selected one.
            newer.EndSessionStart(new(true, "new-recording"));
            jobs.VerifyAll();
            sessions.VerifyAll();
        }
        finally
        {
            // Registry placeholders are not real host processes. Never send teardown to them.
            registry.Clear();
            await host.DisposeAsync();
            if (!childProcess.HasExited)
            {
                childProcess.Kill(entireProcessTree: true);
                await childProcess.WaitForExitAsync(TestContext.Current.CancellationToken);
            }
        }
    }

    [Fact]
    public async Task SchedulerClosesFinishedAutomationBelowCapacityAndKeepsOtherTabs()
    {
        var jobs = new Mock<IJobStore>(MockBehavior.Strict);
        jobs.Setup(s => s.GetRunAsync("finished", It.IsAny<CancellationToken>())).ReturnsAsync(Run("finished", JobRunStatus.Succeeded));
        jobs.Setup(s => s.GetRunAsync("running", It.IsAny<CancellationToken>())).ReturnsAsync(Run("running", JobRunStatus.Running));
        var sessions = new Mock<ISessionStore>(MockBehavior.Strict);
        sessions.Setup(s => s.GetSessionByIdAsync("outer", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionResponse("outer", "shell", null, "/project", DateTime.UtcNow, DateTime.UtcNow, 0));
        using var services = new ServiceCollection().AddSingleton(jobs.Object).AddSingleton(sessions.Object).BuildServiceProvider();
        using var http = new StatusHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"hasActiveSession\":false}") });
        var host = Host(services, http);
        var registry = Registry(host);
        using var placeholder = new Process();
        using var finished = StartHarmlessProcess();
        try
        {
            AddChild(registry, "ordinary", placeholder, 0, null);
            AddChild(registry, "starting", placeholder, 1, new AutomationTabState("starting", "Starting"));
            AddChild(registry, "running", placeholder, 2, Started("running"));
            AddChild(registry, "finished", finished, 3, Started("finished"));
            await host.CloseCompletedAutomationTabsAsync(TestContext.Current.CancellationToken);
            Assert.False(registry.Contains("finished"));
            Assert.True(finished.HasExited);
            Assert.True(registry.Contains("ordinary"));
            Assert.True(registry.Contains("starting"));
            Assert.True(registry.Contains("running"));
            sessions.VerifyAll();
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            if (!finished.HasExited) { finished.Kill(entireProcessTree: true); await finished.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Fact]
    public async Task SchedulerClosesFinishedRunWhoseWrapperSessionLingersAndKeepsFreshAndRunningHosts()
    {
        // VIBE-45: a run reaches a final status while its outer `pwsh … vb --job-run …; exit` wrapper never
        // exits, so the child keeps reporting the run's own session as active and the Automation menu shows
        // the finished agent as Running indefinitely. Once the run row is older than the grace window the
        // pass closes that host exactly like a dismissal: graceful stop first, then the process tree. A run
        // that ended moments ago is still given the chance to exit by itself, and a Running run is untouched.
        var past = DateTime.UtcNow - AutomationTabState.LingeringSessionGrace - TimeSpan.FromMinutes(1);
        var jobs = new Mock<IJobStore>(MockBehavior.Strict);
        jobs.Setup(s => s.GetRunAsync("lingering", It.IsAny<CancellationToken>())).ReturnsAsync(Run("lingering", JobRunStatus.Succeeded, past));
        jobs.Setup(s => s.GetRunAsync("fresh", It.IsAny<CancellationToken>())).ReturnsAsync(Run("fresh", JobRunStatus.Succeeded));
        jobs.Setup(s => s.GetRunAsync("running", It.IsAny<CancellationToken>())).ReturnsAsync(Run("running", JobRunStatus.Running));
        // An active session has no finished recording to wait for, so the session store is never consulted.
        var sessions = new Mock<ISessionStore>(MockBehavior.Strict);
        using var services = new ServiceCollection().AddSingleton(jobs.Object).AddSingleton(sessions.Object).BuildServiceProvider();
        var requests = new ConcurrentQueue<string>();
        using var http = new StatusHandler(request =>
        {
            requests.Enqueue($"{request.Method} {request.RequestUri!.Port}{request.RequestUri.AbsolutePath}");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"hasActiveSession\":true,\"sessionId\":\"outer\"}") };
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var placeholder = new Process();
        using var fresh = StartHarmlessProcess();
        using var lingering = StartHarmlessProcess();
        try
        {
            AddChild(registry, "ordinary", placeholder, 0, null);
            AddChild(registry, "running", placeholder, 1, Started("running"));
            AddChild(registry, "fresh", fresh, 2, Started("fresh"));
            AddChild(registry, "lingering", lingering, 3, Started("lingering"));
            await host.CloseCompletedAutomationTabsAsync(TestContext.Current.CancellationToken);
            Assert.False(registry.Contains("lingering"));
            Assert.True(lingering.HasExited);
            Assert.True(registry.Contains("ordinary"));
            Assert.True(registry.Contains("running"));
            Assert.True(registry.Contains("fresh"));
            Assert.False(fresh.HasExited);
            Assert.Equal(["GET 10002/api/v1/terminal/status", "GET 10003/api/v1/terminal/status", "POST 10003/api/v1/terminal/stop"], requests.Order());
            jobs.VerifyAll();
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            foreach (var process in new[] { fresh, lingering })
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Fact]
    public async Task SchedulerClosePassNeverWaitsBehindTabCreation()
    {
        // A Worker launch holds the creation gate through its pre-launch steps; the scheduler's close pass
        // (probes plus graceful stops) must neither wait for it nor make new-tab requests wait for itself.
        using var services = new ServiceCollection().BuildServiceProvider();
        using var http = new StatusHandler(_ => throw new InvalidOperationException("No reclamation probes expected"));
        var host = Host(services, http);
        var gate = (SemaphoreSlim)typeof(TerminalTabHostService)
            .GetField("_createGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
        await gate.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            await host.CloseCompletedAutomationTabsAsync(TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
        finally
        {
            gate.Release();
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task CapacityCheckLeavesFinishedAutomationForSchedulerWhenThereIsRoom()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var http = new StatusHandler(_ => throw new InvalidOperationException("No reclamation probes expected"));
        var host = Host(services, http);
        var registry = Registry(host);
        using var placeholder = new Process();
        try
        {
            AddChild(registry, "finished", placeholder, 1, Started("finished"));
            await ReclaimIfFullAsync(host);
            Assert.True(registry.Contains("finished"));
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task NinetyNineTabsAreRetainedAndFullOrdinaryHostRejectsCreationWithoutEviction()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var http = new StatusHandler(_ => throw new InvalidOperationException("No child calls expected"));
        var host = Host(services, http);
        var registry = Registry(host);
        using var placeholder = new Process();
        try
        {
            for (var i = 0; i < 99; i++)
                AddChild(registry, $"ordinary-{i}", placeholder, i, null);
            await ReclaimIfFullAsync(host);
            Assert.Equal(99, registry.Count);
            AddChild(registry, "ordinary-last", placeholder, 100, null);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.CreateTabAsync(TestContext.Current.CancellationToken));
            Assert.Equal("Maximum of 100 terminal tabs reached.", error.Message);
            Assert.Equal(100, registry.Count);
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
        }
    }

    // VIBE-159 review F1: a view asking again for its owned tab gets the host it has, running agent
    // included, never a second one (two windows, or a Start racing its own discovery).
    [Fact]
    public async Task AnOwnerGetsItsExistingHostInsteadOfASecondOne()
    {
        var ct = TestContext.Current.CancellationToken;
        using var services = new ServiceCollection().BuildServiceProvider();
        using var http = new StatusHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"hasActiveSession\":true,\"sessionId\":\"agent-session\",\"cli\":\"claude\"}")
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var placeholder = new Process();
        using var running = StartHarmlessProcess();
        try
        {
            AddChild(registry, "plain", placeholder, 1, null);
            AddChild(registry, "agent", running, 2, null, owner: "script-agent:a");
            // Full, so any attempt to spawn would throw instead of returning the existing host.
            for (var i = 0; i < 98; i++) AddChild(registry, $"fill-{i}", placeholder, 10 + i, null);

            var tab = await host.CreateTabAsync("script-agent:a", ct);
            Assert.Equal("agent", tab.TabId);
            Assert.Equal("script-agent:a", tab.Owner);
            Assert.True(tab.HasActiveSession);
            Assert.Equal("agent-session", tab.SessionId);
            Assert.Equal(100, registry.Count);

            var other = await Assert.ThrowsAsync<InvalidOperationException>(() => host.CreateTabAsync("script-agent:b", ct));
            Assert.Equal("Maximum of 100 terminal tabs reached.", other.Message);
            Assert.Equal("script-agent:a", (await host.ListTabsAsync(ct)).Single(t => t.TabId == "agent").Owner);
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            if (!running.HasExited) { running.Kill(entireProcessTree: true); await running.WaitForExitAsync(ct); }
        }
    }

    [Theory]
    [InlineData("idle", true)]
    [InlineData("active", false)]
    [InlineData("503", false)]
    [InlineData("json", false)]
    [InlineData("transport", false)]
    [InlineData("timeout", false)]
    [InlineData("missing-readiness", false)]
    [InlineData("cleanup", false)]
    public async Task OwnedCapacityReclaimsOnlyConfirmedIdleHosts(string status, bool removed)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var http = new StatusHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/status"))
            {
                if (status == "transport") throw new HttpRequestException("unavailable");
                if (status == "timeout") await Task.Delay(Timeout.Infinite, ct);
                return new HttpResponseMessage(status == "503" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                {
                    Content = new StringContent(status == "json" ? "invalid" :
                        status == "missing-readiness" ? "{\"hasActiveSession\":false}" :
                        status == "cleanup" ? "{\"hasActiveSession\":false,\"canReclaim\":false}" :
                        status == "active" ? "{\"hasActiveSession\":true,\"canReclaim\":true}" : "{\"hasActiveSession\":false,\"canReclaim\":true}")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var process = StartHarmlessProcess();
        using var placeholder = new Process();
        try
        {
            AddChild(registry, "owned", process, 1, null, "script-agent:a");
            for (var i = 0; i < 98; i++) AddChild(registry, $"ordinary-{i}", placeholder, i + 2, null);
            await ReclaimOwnedAsync(host);
            Assert.True(registry.Contains("owned")); // No pressure, no eviction.
            AddChild(registry, "last", placeholder, 100, null);
            await ReclaimOwnedAsync(host);
            Assert.Equal(!removed, registry.Contains("owned"));
            Assert.Equal(removed, process.HasExited);
            Assert.Equal(removed ? 99 : 100, registry.Count);
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Fact]
    public async Task OwnedReclamationHoldsSessionGateUntilRemoval()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new StatusHandler(async (request, ct) =>
        {
            Assert.DoesNotContain("/start", request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath.EndsWith("/status"))
            {
                checking.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"hasActiveSession\":false,\"canReclaim\":true}") };
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var process = StartHarmlessProcess();
        using var placeholder = new Process();
        try
        {
            AddChild(registry, "owned", process, 1, null, "script-agent:a");
            for (var i = 0; i < 99; i++) AddChild(registry, $"ordinary-{i}", placeholder, i + 2, null);
            var reclaim = ReclaimOwnedAsync(host);
            await checking.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var start = host.StartSessionAsync("owned", new(Cli: "codex"), TestContext.Current.CancellationToken);
            Assert.False(start.IsCompleted);
            release.TrySetResult();
            await reclaim;
            await Assert.ThrowsAsync<InvalidOperationException>(() => start);
            Assert.True(process.HasExited);
        }
        finally
        {
            release.TrySetResult();
            registry.Clear();
            await host.DisposeAsync();
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Theory]
    [InlineData("flushing")]
    [InlineData("missing")]
    [InlineData("unavailable")]
    public async Task OwnedReclamationWaitsForRecordingFinalization(string recordingState)
    {
        var finalized = false;
        var sessions = new Mock<ISessionStore>();
        sessions.Setup(s => s.GetSessionByIdAsync("owned-session", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (!finalized && recordingState == "unavailable") throw new InvalidOperationException("store unavailable");
                if (!finalized && recordingState == "missing") return null;
                return new SessionResponse("owned-session", "codex", null, "/project", DateTime.UtcNow,
                    finalized ? DateTime.UtcNow : null, 0);
            });
        using var services = new ServiceCollection().AddSingleton(sessions.Object).BuildServiceProvider();
        using var http = new StatusHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/start")
                ? "{\"hasActiveSession\":true,\"sessionId\":\"owned-session\"}" : "{\"hasActiveSession\":false,\"canReclaim\":true}")
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var process = StartHarmlessProcess();
        using var placeholder = new Process();
        try
        {
            AddChild(registry, "owned", process, 1, null, "script-agent:a");
            for (var i = 0; i < 99; i++) AddChild(registry, $"ordinary-{i}", placeholder, i + 2, null);
            await host.StartSessionAsync("owned", new(Cli: "codex"), TestContext.Current.CancellationToken);
            await ReclaimOwnedAsync(host);
            Assert.True(registry.Contains("owned"));
            Assert.False(process.HasExited);
            finalized = true;
            await ReclaimOwnedAsync(host);
            Assert.False(registry.Contains("owned"));
            Assert.True(process.HasExited);
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedReclamationRetainsUnconfirmedStartEvenAfterLaterSuccess(bool cancelled)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var starts = 0;
        using var http = new StatusHandler(request =>
        {
            Assert.EndsWith("/start", request.RequestUri!.AbsolutePath); // No status probe or stop is safe.
            if (++starts == 1)
            {
                if (cancelled) throw new TaskCanceledException("caller disconnected during child startup");
                throw new HttpRequestException("start response lost");
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"hasActiveSession\":true,\"sessionId\":\"later\"}") };
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var process = StartHarmlessProcess();
        using var placeholder = new Process();
        try
        {
            AddChild(registry, "owned", process, 1, null, "script-agent:a");
            for (var i = 0; i < 99; i++) AddChild(registry, $"ordinary-{i}", placeholder, i + 2, null);
            await Assert.ThrowsAnyAsync<Exception>(() => host.StartSessionAsync("owned", new(Cli: "codex"), TestContext.Current.CancellationToken));
            await ReclaimOwnedAsync(host);
            Assert.True(registry.Contains("owned"));
            await host.StartSessionAsync("owned", new(Cli: "codex"), TestContext.Current.CancellationToken);
            await ReclaimOwnedAsync(host);
            Assert.True(registry.Contains("owned"));
            Assert.False(process.HasExited);
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    private static Task ReclaimOwnedAsync(TerminalTabHostService host) => (Task)typeof(TerminalTabHostService)
        .GetMethod("ReclaimIdleOwnedTabIfFullAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(host, [TestContext.Current.CancellationToken])!;

    [Theory]
    [InlineData("blank", true)]
    [InlineData("active", false)]
    [InlineData("unavailable", false)]
    [InlineData("invalid", false)]
    [InlineData("not-ready", false)]
    [InlineData("history", false)]
    [InlineData("unconfirmed", false)]
    [InlineData("owned", false)]
    [InlineData("automation", false)]
    [InlineData("external-session", false)]
    public async Task UnusedPruneRequiresAConfirmedNeverStartedOrdinaryHost(string scenario, bool removed)
    {
        var ct = TestContext.Current.CancellationToken;
        using var services = new ServiceCollection().BuildServiceProvider();
        using var http = new StatusHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/start"))
            {
                if (scenario == "unconfirmed") throw new HttpRequestException("lost startup acknowledgement");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"hasActiveSession\":true,\"sessionId\":\"old-session\"}") };
            }
            return new HttpResponseMessage(scenario == "unavailable" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            {
                Content = new StringContent(scenario switch
                {
                    "invalid" => "invalid JSON",
                    "active" => "{\"hasActiveSession\":true,\"canReclaim\":true}",
                    "not-ready" => "{\"hasActiveSession\":false}",
                    "external-session" => "{\"hasActiveSession\":false,\"canReclaim\":true,\"sessionId\":\"existing\"}",
                    _ => "{\"hasActiveSession\":false,\"canReclaim\":true}"
                })
            };
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var process = StartHarmlessProcess();
        try
        {
            AddChild(registry, "tab", process, 1, scenario == "automation" ? new AutomationTabState("run", "Agent") : null,
                scenario == "owned" ? "script-agent:one" : null);
            if (scenario == "history") await host.StartSessionAsync("tab", new(Cli: "codex"), ct);
            if (scenario == "unconfirmed")
                await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartSessionAsync("tab", new(Cli: "codex"), ct));
            Assert.Equal(removed, await host.PruneUnusedTabAsync("tab", ct));
            Assert.Equal(!removed, registry.Contains("tab"));
            Assert.Equal(removed, process.HasExited);
        }
        finally
        {
            registry.Clear();
            await host.DisposeAsync();
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(ct); }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnusedPruneAndStartCannotPassEachOther(bool startFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        using var services = new ServiceCollection().BuildServiceProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        using var http = new StatusHandler(async (request, token) =>
        {
            var start = request.RequestUri!.AbsolutePath.EndsWith("/start");
            if (start) Interlocked.Increment(ref starts);
            if (request.RequestUri.AbsolutePath.EndsWith(startFirst ? "/start" : "/status"))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(start
                ? "{\"hasActiveSession\":true,\"sessionId\":\"session\"}"
                : "{\"hasActiveSession\":false,\"canReclaim\":true}") };
        });
        var host = Host(services, http);
        var registry = Registry(host);
        using var process = StartHarmlessProcess();
        try
        {
            AddChild(registry, "tab", process, 1, null);
            if (startFirst)
            {
                var start = host.StartSessionAsync("tab", new(Cli: "codex"), ct);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.False(await host.PruneUnusedTabAsync("tab", ct));
                release.TrySetResult();
                await start;
                Assert.False(process.HasExited);
            }
            else
            {
                var prune = host.PruneUnusedTabAsync("tab", ct);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                var start = host.StartSessionAsync("tab", new(Cli: "codex"), ct);
                release.TrySetResult();
                Assert.True(await prune);
                await Assert.ThrowsAsync<InvalidOperationException>(() => start);
                Assert.Equal(0, starts);
            }
        }
        finally
        {
            release.TrySetResult();
            registry.Clear();
            await host.DisposeAsync();
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(ct); }
        }
    }

    private static TerminalTabHostService Host(ServiceProvider services, HttpMessageHandler http, IAppEventBus? events = null,
        ILocalToolApiContext? toolContext = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(value => value.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(http, disposeHandler: false));
        return new TerminalTabHostService(factory.Object, Mock.Of<ILocalClientTracker>(), events ?? Mock.Of<IAppEventBus>(),
            toolContext ?? Mock.Of<ILocalToolApiContext>(), Mock.Of<ITokenSavingsStore>(), services.GetRequiredService<IServiceScopeFactory>());
    }

    private static IDictionary Registry(TerminalTabHostService host) => (IDictionary)typeof(TerminalTabHostService)
        .GetField("_tabs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;

    private static void AddChild(IDictionary registry, string id, Process process, int order, AutomationTabState? automation, string? owner = null)
    {
        var childType = typeof(TerminalTabHostService).GetNestedType("TerminalChildProcess", BindingFlags.NonPublic)!;
        var child = Activator.CreateInstance(childType,
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
            [id, process, 10000 + order, "", "session-token", "tab-token", DateTime.UnixEpoch.AddSeconds(order), automation], null)!;
        if (owner is not null) childType.GetProperty("Owner")!.SetValue(child, owner);
        registry.Add(id, child);
    }

    private static Task ReclaimIfFullAsync(TerminalTabHostService host) => (Task)typeof(TerminalTabHostService)
        .GetMethod("ReclaimCompletedAutomationTabIfFullAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(host, [TestContext.Current.CancellationToken, true])!;

    private static AutomationTabState Started(string id)
    {
        var state = new AutomationTabState(id, id);
        state.BeginSessionStart();
        state.EndSessionStart(new(true, "outer", "shell", "/project"));
        return state;
    }

    private static JobRunRecord Run(string id, JobRunStatus status, DateTime? endedUtc = null) => new(id, 1, JobTriggerKind.Manual, $"manual:{id}",
        status, id, "/project", LLM.NotSet, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow,
        endedUtc ?? DateTime.UtcNow, 0, null, false, null, TerminalSessionId: "outer");

    private static Process StartHarmlessProcess()
    {
        var start = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? VibeRails.Utils.PathExecutable.Resolve("powershell.exe") : "/bin/sh",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var arg in OperatingSystem.IsWindows()
            ? new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 120" }
            : new[] { "-c", "sleep 120" })
            start.ArgumentList.Add(arg);
        return Process.Start(start)!;
    }

    private sealed class StatusHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public StatusHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
            : this((request, _) => Task.FromResult(respond(request))) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request, cancellationToken);
    }
}
