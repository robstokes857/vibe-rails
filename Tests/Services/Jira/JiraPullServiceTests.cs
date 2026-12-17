using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.Data.Sqlite;
using Moq;
using VibeRails.Services.Board;
using VibeRails.Services.Board.Tracker;
using VibeRails.Services.Jira;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services.Jira;

public sealed class JiraPullServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"viberails-jira-{Guid.NewGuid():N}");
    private readonly string _connectionString;
    private readonly string _project;
    private readonly BoardStore _store;
    private readonly BoardService _board;
    private readonly MemoryJiraSecrets _secrets = new();
    private readonly ScriptedJira _jira = new();

    public JiraPullServiceTests()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "project");
        _connectionString = $"Data Source={Path.Combine(_root, "board.db")};Mode=ReadWriteCreate;Cache=Shared";
        _store = new BoardStore(_connectionString, _connectionString);
        _board = new BoardService(_store, Mock.Of<IBoardCommitService>(), new NullBoardLiveSessionProbe());
    }

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PageClassifiesLiveDeletedAndUnlinkedIssuesTogetherWithoutRecreatingDeletedCards()
    {
        var service = Service();
        var connection = await service.SaveAsync(_project, (await BoardWithLanes()).Id, Save("secret-token"), "secret-token", Ct);
        var first = Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Keep", "Story", "Medium", "Backlog");
        var second = first with { Id = "101", Key = "PROJ-2", Summary = "Delete" };
        _jira.Pages.Enqueue(Page(first, second));
        await service.PullAsync(_project, connection.BoardId, false, Ct);
        var deleted = (await _store.FindJiraLinkAsync(connection.Id, second.Id, Ct))!;
        await _store.DeleteCardAsync(_project, deleted.CardId, Ct);
        var states = await _store.GetJiraImportStatesAsync(_project, connection.Id, ["100", "101", "102", "100"], Ct);
        Assert.True(states["100"]);
        Assert.False(states["101"]);
        Assert.False(states.ContainsKey("102"));
        Assert.Empty(await _store.GetJiraImportStatesAsync(_project + "-other", connection.Id, ["100"], Ct));
        Assert.Empty(await _store.GetJiraImportStatesAsync(_project, "other-site", ["100"], Ct));

        _jira.Pages.Enqueue(Page(first with { Summary = "" }, second with { Summary = "" },
            first with { Id = "102", Key = "PROJ-3", Summary = "New work" }));
        var report = await service.PullAsync(_project, connection.BoardId, false, Ct);
        Assert.Equal((1, 1, 1, 0), (report.Created, report.AlreadyImported, report.Skipped, report.Failed));
        Assert.Null(await _store.FindCardAsync(_project, deleted.CardId, Ct));
    }

    /// <summary>
    /// Every pull starts from the first page, so issues past the page cap are never reached. The
    /// report has to say so instead of a quiet "ok", as the Azure DevOps pull does.
    /// </summary>
    [Fact]
    public async Task APullThatStopsAtThePageCap_SaysLaterIssuesWereNotImported()
    {
        var service = Service();
        var connection = await service.SaveAsync(_project, (await BoardWithLanes()).Id, Save("secret-token"), "secret-token", Ct);
        for (var page = 0; page < JiraPullService.MaxPages; page++)
            _jira.Pages.Enqueue(new JiraSearchPage(
                [Issue((1000 + page).ToString(), $"PROJ-{page + 1}", "2026-09-01T00:00:00.000Z", "Work", "Task", "Medium", "Backlog")],
                "next-" + page));

        var report = await service.PullAsync(_project, connection.BoardId, dryRun: true, Ct);

        Assert.Equal(JiraPullService.MaxPages, _jira.Searches);
        Assert.Equal(JiraPullService.MaxPages, report.Created);
        // Forty one-issue pages: the report counts the issues read, not pages times 50.
        Assert.Contains($"Stopped after {JiraPullService.MaxPages} pages ({JiraPullService.MaxPages} issues)", report.Message);

        _jira.Pages.Enqueue(Page(Issue("1", "PROJ-1", "2026-09-01T00:00:00.000Z", "Work", "Task", "Medium", "Backlog")));
        Assert.DoesNotContain("Stopped after", (await service.PullAsync(_project, connection.BoardId, dryRun: true, Ct)).Message);
    }

    [Fact]
    public async Task AnIssueImportedWithoutADescription_IsNotRepairedByALaterPull()
    {
        var service = Service();
        var board = await BoardWithLanes();
        var connection = await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct);
        var issue = Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Jira title", "Story", "Medium", "Backlog");
        _jira.Pages.Enqueue(Page(issue with { DescriptionText = "" }));
        await service.PullAsync(_project, connection.BoardId, false, Ct);
        var card = Assert.Single(await _store.GetCardsAsync(_project, Ct, connection.BoardId));
        Assert.Empty(card.Description);

        // The same issue now reads with a description, as it did for older string-only parsing.
        _jira.Pages.Enqueue(Page(issue));
        Assert.Equal(1, (await service.PullAsync(_project, connection.BoardId, false, Ct)).AlreadyImported);
        Assert.Equal(Untouched(card), Untouched((await _store.FindCardAsync(_project, card.Id, Ct))!));
    }

    [Fact]
    public async Task ExistingConnectionSeparatesAtomically_PreservingCardsAndLaneChoices()
    {
        var source = await BoardWithLanes();
        var lane = (await _store.GetColumnsAsync(_project, Ct, source.Id))[0];
        var native = await _store.CreateCardAsync(_project, new NewBoardCard(lane.Id, "Local work", "", null,
            "medium", null, [], false, null, BoardId: source.Id), Ct);
        var imported = (await _store.CreateJiraCardAsync(_project, new NewBoardCard(lane.Id, "Jira work", "", null,
            "medium", null, [], false, null, BoardId: source.Id),
            new BoardJiraLinkRecord("", "jira_old", "100", "PROJ-1", null, DateTime.UtcNow, DateTime.UtcNow), Ct))!;
        await _store.AddCommentAsync(_project, imported.Id, BoardAuthor.User(), "Keep this discussion", Ct);
        await _store.SaveJiraConnectionAsync(new BoardJiraConnectionRecord("jira_old", _project, source.Id,
            "https://acme.atlassian.net", "ada@example.com", true, "saved", null, "project = PROJ", true,
            null, lane.Id, null, null, null,
            ColumnMap: TrackerColumnMap.Serialize([new TrackerColumnChoice("To Do", lane.Id)])), Ct);

        Assert.False((await _board.GetBoardsAsync(_project, Ct)).Boards.Single(board => board.Id == source.Id).IsJiraBoard);
        var destination = await _store.EnsureDedicatedJiraBoardAsync(_project, "jira_old", Ct);
        Assert.NotEqual(source.Id, destination.BoardId);
        Assert.True(destination.DedicatedBoard);
        Assert.Null(await _store.GetJiraConnectionAsync(_project, source.Id, Ct));
        Assert.Equal(native.Id, Assert.Single(await _store.GetCardsAsync(_project, Ct, source.Id)).Id);
        var moved = Assert.Single(await _store.GetCardsAsync(_project, Ct, destination.BoardId));
        Assert.Equal(imported.Id, moved.Id);
        Assert.Equal(imported.Key, moved.Key);
        Assert.Equal(imported.DisplayId, moved.DisplayId);
        Assert.Equal("PROJ-1", moved.JiraIssueKey);
        Assert.Equal(moved.ColumnId, destination.OverflowColumnId);
        Assert.Equal(moved.ColumnId, Assert.Single(TrackerColumnMap.Parse(destination.ColumnMap)).LaneId);
        Assert.Contains((await _store.GetCardDetailAsync(_project, moved.Id, Ct))!.Comments,
            comment => comment.Body == "Keep this discussion");
        Assert.Equal(destination.BoardId, (await _store.EnsureDedicatedJiraBoardAsync(_project, "jira_old", Ct)).BoardId);
        Assert.Equal(2, (await _store.GetBoardsAsync(_project, Ct)).Count);
        Assert.Empty(await _store.GetPendingLaneAutomationsAsync(_project, moved.Id, Ct));
        var boards = (await _board.GetBoardsAsync(_project, Ct)).Boards;
        Assert.False(boards.Single(board => board.Id == source.Id).IsJiraBoard);
        Assert.True(boards.Single(board => board.Id == destination.BoardId).IsJiraBoard);
    }

    [Fact]
    public async Task SaveNeverReturnsTheToken_AndABlankTokenKeepsTheSavedOne()
    {
        var service = Service();
        var board = await _store.CreateBoardAsync(_project, "Main", Ct);
        var saved = await service.SaveAsync(_project, board.Id, Save("token-one"), "token-one", Ct);
        board = board with { Id = saved.BoardId };

        Assert.True(saved.HasToken);
        Assert.Equal("token-one", _secrets.ReadToken(saved.Id));
        Assert.DoesNotContain("token-one", saved.ToString());

        var again = await service.SaveAsync(_project, board.Id, Save(null), "   ", Ct);
        Assert.Equal(saved.Id, again.Id);
        Assert.Equal("token-one", _secrets.ReadToken(saved.Id));
    }

    [Fact]
    public async Task UnlinkKeepsImportedWorkAndIssueLinks_ButRemovesOnlyItsConnectionAndToken()
    {
        var service = Service();
        var source = await BoardWithLanes();
        var saved = await service.SaveAsync(_project, source.Id, Save("secret-token"), "secret-token", Ct);
        _jira.Pages.Enqueue(Page(Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Keep this story", "Story", "Medium", "Backlog")));
        await service.PullAsync(_project, saved.BoardId, false, Ct);
        var card = Assert.Single(await _store.GetCardsAsync(_project, Ct, saved.BoardId));
        await _store.AddCommentAsync(_project, card.Id, BoardAuthor.User(), "Keep this note", Ct);
        // Another source: the same one is refused while the first connection holds it.
        var other = await service.SaveAsync(_project, source.Id, Save("other-token") with { Jql = "project = OPS" }, "other-token", Ct);

        Assert.False(await service.UnlinkAsync(_project + "-foreign", saved.BoardId, Ct));
        Assert.False(await _store.DeleteJiraConnectionAsync(_project + "-foreign", saved.BoardId, saved.Id, Ct));
        Assert.False(await _store.DeleteJiraConnectionAsync(_project, saved.BoardId, other.Id, Ct));
        Assert.Equal("secret-token", _secrets.ReadToken(saved.Id));

        Assert.True(await service.UnlinkAsync(_project, saved.BoardId, Ct));
        Assert.True(await service.UnlinkAsync(_project, saved.BoardId, Ct));
        Assert.Null(await service.GetAsync(_project, saved.BoardId, Ct));
        Assert.Null(_secrets.ReadToken(saved.Id));
        Assert.NotNull(await _store.GetBoardAsync(_project, saved.BoardId, Ct));
        var kept = Assert.Single(await _store.GetCardsAsync(_project, Ct, saved.BoardId));
        Assert.Equal(card.Id, kept.Id);
        Assert.Equal(card.Title, kept.Title);
        Assert.Equal(card.Description, kept.Description);
        Assert.Equal(card.ColumnId, kept.ColumnId);
        Assert.Contains((await _store.GetCardDetailAsync(_project, card.Id, Ct))!.Comments, comment => comment.Body == "Keep this note");
        Assert.Equal(card.Id, (await _store.FindJiraLinkAsync(saved.Id, "100", Ct))!.CardId);
        Assert.Equal(other.Id, (await service.GetAsync(_project, other.BoardId, Ct))!.Id);
        Assert.Equal("other-token", _secrets.ReadToken(other.Id));
        await Assert.ThrowsAsync<JiraConfigException>(() => service.PullAsync(_project, saved.BoardId, false, Ct));
        Assert.Equal(1, _jira.Searches);
    }

    [Fact]
    public async Task UnlinkAndConnectionTestsRespectTheCrossProcessOperationLock()
    {
        var service = Service();
        var source = await BoardWithLanes();
        var saved = await service.SaveAsync(_project, source.Id, Save("secret-token"), "secret-token", Ct);
        using (var held = CrossProcessFileLock.TryAcquire(LockPath))
        {
            Assert.NotNull(held);
            await Assert.ThrowsAsync<JiraConfigException>(() => service.UnlinkAsync(_project, saved.BoardId, Ct));
            await Assert.ThrowsAsync<JiraConfigException>(() => service.TestAsync(_project, saved.BoardId, Ct));
            Assert.Equal("secret-token", _secrets.ReadToken(saved.Id));
            Assert.NotNull(await service.GetAsync(_project, saved.BoardId, Ct));
        }
        Assert.True(await service.UnlinkAsync(_project, saved.BoardId, Ct));
    }

    [Fact]
    public async Task DryRunCountsWithoutWriting_AndARealPullCreatesThenSkips()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct)).BoardId };
        _jira.Pages.Enqueue(Page(
            Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Fix login", "Bug", "Highest", "Backlog"),
            Issue("101", "PROJ-2", "2026-09-01T00:00:00.000Z", "Tell the story", "Story", "Low", "Review")));

        var dry = await service.PullAsync(_project, board.Id, dryRun: true, Ct);
        Assert.Equal(2, dry.Created);
        Assert.Empty(await _store.GetCardsAsync(_project, Ct, board.Id));

        _jira.Pages.Enqueue(Page(
            Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Fix login", "Bug", "Highest", "Backlog"),
            Issue("101", "PROJ-2", "2026-09-01T00:00:00.000Z", "Tell the story", "Story", "Low", "Review")));
        var wrote = await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        Assert.Equal("ok", wrote.Outcome);
        Assert.Equal(2, wrote.Created);

        var cards = await _store.GetCardsAsync(_project, Ct, board.Id);
        var bug = Assert.Single(cards, card => card.Title == "Fix login");
        Assert.Equal(BoardCardTypes.Bug, bug.Type);
        Assert.Equal("critical", bug.Priority);
        Assert.Null(bug.Assignee);
        var story = Assert.Single(cards, card => card.Title == "Tell the story");
        Assert.Equal(BoardCardTypes.Feature, story.Type);
        Assert.Equal("low", story.Priority);

        _jira.Pages.Enqueue(Page(
            Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Fix login", "Bug", "Highest", "Backlog")));
        var second = await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        Assert.Equal((0, 1, 0), (second.Created, second.AlreadyImported, second.Skipped));
        Assert.Equal("0 created, 1 already imported, 0 skipped, 0 failed.", second.Message);
    }

    /// <summary>VIBE-236: Jira is the source of truth for its issues, and a pull copies each one once.</summary>
    [Fact]
    public async Task ALocallyEditedCard_IsNeverChangedOrCommentedOn_WhenItsIssueChangesInJira()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct)).BoardId };
        _jira.Pages.Enqueue(Page(Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Fix login", "Bug", "High", "Backlog")));
        await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        var card = Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id));
        var connectionId = (await _store.GetJiraConnectionAsync(_project, board.Id, Ct))!.Id;
        var link = await _store.FindJiraLinkAsync(connectionId, "100", Ct);

        var ready = (await _store.GetColumnsAsync(_project, Ct, board.Id)).Single(lane => lane.Name == "Ready");
        await _board.UpdateCardAsync(_project, card.Id, new VibeRails.DTOs.UpdateBoardCardRequest(
            Title: "Local title", Description: "Local notes", Priority: "low", Tags: ["local"]), Ct);
        await _board.MoveCardAsync(_project, card.Id, new BoardCardMoveRequest(ready.Id, SkipLaneAutomations: true), Ct);
        var edited = (await _store.FindCardAsync(_project, card.Id, Ct))!;

        // Every field a pull used to write changes in Jira, and so do the status and the key.
        var changed = Issue("100", "PROJ-9", "2026-09-02T00:00:00.000Z", "Fix login again", "Story", "Highest", "Done")
            with { DescriptionText = "Rewritten in Jira", Labels = ["two"], StoryPoints = 8 };
        _jira.Pages.Enqueue(Page(changed));
        Assert.Equal("Dry run. 0 created, 1 already imported, 0 skipped, 0 failed.",
            (await service.PullAsync(_project, board.Id, dryRun: true, Ct)).Message);
        _jira.Pages.Enqueue(Page(changed));
        var report = await service.PullAsync(_project, board.Id, dryRun: false, Ct);

        Assert.Equal(("ok", 0, 1, 0, 0), (report.Outcome, report.Created, report.AlreadyImported, report.Skipped, report.Failed));
        Assert.Equal("0 created, 1 already imported, 0 skipped, 0 failed.", report.Message);
        var after = (await _store.FindCardAsync(_project, card.Id, Ct))!;
        Assert.Equal(Untouched(edited), Untouched(after));
        Assert.Equal(("Local title", "Local notes", "low", ready.Id), (after.Title, after.Description, after.Priority, after.ColumnId));
        Assert.DoesNotContain((await _store.GetCardDetailAsync(_project, card.Id, Ct))!.Comments,
            comment => comment.Author.Label == "Jira");
        // The link keeps what it was imported with; delivery addresses the issue by its id.
        Assert.Equal(link, await _store.FindJiraLinkAsync(connectionId, "100", Ct));
        Assert.Empty(await _store.GetJiraDeliveriesAsync(_project, card.Id, Ct));
    }

    [Fact]
    public async Task CommentsStillReachTheIssue_WhileThePullLeavesItsCardAlone()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct)).BoardId };
        var issue = Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Fix login", "Bug", "High", "Backlog");
        _jira.Pages.Enqueue(Page(issue));
        await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        _jira.Pages.Enqueue(Page(issue with { Key = "PROJ-9", Updated = DateTime.Parse("2026-09-02T00:00:00Z").ToUniversalTime(), StatusName = "Done" }));
        await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        var card = Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id));

        await _board.AddCommentAsync(_project, card.Id, BoardAuthor.User(), "Ready for review", Ct);
        await _board.AddCommentAsync(_project, card.Id, BoardAuthor.User(), "Internal only", Ct, syncToJira: false);
        var comments = new Mock<IJiraCommentClient>();
        comments.Setup(c => c.AddCommentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JiraCommentResult(true, false, "Posted", "1"));
        await new JiraDeliveryService(_store, _secrets, comments.Object, Mock.Of<IJiraSessionSharing>(), new JiraPullLock(LockPath)).DrainAsync(Ct);

        comments.Verify(c => c.AddCommentAsync("https://acme.atlassian.net", "ada@example.com", "secret-token", "100",
            It.Is<string>(body => body.Contains("Ready for review")), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        comments.VerifyNoOtherCalls();
        Assert.Equal("sent", Assert.Single(await _store.GetJiraDeliveriesAsync(_project, card.Id, Ct)).Status);
    }

    [Fact]
    public async Task ConnectingABoardNothingElseUses_MakesItTheJiraBoard_UnlessTheNewBoardDialogAsks()
    {
        var service = Service();
        await BoardWithLanes();
        var empty = await _store.CreateBoardAsync(_project, "Jira work", Ct);
        var kept = await service.SaveAsync(_project, empty.Id, Save("secret-token"), "secret-token", Ct);
        Assert.Equal((empty.Id, true), (kept.BoardId, kept.DedicatedBoard));
        Assert.Equal("Jira work", (await _store.GetBoardAsync(_project, empty.Id, Ct))!.Name);

        var template = await _store.CreateBoardAsync(_project, "Template", Ct);
        var copied = await service.SaveAsync(_project, template.Id, Save("secret-token") with { NewBoard = true, Jql = "project = OPS" }, "secret-token", Ct);
        Assert.NotEqual(template.Id, copied.BoardId);
        Assert.True(copied.DedicatedBoard);
        Assert.Null(await _store.GetJiraConnectionAsync(_project, template.Id, Ct));
        Assert.Equal(4, (await _store.GetBoardsAsync(_project, Ct)).Count);
    }

    [Fact]
    public async Task UnknownStatusParksInOneOverflowLaneAndCommentsOnce()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct)).BoardId };
        var issue = Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Waiting", "Task", "Medium", "In QA");
        _jira.Pages.Enqueue(Page(issue));
        await service.PullAsync(_project, board.Id, dryRun: false, Ct);

        var lanes = await _store.GetColumnsAsync(_project, Ct, board.Id);
        var overflow = Assert.Single(lanes, lane => lane.Name == "Jira");
        // The overflow lane is made first, before the lanes the board already had.
        Assert.Equal(overflow.Id, lanes[0].Id);
        Assert.Equal(Enumerable.Range(0, lanes.Count), lanes.Select(lane => lane.Position));
        var card = Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id));
        Assert.Equal(overflow.Id, card.ColumnId);
        var first = (await _store.GetCardDetailAsync(_project, card.Id, Ct))!;
        Assert.Single(first.Comments);

        _jira.Pages.Enqueue(Page(issue with { Updated = DateTime.Parse("2026-09-03T00:00:00Z").ToUniversalTime() }));
        await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        var second = (await _store.GetCardDetailAsync(_project, card.Id, Ct))!;
        Assert.Single(second.Comments);
        Assert.Single((await _store.GetColumnsAsync(_project, Ct, board.Id)).Where(lane => lane.Name == "Jira"));
    }

    [Fact]
    public async Task ABadIssueIsCountedAndThePageContinues()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct)).BoardId };
        _jira.Pages.Enqueue(Page(
            Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "   ", "Task", "Medium", "Backlog"),
            Issue("101", "PROJ-2", "2026-09-01T00:00:00.000Z", "Kept", "Task", "Medium", "Backlog")));

        var report = await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        Assert.Equal(1, report.Failed);
        Assert.Equal(1, report.Created);
        Assert.Equal("Kept", Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id)).Title);
    }

    [Fact]
    public async Task BadJqlDisablesTheFilterOnceAndUnauthorizedMarksTheConnectionExpired()
    {
        var service = Service();
        var board = await BoardWithLanes();
        var saved = await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct);
        board = board with { Id = saved.BoardId };

        _jira.Outcome = JiraCallOutcome.BadJql;
        _jira.Detail = "Bounded query required.";
        var bad = await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        Assert.Equal("bad-jql", bad.Outcome);
        var disabled = (await _store.GetJiraConnectionAsync(_project, board.Id, Ct))!;
        Assert.False(disabled.Enabled);
        // Jira's own words are never shown; the fixed text links the query in Jira's issue search.
        Assert.StartsWith("Bounded query required. Open it in Jira's issue search to see why: https://", disabled.DisabledReason, StringComparison.Ordinal);

        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), null, Ct)).BoardId };
        _jira.Outcome = JiraCallOutcome.Unauthorized;
        var expired = await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        Assert.Equal("expired", expired.Outcome);
        Assert.Equal(BoardJiraAuthStatus.Expired, (await _store.GetJiraConnectionAsync(_project, board.Id, Ct))!.AuthStatus);
        Assert.Equal(saved.Id, disabled.Id);
    }

    [Fact]
    public async Task LinkMatchesTheIssueId_SoAMovedIssueIsStillTheSameImport_UnderItsImportedKey()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct)).BoardId };
        _jira.Pages.Enqueue(Page(Issue("100", "OLD-1", "2026-09-01T00:00:00.000Z", "Moved", "Task", "Medium", "Backlog")));
        await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        _jira.Pages.Enqueue(Page(Issue("100", "NEW-9", "2026-09-02T00:00:00.000Z", "Moved", "Task", "Medium", "Backlog")));
        Assert.Equal(1, (await service.PullAsync(_project, board.Id, dryRun: false, Ct)).AlreadyImported);

        Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id));
        var connection = (await _store.GetJiraConnectionAsync(_project, board.Id, Ct))!;
        Assert.Equal("OLD-1", (await _store.FindJiraLinkAsync(connection.Id, "100", Ct))!.IssueKey);
    }

    [Fact]
    public async Task ChangingTheSiteStartsANewLinkNamespace_SoACollidingIssueIdNeverOverwritesAnOldCard()
    {
        var service = Service();
        var board = await BoardWithLanes();
        var first = await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct);
        board = board with { Id = first.BoardId };
        _jira.Pages.Enqueue(Page(Issue("100", "OLD-1", "2026-09-01T00:00:00.000Z", "From the old site", "Task", "Medium", "Backlog")));
        await service.PullAsync(_project, board.Id, dryRun: false, Ct);

        // The saved token is never sent to a different site.
        var other = Save(null) with { SiteUrl = "https://other.atlassian.net" };
        await Assert.ThrowsAsync<JiraConfigException>(() => service.SaveAsync(_project, board.Id, other, null, Ct));
        Assert.Equal(first.Id, (await _store.GetJiraConnectionAsync(_project, board.Id, Ct))!.Id);

        var moved = await service.SaveAsync(_project, board.Id, other, "secret-token", Ct);
        Assert.NotEqual(first.Id, moved.Id);
        Assert.Null(_secrets.ReadToken(first.Id));
        Assert.Contains("Site changed", moved.LastReport);

        // Jira issue ids are tenant-local: id 100 on the new site is a different issue.
        _jira.Pages.Enqueue(Page(Issue("100", "NEW-1", "2026-09-05T00:00:00.000Z", "From the new site", "Task", "Medium", "Backlog")));
        var report = await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        Assert.Equal(1, report.Created);
        var titles = (await _store.GetCardsAsync(_project, Ct, board.Id)).Select(card => card.Title).Order().ToList();
        Assert.Equal(["From the new site", "From the old site"], titles);
    }

    [Fact]
    public async Task CardAndLinkAreCreatedTogether_AndASecondCreateForTheSameIssueCreatesNothing()
    {
        var board = await BoardWithLanes();
        var lane = (await _store.GetColumnsAsync(_project, Ct, board.Id))[0];
        var card = new NewBoardCard(lane.Id, "One", "", null, "medium", null, [], false, null, "task", board.Id, false);
        var link = new BoardJiraLinkRecord("", "jira_site", "100", "PROJ-1", null, DateTime.UtcNow, DateTime.UtcNow);

        var created = await _store.CreateJiraCardAsync(_project, card, link, Ct);
        Assert.NotNull(created);
        Assert.Equal(created.Id, (await _store.FindJiraLinkAsync("jira_site", "100", Ct))!.CardId);

        // What a concurrent pull that lost the race sees: no second card.
        Assert.Null(await _store.CreateJiraCardAsync(_project, card with { Title = "Two" }, link, Ct));
        Assert.Equal("One", Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id)).Title);
    }

    [Fact]
    public async Task ExistingCardsStayPutWhenJiraMovesThemToUnknownStatuses_AndNoOverflowLaneIsMade()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct)).BoardId };
        _jira.Pages.Enqueue(Page(
            Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "One", "Task", "Medium", "Backlog"),
            Issue("101", "PROJ-2", "2026-09-01T00:00:00.000Z", "Two", "Task", "Medium", "Backlog")));
        await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        var lanes = await _store.GetColumnsAsync(_project, Ct, board.Id);
        Assert.DoesNotContain(lanes, lane => lane.Name == "Jira");
        var backlog = lanes.Single(lane => lane.Name == "Backlog");

        // Both change to a status with no lane in the same pull: nothing moves or is noted, and
        // the overflow lane a new card would need is not created for them.
        _jira.Pages.Enqueue(Page(
            Issue("100", "PROJ-1", "2026-09-02T00:00:00.000Z", "One", "Task", "Medium", "In QA"),
            Issue("101", "PROJ-2", "2026-09-02T00:00:00.000Z", "Two", "Task", "Medium", "Blocked upstream")));
        Assert.Equal(2, (await service.PullAsync(_project, board.Id, dryRun: false, Ct)).AlreadyImported);

        Assert.DoesNotContain(await _store.GetColumnsAsync(_project, Ct, board.Id), lane => lane.Name == "Jira");
        var cards = await _store.GetCardsAsync(_project, Ct, board.Id);
        Assert.Equal(2, cards.Count);
        foreach (var card in cards)
        {
            Assert.Equal(backlog.Id, card.ColumnId);
            Assert.Empty((await _store.GetCardDetailAsync(_project, card.Id, Ct))!.Comments);
        }
    }

    [Fact]
    public async Task TwoNewIssuesWithUnknownStatusesShareOneOverflowLane_AndBothAreCommented()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct)).BoardId };
        _jira.Pages.Enqueue(Page(
            Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "One", "Task", "Medium", "In QA"),
            Issue("101", "PROJ-2", "2026-09-01T00:00:00.000Z", "Two", "Task", "Medium", "Blocked upstream")));
        Assert.Equal(2, (await service.PullAsync(_project, board.Id, dryRun: false, Ct)).Created);

        var overflow = Assert.Single(await _store.GetColumnsAsync(_project, Ct, board.Id), lane => lane.Name == "Jira");
        var cards = await _store.GetCardsAsync(_project, Ct, board.Id);
        Assert.Equal(2, cards.Count);
        foreach (var card in cards)
        {
            Assert.Equal(overflow.Id, card.ColumnId);
            Assert.Contains("Parked in Jira", Assert.Single((await _store.GetCardDetailAsync(_project, card.Id, Ct))!.Comments).Body);
        }
    }

    [Fact]
    public async Task ACardMovedToAnotherLocalBoardStaysThere_AndIsNeverUpdated()
    {
        var service = Service();
        var source = await BoardWithLanes();
        var connection = await service.SaveAsync(_project, source.Id, Save("secret-token"), "secret-token", Ct);
        var issue = Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Plan it", "Task", "Medium", "Backlog");
        _jira.Pages.Enqueue(Page(issue));
        await service.PullAsync(_project, connection.BoardId, dryRun: false, Ct);
        var card = Assert.Single(await _store.GetCardsAsync(_project, Ct, connection.BoardId));

        // The developer tracks the work on another local board.
        var sprint = await _store.CreateBoardAsync(_project, "Sprint", Ct);
        var lane = (await _store.GetColumnsAsync(_project, Ct, sprint.Id))[0];
        await _board.MoveCardAsync(_project, card.Id, new BoardCardMoveRequest(lane.Id, SkipLaneAutomations: true), Ct);

        var moved = (await _store.FindCardAsync(_project, card.Id, Ct))!;
        _jira.Pages.Enqueue(Page(issue));
        Assert.Equal(1, (await service.PullAsync(_project, connection.BoardId, dryRun: false, Ct)).AlreadyImported);
        _jira.Pages.Enqueue(Page(issue with
        {
            Updated = DateTime.Parse("2026-09-02T00:00:00Z").ToUniversalTime(),
            Summary = "Plan it better",
            StatusName = "Done"
        }));
        Assert.Equal(1, (await service.PullAsync(_project, connection.BoardId, dryRun: false, Ct)).AlreadyImported);

        var kept = (await _store.FindCardAsync(_project, card.Id, Ct))!;
        Assert.Equal((sprint.Id, lane.Id, "Plan it"), (kept.BoardId, kept.ColumnId, kept.Title));
        Assert.Equal(Untouched(moved), Untouched(kept));
        Assert.Empty(await _store.GetCardsAsync(_project, Ct, connection.BoardId));
    }

    [Fact]
    public async Task TheSchedulerSkipsAnExpiredConnection_UntilTheTokenIsSavedAgain()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct)).BoardId };
        _jira.Outcome = JiraCallOutcome.Unauthorized;
        Assert.Equal("expired", (await service.PullAsync(_project, board.Id, dryRun: false, Ct)).Outcome);
        var searches = _jira.Searches;

        _jira.Outcome = JiraCallOutcome.Ok;
        Assert.True(await service.PullDueAsync(Ct));
        Assert.Equal(searches, _jira.Searches);
        await Assert.ThrowsAsync<JiraConfigException>(() => service.PullAsync(_project, board.Id, dryRun: false, Ct));

        // Saving the token again restores the connection for both paths.
        await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct);
        _jira.Pages.Enqueue(Page(Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Back", "Task", "Medium", "Backlog")));
        Assert.True(await service.PullDueAsync(Ct));
        Assert.Equal(searches + 1, _jira.Searches);
    }

    [Fact]
    public async Task ARateLimitedPullStopsAtOnce_InsteadOfSleepingThroughRetryAfterUnderTheLock()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct)).BoardId };
        _jira.Outcome = JiraCallOutcome.RateLimited;
        _jira.RetryAfter = TimeSpan.FromSeconds(30);

        var started = Stopwatch.StartNew();
        var report = await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        Assert.Equal("rate-limited", report.Outcome);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), $"waited {started.Elapsed} for Retry-After");
        var connection = (await _store.GetJiraConnectionAsync(_project, board.Id, Ct))!;
        Assert.True(connection.Enabled);
        Assert.StartsWith("rate-limited:", connection.LastReport);
    }

    [Fact]
    public async Task ASoftDeletedCardIsSkipped_WithoutRecreatingItOrCreatingTheOverflowLane()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct)).BoardId };
        _jira.Pages.Enqueue(Page(Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Gone", "Task", "Medium", "Backlog")));
        await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        var card = Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id));
        Assert.True(await _store.DeleteCardAsync(_project, card.Id, Ct));
        var lanesBefore = (await _store.GetColumnsAsync(_project, Ct, board.Id)).Count;

        // A newer update with a status no lane matches: the create path would have made the overflow lane first.
        var newer = Page(Issue("100", "PROJ-1", "2026-09-02T00:00:00.000Z", "Gone", "Task", "Medium", "In QA"));
        _jira.Pages.Enqueue(newer);
        var dry = await service.PullAsync(_project, board.Id, dryRun: true, Ct);
        Assert.Equal(0, dry.Created);
        Assert.Equal(1, dry.Skipped);
        Assert.Equal("Dry run. 0 created, 0 already imported, 1 skipped, 0 failed. Skipped: 1 previously deleted in VibeRails.", dry.Message);

        _jira.Pages.Enqueue(newer);
        var report = await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        Assert.Equal(0, report.Created);
        Assert.Equal(0, report.AlreadyImported);
        Assert.Equal(1, report.Skipped);
        Assert.Equal("0 created, 0 already imported, 1 skipped, 0 failed. Skipped: 1 previously deleted in VibeRails.", report.Message);
        Assert.Equal("ok: " + report.Message, (await _store.GetJiraConnectionAsync(_project, board.Id, Ct))!.LastReport);
        Assert.Empty(await _store.GetCardsAsync(_project, Ct, board.Id));
        var lanes = await _store.GetColumnsAsync(_project, Ct, board.Id);
        Assert.Equal(lanesBefore, lanes.Count);
        Assert.DoesNotContain(lanes, lane => lane.Name == "Jira");
    }

    [Fact]
    public async Task PullReportDistinguishesImportedDeletedAndFailedIssues()
    {
        var service = Service();
        var source = await BoardWithLanes();
        var connection = await service.SaveAsync(_project, source.Id, Save("secret-token"), "secret-token", Ct);
        var imported = Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Keep", "Task", "Medium", "Backlog");
        var deleted = Issue("101", "PROJ-2", "2026-09-01T00:00:00.000Z", "Gone", "Task", "Medium", "Backlog");
        _jira.Pages.Enqueue(Page(imported, deleted));
        await service.PullAsync(_project, connection.BoardId, dryRun: false, Ct);
        var card = Assert.Single(await _store.GetCardsAsync(_project, Ct, connection.BoardId), card => card.Title == "Gone");
        Assert.True(await _store.DeleteCardAsync(_project, card.Id, Ct));

        // An imported issue whose summary is now blank is never read again, so it is not a failure.
        _jira.Pages.Enqueue(Page(imported with { Summary = " " }, deleted,
            Issue("102", "PROJ-3", "2026-09-01T00:00:00.000Z", "New", "Task", "Medium", "Backlog"),
            Issue("103", "PROJ-4", "2026-09-01T00:00:00.000Z", "", "Task", "Medium", "Backlog")));
        var report = await service.PullAsync(_project, connection.BoardId, dryRun: false, Ct);

        Assert.Equal(1, report.Created);
        Assert.Equal(1, report.AlreadyImported);
        Assert.Equal(1, report.Skipped);
        Assert.Equal(1, report.Failed);
        Assert.Equal("1 created, 1 already imported, 1 skipped, 1 failed. Skipped: 1 previously deleted in VibeRails.", report.Message);
        Assert.Equal(2, (await _store.GetCardsAsync(_project, Ct, connection.BoardId)).Count);
        Assert.Null(await _store.FindCardAsync(_project, card.Id, Ct));
        Assert.Equal(card.Id, (await _store.FindJiraLinkAsync(connection.Id, deleted.Id, Ct))!.CardId);
    }

    [Fact]
    public async Task SaveRefusesAMissingBoard_AndDeletingABoardDropsItsConnectionAndToken()
    {
        var service = Service();
        await BoardWithLanes();
        await Assert.ThrowsAsync<JiraConfigException>(() => service.SaveAsync(_project, "brd_missing", Save(null), "secret-token", Ct));
        Assert.Empty(await _store.GetJiraConnectionsAsync(Ct));
        Assert.Equal(0, _secrets.Count);

        var sprint = await _store.CreateBoardAsync(_project, "Sprint", Ct);
        var saved = await service.SaveAsync(_project, sprint.Id, Save(null), "secret-token", Ct);
        Assert.NotNull(await _store.DeleteBoardAsync(_project, saved.BoardId, Ct));
        Assert.Null(await _store.GetJiraConnectionAsync(_project, sprint.Id, Ct));

        await service.PullDueAsync(Ct);
        Assert.Null(_secrets.ReadToken(saved.Id));
        Assert.Equal(0, _jira.Searches);
    }

    [Fact]
    public async Task APullReportsBusy_AndTheSchedulerSkips_WhileAnotherProcessHoldsThePullLock()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct)).BoardId };

        using (var held = CrossProcessFileLock.TryAcquire(LockPath))
        {
            Assert.NotNull(held);
            var busy = await service.PullAsync(_project, board.Id, dryRun: false, Ct);
            Assert.Equal("busy", busy.Outcome);
            Assert.False(await service.PullDueAsync(Ct));
        }

        Assert.Equal(0, _jira.Searches);
        Assert.Null((await _store.GetJiraConnectionAsync(_project, board.Id, Ct))!.LastPullUtc);
        _jira.Pages.Enqueue(Page(Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "After release", "Task", "Medium", "Backlog")));
        Assert.Equal(1, (await service.PullAsync(_project, board.Id, dryRun: false, Ct)).Created);
    }

    /// <summary>
    /// VIBE-423: unlinking and connecting the same Jira board again used to mint a new connection
    /// id, so every issue was imported again beside its old card. Now the id comes back: a card
    /// nobody touched is replaced by a fresh import, a card with local work (a comment, a move) is
    /// kept as "already imported", and a card deleted in VibeRails stays deleted.
    /// </summary>
    [Fact]
    public async Task ReconnectingAnUnlinkedBoard_ReusesItsId_ReplacesUntouchedCards_AndKeepsCardsWithWork()
    {
        var service = Service();
        var first = await service.SaveAsync(_project, (await BoardWithLanes()).Id, LinkSave(), "secret-token", Ct);
        var issues = new[]
        {
            Issue("100", "SCRUM-1", "2026-09-01T00:00:00.000Z", "Untouched", "Task", "Medium", "Backlog"),
            Issue("101", "SCRUM-2", "2026-09-01T00:00:00.000Z", "Commented", "Task", "Medium", "Backlog"),
            Issue("102", "SCRUM-3", "2026-09-01T00:00:00.000Z", "Moved", "Task", "Medium", "Backlog"),
            Issue("103", "SCRUM-4", "2026-09-01T00:00:00.000Z", "Deleted", "Task", "Medium", "Backlog")
        };
        _jira.Pages.Enqueue(Page(issues));
        Assert.Equal(4, (await service.PullAsync(_project, first.BoardId, false, Ct)).Created);
        var before = (await _store.GetCardsAsync(_project, Ct, first.BoardId)).ToDictionary(card => card.Title);
        await _store.AddCommentAsync(_project, before["Commented"].Id, BoardAuthor.User(), "Local work", Ct);
        var otherLane = (await _store.GetColumnsAsync(_project, Ct, first.BoardId)).First(lane => lane.Id != before["Moved"].ColumnId);
        await _board.MoveCardAsync(_project, before["Moved"].Id, new BoardCardMoveRequest(otherLane.Id), Ct);
        await _store.DeleteCardAsync(_project, before["Deleted"].Id, Ct);

        Assert.True(await service.UnlinkAsync(_project, first.BoardId, Ct));
        var again = await service.SaveAsync(_project, first.BoardId, LinkSave(), "secret-token", Ct);
        Assert.Equal(first.Id, again.Id);
        Assert.Contains("Reconnected", again.LastReport, StringComparison.Ordinal);

        _jira.Pages.Enqueue(Page(issues));
        var report = await service.PullAsync(_project, again.BoardId, false, Ct);
        Assert.Equal((1, 2, 1, 0), (report.Created, report.AlreadyImported, report.Skipped, report.Failed));
        Assert.Contains("Reconnected: 1 cards nothing had changed", report.Message, StringComparison.Ordinal);
        var after = await _store.GetCardsAsync(_project, Ct, again.BoardId);
        Assert.Equal(["Commented", "Moved", "Untouched"], after.Select(card => card.Title).Order());
        Assert.NotEqual(before["Untouched"].Id, after.Single(card => card.Title == "Untouched").Id);
        Assert.Equal(before["Commented"].Id, after.Single(card => card.Title == "Commented").Id);
        Assert.Equal(before["Moved"].Id, after.Single(card => card.Title == "Moved").Id);
        Assert.Null(await _store.FindCardAsync(_project, before["Untouched"].Id, Ct));

        // Once per reconnect: the next pull finds everything imported.
        _jira.Pages.Enqueue(Page(issues));
        var next = await service.PullAsync(_project, again.BoardId, false, Ct);
        Assert.Equal((0, 3, 1, 0), (next.Created, next.AlreadyImported, next.Skipped, next.Failed));
        Assert.DoesNotContain("Reconnected", next.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedReplacementLinkRollsBackTheOriginalCardAndLink()
    {
        var service = Service();
        var first = await service.SaveAsync(_project, (await BoardWithLanes()).Id, LinkSave(), "secret-token", Ct);
        var issue = Issue("100", "SCRUM-1", "2026-09-01T00:00:00.000Z", "Original", "Task", "Medium", "Backlog");
        _jira.Pages.Enqueue(Page(issue));
        await service.PullAsync(_project, first.BoardId, false, Ct);
        var before = Assert.Single(await _store.GetCardsAsync(_project, Ct, first.BoardId));
        Assert.True(await service.UnlinkAsync(_project, first.BoardId, Ct));
        var again = await service.SaveAsync(_project, first.BoardId, LinkSave(), "secret-token", Ct);

        using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync(Ct);
        using var fail = db.CreateCommand();
        fail.CommandText = """
            CREATE TRIGGER FailRelink BEFORE INSERT ON BoardJiraLinks
            BEGIN SELECT RAISE(ABORT, 'relink failed'); END;
            """;
        await fail.ExecuteNonQueryAsync(Ct);
        _jira.Pages.Enqueue(Page(issue with { Summary = "Updated" }));
        var report = await service.PullAsync(_project, again.BoardId, false, Ct);
        Assert.Equal(1, report.Failed);
        var after = Assert.Single(await _store.GetCardsAsync(_project, Ct, again.BoardId));
        Assert.Equal((before.Id, before.Title), (after.Id, after.Title));
        Assert.Equal(before.Id, (await _store.FindJiraLinkAsync(again.Id, issue.Id, Ct))?.CardId);
    }

    [Fact]
    public async Task AReconnect_KeepsUntouchedCardsWhoseIssuesLeftTheFilter()
    {
        var service = Service();
        var first = await service.SaveAsync(_project, (await BoardWithLanes()).Id, LinkSave(), "secret-token", Ct);
        var open = Issue("100", "SCRUM-1", "2026-09-01T00:00:00.000Z", "Open", "Task", "Medium", "Backlog");
        var finished = Issue("101", "SCRUM-2", "2026-09-01T00:00:00.000Z", "Finished long ago", "Task", "Medium", "Backlog");
        _jira.Pages.Enqueue(Page(open, finished));
        await service.PullAsync(_project, first.BoardId, false, Ct);
        var before = (await _store.GetCardsAsync(_project, Ct, first.BoardId)).ToDictionary(card => card.Title);

        Assert.True(await service.UnlinkAsync(_project, first.BoardId, Ct));
        var again = await service.SaveAsync(_project, first.BoardId, LinkSave(), "secret-token", Ct);
        _jira.Pages.Enqueue(Page(open));
        var report = await service.PullAsync(_project, again.BoardId, false, Ct);

        Assert.Contains("Reconnected: 1 cards", report.Message, StringComparison.Ordinal);
        var after = (await _store.GetCardsAsync(_project, Ct, again.BoardId)).ToDictionary(card => card.Title);
        Assert.Equal(before["Finished long ago"].Id, after["Finished long ago"].Id);
        Assert.NotEqual(before["Open"].Id, after["Open"].Id);
    }

    /// <summary>
    /// A reconnect pull that stops on a later page leaves even the first page untouched.
    /// </summary>
    [Fact]
    public async Task AReconnectPullStoppedOnALaterPage_ReplacesEachCardOnce()
    {
        var service = Service();
        var first = await service.SaveAsync(_project, (await BoardWithLanes()).Id, LinkSave(), "secret-token", Ct);
        var one = Issue("100", "SCRUM-1", "2026-09-01T00:00:00.000Z", "Page one", "Task", "Medium", "Backlog");
        var two = Issue("101", "SCRUM-2", "2026-09-01T00:00:00.000Z", "Page two", "Task", "Medium", "Backlog");
        _jira.Pages.Enqueue(Page(one, two));
        await service.PullAsync(_project, first.BoardId, false, Ct);
        var before = (await _store.GetCardsAsync(_project, Ct, first.BoardId)).ToDictionary(card => card.Title);

        Assert.True(await service.UnlinkAsync(_project, first.BoardId, Ct));
        var again = await service.SaveAsync(_project, first.BoardId, LinkSave(), "secret-token", Ct);
        _jira.Pages.Enqueue(new JiraSearchPage([one], "page-2"));
        _jira.LaterPagesOutcome = JiraCallOutcome.RateLimited;
        Assert.Equal("rate-limited", (await service.PullAsync(_project, again.BoardId, false, Ct)).Outcome);
        var stopped = (await _store.GetCardsAsync(_project, Ct, again.BoardId)).ToDictionary(card => card.Title);
        Assert.Equal(before["Page one"].Id, stopped["Page one"].Id);
        Assert.Equal(before["Page two"].Id, stopped["Page two"].Id);

        _jira.LaterPagesOutcome = null;
        _jira.Pages.Enqueue(new JiraSearchPage([one], "page-2"));
        _jira.Pages.Enqueue(Page(two));
        var report = await service.PullAsync(_project, again.BoardId, false, Ct);
        Assert.Equal((2, 0), (report.Created, report.AlreadyImported));
        var after = (await _store.GetCardsAsync(_project, Ct, again.BoardId)).ToDictionary(card => card.Title);
        Assert.NotEqual(stopped["Page one"].Id, after["Page one"].Id);
        Assert.NotEqual(before["Page two"].Id, after["Page two"].Id);

        _jira.Pages.Enqueue(Page(one, two));
        Assert.DoesNotContain("Reconnected", (await service.PullAsync(_project, again.BoardId, false, Ct)).Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A writing pull that waited for the lock reads the connection and its token only once it holds
    /// it, so a token saved meanwhile is the one used (and never marked expired by the old one).
    /// </summary>
    [Fact]
    public async Task APullThatWaitedForTheLock_UsesTheTokenSavedMeanwhile()
    {
        var service = Service();
        var connection = await service.SaveAsync(_project, (await BoardWithLanes()).Id, Save("secret-token"), "secret-token", Ct);
        _jira.Pages.Enqueue(Page(Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Work", "Task", "Medium", "Backlog")));

        var held = CrossProcessFileLock.TryAcquire(LockPath);
        Assert.NotNull(held);
        var pulling = service.PullAsync(_project, connection.BoardId, false, Ct);
        await Task.Delay(200, Ct);
        _secrets.SaveToken(connection.Id, "rotated-token");
        _jira.ExpectedToken = "rotated-token";
        held.Dispose();

        var report = await pulling;
        Assert.Equal(("ok", 1), (report.Outcome, report.Created));
    }

    /// <summary>
    /// An older version could leave two connections on one source. Editing either in place (here,
    /// pausing it) must still work; only a save that sets a source is checked.
    /// </summary>
    [Fact]
    public async Task AConnectionLeftOnTheSameSourceByAnOlderVersion_CanStillBeEditedInPlace()
    {
        var service = Service();
        var saved = await service.SaveAsync(_project, (await BoardWithLanes()).Id, LinkSave(), "secret-token", Ct);
        var other = await _store.CreateBoardAsync(_project, "Older copy", Ct);
        await _store.SaveJiraConnectionAsync(saved with { Id = "jira_olderversion", BoardId = other.Id, DedicatedBoard = false }, Ct);

        Assert.False((await service.SaveAsync(_project, saved.BoardId, LinkSave() with { Enabled = false }, null, Ct)).Enabled);
        Assert.False((await service.SaveAsync(_project, other.Id, LinkSave() with { Enabled = false }, null, Ct)).Enabled);
    }

    /// <summary>
    /// A page too large to read with its descriptions (pasted logs) is read again without them, and
    /// each new issue's description is read on its own; one too large even alone gets a note.
    /// </summary>
    [Fact]
    public async Task APageTooLargeWithDescriptions_IsReadWithoutThem_ThenEachDescriptionOnItsOwn()
    {
        var service = Service();
        var connection = await service.SaveAsync(_project, (await BoardWithLanes()).Id, Save("secret-token"), "secret-token", Ct);
        _jira.TooLargeWithDescriptions = true;
        _jira.Descriptions["100"] = "Read on its own";
        _jira.Pages.Enqueue(Page(
            Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Normal", "Task", "Medium", "Backlog"),
            Issue("101", "PROJ-2", "2026-09-01T00:00:00.000Z", "Huge", "Task", "Medium", "Backlog")));

        var report = await service.PullAsync(_project, connection.BoardId, false, Ct);

        Assert.Equal(("ok", 2, 0), (report.Outcome, report.Created, report.Failed));
        Assert.Equal(["100", "101"], _jira.DescriptionReads);
        var cards = await _store.GetCardsAsync(_project, Ct, connection.BoardId);
        Assert.Equal("Read on its own", cards.Single(card => card.Title == "Normal").Description);
        Assert.Contains("PROJ-2 is too large to import", cards.Single(card => card.Title == "Huge").Description, StringComparison.Ordinal);
    }

    /// <summary>
    /// Jira's own error text is never shown or saved (API_SEC.md), so a rejected JQL links the same
    /// query in Jira's issue search, where Jira says why.
    /// </summary>
    [Fact]
    public async Task ARejectedJql_LinksTheQueryInJirasIssueSearch()
    {
        var service = Service();
        var connection = await service.SaveAsync(_project, (await BoardWithLanes()).Id, Save("secret-token"), "secret-token", Ct);
        _jira.Outcome = JiraCallOutcome.BadJql;
        _jira.Detail = "Jira rejected the JQL.";

        var report = await service.PullAsync(_project, connection.BoardId, false, Ct);

        Assert.Equal("bad-jql", report.Outcome);
        Assert.StartsWith("Jira rejected the JQL. Open it in Jira's issue search to see why: https://acme.atlassian.net/issues/?jql=", report.Message, StringComparison.Ordinal);
        var saved = (await _store.GetJiraConnectionAsync(_project, connection.BoardId, Ct))!;
        Assert.False(saved.Enabled);
        Assert.Equal(report.Message, saved.DisabledReason);
    }

    [Theory]
    [InlineData("labels = a) OR (project = B")]
    [InlineData("(labels = a")]
    [InlineData("summary ~ \"unterminated")]
    public void NarrowingWithUnbalancedParenthesesOrQuotes_IsRefusedAtSave(string jql) =>
        Assert.Contains("unbalanced", Assert.Throws<JiraConfigException>(() => JiraJql.ValidateNarrowing(jql)).Message, StringComparison.Ordinal);

    [Fact]
    public void BalancedNarrowing_KeepsParenthesesInsideQuotes() =>
        Assert.Equal("summary ~ \"(draft\" AND (labels = a OR labels = b)",
            JiraJql.ValidateNarrowing("  summary ~ \"(draft\" AND (labels = a OR labels = b)  "));

    /// <summary>One malformed issue (a null entry, a null table row or cell) is counted, never stops the page.</summary>
    [Fact]
    public void AMalformedIssueIsCountedUnreadable_AndTheRestOfThePageIsRead()
    {
        using var document = System.Text.Json.JsonDocument.Parse("""
            {"issues":[null,
              {"id":"1","key":"A-1","fields":{"updated":"2026-09-01T00:00:00.000+0000","summary":"S",
                "description":{"type":"doc","content":[{"type":"table","content":[null,
                  {"type":"tableRow","content":[null,{"type":"tableCell","content":[
                    {"type":"paragraph","content":[null,{"type":"text","text":"cell"}]}]}]}]}]}}}]}
            """);

        var page = JiraCloudClient.ReadPage(document.RootElement, null);

        Assert.Equal(1, page.Unreadable);
        Assert.Equal("| cell |", Assert.Single(page.Issues).DescriptionText);
    }

    /// <summary>
    /// The activity drain takes the lock every five seconds, usually for milliseconds. A person's
    /// Pull now that lands on it waits that out instead of reporting busy; the scheduled pull
    /// still never waits.
    /// </summary>
    [Fact]
    public async Task APersonsPullWaitsOutABriefHold_TheSchedulerDoesNot()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct)).BoardId };
        _jira.Pages.Enqueue(Page(Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "After a short hold", "Task", "Medium", "Backlog")));

        var held = CrossProcessFileLock.TryAcquire(LockPath);
        Assert.NotNull(held);
        Assert.False(await service.PullDueAsync(Ct));
        var pulling = service.PullAsync(_project, board.Id, dryRun: false, Ct);
        await Task.Delay(300, Ct);
        Assert.False(pulling.IsCompleted);
        held.Dispose();

        var report = await pulling;
        Assert.Equal(("ok", 1), (report.Outcome, report.Created));
    }

    [Fact]
    public void SiteUrlRejectsAnythingButAnHttpsOrigin()
    {
        Assert.Equal("https://acme.atlassian.net", JiraSite.Parse("https://acme.atlassian.net").Origin);
        Assert.Equal("https://acme.atlassian.net", JiraSite.Parse("https://acme.atlassian.net/").Origin);
        Assert.Throws<JiraConfigException>(() => JiraSite.Parse("http://acme.atlassian.net"));
        Assert.Throws<JiraConfigException>(() => JiraSite.Parse("https://user:token@acme.atlassian.net"));
        Assert.Throws<JiraConfigException>(() => JiraSite.Parse("https://acme.atlassian.net/jira"));
    }

    [Fact]
    public void SearchReadsTheNewEndpointAndStopsWhenThePageTokenIsAbsent()
    {
        const string body = """
            {"issues":[{"id":"100","key":"PROJ-1","fields":{
              "summary":"Fix login","description":{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"Hello"}]}]},
              "status":{"name":"Backlog"},"issuetype":{"name":"Bug"},"priority":{"name":"High"},
              "labels":["auth"],"assignee":{"displayName":"Ada"},"updated":"2026-09-01T00:00:00.000+0000",
              "customfield_10016":5}}],"nextPageToken":null}
            """;
        using var document = System.Text.Json.JsonDocument.Parse(body);
        var issueElement = document.RootElement.GetProperty("issues")[0];
        Assert.True(JiraCloudClient.TryReadIssue(issueElement, "customfield_10016", out var issue));
        Assert.Equal("100", issue.Id);
        Assert.Equal("Hello", issue.DescriptionText);
        Assert.Equal(5, issue.StoryPoints);
        Assert.Equal("Ada", issue.AssigneeDisplay);
        Assert.Null(document.RootElement.GetProperty("nextPageToken").GetString());
    }

    // ---------------------------------------------------------------- VIBE-102: board link

    private const string RobsLink =
        "https://robstokes857.atlassian.net/jira/software/projects/SCRUM/boards/1?filter=&groupBy=none&atlOrigin=eyJpIjoiOWI3NmJkMjE1Yjc1NDVhZjhlNDk5NDhkMmYxZjcyNDkiLCJwIjoiaiJ9";

    [Fact]
    public async Task ABoardLinkSavesTheSiteAndBoard_IgnoresTheBoardViewQuery_AndKeepsAProjectJqlForOlderVersions()
    {
        var service = Service();
        var board = await BoardWithLanes();
        var saved = await service.SaveAsync(_project, board.Id, LinkSave(), "secret-token", Ct);
        board = board with { Id = saved.BoardId };

        Assert.Equal("https://robstokes857.atlassian.net", saved.SiteUrl);
        Assert.Equal("https://robstokes857.atlassian.net/jira/software/projects/SCRUM/boards/1", saved.BoardLink);
        Assert.Equal("1", saved.JiraBoardId);
        Assert.Equal("project = \"SCRUM\"", saved.Jql);
        Assert.True(saved.SkipOldDone);
        Assert.True(saved.Enabled);

        var site = await Assert.ThrowsAsync<JiraConfigException>(() =>
            service.SaveAsync(_project, board.Id, LinkSave("https://robstokes857.atlassian.net/"), null, Ct));
        Assert.Contains("not just the site", site.Message);
    }

    /// <summary>
    /// Save makes the dedicated board before Connect reads the Jira board, so it starts as
    /// "Jira · 1". Connect replaces that provisional label once it knows the name; a name the user
    /// gave the board is never replaced.
    /// </summary>
    [Fact]
    public async Task ConnectNamesTheNewBoardAfterTheJiraBoard_ButKeepsAUsersRename()
    {
        var service = Service();
        var source = await BoardWithLanes();
        var saved = await service.SaveAsync(_project, source.Id, LinkSave(), "secret-token", Ct);
        Assert.NotEqual(source.Id, saved.BoardId);
        Assert.Equal("Jira · 1", (await _store.GetBoardAsync(_project, saved.BoardId, Ct))!.Name);

        Assert.True((await service.TestAsync(_project, saved.BoardId, Ct)).Ok);
        Assert.Equal("Jira · SCRUM board", (await _store.GetBoardAsync(_project, saved.BoardId, Ct))!.Name);

        await _store.RenameBoardAsync(_project, saved.BoardId, "Sprint work", null, Ct);
        _jira.Board = _jira.Board with { Name = "Renamed in Jira" };
        Assert.True((await service.TestAsync(_project, saved.BoardId, Ct)).Ok);
        _jira.Pages.Enqueue(Page());
        await service.PullAsync(_project, saved.BoardId, false, Ct);
        Assert.Equal("Sprint work", (await _store.GetBoardAsync(_project, saved.BoardId, Ct))!.Name);
    }

    /// <summary>
    /// Links belong to a connection id, so connecting the same Jira board again (from the board the
    /// connection moved away from, or from New board) would import every issue a second time.
    /// Another Jira board in the same project is fine.
    /// </summary>
    [Fact]
    public async Task ConnectingTheSameJiraBoardAgainFromAnotherBoard_IsRefused()
    {
        var service = Service();
        var source = await BoardWithLanes();
        var first = await service.SaveAsync(_project, source.Id, LinkSave(), "secret-token", Ct);
        Assert.NotEqual(source.Id, first.BoardId);

        var again = await Assert.ThrowsAsync<JiraConfigException>(() =>
            service.SaveAsync(_project, source.Id, LinkSave() with { NewBoard = true }, "secret-token", Ct));
        Assert.Contains("already connected to the board \"Jira · 1\"", again.Message, StringComparison.Ordinal);
        Assert.Null(await _store.GetJiraConnectionAsync(_project, source.Id, Ct));

        var other = await service.SaveAsync(_project, source.Id,
            LinkSave("https://robstokes857.atlassian.net/jira/software/projects/OPS/boards/7"), "secret-token", Ct);
        Assert.NotEqual(first.Id, other.Id);
        Assert.Equal(first.Id, (await service.SaveAsync(_project, first.BoardId, LinkSave(), null, Ct)).Id);
    }

    /// <summary>
    /// A Connect without the token used to save the 15-minute switch off, and the form then showed
    /// it off, so adding the token left pulls paused. The switch is saved as chosen; the scheduler
    /// skips a connection that has no token.
    /// </summary>
    [Fact]
    public async Task AConnectWithoutTheTokenKeepsTheIntervalSwitch_AndTheSchedulerWaitsForTheToken()
    {
        var service = Service();
        var board = await BoardWithLanes();
        var saved = await service.SaveAsync(_project, board.Id, LinkSave(), null, Ct);
        Assert.True(saved.Enabled);
        Assert.False(saved.HasToken);

        Assert.True(await service.PullDueAsync(Ct));
        Assert.Equal(0, _jira.Searches);

        saved = await service.SaveAsync(_project, saved.BoardId, LinkSave(), "secret-token", Ct);
        Assert.True(saved.Enabled);
        Assert.True(saved.HasToken);
        _jira.Pages.Enqueue(Page());
        Assert.True(await service.PullDueAsync(Ct));
        Assert.Equal(1, _jira.Searches);
    }

    [Fact]
    public async Task ConnectReadsTheBoard_WritesItsFilterJql_AndMapsJiraColumnsOntoLanes()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, LinkSave(), "secret-token", Ct)).BoardId };
        _jira.Configuration = ScrumConfiguration();
        _jira.FilterJql = "project = SCRUM ORDER BY Rank ASC";

        var report = await service.TestAsync(_project, board.Id, Ct);

        Assert.True(report.Ok, report.Error);
        Assert.Equal("Ada", report.Account);
        var summary = Assert.IsType<JiraBoardSummary>(report.Board);
        Assert.Equal("SCRUM board", summary.Name);
        Assert.Equal(12, summary.IssueCount);
        Assert.Equal("customfield_10016", summary.StoryPointsFieldId);
        Assert.Equal("Story point estimate", summary.StoryPointsFieldName);
        Assert.Empty(summary.Warnings);
        Assert.Equal(["To Do→Backlog", "In Progress→", "Done→Done"], summary.Columns.Select(c => c.Name + "→" + c.LaneName));
        Assert.All(summary.Columns, column => Assert.True(column.Automatic));
        Assert.Equal(JiraJql.SkipOldDoneClause, Assert.Single(_jira.CountJql));

        var stored = (await _store.GetJiraConnectionAsync(_project, board.Id, Ct))!;
        Assert.Equal("project = SCRUM ORDER BY Rank ASC", stored.Jql);
        Assert.Equal("SCRUM board", stored.JiraBoardName);
        Assert.Equal(["To Do", "In Progress", "Done"], TrackerColumnMap.Parse(stored.ColumnMap).Select(c => c.Name));
        Assert.NotNull(stored.LastTestedUtc);
    }

    [Fact]
    public async Task APullReadsTheBoardsIssues_PlacesThemByColumn_AndReadsTheBoardsStoryPointsField()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, LinkSave(), "secret-token", Ct)).BoardId };
        _jira.Configuration = ScrumConfiguration();
        await service.TestAsync(_project, board.Id, Ct);
        var lanes = await _store.GetColumnsAsync(_project, Ct, board.Id);

        _jira.Pages.Enqueue(Page(
            Issue("100", "SCRUM-1", "2026-09-01T00:00:00.000Z", "Plan it", "Story", "Medium", "To Do") with { StatusId = "10000", StoryPoints = 5 },
            Issue("101", "SCRUM-2", "2026-09-01T00:00:00.000Z", "Build it", "Task", "Medium", "In Progress") with { StatusId = "3" },
            Issue("102", "SCRUM-3", "2026-09-01T00:00:00.000Z", "Ship it", "Task", "Medium", "Done") with { StatusId = "10001" }));
        var report = await service.PullAsync(_project, board.Id, dryRun: false, Ct);

        Assert.Equal("ok", report.Outcome);
        Assert.Equal(3, report.Created);
        Assert.Equal(JiraJql.SkipOldDoneClause, Assert.Single(_jira.BoardSearchJql));
        Assert.Equal("customfield_10016", Assert.Single(_jira.BoardSearchFields));
        var cards = await _store.GetCardsAsync(_project, Ct, board.Id);
        var planned = Assert.Single(cards, card => card.Title == "Plan it");
        Assert.Equal(lanes.Single(lane => lane.Name == "Backlog").Id, planned.ColumnId);
        Assert.Equal(5, planned.Points);
        Assert.Equal(lanes.Single(lane => lane.Name == "Done").Id, Assert.Single(cards, card => card.Title == "Ship it").ColumnId);
        var parked = Assert.Single(cards, card => card.Title == "Build it");
        var overflow = Assert.Single(await _store.GetColumnsAsync(_project, Ct, board.Id), lane => lane.Name == "Jira");
        Assert.Equal(overflow.Id, parked.ColumnId);
        var comment = Assert.Single((await _store.GetCardDetailAsync(_project, parked.Id, Ct))!.Comments);
        Assert.Contains("Jira column \"In Progress\"", comment.Body);

        // A lane picked for the column under Advanced places the next new card from it; the
        // parked card was already imported and stays where it is.
        var build = lanes.Single(lane => lane.Name == "Build");
        await service.SaveAsync(_project, board.Id, LinkSave() with
        {
            ColumnMap = new Dictionary<string, string?> { ["In Progress"] = build.Id }
        }, null, Ct);
        _jira.Pages.Enqueue(Page(
            Issue("101", "SCRUM-2", "2026-09-02T00:00:00.000Z", "Build it", "Task", "Medium", "In Progress") with { StatusId = "3" },
            Issue("103", "SCRUM-4", "2026-09-02T00:00:00.000Z", "Test it", "Task", "Medium", "In Progress") with { StatusId = "3" }));
        var second = await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        Assert.Equal(1, second.AlreadyImported);
        Assert.Equal(1, second.Created);
        cards = await _store.GetCardsAsync(_project, Ct, board.Id);
        Assert.Equal(overflow.Id, Assert.Single(cards, card => card.Title == "Build it").ColumnId);
        Assert.Equal(build.Id, Assert.Single(cards, card => card.Title == "Test it").ColumnId);
    }

    [Fact]
    public async Task WithoutTheBoardConfiguration_ConnectWarns_AndThePullMatchesStatusNamesWithoutPoints()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, LinkSave(), "secret-token", Ct)).BoardId };
        _jira.ConfigurationOutcome = JiraCallOutcome.Forbidden;

        var report = await service.TestAsync(_project, board.Id, Ct);
        Assert.True(report.Ok);
        Assert.Contains("status names", Assert.Single(report.Board!.Warnings));
        Assert.Empty(report.Board.Columns);
        var stored = (await _store.GetJiraConnectionAsync(_project, board.Id, Ct))!;
        Assert.Equal("project = \"SCRUM\"", stored.Jql);
        Assert.Null(stored.ColumnMap);

        _jira.Pages.Enqueue(Page(
            Issue("100", "SCRUM-1", "2026-09-01T00:00:00.000Z", "Plan it", "Story", "Medium", "Review") with { StatusId = "10000", StoryPoints = 5 }));
        Assert.Equal(1, (await service.PullAsync(_project, board.Id, dryRun: false, Ct)).Created);
        Assert.Null(Assert.Single(_jira.BoardSearchFields));
        var card = Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id));
        Assert.Equal((await _store.GetColumnsAsync(_project, Ct, board.Id)).Single(lane => lane.Name == "Review").Id, card.ColumnId);
        Assert.Null(card.Points);
    }

    [Fact]
    public async Task AnExpiredTokenOnTheBoardConfigurationEndsThePullAsExpired()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, LinkSave(), "secret-token", Ct)).BoardId };
        _jira.ConfigurationOutcome = JiraCallOutcome.Unauthorized;

        var report = await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        Assert.Equal("expired", report.Outcome);
        Assert.Equal(0, _jira.Searches);
        Assert.Equal(BoardJiraAuthStatus.Expired, (await _store.GetJiraConnectionAsync(_project, board.Id, Ct))!.AuthStatus);
    }

    [Fact]
    public async Task APointsFieldChangeOrALanePick_OnlyReachesNewCards_AndALocalMoveAlwaysStays()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, LinkSave(), "secret-token", Ct)).BoardId };
        _jira.Configuration = ScrumConfiguration();
        await service.TestAsync(_project, board.Id, Ct);
        var lanes = await _store.GetColumnsAsync(_project, Ct, board.Id);
        var issue = Issue("100", "SCRUM-1", "2026-09-01T00:00:00.000Z", "Plan it", "Story", "Medium", "To Do") with { StatusId = "10000", StoryPoints = 5 };
        _jira.Pages.Enqueue(Page(issue));
        await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        var card = Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id));
        Assert.Equal(lanes.Single(lane => lane.Name == "Backlog").Id, card.ColumnId);

        // Dragged here and nothing changed in Jira: the pull leaves it alone.
        var ready = lanes.Single(lane => lane.Name == "Ready");
        await _board.MoveCardAsync(_project, card.Id, new BoardCardMoveRequest(ready.Id, SkipLaneAutomations: true), Ct);
        var dragged = (await _store.FindCardAsync(_project, card.Id, Ct))!;
        _jira.Pages.Enqueue(Page(issue));
        Assert.Equal(1, (await service.PullAsync(_project, board.Id, dryRun: false, Ct)).AlreadyImported);
        Assert.Equal(ready.Id, Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id)).ColumnId);

        // A lane picked for the column only places new cards: this one stays where it was dragged.
        var review = lanes.Single(lane => lane.Name == "Review");
        await service.SaveAsync(_project, board.Id, LinkSave() with
        {
            ColumnMap = new Dictionary<string, string?> { ["To Do"] = review.Id }
        }, null, Ct);
        _jira.Pages.Enqueue(Page(issue));
        Assert.Equal(1, (await service.PullAsync(_project, board.Id, dryRun: false, Ct)).AlreadyImported);

        // A new estimation field on the board estimates the next new card, not the imported one.
        _jira.Configuration = ScrumConfiguration() with { EstimationFieldId = "customfield_10020" };
        _jira.Pages.Enqueue(Page(issue with { StoryPoints = 8 },
            Issue("101", "SCRUM-2", "2026-09-01T00:00:00.000Z", "Size it", "Story", "Medium", "To Do") with { StatusId = "10000", StoryPoints = 8 }));
        var report = await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        Assert.Equal((1, 1), (report.Created, report.AlreadyImported));
        Assert.Equal("customfield_10020", _jira.BoardSearchFields[^1]);
        Assert.Equal(Untouched(dragged), Untouched((await _store.FindCardAsync(_project, card.Id, Ct))!));
        Assert.Equal(5, dragged.Points);
        var sized = Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id), other => other.Title == "Size it");
        Assert.Equal((8, review.Id), (sized.Points, sized.ColumnId));
    }

    [Fact]
    public async Task AJqlConnectionSwitchedToABoardLink_KeepsItsExistingCardsWhereTheyAre()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, Save("secret-token"), "secret-token", Ct)).BoardId };
        var issue = Issue("100", "PROJ-1", "2026-09-01T00:00:00.000Z", "Plan it", "Story", "Medium", "To Do");
        _jira.Pages.Enqueue(Page(issue));
        await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        var overflow = Assert.Single(await _store.GetColumnsAsync(_project, Ct, board.Id), lane => lane.Name == "Jira");
        Assert.Equal(overflow.Id, Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id)).ColumnId);

        // Same site, so the saved token is kept, and the issue's link still matches: the board's
        // columns and estimation field neither re-place nor re-read the imported card.
        var imported = Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id));
        board = board with { Id = (await service.SaveAsync(_project, board.Id, LinkSave("https://acme.atlassian.net/jira/software/projects/PROJ/boards/1"), null, Ct)).BoardId };
        _jira.Configuration = ScrumConfiguration();
        await service.TestAsync(_project, board.Id, Ct);
        _jira.Pages.Enqueue(Page(issue with { StatusId = "10000", StoryPoints = 3 }));
        Assert.Equal(1, (await service.PullAsync(_project, board.Id, dryRun: false, Ct)).AlreadyImported);

        var card = Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id));
        Assert.Equal(overflow.Id, card.ColumnId);
        Assert.Null(card.Points);
        Assert.Equal(Untouched(imported), Untouched(card));
    }

    [Fact]
    public async Task ATransientConfigurationFailureStopsThePull_InsteadOfMatchingStatusNames()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, LinkSave(), "secret-token", Ct)).BoardId };
        _jira.Configuration = ScrumConfiguration();
        await service.TestAsync(_project, board.Id, Ct);
        _jira.Pages.Enqueue(Page(Issue("100", "SCRUM-1", "2026-09-01T00:00:00.000Z", "Plan it", "Story", "Medium", "To Do") with { StatusId = "10000" }));
        await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        var backlog = (await _store.GetColumnsAsync(_project, Ct, board.Id)).Single(lane => lane.Name == "Backlog");

        _jira.ConfigurationOutcome = JiraCallOutcome.Failed;
        _jira.Pages.Enqueue(Page(Issue("100", "SCRUM-1", "2026-09-02T00:00:00.000Z", "Plan it", "Story", "Medium", "To Do") with { StatusId = "10000" }));
        var report = await service.PullAsync(_project, board.Id, dryRun: false, Ct);

        Assert.Equal("failed", report.Outcome);
        Assert.Contains("next interval", report.Message);
        Assert.Single(_jira.BoardSearchJql);
        Assert.Equal(backlog.Id, Assert.Single(await _store.GetCardsAsync(_project, Ct, board.Id)).ColumnId);
        var connection = (await _store.GetJiraConnectionAsync(_project, board.Id, Ct))!;
        Assert.True(connection.Enabled);
        Assert.Equal(BoardJiraAuthStatus.Saved, connection.AuthStatus);
    }

    [Fact]
    public async Task NarrowingJqlIsAndedOntoTheBoard_AndOrderByIsRefused()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, LinkSave() with { NarrowJql = "  assignee = currentUser()  ", SkipOldDone = false },
            "secret-token", Ct)).BoardId };
        _jira.Configuration = ScrumConfiguration() with { SubQuery = "resolution = EMPTY" };
        _jira.Pages.Enqueue(Page());
        await service.PullAsync(_project, board.Id, dryRun: false, Ct);
        Assert.Equal("(resolution = EMPTY) AND (assignee = currentUser())", Assert.Single(_jira.BoardSearchJql));

        var ordered = await Assert.ThrowsAsync<JiraConfigException>(() => service.SaveAsync(_project, board.Id,
            LinkSave() with { NarrowJql = "assignee = currentUser() ORDER BY rank" }, null, Ct));
        Assert.Contains("ORDER BY", ordered.Message);
    }

    [Fact]
    public async Task SavingWithoutALinkKeepsTheBoard_AndADifferentBoardStartsItsColumnMapAgain()
    {
        var service = Service();
        var board = await BoardWithLanes();
        board = board with { Id = (await service.SaveAsync(_project, board.Id, LinkSave(), "secret-token", Ct)).BoardId };
        _jira.Configuration = ScrumConfiguration();
        _jira.FilterJql = "project = SCRUM ORDER BY Rank ASC";
        await service.TestAsync(_project, board.Id, Ct);

        // Only the switch changes: no link, no site, no JQL in the body.
        var toggled = await service.SaveAsync(_project, board.Id,
            new BoardJiraConnectionSave("", "ada@example.com", null, "", false), null, Ct);
        Assert.Equal("1", toggled.JiraBoardId);
        Assert.Equal("project = SCRUM ORDER BY Rank ASC", toggled.Jql);
        Assert.NotNull(toggled.ColumnMap);
        Assert.False(toggled.Enabled);

        // The same board pasted again keeps what Connect read; another board starts over.
        var again = await service.SaveAsync(_project, board.Id, LinkSave(), null, Ct);
        Assert.Equal("SCRUM board", again.JiraBoardName);
        Assert.NotNull(again.ColumnMap);
        // Picks sent with another board's link were made for the previous board's columns.
        var other = await service.SaveAsync(_project, board.Id,
            LinkSave("https://robstokes857.atlassian.net/jira/software/c/projects/OPS/boards/7/backlog") with
            {
                ColumnMap = new Dictionary<string, string?> { ["To Do"] = "col_from_board_1" }
            }, null, Ct);
        Assert.Equal("7", other.JiraBoardId);
        Assert.Null(other.JiraBoardName);
        Assert.Null(other.ColumnMap);
        Assert.Equal("project = \"OPS\"", other.Jql);
        Assert.Equal(again.Id, other.Id);
    }

    [Fact]
    public async Task DetailsResolveTheSavedColumnMap_AndASavedEmailNeedsNoSuggestion()
    {
        var service = Service();
        var board = await BoardWithLanes();
        Assert.Null((await service.GetDetailsAsync(_project, board.Id, Ct)).Connection);

        board = board with { Id = (await service.SaveAsync(_project, board.Id, LinkSave(), "secret-token", Ct)).BoardId };
        _jira.Configuration = ScrumConfiguration();
        await service.TestAsync(_project, board.Id, Ct);

        var details = await service.GetDetailsAsync(_project, board.Id, Ct);
        Assert.Equal(["Backlog", null, "Done"], details.Columns.Select(column => column.LaneName));
        Assert.Equal(5, details.Lanes.Count);
        Assert.Null(details.SuggestedEmail);
        Assert.True(details.Connection!.HasToken);
    }

    [Fact]
    public async Task AnOlderVersionsUpsertLeavesTheBoardLinkColumnsAsTheyWere()
    {
        var service = Service();
        var board = await BoardWithLanes();
        var saved = await service.SaveAsync(_project, board.Id, LinkSave(), "secret-token", Ct);
        board = board with { Id = saved.BoardId };

        // The board/12 statement an older binary runs: it names none of the board/28 columns.
        await using (var db = new SqliteConnection(_connectionString))
        {
            await db.OpenAsync(Ct);
            await using var command = db.CreateCommand();
            command.CommandText = """
                INSERT INTO BoardJiraConnections
                    (Id, ProjectPath, BoardId, SiteUrl, Email, HasToken, AuthStatus, StoryPointsFieldId,
                     Jql, Enabled, DisabledReason, OverflowColumnId, LastTestedUTC, LastPullUTC, LastReport)
                SELECT $id, ProjectPath, BoardId, SiteUrl, Email, HasToken, AuthStatus, NULL,
                       'project = SCRUM AND updated >= -7d', 0, NULL, NULL, NULL, NULL, 'ok: from 1.11'
                FROM BoardJiraConnections WHERE Id = $id
                ON CONFLICT(ProjectPath, BoardId) DO UPDATE SET
                    Id = excluded.Id, SiteUrl = excluded.SiteUrl, Email = excluded.Email, HasToken = excluded.HasToken,
                    AuthStatus = excluded.AuthStatus, StoryPointsFieldId = excluded.StoryPointsFieldId,
                    Jql = excluded.Jql, Enabled = excluded.Enabled, DisabledReason = excluded.DisabledReason,
                    OverflowColumnId = excluded.OverflowColumnId, LastTestedUTC = excluded.LastTestedUTC,
                    LastPullUTC = excluded.LastPullUTC, LastReport = excluded.LastReport;
                """;
            command.Parameters.AddWithValue("$id", saved.Id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
        }

        var after = (await _store.GetJiraConnectionAsync(_project, board.Id, Ct))!;
        Assert.Equal("project = SCRUM AND updated >= -7d", after.Jql);
        Assert.Equal(saved.BoardLink, after.BoardLink);
        Assert.Equal("1", after.JiraBoardId);
        Assert.True(after.SkipOldDone);
        Assert.True(after.DedicatedBoard);
    }

    private static BoardJiraConnectionSave LinkSave(string link = RobsLink) =>
        new("", "ada@example.com", null, "", true, link);

    private static JiraBoardConfiguration ScrumConfiguration() => new(
        "10010", null,
        [
            new JiraBoardColumn("To Do", ["10000"]),
            new JiraBoardColumn("In Progress", ["3"]),
            new JiraBoardColumn("Done", ["10001"]),
            new JiraBoardColumn("Unmapped", [])
        ],
        "customfield_10016", "Story point estimate");

    private string LockPath => Path.Combine(_root, JiraPullLock.FileName);

    private JiraPullService Service() => new(_store, _board, _jira, _secrets, new JiraPullLock(LockPath));

    private async Task<BoardRecord> BoardWithLanes()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        return (await _store.GetBoardsAsync(_project, Ct))[0];
    }

    private static BoardJiraConnectionSave Save(string? token) =>
        new("https://acme.atlassian.net", "ada@example.com", null,
            "project = PROJ AND updated >= -30d ORDER BY updated DESC", true);

    private static JiraSearchPage Page(params JiraIssue[] issues) => new(issues, null);

    private static JiraIssue Issue(string id, string key, string updated, string summary, string type, string priority, string status) =>
        new(id, key, DateTime.Parse(updated).ToUniversalTime(), summary, "body", status, type, priority, ["one"], "Ada", null);

    /// <summary>Everything a pull could write on a card, plus the stamps any write or comment bumps.</summary>
    private static object Untouched(BoardCardRecord card) =>
        (card.Title, card.Description, card.Type, card.Priority, card.Points, string.Join("|", card.Tags),
            card.BoardId, card.ColumnId, card.CommentCount, card.UpdatedUtc);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private sealed class MemoryJiraSecrets : IJiraSecretStore
    {
        private readonly Dictionary<string, string> _tokens = new(StringComparer.Ordinal);
        public bool HasToken(string connectionId) => _tokens.ContainsKey(connectionId);
        public string? ReadToken(string connectionId) => _tokens.TryGetValue(connectionId, out var token) ? token : null;
        public void SaveToken(string connectionId, string token) => _tokens[connectionId] = token;
        public void DeleteToken(string connectionId) => _tokens.Remove(connectionId);
        public int Count => _tokens.Count;

        public async Task PruneAsync(Func<CancellationToken, Task<IReadOnlyCollection<string>>> liveConnectionIds, CancellationToken cancellationToken)
        {
            var live = (await liveConnectionIds(cancellationToken)).ToHashSet(StringComparer.Ordinal);
            foreach (var id in _tokens.Keys.Where(id => !live.Contains(id)).ToList())
                _tokens.Remove(id);
        }
    }

    internal sealed class ScriptedJira : IJiraCloudClient
    {
        public Queue<JiraSearchPage> Pages { get; } = new();
        public JiraCallOutcome Outcome { get; set; } = JiraCallOutcome.Ok;
        /// <summary>When set, every page after the first answers with this outcome.</summary>
        public JiraCallOutcome? LaterPagesOutcome { get; set; }
        public string? Detail { get; set; }
        public TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(1);
        public int Searches { get; private set; }

        // Board calls (VIBE-102).
        public JiraBoard Board { get; set; } = new("1", "SCRUM board", "scrum", "SCRUM");
        public JiraCallOutcome BoardOutcome { get; set; } = JiraCallOutcome.Ok;
        public JiraBoardConfiguration? Configuration { get; set; }
        public JiraCallOutcome ConfigurationOutcome { get; set; } = JiraCallOutcome.Ok;
        public string? FilterJql { get; set; }
        public int Count { get; set; } = 12;
        public List<string?> BoardSearchJql { get; } = [];
        public List<string?> BoardSearchFields { get; } = [];
        public List<string?> CountJql { get; } = [];
        public int BoardCalls { get; private set; }

        public Task<JiraCallResult<JiraBoard>> GetBoardAsync(
            string siteUrl, string email, string apiToken, string boardId, CancellationToken cancellationToken)
        {
            BoardCalls++;
            return Task.FromResult(BoardOutcome == JiraCallOutcome.Ok
                ? new JiraCallResult<JiraBoard>(JiraCallOutcome.Ok, Board with { Id = boardId }, null, null)
                : new JiraCallResult<JiraBoard>(BoardOutcome, null, $"Jira has no board {boardId} that this account can see.", null));
        }

        public Task<JiraCallResult<JiraBoardConfiguration>> GetBoardConfigurationAsync(
            string siteUrl, string email, string apiToken, string boardId, CancellationToken cancellationToken) =>
            Task.FromResult(ConfigurationOutcome == JiraCallOutcome.Ok && Configuration is not null
                ? new JiraCallResult<JiraBoardConfiguration>(JiraCallOutcome.Ok, Configuration, null, null)
                : new JiraCallResult<JiraBoardConfiguration>(ConfigurationOutcome == JiraCallOutcome.Ok ? JiraCallOutcome.Forbidden : ConfigurationOutcome,
                    null, $"Jira did not let this account read the configuration of board {boardId}.", null));

        public Task<JiraCallResult<JiraSearchPage>> SearchBoardAsync(
            string siteUrl, string email, string apiToken, string boardId, string? jql, string? nextPageToken,
            string? storyPointsFieldId, CancellationToken cancellationToken, bool withDescriptions = true)
        {
            Searches++;
            if (TooLargeWithDescriptions && withDescriptions)
                return Task.FromResult(new JiraCallResult<JiraSearchPage>(JiraCallOutcome.TooLarge, null, "Jira's answer exceeded the 4 MiB limit.", null));
            Assert.Equal(ExpectedToken, apiToken);
            BoardSearchJql.Add(jql);
            BoardSearchFields.Add(storyPointsFieldId);
            if (Outcome != JiraCallOutcome.Ok)
                return Task.FromResult(new JiraCallResult<JiraSearchPage>(Outcome, null, Detail, RetryAfter));
            if (nextPageToken is not null && LaterPagesOutcome is { } later)
                return Task.FromResult(new JiraCallResult<JiraSearchPage>(later, null, Detail, RetryAfter));
            return Task.FromResult(new JiraCallResult<JiraSearchPage>(JiraCallOutcome.Ok, Pages.Dequeue(), null, null));
        }

        public Task<JiraCallResult<JiraIssueCount>> CountBoardIssuesAsync(
            string siteUrl, string email, string apiToken, string boardId, string? jql, CancellationToken cancellationToken)
        {
            CountJql.Add(jql);
            return Task.FromResult(new JiraCallResult<JiraIssueCount>(JiraCallOutcome.Ok, new JiraIssueCount(Count), null, null));
        }

        public Task<JiraCallResult<string>> GetFilterJqlAsync(
            string siteUrl, string email, string apiToken, string filterId, CancellationToken cancellationToken) =>
            Task.FromResult(FilterJql is null
                ? new JiraCallResult<string>(JiraCallOutcome.NotFound, null, "No filter.", null)
                : new JiraCallResult<string>(JiraCallOutcome.Ok, FilterJql, null, null));

        public Task<JiraCallResult<JiraSearchPage>> SearchAsync(
            string siteUrl, string email, string apiToken, string jql, string? nextPageToken,
            string? storyPointsFieldId, CancellationToken cancellationToken, bool withDescriptions = true)
        {
            Searches++;
            if (TooLargeWithDescriptions && withDescriptions)
                return Task.FromResult(new JiraCallResult<JiraSearchPage>(JiraCallOutcome.TooLarge, null, "Jira's answer exceeded the 4 MiB limit.", null));
            Assert.Equal(ExpectedToken, apiToken);
            Assert.DoesNotContain("/rest/api/3/search?", siteUrl);
            if (Outcome != JiraCallOutcome.Ok)
                return Task.FromResult(new JiraCallResult<JiraSearchPage>(Outcome, null, Detail, RetryAfter));
            if (nextPageToken is not null && LaterPagesOutcome is { } later)
                return Task.FromResult(new JiraCallResult<JiraSearchPage>(later, null, Detail, RetryAfter));
            return Task.FromResult(new JiraCallResult<JiraSearchPage>(JiraCallOutcome.Ok, Pages.Dequeue(), null, null));
        }

        public Task<JiraCallResult<string>> TestAsync(string siteUrl, string email, string apiToken, CancellationToken cancellationToken) =>
            Task.FromResult(new JiraCallResult<string>(JiraCallOutcome.Ok, "Ada", null, null));

        /// <summary>The token every search must use.</summary>
        public string ExpectedToken { get; set; } = "secret-token";

        /// <summary>Every page is too large to read with descriptions (pasted logs).</summary>
        public bool TooLargeWithDescriptions { get; set; }

        /// <summary>Issue id to its description; an id missing here is too large on its own as well.</summary>
        public Dictionary<string, string> Descriptions { get; } = new(StringComparer.Ordinal);
        public List<string> DescriptionReads { get; } = [];

        public Task<JiraCallResult<string>> GetIssueDescriptionAsync(
            string siteUrl, string email, string apiToken, string issueId, CancellationToken cancellationToken)
        {
            DescriptionReads.Add(issueId);
            return Task.FromResult(Descriptions.TryGetValue(issueId, out var text)
                ? new JiraCallResult<string>(JiraCallOutcome.Ok, text, null, null)
                : new JiraCallResult<string>(JiraCallOutcome.TooLarge, null, "Jira's answer exceeded the 4 MiB limit.", null));
        }
    }
}

public sealed class JiraCloudClientHttpTests
{
    [Fact]
    public async Task SearchCallsTheJqlEndpointAndHonorsRetryAfter()
    {
        var handler = new QueueHandler();
        handler.Enqueue(HttpStatusCode.TooManyRequests, "", "2");
        using var http = new HttpClient(handler);
        var client = new JiraCloudClient(http);

        var limited = await client.SearchAsync("https://acme.atlassian.net", "ada@example.com", "secret",
            "project = PROJ", null, null, TestContext.Current.CancellationToken);
        Assert.Equal(JiraCallOutcome.RateLimited, limited.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(2), limited.RetryAfter);
        Assert.Contains("/rest/api/3/search/jql?", handler.LastPath, StringComparison.Ordinal);
        Assert.DoesNotContain("/rest/api/3/search?", handler.LastPath, StringComparison.Ordinal);
        Assert.StartsWith("Basic ", handler.LastAuthorization, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", handler.LastPath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BoardCallsUseTheAgileAndEnhancedSoftwareEndpointsOnTheSavedOrigin()
    {
        var handler = new QueueHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"id":1,"name":"SCRUM board","type":"scrum","location":{"projectKey":"SCRUM"}}""");
        handler.Enqueue(HttpStatusCode.OK, """
            {"filter":{"id":"10010"},"subQuery":{"query":"resolution = EMPTY"},
             "columnConfig":{"columns":[
               {"name":"To Do","statuses":[{"id":"10000"},{"id":1}]},
               {"name":"Done","statuses":[{"id":"10001"}]}]},
             "estimation":{"type":"field","field":{"fieldId":"customfield_10016","displayName":"Story point estimate"}}}
            """);
        handler.Enqueue(HttpStatusCode.OK, """
            {"isLast":true,"nextPageToken":"ignored","issues":[{"id":"100","key":"SCRUM-1","fields":{
              "summary":"Plan it","status":{"id":"10000","name":"To Do"},"issuetype":{"name":"Story"},
              "updated":"2026-09-01T00:00:00.000+0000","customfield_10016":3}}]}
            """);
        handler.Enqueue(HttpStatusCode.OK, """{"count":153}""");
        handler.Enqueue(HttpStatusCode.OK, """{"id":"10010","jql":"project = SCRUM ORDER BY Rank ASC"}""");
        using var http = new HttpClient(handler);
        var client = new JiraCloudClient(http);
        var ct = TestContext.Current.CancellationToken;
        const string site = "https://acme.atlassian.net";

        var board = await client.GetBoardAsync(site, "ada@example.com", "secret", "1", ct);
        Assert.Equal(new JiraBoard("1", "SCRUM board", "scrum", "SCRUM"), board.Value);
        Assert.Equal("/rest/agile/1.0/board/1", handler.Paths[^1]);

        var config = (await client.GetBoardConfigurationAsync(site, "ada@example.com", "secret", "1", ct)).Value!;
        Assert.Equal("/rest/agile/1.0/board/1/configuration", handler.Paths[^1]);
        Assert.Equal("10010", config.FilterId);
        Assert.Equal("resolution = EMPTY", config.SubQuery);
        Assert.Equal(["10000", "1"], config.Columns[0].StatusIds);
        Assert.Equal("customfield_10016", config.EstimationFieldId);
        Assert.Equal("Story point estimate", config.EstimationFieldName);

        var page = (await client.SearchBoardAsync(site, "ada@example.com", "secret", "1", "labels = ui", null, "customfield_10016", ct)).Value!;
        Assert.StartsWith("/rest/software/1.0/board/1/issue?", handler.Paths[^1], StringComparison.Ordinal);
        Assert.Contains("jql=labels%20%3D%20ui", handler.Paths[^1], StringComparison.Ordinal);
        Assert.Contains("customfield_10016", handler.Paths[^1], StringComparison.Ordinal);
        Assert.Null(page.NextPageToken);
        var issue = Assert.Single(page.Issues);
        Assert.Equal("10000", issue.StatusId);
        Assert.Equal(3, issue.StoryPoints);

        Assert.Equal(153, (await client.CountBoardIssuesAsync(site, "ada@example.com", "secret", "1", null, ct)).Value!.Count);
        Assert.Equal("/rest/software/1.0/board/1/issue/approximate-count", handler.Paths[^1]);

        Assert.Equal("project = SCRUM ORDER BY Rank ASC", (await client.GetFilterJqlAsync(site, "ada@example.com", "secret", "10010", ct)).Value);
        Assert.Equal("/rest/api/3/filter/10010", handler.Paths[^1]);
        Assert.All(handler.Hosts, host => Assert.Equal("acme.atlassian.net", host));
        Assert.All(handler.Authorizations, value => Assert.StartsWith("Basic ", value, StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Paths, path => path.Contains("/rest/agile/1.0/board/1/issue", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BoardRefusalsAreTyped_AndARedirectIsAFailureThatIsNotFollowed()
    {
        var handler = new QueueHandler();
        handler.Enqueue(HttpStatusCode.Forbidden, "");
        handler.Enqueue(HttpStatusCode.NotFound, "");
        handler.Enqueue(HttpStatusCode.Unauthorized, "");
        handler.Enqueue(HttpStatusCode.Redirect, "");
        handler.Enqueue(HttpStatusCode.OK, """{"estimation":{"type":"field","field":{"fieldId":"timeoriginalestimate"}}}""");
        using var http = new HttpClient(handler);
        var client = new JiraCloudClient(http);
        var ct = TestContext.Current.CancellationToken;
        const string site = "https://acme.atlassian.net";

        Assert.Equal(JiraCallOutcome.Forbidden, (await client.GetBoardConfigurationAsync(site, "a@b.c", "secret", "1", ct)).Outcome);
        // The pull treats a board it can't see as a failed pull, not an expired token.
        Assert.Equal(JiraCallOutcome.Failed, (await client.SearchBoardAsync(site, "a@b.c", "secret", "1", null, null, null, ct)).Outcome);
        Assert.Equal(JiraCallOutcome.Unauthorized, (await client.GetBoardAsync(site, "a@b.c", "secret", "1", ct)).Outcome);
        Assert.Equal(JiraCallOutcome.Failed, (await client.GetBoardAsync(site, "a@b.c", "secret", "1", ct)).Outcome);
        Assert.Equal(4, handler.Paths.Count);
        // Time tracking is not a story points field.
        Assert.Null((await client.GetBoardConfigurationAsync(site, "a@b.c", "secret", "1", ct)).Value!.EstimationFieldId);

        await Assert.ThrowsAsync<JiraConfigException>(() => client.GetBoardAsync(site, "a@b.c", "secret", "1/../2", ct));
        await Assert.ThrowsAsync<JiraConfigException>(() => client.GetFilterJqlAsync(site, "a@b.c", "secret", "-1", ct));
    }

    [Fact]
    public async Task BadJqlReportsFixedWordingWithoutTheJiraMessage()
    {
        var handler = new QueueHandler();
        handler.Enqueue(HttpStatusCode.BadRequest, """{"errorMessages":["Unbounded JQL queries are not allowed."]}""");
        using var http = new HttpClient(handler);
        var client = new JiraCloudClient(http);

        var result = await client.SearchAsync("https://acme.atlassian.net", "ada@example.com", "secret",
            "order by key desc", null, null, TestContext.Current.CancellationToken);
        Assert.Equal(JiraCallOutcome.BadJql, result.Outcome);
        Assert.Equal("Jira rejected the JQL.", result.Detail);
    }

    private sealed class QueueHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new();
        public string? LastPath { get; private set; }
        public string? LastAuthorization { get; private set; }
        public List<string> Paths { get; } = [];
        public List<string> Hosts { get; } = [];
        public List<string> Authorizations { get; } = [];

        public void Enqueue(HttpStatusCode status, string body, string? retryAfter = null)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (retryAfter is not null)
                response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            _responses.Enqueue(response);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastPath = request.RequestUri!.PathAndQuery;
            LastAuthorization = request.Headers.Authorization?.ToString();
            Paths.Add(LastPath);
            Hosts.Add(request.RequestUri.Host);
            Authorizations.Add(LastAuthorization ?? string.Empty);
            return Task.FromResult(_responses.Dequeue());
        }
    }
}
