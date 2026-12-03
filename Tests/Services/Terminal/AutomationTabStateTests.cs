using System.Text.Json;
using Moq;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Services;
using VibeRails.Services.Terminal;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services.Terminal;

public sealed class AutomationTabStateTests
{
    [Theory]
    [InlineData(JobRunStatus.Succeeded, true)]
    [InlineData(JobRunStatus.Failed, true)]
    [InlineData(JobRunStatus.Running, false)]
    [InlineData(JobRunStatus.Queued, false)]
    public async Task MenuUsesTheRunOutcomeEvenWhenTheWrapperRemainsAlive(JobRunStatus status, bool expected)
    {
        Assert.Equal(expected, await Started().HasCompletedRunAsync(Jobs(status).Object,
            new(true, "outer"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task MenuCompletionNeverHidesAReplacementOrAnUnconfirmedSession()
    {
        var state = Started();
        var store = Mock.Of<IJobStore>(MockBehavior.Strict);
        Assert.False(await state.HasCompletedRunAsync(store, new(true, "other"), TestContext.Current.CancellationToken));
        Assert.False(await state.HasCompletedRunAsync(store, null, TestContext.Current.CancellationToken));
        state.BeginSessionStart();
        state.EndSessionStart(null);
        Assert.False(await state.HasCompletedRunAsync(store, new(true, "outer"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SessionStartDuringRunReadInvalidatesMenuCompletion()
    {
        var state = Started();
        var jobs = Jobs(JobRunStatus.Succeeded);
        jobs.Setup(store => store.GetRunAsync("run", It.IsAny<CancellationToken>())).Callback(() =>
        {
            state.BeginSessionStart();
            state.EndSessionStart(new(true, "other"));
        }).ReturnsAsync((await Jobs(JobRunStatus.Succeeded).Object.GetRunAsync("run", TestContext.Current.CancellationToken))!);
        Assert.False(await state.HasCompletedRunAsync(jobs.Object, new(true, "outer"), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(JobRunStatus.Succeeded)]
    [InlineData(JobRunStatus.Failed)]
    [InlineData(JobRunStatus.Cancelled)]
    [InlineData(JobRunStatus.TimedOut)]
    [InlineData(JobRunStatus.Interrupted)]
    public async Task FinishedRunWithFlushedRecordingCanBeReclaimedAndCannotRestart(JobRunStatus status)
    {
        var state = Started();
        var jobs = Jobs(status);
        var sessions = Sessions(DateTime.UtcNow);

        Assert.True(await state.TryReserveForReclamationAsync(jobs.Object, sessions.Object,
            _ => Task.FromResult<TerminalStatusResponse?>(new(false)), TestContext.Current.CancellationToken));
        Assert.Throws<InvalidOperationException>(state.BeginSessionStart);
        Assert.False(await state.TryReserveForReclamationAsync(jobs.Object, sessions.Object,
            _ => throw new InvalidOperationException("Already reserved"), TestContext.Current.CancellationToken));
        Assert.Equal("outer", state.LastSession?.SessionId);
    }

    [Theory]
    [InlineData(JobRunStatus.Queued)]
    [InlineData(JobRunStatus.Running)]
    [InlineData((JobRunStatus)99)]
    public async Task NonterminalOrUnknownRunNeverReclaimsItsTab(JobRunStatus status)
    {
        Assert.False(await Started().TryReserveForReclamationAsync(Jobs(status).Object,
            Mock.Of<ISessionStore>(MockBehavior.Strict), _ => throw new InvalidOperationException("No status read expected"),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnavailableChildIsNeverReclaimed()
    {
        Assert.False(await Started().TryReserveForReclamationAsync(Jobs(JobRunStatus.Succeeded).Object,
            Mock.Of<ISessionStore>(MockBehavior.Strict),
            _ => Task.FromResult<TerminalStatusResponse?>(null),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ActiveWrapperSessionOfAJustFinishedRunIsLeftToExitOnItsOwn()
    {
        // The run row is final but the wrapper shell has only had a moment to reach its `exit`.
        Assert.False(await Started().TryReserveForReclamationAsync(Jobs(JobRunStatus.Succeeded, DateTime.UtcNow).Object,
            Mock.Of<ISessionStore>(MockBehavior.Strict),
            _ => Task.FromResult<TerminalStatusResponse?>(new(true, "outer")),
            TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(JobRunStatus.Succeeded)]
    [InlineData(JobRunStatus.Failed)]
    [InlineData(JobRunStatus.Interrupted)]
    public async Task LingeringWrapperSessionOfAFinishedRunIsReclaimedAfterTheGrace(JobRunStatus status)
    {
        // VIBE-45: the workflow finished long ago but its outer shell never exited, so the child still
        // reports the run's own session as active. That recording is still open, so the session store
        // must not be consulted: closing the host is what ends it.
        var state = Started();
        var ended = DateTime.UtcNow - AutomationTabState.LingeringSessionGrace - TimeSpan.FromSeconds(1);
        Assert.True(await state.TryReserveForReclamationAsync(Jobs(status, ended).Object,
            Mock.Of<ISessionStore>(MockBehavior.Strict),
            _ => Task.FromResult<TerminalStatusResponse?>(new(true, "outer", "shell", "/project")),
            TestContext.Current.CancellationToken));
        Assert.Throws<InvalidOperationException>(state.BeginSessionStart);
    }

    [Fact]
    public async Task ActiveSessionThatIsNotTheRunsOwnIsNeverReclaimed()
    {
        var ended = DateTime.UtcNow - AutomationTabState.LingeringSessionGrace - TimeSpan.FromMinutes(5);
        Assert.False(await Started().TryReserveForReclamationAsync(Jobs(JobRunStatus.Succeeded, ended).Object,
            Mock.Of<ISessionStore>(MockBehavior.Strict),
            _ => Task.FromResult<TerminalStatusResponse?>(new(true, "another-session")),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnfinishedRecordingProtectsFinalOutputFlush()
    {
        Assert.False(await Started().TryReserveForReclamationAsync(Jobs(JobRunStatus.Succeeded).Object,
            Sessions(null).Object, _ => Task.FromResult<TerminalStatusResponse?>(new(false)),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnstartedAutomationHasNoReclaimableSession()
    {
        Assert.False(await new AutomationTabState("run", "workflow").TryReserveForReclamationAsync(
            Mock.Of<IJobStore>(MockBehavior.Strict), Mock.Of<ISessionStore>(MockBehavior.Strict),
            _ => throw new InvalidOperationException("No status read expected"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RepurposedAutomationHostIsNeverReclaimedForItsOldRun()
    {
        var state = Started();
        state.BeginSessionStart();
        state.EndSessionStart(new(true, "new-session"));

        Assert.False(await state.TryReserveForReclamationAsync(Jobs(JobRunStatus.Succeeded).Object,
            Mock.Of<ISessionStore>(MockBehavior.Strict), _ => throw new InvalidOperationException("No status read expected"),
            TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionStartRacingCompletionChecksProtectsHostEvenIfStartFinishes(bool finishStart)
    {
        var state = Started();
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readContinue = new TaskCompletionSource<TerminalStatusResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reclaim = state.TryReserveForReclamationAsync(Jobs(JobRunStatus.Succeeded).Object,
            Sessions(DateTime.UtcNow).Object, _ =>
            {
                readStarted.SetResult();
                return readContinue.Task;
            }, TestContext.Current.CancellationToken);
        await readStarted.Task;
        state.BeginSessionStart();
        if (finishStart)
            state.EndSessionStart(null); // Even a failed start invalidates the old status check.
        readContinue.SetResult(new(false));

        Assert.False(await reclaim);
        if (!finishStart)
            state.EndSessionStart(null);
        Assert.False(await state.TryReserveForReclamationAsync(Jobs(JobRunStatus.Succeeded).Object,
            Sessions(DateTime.UtcNow).Object, _ => Task.FromResult<TerminalStatusResponse?>(new(false)),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AmbiguousFailedStartNeverReclaimsUsingTheOlderRecording()
    {
        var state = Started();
        state.BeginSessionStart();
        state.EndSessionStart(null);

        Assert.Equal("outer", state.LastSession?.SessionId);
        Assert.False(await state.TryReserveForReclamationAsync(Mock.Of<IJobStore>(MockBehavior.Strict),
            Mock.Of<ISessionStore>(MockBehavior.Strict), _ => throw new InvalidOperationException("No status read expected"),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StatusFailureDoesNotReserveHostOrPreventLaterRetry()
    {
        var state = Started();
        var jobs = Jobs(JobRunStatus.Succeeded);
        var sessions = Sessions(DateTime.UtcNow);
        await Assert.ThrowsAsync<HttpRequestException>(() => state.TryReserveForReclamationAsync(jobs.Object,
            sessions.Object, _ => throw new HttpRequestException("Offline"), TestContext.Current.CancellationToken));
        Assert.True(await state.TryReserveForReclamationAsync(jobs.Object, sessions.Object,
            _ => Task.FromResult<TerminalStatusResponse?>(new(false)), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void AutomationIdentityAndUnavailableStatusSurviveAotSerialization()
    {
        var tab = new TerminalTabStatusResponse("tab", DateTime.UtcNow, false, "outer", "shell", "/project",
            "run", "Nightly build", StatusAvailable: false);
        var json = JsonSerializer.Serialize(tab, AppJsonSerializerContext.Default.TerminalTabStatusResponse);
        using var document = JsonDocument.Parse(json);
        Assert.Equal("run", document.RootElement.GetProperty("jobRunId").GetString());
        Assert.Equal("Nightly build", document.RootElement.GetProperty("automationName").GetString());
        Assert.False(document.RootElement.GetProperty("statusAvailable").GetBoolean());
        Assert.Equal(tab, JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.TerminalTabStatusResponse));
    }

    [Theory]
    [InlineData("succeeded", false, true, true)]
    [InlineData("running", false, true, false)]
    [InlineData("uncertain", false, true, false)]
    [InlineData("succeeded", true, true, false)]
    [InlineData("succeeded", false, false, false)]
    public async Task SavedLaunchReclamationRequiresTerminalRunIdleExactSessionAndFlushedRecording(string status, bool active, bool flushed, bool expected)
    {
        var state = new AutomationTabState("run", "Agent", savedLaunch: true);
        state.BeginSessionStart();
        state.EndSessionStart(new(true, "outer"));
        var runs = new Mock<VibeRails.Launches.ILaunchStore>(MockBehavior.Strict);
        runs.Setup(x => x.GetRunAsync("run", It.IsAny<CancellationToken>())).ReturnsAsync(
            new VibeRails.Launches.LaunchRun("run", 1, "preset", "preset", "/project", "event", null!, status, DateTime.UtcNow, SessionId: "outer"));
        var version = await state.CheckReclamationAsync(runs.Object, Sessions(flushed ? DateTime.UtcNow : null).Object,
            _ => Task.FromResult<TerminalStatusResponse?>(new(active, "outer")), TestContext.Current.CancellationToken);
        Assert.Equal(expected, version is not null);
        if (version is { } checkedVersion)
        {
            state.BeginSessionStart();
            state.EndSessionStart(new(true, "replacement"));
            Assert.False(state.TryReserveForReclamation(checkedVersion));
        }
    }

    /// <summary>
    /// VIBE-386: a reviewer an agent started on a base CLI has no run row, so its host is finished
    /// when its own session has ended. No Job or launch store is consulted.
    /// </summary>
    [Theory]
    [InlineData(false, null, true)]
    [InlineData(false, "outer", true)]
    [InlineData(true, "outer", false)]
    [InlineData(false, "replacement", false)]
    public void AgentReviewMenuCompletionFollowsItsOwnSession(bool active, string? reported, bool expected)
    {
        Assert.Equal(expected, StartedReview().HasEndedSession(new(active, reported)));
    }

    [Fact]
    public void AgentReviewIsNeverFinishedWhileUnstartedUnavailableOrUncertain()
    {
        Assert.False(new AutomationTabState("review_1", "Code review", sessionOnly: true).HasEndedSession(new(false)));
        var state = StartedReview();
        Assert.False(state.HasEndedSession(null));
        state.BeginSessionStart();
        Assert.False(state.HasEndedSession(new(false)));
        state.EndSessionStart(null); // A start that may have reached the child protects the host for good.
        Assert.False(state.HasEndedSession(new(false)));
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task AgentReviewHostIsReclaimedOnlyAfterItsSessionEndedAndItsRecordingFlushed(bool active, bool flushed, bool expected)
    {
        var state = StartedReview();
        var sessions = active ? Mock.Of<ISessionStore>(MockBehavior.Strict) : Sessions(flushed ? DateTime.UtcNow : null).Object;
        var version = await state.CheckReclamationAsync(sessions,
            _ => Task.FromResult<TerminalStatusResponse?>(new(active, active ? "outer" : null)), TestContext.Current.CancellationToken);
        Assert.Equal(expected, version is not null);
        if (version is { } checkedVersion)
        {
            Assert.True(state.TryReserveForReclamation(checkedVersion));
            Assert.Throws<InvalidOperationException>(state.BeginSessionStart);
        }
    }

    [Fact]
    public async Task AgentReviewHostWithAnUnavailableChildOrAnotherSessionIsKept()
    {
        var strict = Mock.Of<ISessionStore>(MockBehavior.Strict);
        Assert.Null(await StartedReview().CheckReclamationAsync(strict,
            _ => Task.FromResult<TerminalStatusResponse?>(null), TestContext.Current.CancellationToken));
        Assert.Null(await StartedReview().CheckReclamationAsync(strict,
            _ => Task.FromResult<TerminalStatusResponse?>(new(false, "replacement")), TestContext.Current.CancellationToken));
        Assert.Null(await new AutomationTabState("review_1", "Code review", sessionOnly: true).CheckReclamationAsync(strict,
            _ => throw new InvalidOperationException("No status read expected"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SessionStartRacingAnAgentReviewCheckInvalidatesIt()
    {
        var state = StartedReview();
        var version = await state.CheckReclamationAsync(Sessions(DateTime.UtcNow).Object, _ =>
        {
            state.BeginSessionStart();
            state.EndSessionStart(new(true, "replacement"));
            return Task.FromResult<TerminalStatusResponse?>(new(false));
        }, TestContext.Current.CancellationToken);
        Assert.False(version is { } checkedVersion && state.TryReserveForReclamation(checkedVersion));
    }

    private static AutomationTabState StartedReview()
    {
        var state = new AutomationTabState("review_1", "Code review · VIBE-1", sessionOnly: true);
        state.BeginSessionStart();
        state.EndSessionStart(new(true, "outer", "claude", "/project"));
        return state;
    }

    private static AutomationTabState Started()
    {
        var state = new AutomationTabState("run", "workflow");
        state.BeginSessionStart();
        state.EndSessionStart(new(true, "outer", "shell", "/project"));
        return state;
    }

    private static Mock<IJobStore> Jobs(JobRunStatus status, DateTime? endedUtc = null)
    {
        var jobs = new Mock<IJobStore>(MockBehavior.Strict);
        jobs.Setup(store => store.GetRunAsync("run", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobRunRecord("run", 1, JobTriggerKind.Manual, "manual:run", status, "workflow", "/project",
                LLM.NotSet, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow, endedUtc ?? DateTime.UtcNow, 0, null,
                false, null, TerminalSessionId: "outer"));
        return jobs;
    }

    private static Mock<ISessionStore> Sessions(DateTime? ended)
    {
        var sessions = new Mock<ISessionStore>(MockBehavior.Strict);
        sessions.Setup(store => store.GetSessionByIdAsync("outer", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionResponse("outer", "shell", null, "/project", DateTime.UtcNow, ended, ended is null ? null : 0));
        return sessions;
    }
}
