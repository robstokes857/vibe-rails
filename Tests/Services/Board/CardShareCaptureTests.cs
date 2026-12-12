using Moq;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Services.Board;
using VibeRails.Services.Board.Sharing;
using Xunit;

namespace Tests.Services.Board;

public sealed class CardShareCaptureTests
{
    private static readonly DateTime Now = new(2026, 10, 9, 12, 0, 0, DateTimeKind.Utc);
    private readonly Mock<IBoardStore> _boards = new();
    private readonly Mock<ISessionStore> _sessions = new();
    private readonly Mock<IChatSummaryStore> _summaries = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static BoardCardRecord Card() => new("card_test", "project", 1, "lane", 0, "Complete card", "Description",
        null, "medium", 3, ["feature"], false, 1, Now, Now, BoardId: "board", StoredKey: "VB-CARDS-123");

    [Fact]
    public async Task SharesOnlyRelatedCardsFromTheProjectScopedPublicationProjection()
    {
        var local = new BoardLinkedCardRecord("local", 2, "Public local", "board", "Board", "lane", "Lane", ProjectPath: "project");
        var foreign = local with { Id = "foreign", Title = "PRIVATE_OTHER_PROJECT", ProjectPath = "other" };
        var detail = new BoardCardDetailRecord(Card(), [], [], [], [], []) { LinkedCards = [local, foreign] };
        var capture = SetUp(detail);
        _boards.Setup(b => b.GetSyncActivityAsync("project", "board", "card_test", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardSyncActivityRecord([], [], [], [local]));
        var document = await capture.CaptureAsync("project", "card_test", Ct);
        Assert.DoesNotContain("PRIVATE_OTHER_PROJECT", System.Text.Encoding.UTF8.GetString(document.Json));
        Assert.Contains("Public local", System.Text.Encoding.UTF8.GetString(document.Json));
    }

    private CardShareCapture SetUp(BoardCardDetailRecord detail, IReadOnlyList<BoardAttachmentMetadata>? attachments = null)
    {
        _boards.Setup(b => b.FindCardAsync("project", "card_test", It.IsAny<CancellationToken>())).ReturnsAsync(detail.Card);
        _boards.Setup(b => b.GetSyncActivityAsync("project", "board", "card_test", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardSyncActivityRecord(detail.Sessions.Take(201).ToList(), detail.Commits.Take(201).ToList(), attachments ?? [], []));
        _boards.Setup(b => b.GetCardDetailAsync("project", "card_test", It.IsAny<CancellationToken>())).ReturnsAsync(detail);
        _boards.Setup(b => b.GetResearchHistoryAsync("project", "card_test", 1, It.IsAny<CancellationToken>())).ReturnsAsync(detail.Research);
        _boards.Setup(b => b.GetCardHistoryAsync("project", "card_test", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _boards.Setup(b => b.GetReviewsAsync("project", "card_test", It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _boards.Setup(b => b.GetChecksAsync("project", "card_test", It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _summaries.Setup(s => s.GetChatSummariesBySessionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        return new(_boards.Object, _sessions.Object, _summaries.Object);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Revised findings")]
    public async Task RefusesStaleResearchEvenWhenTheCardTimestampIsUnchanged(string? replacement)
    {
        var first = new BoardResearchVersion("log_1", BoardAuthor.User(), Now, "Superseded findings");
        var detail = new BoardCardDetailRecord(Card(), [], [], [], [], []) { Research = new([first], 1) };
        var capture = SetUp(detail);
        var latest = first with { Id = "log_2", Text = replacement, CreatedUtc = Now.AddMinutes(1) };
        _boards.Setup(b => b.GetResearchHistoryAsync("project", "card_test", 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardResearchHistory([latest], 2));

        var error = await Assert.ThrowsAsync<BoardValidationException>(() => capture.CaptureAsync("project", "card_test", Ct));

        Assert.Contains("changed", error.Message);
    }

    // VIBE-410: a published card carries the research as it stands, once, in the order it was written.
    [Fact]
    public async Task PublishesTheCurrentResearchInPlaceOfTheFirstAutomaticFindings()
    {
        var automatic = new BoardCommentRecord("research", "card_test", BoardAuthor.System(BoardResearchText.AutomaticLabel), "## Research\n\nStart in sync.cs.", Now);
        var comment = new BoardCommentRecord("comment", "card_test", BoardAuthor.User(), "Looks right.", Now.AddMinutes(5));
        var corrected = new BoardResearchVersion("log_2", BoardAuthor.Agent("Claude", "claude", "session-1"), Now.AddMinutes(10), "Start in board-sync.cs.", "The file was renamed");
        var detail = new BoardCardDetailRecord(Card(), [automatic, comment], [], [], [], []) { Research = new([corrected], 2) };

        var discussion = (await SetUp(detail).CaptureAsync("project", "card_test", Ct)).Snapshot.Discussion;

        Assert.Equal(new[] { ("You", "Looks right."), ("Claude", "## Research\n\nStart in board-sync.cs.") }, discussion.Select(entry => (entry.Author, entry.Body)));
        Assert.Equal(Now.AddMinutes(10), discussion[1].CreatedUtc);

        // Removed research is not published, and neither is its first version.
        var removed = detail with { Research = new([corrected with { Text = null }], 3) };
        Assert.Equal(new[] { "Looks right." }, (await SetUp(removed).CaptureAsync("project", "card_test", Ct)).Snapshot.Discussion.Select(entry => entry.Body));
    }

    // A public page says that the research changed, never what an earlier or removed version said.
    [Fact]
    public async Task HistoryNamesEachResearchChangeWithoutPublishingItsText()
    {
        var claude = BoardAuthor.Agent("Claude", "claude", "session-1");
        BoardCommentRecord Change(string id, string body, string? text, string summary, int minute) =>
            new(id, "card_test", claude, body, Now.AddMinutes(minute), BoardCommentKinds.Change, BoardResearchText.ToChanges(text, summary));
        var history = new[]
        {
            Change("log_1", "Research saved: First findings", "EARLIER_VERSION names an internal host.", "First findings", 1),
            Change("log_2", "Research updated: Dropped the host", "Start in board-sync.cs.", "Dropped the host", 2),
            Change("log_3", "Research removed: No longer applies", null, "No longer applies", 3),
            new BoardCommentRecord("log_4", "card_test", BoardAuthor.User(), "Changed the title", Now.AddMinutes(4), BoardCommentKinds.Change,
                """{"title":{"from":"Old title","to":"New title"}}""")
        };
        var detail = new BoardCardDetailRecord(Card(), [], [], [], [], [])
            { Research = new([new("log_3", claude, Now.AddMinutes(3), null, "No longer applies")], 3) };
        var capture = SetUp(detail);
        _boards.Setup(b => b.GetCardHistoryAsync("project", "card_test", It.IsAny<CancellationToken>())).ReturnsAsync(history);

        var document = await capture.CaptureAsync("project", "card_test", Ct);

        Assert.Equal(new[] { "Changed: research\n\nResearch updated: First findings", "Changed: research\n\nResearch updated: Dropped the host",
                "Changed: research\n\nResearch removed: No longer applies" },
            document.Snapshot.History.Take(3).Select(entry => entry.Body));
        // Other fields keep their published values: only research text is held back.
        Assert.Contains("New title", document.Snapshot.History[3].Body);
        var json = System.Text.Encoding.UTF8.GetString(document.Json);
        Assert.DoesNotContain("EARLIER_VERSION", json);
        Assert.DoesNotContain("board-sync.cs", json);
    }

    [Fact]
    public async Task CapturesGitHubReferencesWithoutLocalIdentifiers()
    {
        var link = BoardCodeLinks.Parse("https://github.com/org/repo/pull/42") with { Id = "private-id", CreatedUtc = Now };
        var detail = new BoardCardDetailRecord(Card(), [], [], [], [], []) { CodeLinks = [link] };
        var capture = await SetUp(detail).CaptureAsync("project", "card_test", Ct);
        Assert.NotNull(capture.Snapshot.CodeLinks);
        var shared = Assert.Single(capture.Snapshot.CodeLinks);
        Assert.Equal(link.Url, shared.Url);
        Assert.Equal("pull_request", shared.Kind);
        Assert.DoesNotContain("private-id", System.Text.Encoding.UTF8.GetString(capture.Json));
    }

    [Fact]
    public async Task CapturesAllLinkedSessionsLargeDocumentsAndSavedCommitContentWithoutHostedSyncTruncation()
    {
        var sessions = Enumerable.Range(0, 205).Select(i => new BoardSessionRecord(Guid.NewGuid().ToString("D"), "card_test", null,
            "base:codex", "codex", "Session " + i, "launch", Now)).ToList();
        var document = new byte[2 * 1024 * 1024]; Array.Fill(document, (byte)'x');
        var attachment = new BoardAttachmentRecord("att_test", "card_test", "design.md", "text/markdown", document.Length, "", Now);
        var detail = new BoardCardDetailRecord(Card(), [new("comment", "card_test", BoardAuthor.User(), "Notes", Now)], sessions,
            [attachment], [new("card_test", "abcdef0123456", "Author", "Message", Now, Now)], []);
        var capture = SetUp(detail, [new("att_test", "card_test", attachment.Name, attachment.MimeType, attachment.Bytes, Now)]);
        _boards.Setup(b => b.GetAttachmentContentAsync("project", "card_test", "att_test", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardAttachmentContent(attachment, document));
        var code = new string('x', 300000);
        _boards.Setup(b => b.GetCommitSnapshotAsync("project", "card_test", "abcdef0123456", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxDiffResponse([new("app.cs", "csharp", "before", code)], 1));
        _summaries.Setup(s => s.GetChatSummariesBySessionAsync(sessions[0].SessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ChatSummary { SummaryText = new string('s', 20000), Date = Now }]);
        var snapshot = (await capture.CaptureAsync("project", "card_test", Ct)).Snapshot;
        Assert.Equal(205, snapshot.Sessions.Count);
        Assert.Equal(20000, snapshot.Sessions[0].Summary!.Length);
        Assert.Equal(document, Convert.FromBase64String(Assert.Single(snapshot.Attachments).ContentBase64));
        Assert.Equal(code, Assert.Single(Assert.Single(snapshot.Commits).Files).After);
        Assert.Equal("Notes", Assert.Single(snapshot.Discussion).Body);
    }
    [Fact]
    public async Task HistoryPreservesFullFieldValuesWithoutLocalLaunchConfiguration()
    {
        var detail = new BoardCardDetailRecord(Card() with { Assignee = "env:123:codex" }, [], [], [], [], []);
        var capture = SetUp(detail);
        var description = new string('d', 100000);
        var changes = System.Text.Json.JsonSerializer.Serialize(new
        {
            description = new { to = description },
            title = new { from = "Old title", to = "New title" },
            assignee = new { from = "env:456:claude", to = "env:123:codex" },
            launchPath = new { to = "PRIVATE_LOCAL_CONFIGURATION" }
        });
        _boards.Setup(b => b.GetCardHistoryAsync("project", "card_test", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new("change", "card_test", BoardAuthor.User(), "Assignee: env:456:claude → env:123:codex", Now,
                BoardCommentKinds.Change, changes)]);
        var snapshot = (await capture.CaptureAsync("project", "card_test", Ct)).Snapshot;
        Assert.Equal("base:codex", snapshot.Assignee);
        var history = Assert.Single(snapshot.History).Body;
        Assert.Contains(description, history);
        Assert.Contains("from: Old title\nto: New title", history);
        Assert.Contains("from: base:claude\nto: base:codex", history);
        Assert.DoesNotContain("env:", history);
        Assert.DoesNotContain("PRIVATE_LOCAL_CONFIGURATION", history);
    }
    [Fact]
    public async Task RejectsOversizedAttachmentBeforeLoadingCardBodies()
    {
        var detail = new BoardCardDetailRecord(Card(), [], [], [], [], []);
        var capture = SetUp(detail, [new("att_large", "card_test", "large.bin", "application/octet-stream", 100_000_000, Now)]);
        await Assert.ThrowsAsync<BoardValidationException>(() => capture.CaptureAsync("project", "card_test", Ct));
        _boards.Verify(b => b.GetCardDetailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _boards.Verify(b => b.GetAttachmentContentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
    [Fact]
    public async Task PagesAllSavedReviewReports()
    {
        var detail = new BoardCardDetailRecord(Card(), [], [], [], [], []);
        var capture = SetUp(detail);
        var reviews = Enumerable.Range(0, 51).Select(i => new BoardReviewRecord("review_" + i, "card_test", "codex", "Reviewer", Now,
            Result: "No findings reported", Findings: "Findings " + i, Validation: "Validated")).ToList();
        _boards.Setup(b => b.GetReviewsAsync("project", "card_test", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string p, string c, int offset, CancellationToken token) => reviews.Skip(offset).Take(50).ToList());
        _boards.Setup(b => b.GetReviewAsync("project", "card_test", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string p, string c, string id, CancellationToken token) => reviews.Single(r => r.Id == id));
        var snapshot = (await capture.CaptureAsync("project", "card_test", Ct)).Snapshot;
        Assert.Equal(51, snapshot.Evidence.Count);
        Assert.Contains("Findings 50", snapshot.Evidence[^1].Body);
    }
    [Fact]
    public async Task DeletedCardDuringCaptureCannotBePublished()
    {
        var detail = new BoardCardDetailRecord(Card(), [], [], [], [], []);
        var capture = SetUp(detail);
        _boards.SetupSequence(b => b.FindCardAsync("project", "card_test", It.IsAny<CancellationToken>()))
            .ReturnsAsync(detail.Card).ReturnsAsync((BoardCardRecord?)null);
        await Assert.ThrowsAsync<BoardValidationException>(() => capture.CaptureAsync("project", "card_test", Ct));
    }
}
