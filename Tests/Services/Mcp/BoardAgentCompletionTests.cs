using Microsoft.Data.Sqlite;
using Moq;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Services;
using VibeRails.Services.Board;
using VibeRails.Services.Mcp;
using VibeRails.Services.Mcp.Tools;
using Xunit;

namespace Tests.Services.Mcp;

public sealed class BoardAgentCompletionTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "board-agent-" + Guid.NewGuid().ToString("N"));
    private readonly BoardStore store;
    private readonly Repository repository;
    private readonly JobStore jobs;
    private readonly BoardService service;
    private readonly Resolver resolver;
    private readonly BoardTool tool;
    private readonly VibeRails.Data.Sqlite.LaunchStore launches;
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public BoardAgentCompletionTests()
    {
        Directory.CreateDirectory(root);
        var state = $"Data Source={Path.Combine(root, "state.db")};Pooling=False";
        repository = new Repository(state);
        store = new BoardStore($"Data Source={Path.Combine(root, "board.db")};Pooling=False", state);
        jobs = new JobStore(state, store);
        service = new BoardService(store, Mock.Of<IBoardCommitService>(), new NullBoardLiveSessionProbe());
        resolver = new Resolver(root);
        launches = new($"Data Source={Path.Combine(root, "launches.db")};Pooling=False");
        tool = new BoardTool(service, resolver, store, new BoardWorkflowService(), launches: launches);
    }

    [Fact]
    public async Task CompletionIsDurableIdempotentScopedAndDoesNotEndTheProcess()
    {
        var card = await Card();
        var session = Guid.NewGuid().ToString();
        resolver.CurrentSessionId = session;
        Assert.StartsWith("FAIL:", await tool.CompleteBoardAgent("Ready", card: card.Key, cancellationToken: Ct));
        await repository.CreateSessionAsync(session, "codex", null, root, Environment.ProcessId);
        await store.LinkSessionAsync(root, card.Id, session, "tab", "base:codex", "codex", "Reviewer", "automation", Ct);
        await store.AddCommentAsync(root, card.Id, BoardAuthor.Agent("Reviewer", "codex", session), "Checking regressions", Ct);
        var completion = await tool.CompleteBoardAgent("Tests passed", cancellationToken: Ct);
        Assert.Contains("reported succeeded", completion);
        Assert.DoesNotContain("You may now exit", completion);
        Assert.DoesNotContain("end_agent_session", completion);
        Assert.Contains("Tests passed", await tool.CompleteBoardAgent("This retry cannot rewrite the result", "failed", cancellationToken: Ct));
        Assert.Null((await repository.GetSessionByIdAsync(session, Ct))!.EndedUTC);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            var retry = await service.CompleteAgentAsync(root.ToUpperInvariant(), card.Id, session, "failed", "case variant retry", Ct);
            Assert.Equal("Tests passed", retry!.Summary);
            Assert.Single(await store.GetAgentCompletionsAsync(root, card.Id, Ct));
        }

        var secondClient = new BoardTool(service, new Resolver(root), store, new BoardWorkflowService());
        var status = await secondClient.GetBoardAgentStatus(card.Key, session, Ct);
        Assert.Contains("Agent reported succeeded", status);
        Assert.Contains("Tests passed", status);
        Assert.Contains("Checking regressions", status);
        Assert.Contains("liveness unknown", status); // A stdio host has no live PTY probe.
        Assert.Contains("Poll about once a minute while waiting", status);
        Assert.DoesNotContain("10 seconds", status);
        await repository.CompleteSessionAsync(session, 7);
        Assert.Contains("exit code 7", await secondClient.GetBoardAgentStatus(card.Key, session, Ct));
        Assert.Empty(await store.GetAgentCompletionsAsync(Path.Combine(root, "other"), card.Id, Ct));
        Assert.Empty(await store.GetAgentSessionsAsync(Path.Combine(root, "other"), card.Id, session, Ct));
        Assert.StartsWith("FAIL:", await secondClient.CompleteBoardAgent("Cannot impersonate the agent", card: card.Key, cancellationToken: Ct));
        var other = await Card();
        Assert.StartsWith("FAIL:", await tool.GetBoardAgentStatus(other.Key, session, Ct));
    }

    [Fact]
    public async Task StatusPreservesPlanningWorkerRole()
    {
        var card = await Card();
        var session = Guid.NewGuid().ToString();
        await store.LinkSessionAsync(root, card.Id, session, null, "base:claude", "claude", "Planner", "agent_worker_planning", Ct);
        Assert.Contains("role: worker (planning)", await tool.GetBoardAgentStatus(card.Key, session, Ct));
    }

    [Fact]
    public async Task PollingSeesPendingQueuedAndFailedRunsBeforeARecordingExists()
    {
        var card = await Card();
        var launchService = new VibeRails.Services.Launches.LaunchService(launches, Mock.Of<VibeRails.Services.Jobs.IAutomationScriptService>());
        var preset = (await launchService.SavePresetAsync(null, new("Review", "", "codex", InitialPrompt: "Review"), Ct)).Preset;
        var review = (await store.GetColumnsAsync(root, Ct)).Single(c => c.Name == "Review");
        await store.SaveLaunchLaneAsync(root, review.Id, new([new(preset.Id, "preset")], 0), Ct);
        await store.MoveCardAsync(root, card.Id, review.Id, null, Ct);
        Assert.Contains("not queued", await tool.GetBoardAgentStatus(card.Key, cancellationToken: Ct));
        var entry = Assert.Single(await store.GetLaunchEventsAsync(root, card.Id, Ct));
        var run = await launchService.EnqueueAsync("preset", preset.Id, new(root, root, "board-lane", "test", CardId: card.Id, LaneEntryId: entry.Id), Ct);
        await store.AcknowledgeLaunchEventAsync(entry.Id, run.Id, Ct);
        Assert.Contains(run.Id, await tool.GetBoardAgentStatus(card.Key, cancellationToken: Ct));
        var claim = (await launches.TryClaimAsync(run.Id, 3, 1, DateTime.UtcNow, Ct))!;
        await launches.CompleteAsync(claim, "failed", 1, "Worker failed before launch", ct: Ct);
        var failed = await tool.GetBoardAgentStatus(card.Key, cancellationToken: Ct);
        Assert.Contains("failed", failed);
        Assert.Contains("Worker failed before launch", failed);
        var other = await Card();
        Assert.DoesNotContain(run.Id, await tool.GetBoardAgentStatus(other.Key, cancellationToken: Ct));
    }

    [Theory]
    [InlineData("", "succeeded")]
    [InlineData("valid", "maybe")]
    public async Task InvalidCompletionDoesNotPersist(string summary, string outcome)
    {
        var card = await Card();
        resolver.CurrentSessionId = Guid.NewGuid().ToString();
        await store.LinkSessionAsync(root, card.Id, resolver.CurrentSessionId, null, "", "codex", "Agent", "mcp", Ct);
        Assert.StartsWith("FAIL:", await tool.CompleteBoardAgent(summary, outcome, card.Key, Ct));
        Assert.Empty(await store.GetAgentCompletionsAsync(root, card.Id, Ct));
    }

    [Fact]
    public async Task PollingBoundsSessionsAndLatestUpdateAndCanFindAnOlderSession()
    {
        var card = await Card();
        var ids = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            var id = Guid.NewGuid().ToString();
            ids.Add(id);
            await store.LinkSessionAsync(root, card.Id, id, null, "", "codex", "Agent", "mcp", Ct);
            await store.AddNoteAsync(root, card.Id, BoardAuthor.Agent("Agent", "codex", id), new string('x', 5000), Ct);
        }
        var statuses = await store.GetAgentSessionsAsync(root, card.Id, cancellationToken: Ct);
        Assert.Equal(10, statuses.Count);
        Assert.All(statuses, s => Assert.Equal(600, s.LastUpdate!.Length));
        Assert.Single(await store.GetAgentSessionsAsync(root, card.Id, ids[0], Ct));
        Assert.Contains(ids[0], await tool.GetBoardAgentStatus(card.Key, ids[0], Ct));
    }

    [Fact]
    public async Task ReviewToolsRegisterLinkedSessions_RequireOwnership_AndExposeCanonicalIncompleteReport()
    {
        var card = await Card();
        Assert.StartsWith("FAIL:", await tool.BeginBoardReview("unknown", "No session", card: card.Key, cancellationToken: Ct));
        var session = Guid.NewGuid().ToString(); resolver.CurrentSessionId = session;
        await store.LinkSessionAsync(root, card.Id, session, null, "base:codex", "codex", "Reviewer", "code_review", Ct);
        await store.SaveReviewAsync(root, new("review", card.Id, "codex", "Reviewer", DateTime.UtcNow, SessionId: session), Ct);
        Assert.Contains("Scope ambiguous", await tool.BeginBoardReview("unknown", "Several unrelated changes", card: card.Key, cancellationToken: Ct));
        Assert.Contains("Incomplete", await tool.SaveBoardReview("review", "No findings reported", "None", "Read handoff", "Unknown scope", card.Key, Ct));
        Assert.Contains("Incomplete", await tool.GetBoardReviews(card.Key, "review", cancellationToken: Ct));
        Assert.Contains("get_board_reviews", await tool.GetBoardAgentStatus(card.Key, cancellationToken: Ct));
        var ordinary = Guid.NewGuid().ToString(); resolver.CurrentSessionId = ordinary;
        await store.LinkSessionAsync(root, card.Id, ordinary, null, "base:codex", "codex", "Code review name", "launch", Ct);
        Assert.Contains("Scope ambiguous", await tool.BeginBoardReview("unknown", "Explicitly volunteering to review", card: card.Key, cancellationToken: Ct));
        var registered = Assert.Single((await store.GetReviewsAsync(root, card.Id, cancellationToken: Ct)).Where(r => r.SessionId == ordinary));
        Assert.Equal("codex", registered.Provider);
        Assert.Equal("launch", (await store.GetAgentSessionsAsync(root, card.Id, ordinary, Ct)).Single().Session.Origin);
        Assert.StartsWith("FAIL:", await tool.SaveBoardReview("review", "Findings", "Fake", "None", "None", card.Key, Ct));
        var other = await Card();
        Assert.StartsWith("FAIL:", await tool.GetBoardReviews(other.Key, "review", cancellationToken: Ct));
        Assert.Single((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments);
    }

    [Fact]
    public async Task SelfRegistrationRequiresAnAttachmentAndValidScopeBeforeWriting()
    {
        var card = await Card();
        var session = Guid.NewGuid().ToString();
        resolver.CurrentSessionId = session;
        await repository.CreateSessionAsync(session, "codex", null, root, Environment.ProcessId);
        Assert.Contains("attach_board_session", await tool.BeginBoardReview("unknown", "Review", card: card.Key, cancellationToken: Ct));
        Assert.Empty(await store.GetReviewsAsync(root, card.Id, cancellationToken: Ct));
        Assert.StartsWith("Attached session", await tool.AttachBoardSession(card.Key, Ct));
        Assert.StartsWith("FAIL:", await tool.BeginBoardReview("invalid", "Review", card: card.Key, cancellationToken: Ct));
        Assert.StartsWith("FAIL:", await tool.BeginBoardReview("range", "Review", baseCommit: "not-a-sha", card: card.Key, cancellationToken: Ct));
        Assert.StartsWith("FAIL:", await tool.BeginBoardReview("unknown", " ", card: card.Key, cancellationToken: Ct));
        Assert.Empty(await store.GetReviewsAsync(root, card.Id, cancellationToken: Ct));
        var other = await Card();
        Assert.Contains("attach_board_session", await tool.BeginBoardReview("unknown", "Other card", card: other.Key, cancellationToken: Ct));
        var foreign = Path.Combine(root, "foreign");
        await store.EnsureDefaultColumnsAsync(foreign, Ct);
        var foreignCard = await store.CreateCardAsync(foreign, new(null, "Foreign", "", null, "medium", null, [], false), Ct);
        // Another project's card is refused before membership: a review captures this checkout (VIBE-352).
        Assert.Contains("belongs to another local project", await tool.BeginBoardReview("unknown", "Foreign review", card: foreignCard.Key, cancellationToken: Ct));
        Assert.Empty(await store.GetReviewsAsync(foreign, foreignCard.Id, cancellationToken: Ct));

        Assert.Contains("Scope ambiguous", await tool.BeginBoardReview("unknown", "Explicit review", card: card.Key, cancellationToken: Ct));
        var registered = Assert.Single(await store.GetReviewsAsync(root, card.Id, cancellationToken: Ct));
        Assert.Null(registered.ReportedUtc);
        Assert.Empty((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments);
        Assert.Contains("Incomplete", await tool.SaveBoardReview(registered.Id, "No findings reported", "None", "Read code", "Scope unknown", card.Key, Ct));
        Assert.Contains(registered.Id, await tool.GetBoardReviews(card.Key, cancellationToken: Ct));
    }

    [Fact]
    public async Task DesktopCannotRegisterOrSaveUsingAnInheritedTerminalSession()
    {
        var card = await Card();
        resolver.CurrentSessionId = Guid.NewGuid().ToString();
        await store.LinkSessionAsync(root, card.Id, resolver.CurrentSessionId, null, "base:codex", "codex", "Codex", "mcp", Ct);
        Assert.Contains("Scope ambiguous", await tool.BeginBoardReview("unknown", "Terminal review", card: card.Key, cancellationToken: Ct));
        var review = Assert.Single(await store.GetReviewsAsync(root, card.Id, cancellationToken: Ct));
        using var tracker = new DesktopMcpActivityTracker(store, true, _ => null, TimeProvider.System);
        var desktop = new BoardTool(service, resolver, store, new BoardWorkflowService(), desktopActivity: tracker);
        Assert.StartsWith("FAIL:", await desktop.BeginBoardReview("unknown", "Desktop review", card: card.Key, cancellationToken: Ct));
        Assert.StartsWith("FAIL:", await desktop.SaveBoardReview(review.Id, "Incomplete", "None", "None", "Unknown", card.Key, Ct));
        Assert.Null((await store.GetReviewAsync(root, card.Id, review.Id, Ct))!.ReportedUtc);
        Assert.Single(await store.GetReviewsAsync(root, card.Id, cancellationToken: Ct));
    }

    private async Task<BoardCardRecord> Card()
    {
        await service.GetColumnsAsync(root, Ct);
        return await store.CreateCardAsync(root, new(null, "Work", "Task", null, "medium", null, [], false), Ct);
    }

    private sealed class Resolver(string project) : IBoardProjectResolver
    {
        public string GitWorkingDirectory => project;
        public string? CurrentSessionId { get; set; }
        public Task<string> ResolveAsync(CancellationToken cancellationToken = default) => Task.FromResult(project);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, true);
    }
}
