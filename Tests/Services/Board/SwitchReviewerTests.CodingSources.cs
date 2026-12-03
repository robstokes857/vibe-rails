using Microsoft.Extensions.DependencyInjection;
using Moq;
using VibeRails.DTOs;
using VibeRails.Services;
using VibeRails.Services.Board;
using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Services.Board;

public sealed partial class SwitchReviewerTests
{
    [Theory]
    // The last column is the start intent recorded for the session (VIBE-51): a review delegated on
    // an Agent-workflow card is a code review even though its link origin is agent_worker.
    [InlineData("agent", "work", "task", null, "agent_manager", false, "manager")]
    [InlineData("agent", "manager", "research-spike", null, "agent_manager", false, "manager")]
    [InlineData("agent", "worker", "research-spike", null, "agent_worker_planning", false, "worker")]
    [InlineData("agent", "worker", "task", "--permission-mode plan", "agent_worker_planning", false, "worker")]
    [InlineData("agent", "worker", "task", "--permission-mode=plan", "agent_worker_planning", false, "worker")]
    [InlineData("agent", "worker", "task", "--mode plan", "agent_worker_planning", false, "worker")]
    [InlineData("agent", "worker", "task", "--agent=plan", "agent_worker_planning", false, "worker")]
    [InlineData("agent", "worker", "task", null, "agent_worker", true, "worker")]
    [InlineData("agent", "code_review", "research-spike", null, "agent_worker", false, "code_review")]
    [InlineData("manual", "work", "research-spike", null, "planning", false, "work")]
    [InlineData("manual", "work", "task", "--permission-mode plan", "planning", false, "work")]
    [InlineData("manual", "work", "task", null, "launch", true, "work")]
    [InlineData("manual", "chat", "research-spike", null, "chat", false, "chat")]
    [InlineData("manual", "code_review", "research-spike", null, "code_review", false, "code_review")]
    public async Task LaunchedRoleAndPurposeControlCodingEligibility_WithoutContextSamples(
        string workflow, string intent, string type, string? args, string origin, bool eligible, string startIntent)
    {
        await VerifyLaunch(workflow, intent, type, args, origin, eligible, earlyAttachment: false, startIntent);
        await VerifyLaunch(workflow, intent, type, args, origin, eligible, earlyAttachment: true, startIntent);
    }

    private async Task VerifyLaunch(string workflow, string intent, string type, string? args, string origin,
        bool eligible, bool earlyAttachment, string startIntent)
    {
        var launches = new VibeRails.Data.Sqlite.LaunchStore($"Data Source={Path.Combine(root, "launches.db")};Pooling=False");
        var launchService = new VibeRails.Services.Launches.LaunchService(launches, Mock.Of<VibeRails.Services.Jobs.IAutomationScriptService>(), boards);
        var selection = "base:claude";
        if (args is not null)
        {
            var preset = (await launchService.SavePresetAsync(null, new("Planning", "", "claude",
                AdditionalArgv: VibeRails.Utils.ShellArgSanitizer.ParseAndValidate(args).ToArray(), InitialPrompt: "Work"), Ct)).Preset;
            selection = $"preset:{preset.Id}:claude";
        }
        card = await boards.CreateCardAsync(project, new(null, "Role and purpose", "", selection, "low", null, [], false,
            Type: type, WorkflowMode: workflow, ManagerSelection: workflow == "agent" ? "base:claude" : null), Ct);
        var sessionId = Guid.NewGuid().ToString();
        await repository.CreateSessionAsync(sessionId, "claude", null, project, 1);
        BoardSessionRecord? earlyLink = null;
        string? startedTitle = null;
        StartTerminalRequest? started = null;
        var tabs = new Mock<ITerminalTabHostService>();
        tabs.SetupGet(t => t.MaxTabs).Returns(8);
        tabs.Setup(t => t.ListTabsAsync(Ct)).ReturnsAsync([]);
        tabs.Setup(t => t.CreateTabAsync(Ct)).ReturnsAsync(new TerminalTabStatusResponse("tab", DateTime.UtcNow, false));
        tabs.Setup(t => t.StartSessionAsync("tab", It.IsAny<StartTerminalRequest>(), Ct))
            .Returns(async (string tab, StartTerminalRequest request, CancellationToken token) =>
            {
                startedTitle = request.Title;
                started = request;
                if (request.LaunchClaim is { } claim) await launches.StartAsync(claim, sessionId, "Work", project, Environment.ProcessId, DateTime.UtcNow, ct: token);
                if (earlyAttachment)
                    earlyLink = await boards.LinkSessionAsync(project, card.Id, sessionId, null, selection, "claude", "Early attachment", "mcp", Ct);
                return new TerminalStatusResponse(true, sessionId, "claude", project);
            });
        // Context measurement is best effort. Eligibility must survive its failure.
        var estimator = new Mock<IBoardContextEstimator>(MockBehavior.Strict);
        using var services = new ServiceCollection().BuildServiceProvider();
        var dispatcher = new VibeRails.Services.Launches.LaunchDispatcher(launches, launchService, tabs.Object, services.GetRequiredService<IServiceScopeFactory>(), boards);
        var launcher = new BoardLaunchService(boards, tabs.Object, estimator.Object,
            launchStore: launches, launchService: launchService, launchDispatcher: dispatcher);
        await launcher.LaunchAsync(project, card.Id, null, Ct, intent);

        // Where the session started. A built-in CLI receives it as a server-only request field; a
        // saved Agent carries it in its run snapshot, which the tab's process reads.
        var expectedStart = VibeRails.DB.SessionStart.Board(startIntent);
        Assert.Equal(startIntent, expectedStart.Intent);
        if (started!.LaunchClaim is { } launchClaim)
        {
            Assert.Null(started.Start);
            var run = (await launches.GetRunAsync(launchClaim.RunId, Ct))!;
            Assert.Equal(startIntent, run.Snapshot.Context.StartIntent);
            Assert.Equal(expectedStart, VibeRails.DB.SessionStart.ForLaunch(run.Snapshot));
        }
        else Assert.Equal(expectedStart, started.Start);

        var linked = Assert.Single((await boards.GetCardDetailAsync(project, card.Id, Ct))!.Sessions);
        Assert.Equal(origin, linked.Origin);
        // A saved Agent (preset) launch is titled after the card like a base launch, not after the
        // preset, and its one link carries that title (VIBE-296 item 4).
        var cardTitle = $"{card.DisplayId} · Role and purpose";
        Assert.Equal(cardTitle, startedTitle);
        if (earlyLink is not null)
        {
            Assert.Equal(earlyLink.CreatedUtc, linked.CreatedUtc);
            Assert.Equal(earlyLink.DisplayName, linked.DisplayName);
        }
        else Assert.Equal(cardTitle, linked.DisplayName);
        if (intent != "code_review")
            Assert.Equal(!eligible, await boards.IsNonCodingSessionAsync(project, sessionId, Ct));
        if (origin == "agent_worker_planning")
        {
            tabs.Setup(t => t.ListTabsAsync(Ct)).ReturnsAsync([new("tab", DateTime.UtcNow, true, sessionId)]);
            await Assert.ThrowsAsync<BoardConflictException>(() => launcher.LaunchAsync(project, card.Id, null, Ct, "worker"));
        }

        var other = await boards.CreateCardAsync(project, new(null, "Additional card", "", null, "low", null, [], false), Ct);
        var service = new BoardService(boards, Mock.Of<IBoardCommitService>(), new NullBoardLiveSessionProbe());
        Assert.NotNull(await service.AttachSessionAsync(project, other.Id, sessionId, null, Ct));
        foreach (var target in new[] { card.Id, other.Id })
        {
            var dto = Assert.Single((await service.GetSessionsAsync(project, target, Ct))!);
            Assert.Equal(!eligible, dto.IsNonCoding);
            var settings = new BoardReviewSettings("session", sessionId, "Claimed coding contribution");
            if (eligible)
            {
                Assert.NotNull(await routing.SaveSettingsAsync(project, target, settings, Ct));
                var resolved = await routing.ResolveAsync(project, target, ReviewerRouting.SwitchDefault(), null, Ct);
                Assert.Null(resolved.Resolution.Problem);
                Assert.Equal("claude", resolved.Resolution.Source.Provider);
                Assert.Equal("codex", resolved.Resolution.Provider);
            }
            else
            {
                await Assert.ThrowsAsync<BoardValidationException>(() => routing.SaveSettingsAsync(project, target, settings, Ct));
                // An older version could have saved an invalid source. Resolution must reject it too.
                await boards.SaveReviewSettingsAsync(project, target, settings, Ct);
                var resolved = await routing.ResolveAsync(project, target, ReviewerRouting.SwitchDefault(), null, Ct);
                Assert.Contains("cannot be selected as coding evidence", resolved.Resolution.Problem);
                Assert.Null(resolved.Resolution.Source.Provider);
                await Assert.ThrowsAsync<BoardValidationException>(() => routing.RequireLaunchAsync(resolved, Ct));
            }
        }
        Assert.Equal(origin, Assert.Single((await boards.GetCardDetailAsync(project, card.Id, Ct))!.Sessions).Origin);
    }

    [Fact]
    public async Task NonCodingBatchLookupIsScopedAndHandlesMultipleBatches()
    {
        var session = await Session("claude", "agent_manager");
        var ids = Enumerable.Range(0, 101).Select(i => "missing-" + i).Concat([session, session]).ToList();
        Assert.Equal(session, Assert.Single(await boards.GetNonCodingSessionIdsAsync(project, ids, Ct)));
        Assert.Empty(await boards.GetNonCodingSessionIdsAsync(root, ids, Ct));
        Assert.Empty(await boards.GetNonCodingSessionIdsAsync(project, [], Ct));
    }

    [Fact]
    public async Task LaunchOriginConfirmationOnlyRefinesTheExactAttachment_AndDoesNotChangeDuplicateLinkBehavior()
    {
        var session = await Session("claude", "mcp");
        var other = await boards.CreateCardAsync(project, new(null, "Additional", "", null, "low", null, [], false), Ct);
        await boards.LinkSessionAsync(project, other.Id, session, null, "base:claude", "claude", "Other", "mcp", Ct);
        Assert.False(await boards.ConfirmSessionLaunchOriginAsync(root, card.Id, session, "agent_manager", Ct));
        Assert.False(await boards.ConfirmSessionLaunchOriginAsync(project, card.Id, "missing", "agent_manager", Ct));
        Assert.True(await boards.ConfirmSessionLaunchOriginAsync(project, other.Id, session, "agent_worker_planning", Ct));
        Assert.Equal("mcp", Assert.Single((await boards.GetCardDetailAsync(project, card.Id, Ct))!.Sessions).Origin);
        Assert.False(await boards.ConfirmSessionLaunchOriginAsync(project, other.Id, session, "agent_worker", Ct));
        await Assert.ThrowsAsync<BoardConflictException>(() =>
            boards.LinkSessionAsync(project, other.Id, session, null, "base:claude", "claude", "Duplicate", "mcp", Ct));
        Assert.Equal("agent_worker_planning", Assert.Single((await boards.GetCardDetailAsync(project, other.Id, Ct))!.Sessions).Origin);
    }
}
