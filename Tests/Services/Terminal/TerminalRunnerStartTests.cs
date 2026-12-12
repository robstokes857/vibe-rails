using Moq;
using VibeRails.DB;
using VibeRails.Interfaces;
using VibeRails.Launches;
using VibeRails.Services;
using VibeRails.Services.AgentTools;
using VibeRails.Services.Environments.Steps;
using VibeRails.Services.Launches;
using VibeRails.Services.LlmProxy;
using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Services.Terminal;

/// <summary>
/// The one place a terminal session row is created from the runner (VIBE-51): a saved launch's run
/// snapshot decides where it started, so a tab run, a native run and a retry agree; every other
/// caller's value is passed through unchanged.
/// </summary>
public sealed class TerminalRunnerStartTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(20)]
    [InlineData(20_000)]
    public async Task HandoffMustBeSavedUnmodifiedBeforeSpawnEvenWhenItFits(int length)
    {
        var handoff = new SessionHandoff("line 1\r\n" + new string('x', length - 8), "source", "\ncard references");
        var state = new Mock<ITerminalStateService>();
        state.Setup(s => s.CreateSessionAsync(It.IsAny<string>(), It.IsAny<string>(), null, It.IsAny<bool>(),
                Ct, null, null, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), null))
            .ReturnsAsync("child");
        var commands = new Mock<ICommandService>(MockBehavior.Strict);
        commands.Setup(c => c.PrepareSessionAsync(LLM.Codex, null, null, null, handoff, "child", false, null))
            .ReturnsAsync(new PreparedTerminalSession("cmd", "shortened", [], new()));
        var repository = new Mock<IRepository>();
        repository.Setup(r => r.SaveSessionHandoffAsync("child", "source", handoff.Text, Ct))
            .ThrowsAsync(new IOException("storage unavailable"));
        var tools = new Mock<ILocalToolApiContext>(MockBehavior.Strict);
        var runner = new TerminalRunner(state.Object, commands.Object, tools.Object,
            Mock.Of<ILlmProxySessionState>(), Mock.Of<IAutomationConsumer>(), repository.Object,
            Mock.Of<IEnvironmentStepRunner>(), Mock.Of<IAppEventBus>());
        await Assert.ThrowsAsync<IOException>(() => runner.CreateSessionAsync(LLM.Codex, Path.GetTempPath(),
            null, null, Ct, handoff: handoff));
        repository.VerifyAll();
        state.Verify(s => s.CompleteSessionAsync("child", -1), Times.Once);
        tools.VerifyNoOtherCalls();
    }

    private static (TerminalRunner Runner, Func<SessionStart?> Recorded) Runner()
    {
        SessionStart? recorded = null;
        var state = new Mock<ITerminalStateService>();
        state.Setup(s => s.CreateSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(),
                It.IsAny<SessionStart?>()))
            .Callback(new InvocationAction(call => recorded = (SessionStart?)call.Arguments[10]))
            .ThrowsAsync(new SessionWasCreated());
        var runner = new TerminalRunner(state.Object, Mock.Of<ICommandService>(), Mock.Of<ILocalToolApiContext>(),
            Mock.Of<ILlmProxySessionState>(), Mock.Of<IAutomationConsumer>(), Mock.Of<IRepository>(),
            Mock.Of<IEnvironmentStepRunner>(), Mock.Of<IAppEventBus>());
        return (runner, () => recorded);
    }

    private static LaunchExecution Launch(string trigger, string? card, bool terminalTab, string? intent)
    {
        var preset = new LaunchPreset("preset-1", "Agent", "", LLM.Codex, new(), [], "Work", true, 1, DateTime.UnixEpoch, DateTime.UnixEpoch);
        var snapshot = new LaunchSnapshot(new(Path.GetTempPath(), Path.GetTempPath(), trigger, "occurrence", CardId: card,
            TerminalTab: terminalTab, StartIntent: intent), preset);
        var run = new LaunchRun("run-1", 1, preset.Id, "preset", Path.GetTempPath(), "occurrence", snapshot, "claimed", DateTime.UtcNow);
        return new LaunchExecution(Mock.Of<ILaunchStore>(), null!, run);
    }

    [Theory]
    [InlineData("board", "card", false, "worker", "board", "worker")]
    [InlineData("board", null, false, "manager", "board", "manager")]
    [InlineData("manual", null, true, null, "terminal_launch", null)]
    [InlineData("manual", null, false, null, "automation", null)]
    [InlineData("manual", "card", false, null, "automation", null)]
    [InlineData("board-lane", "card", false, null, "automation", null)]
    public async Task ASavedLaunchRecordsTheStartItsSnapshotNames(string trigger, string? card, bool terminalTab, string? intent,
        string source, string? expectedIntent)
    {
        var (runner, recorded) = Runner();
        // A value passed alongside a launch never overrides its snapshot.
        await Assert.ThrowsAsync<SessionWasCreated>(() => runner.CreateSessionAsync(LLM.Codex, Path.GetTempPath(), null, null, Ct,
            launch: Launch(trigger, card, terminalTab, intent), start: SessionStart.CommandLine));
        Assert.Equal((source, expectedIntent), (recorded()?.Source, recorded()?.Intent));
    }

    [Fact]
    public async Task WithoutALaunchTheCallersStartIsRecorded()
    {
        var (runner, recorded) = Runner();
        await Assert.ThrowsAsync<SessionWasCreated>(() => runner.CreateSessionAsync(LLM.Codex, Path.GetTempPath(), null, null, Ct,
            start: SessionStart.TerminalCli));
        Assert.Equal(SessionStart.TerminalCli, recorded());

        (runner, recorded) = Runner();
        await Assert.ThrowsAsync<SessionWasCreated>(() => runner.CreateSessionAsync(LLM.Codex, Path.GetTempPath(), null, null, Ct));
        Assert.Null(recorded());
    }

    private sealed class SessionWasCreated : Exception;
}
