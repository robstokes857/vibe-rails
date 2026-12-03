using Microsoft.Extensions.DependencyInjection;
using Moq;
using VibeRails;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Interfaces;
using VibeRails.Services;
using VibeRails.Services.AgentTools;
using VibeRails.Services.Board;
using VibeRails.Services.Environments;
using VibeRails.Services.Environments.Steps;
using VibeRails.Services.LlmProxy;
using VibeRails.Services.Terminal;
using VibeRails.Utils;
using Xunit;

namespace Tests;

/// <summary>
/// <c>FindEnvironmentByNameAsync</c> is a global lookup — environment names are unique across the
/// table but are not keyed by project. A hand-typed <c>vb --env &lt;name&gt;</c> therefore has to
/// check the row against the directory it is being launched from; without it, a name learned from
/// anywhere launches that environment's arguments, permission flags, and per-environment
/// credentials directory against whatever repository the user happens to be standing in.
/// </summary>
public sealed class CliLoopEnvironmentScopeTests
{
    private sealed class ReachedThePromptStage : Exception;

    [Fact]
    public async Task AnEnvironmentBelongingToAnotherProject_IsRefused()
    {
        var here = Path.Combine(Path.GetTempPath(), "cliloop-here");
        var (services, _) = BuildServices(Environment("other-project-env", Path.Combine(Path.GetTempPath(), "cliloop-elsewhere")));

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CliLoop.RunTerminalWithWebAsync(
                Args("other-project-env", here),
                services,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("belongs to another project", thrown.Message, StringComparison.Ordinal);
        Assert.Contains(here, thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRefusalHappensBeforeAnyOfTheEnvironmentsStepsRun()
    {
        // The Initial Message is resolved a few lines further down, and resolving one executes
        // every {{step:<id>}} it references. A rejected environment must not get that far.
        var (services, placeholders) = BuildServices(
            Environment("other-project-env", Path.Combine(Path.GetTempPath(), "cliloop-elsewhere")));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CliLoop.RunTerminalWithWebAsync(
                Args("other-project-env", Path.Combine(Path.GetTempPath(), "cliloop-here")),
                services,
                cancellationToken: TestContext.Current.CancellationToken));

        placeholders.Verify(
            item => item.ResolveLaunchAsync(
                It.IsAny<string>(), It.IsAny<PromptPlaceholderContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task AnEnvironmentInThisProject_IsLaunched()
    {
        // The check has to reject the right thing and only that thing — the sentinel throw from
        // the prompt stage is how this test observes the launch proceeding without spawning a PTY.
        var here = Path.Combine(Path.GetTempPath(), "cliloop-here");
        var (services, _) = BuildServices(Environment("my-env", here), throwAtPromptStage: true);

        await Assert.ThrowsAsync<ReachedThePromptStage>(() =>
            CliLoop.RunTerminalWithWebAsync(
                Args("my-env", here),
                services,
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnEnvironmentThatPredatesProjectScoping_IsNotLaunchable()
    {
        // Legacy rows remain stored without being available in every repository.
        var (services, _) = BuildServices(Environment("legacy-env", projectPath: null), throwAtPromptStage: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CliLoop.RunTerminalWithWebAsync(
                Args("legacy-env", Path.Combine(Path.GetTempPath(), "cliloop-here")),
                services,
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnUnknownName_SaysSoRatherThanFallingBackToACli()
    {
        var (services, _) = BuildServices(environment: null);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CliLoop.RunTerminalWithWebAsync(
                Args("no-such-env", Path.Combine(Path.GetTempPath(), "cliloop-here")),
                services,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("Unknown CLI or environment", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEnvIdLaunch_SkipsTheNameLookupEntirely()
    {
        // --env-id comes from a process that already resolved the row and checked it against the
        // project (and may have swapped WorkDir to a clone, which is not the project directory).
        // Re-checking it here would refuse legitimate clone-mode launches.
        var elsewhere = Path.Combine(Path.GetTempPath(), "cliloop-elsewhere");
        var environment = Environment("other-project-env", elsewhere);
        environment.Id = 7;
        var repository = new Mock<IRepository>();
        repository
            .Setup(item => item.GetEnvironmentByIdAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(environment);
        var (services, _) = BuildServices(repository, throwAtPromptStage: true);

        var args = Args("other-project-env", Path.Combine(Path.GetTempPath(), "cliloop-here"));
        args.EnvId = 7;

        await Assert.ThrowsAsync<ReachedThePromptStage>(() =>
            CliLoop.RunTerminalWithWebAsync(args, services, cancellationToken: TestContext.Current.CancellationToken));

        repository.Verify(
            item => item.FindEnvironmentByNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task BoardCardContext_ReachesTheSinglePromptResolutionPass()
    {
        var here = Path.Combine(Path.GetTempPath(), "cliloop-here");
        var (services, placeholders) = BuildServices(Environment("board-worker", here));
        PromptPlaceholderContext? captured = null;
        placeholders
            .Setup(item => item.ResolveLaunchAsync(
                It.IsAny<string>(), It.IsAny<PromptPlaceholderContext>(), It.IsAny<CancellationToken>()))
            .Callback<string?, PromptPlaceholderContext, CancellationToken>((_, context, _) => captured = context)
            .ThrowsAsync(new ReachedThePromptStage());

        await Assert.ThrowsAsync<ReachedThePromptStage>(() =>
            CliLoop.RunTerminalWithWebAsync(
                Args("board-worker", here),
                services,
                boardCardKey: "VB-23",
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("VB-23", captured?.BoardCardKey);
    }

    [Fact]
    public async Task AgentWorkflowCardMakesAutomationWorkerLeaveMovementToTheManager()
    {
        var here = Path.Combine(Path.GetTempPath(), "cliloop-managed");
        var boardStore = new Mock<IBoardStore>();
        boardStore.Setup(s => s.FindCardAsync(here, "VB-23", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardCardRecord("card_23", here, 23, "lane_1", 0, "Task", "Scope", "base:claude", "medium", null, [], false, 0,
                DateTime.UtcNow, DateTime.UtcNow, WorkflowMode: "agent", ManagerSelection: "base:codex"));
        var (services, placeholders) = BuildServices(Environment("board-worker", here), boardStore: boardStore.Object);
        string? template = null;
        placeholders.Setup(p => p.ResolveLaunchAsync(It.IsAny<string>(), It.IsAny<PromptPlaceholderContext>(), It.IsAny<CancellationToken>()))
            .Callback<string?, PromptPlaceholderContext, CancellationToken>((value, _, _) => template = value)
            .ThrowsAsync(new ReachedThePromptStage());

        await Assert.ThrowsAsync<ReachedThePromptStage>(() => CliLoop.RunTerminalWithWebAsync(Args("board-worker", here), services,
            boardCardKey: "VB-23", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("manager owns lane movement and closure", template);
        Assert.Contains("report_automation_step with passed or failed", template);
        Assert.DoesNotContain("Before moving, save your handoff", template);
        boardStore.Verify(s => s.FindCardAsync(here, "VB-23", It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// VIBE-229 review N1: a card-triggered Worker is a card agent, so it starts with every level in
    /// one block, App and Board under its saved-environment nudge and Card and Card type always, and
    /// the child is told the prompt already carries them.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CardAutomationStartsWithEveryContextLevel_AndTheChildAddsNone(bool customEnvsNudge)
    {
        var here = Path.Combine(Path.GetTempPath(), "cliloop-context");
        var boardStore = new Mock<IBoardStore>();
        boardStore.Setup(s => s.FindCardAsync(here, "VB-23", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardCardRecord("card_23", here, 23, "lane_1", 0, "Task", "Scope", "base:claude", "medium", null, [], false, 0,
                DateTime.UtcNow, DateTime.UtcNow, Type: "bug", BoardId: "board_1"));
        boardStore.Setup(s => s.GetAppContextSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new AppContextSettingsRecord("APP level", 1));
        boardStore.Setup(s => s.GetProjectContextSettingsAsync(here, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectContextSettingsRecord("PROJECT level", 1));
        boardStore.Setup(s => s.GetEveryContextSettingsAsync(here, "board_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardEveryContextSettingsRecord("BOARD level", 1));
        boardStore.Setup(s => s.GetContextSettingsAsync(here, "board_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardContextSettingsRecord(new("CARD level", [new("bug", "append", "TYPE level")]), 1));
        var (services, placeholders) = BuildServices(Environment("board-worker", here), boardStore: boardStore.Object);
        string? template = null;
        placeholders.Setup(p => p.ResolveLaunchAsync(It.IsAny<string>(), It.IsAny<PromptPlaceholderContext>(), It.IsAny<CancellationToken>()))
            .Callback<string?, PromptPlaceholderContext, CancellationToken>((value, _, _) => template = value)
            .ReturnsAsync((string value, PromptPlaceholderContext _, CancellationToken _) => new ResolvedPrompt(value, here));
        Mock.Get(services.GetRequiredService<ITerminalStateService>())
            .Setup(s => s.CreateSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<VibeRails.DB.SessionStart?>()))
            .ReturnsAsync("session-1");
        Func<bool, Task<IReadOnlyList<ContextLevels.Level>>>? childResolver = _ => Task.FromResult<IReadOnlyList<ContextLevels.Level>>([]);
        Mock.Get(services.GetRequiredService<ICommandService>())
            .Setup(c => c.PrepareSessionAsync(It.IsAny<LLM>(), It.IsAny<string?>(), It.IsAny<string[]?>(), It.IsAny<string?>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<Func<bool, Task<IReadOnlyList<ContextLevels.Level>>>?>()))
            .Callback<LLM, string?, string[]?, string?, string, string?, bool, Func<bool, Task<IReadOnlyList<ContextLevels.Level>>>?>(
                (_, _, _, _, _, _, _, resolver) => childResolver = resolver)
            .ThrowsAsync(new ReachedThePromptStage());

        await Assert.ThrowsAsync<ReachedThePromptStage>(() => CliLoop.RunTerminalWithWebAsync(Args("board-worker", here), services,
            boardCardKey: "VB-23", cancellationToken: TestContext.Current.CancellationToken,
            launchSettings: () => new Settings { CreateVibeStoryTracking = !customEnvsNudge, CreateVibeStoryTrackingCustomEnvs = customEnvsNudge }));

        const string heading = "Context supplied by the user, broadest first:";
        var cardLevels = "Card context:\nCARD level\n\nCard type context (Bug):\nTYPE level";
        Assert.Contains(heading + "\n\n" + (customEnvsNudge ? "App context:\nAPP level\n\n" : "") +
            "Project context:\nPROJECT level\n\n" + (customEnvsNudge ? "Board context:\nBOARD level\n\n" : "") + cardLevels, template);
        Assert.Equal(customEnvsNudge, template!.Contains("APP level", StringComparison.Ordinal));
        Assert.Equal(1, template.Split(heading).Length - 1);
        // The block sits before the Worker's own Initial Message.
        Assert.True(template.IndexOf(heading, StringComparison.Ordinal) < template.IndexOf("Initial message with a", StringComparison.Ordinal));
        Assert.Null(childResolver);
    }

    [Fact]
    public async Task NativeLaunchRecordsTheResolvedWorktreeAsItsWorkingDirectory()
    {
        var here = Path.Combine(Path.GetTempPath(), "cliloop-here");
        var checkout = Path.Combine(Path.GetTempPath(), "cliloop-worktree");
        var (services, placeholders) = BuildServices(Environment("my-env", here));
        placeholders.Setup(p => p.ResolveLaunchAsync(It.IsAny<string>(), It.IsAny<PromptPlaceholderContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedPrompt("work in " + checkout, checkout));
        var state = Mock.Get(services.GetRequiredService<ITerminalStateService>());
        // vb --env typed in the user's own terminal (or opened by a sandbox launch) records its start (VIBE-51).
        state.Setup(s => s.CreateSessionAsync(LlmParser.ToWireName(LLM.Claude), checkout, "my-env", It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), "work in " + checkout, null, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(),
                VibeRails.DB.SessionStart.CommandLine))
            .ThrowsAsync(new ReachedThePromptStage());

        await Assert.ThrowsAsync<ReachedThePromptStage>(() => CliLoop.RunTerminalWithWebAsync(
            Args("my-env", here), services, cancellationToken: TestContext.Current.CancellationToken));
        state.VerifyAll();
        placeholders.Verify(p => p.ResolveLaunchAsync(It.IsAny<string>(), It.IsAny<PromptPlaceholderContext>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static ParsedArgs Args(string environmentName, string workDir) => new()
    {
        IsLMBootstrap = true,
        LMBootstrapCli = environmentName,
        // Set explicitly so the git-root probe never runs: the check compares against this value,
        // and letting it fall back to the test runner's own directory would make the result
        // depend on where the suite was started from.
        WorkDir = workDir,
    };

    private static LLM_Environment Environment(string name, string? projectPath) => new()
    {
        Id = 1,
        CustomName = name,
        LLM = LLM.Claude,
        ProjectPath = projectPath,
        CustomPrompt = "Initial message with a {{step:2a1f0c4e-0000-4000-8000-000000000001}} reference",
    };

    private static (IServiceProvider Services, Mock<IPromptPlaceholderService> Placeholders) BuildServices(
        LLM_Environment? environment,
        bool throwAtPromptStage = false, IBoardStore? boardStore = null)
    {
        var repository = new Mock<IRepository>();
        repository
            .Setup(item => item.FindEnvironmentByNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(environment);
        return BuildServices(repository, throwAtPromptStage, boardStore);
    }

    private static (IServiceProvider Services, Mock<IPromptPlaceholderService> Placeholders) BuildServices(
        Mock<IRepository> repository,
        bool throwAtPromptStage, IBoardStore? boardStore = null)
    {
        var placeholders = new Mock<IPromptPlaceholderService>();
        if (throwAtPromptStage)
        {
            placeholders
                .Setup(item => item.ResolveLaunchAsync(
                    It.IsAny<string>(), It.IsAny<PromptPlaceholderContext>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new ReachedThePromptStage());
        }

        var services = new ServiceCollection();
        services.AddSingleton(repository.Object);
        services.AddSingleton(boardStore ?? new Mock<IBoardStore>().Object);
        services.AddSingleton(placeholders.Object);
        services.AddSingleton<ILlmParser, LlmParser>();
        services.AddSingleton(new Mock<ITerminalSessionService>().Object);
        // TerminalRunner is a concrete class, so it comes from real DI with mocked collaborators.
        // Nothing in these tests reaches RunCliWithWebAsync — every case ends at the scope check
        // or the prompt stage, both of which are ahead of it.
        services.AddSingleton(new Mock<ITerminalStateService>().Object);
        services.AddSingleton(new Mock<ICommandService>().Object);
        services.AddSingleton(new Mock<ILocalToolApiContext>().Object);
        services.AddSingleton(new Mock<ILlmProxySessionState>().Object);
        services.AddSingleton(new Mock<IAutomationConsumer>().Object);
        services.AddSingleton(new Mock<IEnvironmentStepRunner>().Object);
        services.AddSingleton(new Mock<IAppEventBus>().Object);
        services.AddSingleton<TerminalRunner>();

        return (services.BuildServiceProvider(), placeholders);
    }
}
