using Microsoft.Data.Sqlite;
using Moq;
using VibeRails.Services.Board;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Services.Jira;
using Xunit;

namespace Tests.Services.Jira;

public sealed class JiraDeliveryServiceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "jira-delivery-" + Guid.NewGuid().ToString("N"));
    private readonly BoardStore store;
    private readonly BoardService boards;
    private readonly Mock<IJiraSecretStore> secrets = new();
    private readonly Mock<IJiraCommentClient> client = new();
    private readonly Mock<IJiraSessionSharing> sharing = new();
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Project => Path.Combine(root, "project");
    private const string ShareUrl = "https://viberails.ai/shared/session?key=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    public JiraDeliveryServiceTests()
    {
        Directory.CreateDirectory(root);
        var cs = $"Data Source={Path.Combine(root, "board.db")};Pooling=False";
        store = new(cs, cs);
        boards = new(store, Mock.Of<IBoardCommitService>(), new NullBoardLiveSessionProbe());
        secrets.Setup(s => s.ReadToken("jira")).Returns("test-only-token");
        client.Setup(c => c.AddCommentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JiraCommentResult(true, false, "Posted", "123"));
        sharing.Setup(s => s.CreateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionShareResponse(true, "pending_upload", "Available after upload", ShareUrl));
    }

    private JiraDeliveryService Service() => new(store, secrets.Object, client.Object, sharing.Object, new(Path.Combine(root, "jira.lock")));

    private async Task<BoardCardRecord> CardAsync()
    {
        await store.EnsureDefaultColumnsAsync(Project, Ct);
        var card = await store.CreateCardAsync(Project, new(null, "Test", "", null, "medium", null, [], false), Ct);
        await store.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Before linking", Ct);
        await store.SaveJiraConnectionAsync(new("jira", Project, card.BoardId, "https://jira.example", "test@example.com",
            true, "saved", null, "project = TEST", true, null, null, null, null, null), Ct);
        await store.AddJiraLinkAsync(new(card.Id, "jira", "100", "TEST-1", null, DateTime.UtcNow, DateTime.UtcNow), Ct);
        return card;
    }

    [Fact]
    public async Task CommentsQueueAtomically_InternalNotesAndHistoricalDiscussionStayOffJira()
    {
        var card = await CardAsync();
        var comment = await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Ready for review", Ct);
        var note = await boards.AddNoteAsync(Project, card.Id, BoardAuthor.Agent("Codex", "codex", null), "Internal scratchpad", Ct, false);
        Assert.False(note!.SyncToJira);
        Assert.True(comment!.SyncToJira);
        Assert.Equal(comment.Id, Assert.Single(await store.GetPendingJiraDeliveriesAsync(Ct)).SourceId);
        await Service().DrainAsync(Ct);
        await Service().DrainAsync(Ct);
        Assert.Single(client.Invocations);
        Assert.Empty(sharing.Invocations);
        Assert.Equal("sent", Assert.Single(await store.GetJiraDeliveriesAsync(Project, card.Id, Ct)).Status);
        Assert.Empty(await store.GetJiraDeliveriesAsync(Project + "-foreign", card.Id, Ct));
        Assert.Equal("https://jira.example/browse/TEST-1", (await boards.GetCardAsync(Project, card.Id, Ct))!.JiraIssueUrl);
    }

    /// <summary>
    /// The queue stores "{author}: {text}". An agent keeps its name, but a person's own comment
    /// used to reach the issue as "You: …" under their own Jira account.
    /// </summary>
    [Fact]
    public async Task APersonsCommentIsPostedAsWritten_AnAgentsKeepsItsName()
    {
        var card = await CardAsync();
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Fixed in build 42", Ct);
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.Agent("Codex", "codex", null), "Tests pass", Ct);
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "You: quoting myself", Ct);

        await Service().DrainAsync(Ct);

        // Comments made in the same millisecond may drain in either order.
        var bodies = client.Invocations.Select(call => (string)call.Arguments[4]).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["Codex: Tests pass", "Fixed in build 42", "You: quoting myself"], bodies);
    }

    /// <summary>
    /// A 429 certainly posted nothing. The update waits for a later drain instead of failing for
    /// good, and the drain stops sending so a burst does not burn the rest of the queue.
    /// </summary>
    [Fact]
    public async Task ARateLimitedUpdateWaitsForALaterDrain_AndStopsThisOne()
    {
        var card = await CardAsync();
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "First", Ct);
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Second", Ct);
        client.Setup(c => c.AddCommentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JiraCommentResult(false, false, "Jira rate limited the comment. Wait before trying again.", RateLimited: true));

        await Service().DrainAsync(Ct);

        Assert.Single(client.Invocations);
        var waiting = await store.GetJiraDeliveriesAsync(Project, card.Id, Ct);
        Assert.All(waiting, delivery => Assert.Equal("pending", delivery.Status));
        Assert.Contains(waiting, delivery => delivery.Message == "Jira rate limited this update. It is sent again shortly.");

        client.Setup(c => c.AddCommentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JiraCommentResult(true, false, "Posted", "124"));
        await Service().DrainAsync(Ct);
        Assert.All(await store.GetJiraDeliveriesAsync(Project, card.Id, Ct), delivery => Assert.Equal("sent", delivery.Status));
    }

    /// <summary>
    /// Moving a card past its lane's Automations records why no run followed. That is local lane
    /// bookkeeping, like skip_lane_step's note, and must not be posted to the issue.
    /// </summary>
    [Fact]
    public async Task ALaneEntrySkipNoteStaysOffJira()
    {
        var card = await CardAsync();
        var review = (await store.GetColumnsAsync(Project, Ct, card.BoardId)).First(lane => lane.Id != card.ColumnId);
        await store.SaveLaunchLaneAsync(Project, review.Id, new([new("preset_saved", "preset")], 0), Ct);
        Assert.Empty(await store.GetPendingJiraDeliveriesAsync(Ct));

        var moved = await boards.MoveCardAsync(Project, card.Id, new BoardCardMoveRequest(review.Id, SkipLaneAutomations: true,
            Author: BoardAuthor.Agent("Codex", "codex", null), SkipReason: "The review lane's preset does not apply to this card."), Ct);

        Assert.NotNull(moved);
        var skip = Assert.Single((await boards.GetCardAsync(Project, card.Id, Ct))!.Comments, c => c.Body.Contains("lane Automations skipped"));
        Assert.False(skip.SyncToJira);
        Assert.Empty(await store.GetPendingJiraDeliveriesAsync(Ct));
        Assert.Empty(await store.GetPendingAdoDeliveriesAsync(Ct));
    }

    [Fact]
    public async Task SessionAttachmentCreatesOneShareAndPostsItToTheOriginalIssueAfterAMove()
    {
        var card = await CardAsync();
        var session = Guid.NewGuid().ToString();
        await boards.LinkSessionAsync(Project, card.Id, session, null, "base:codex", "codex", "Working session", "launch", Ct);
        await boards.AttachSessionAsync(Project, card.Id, session, null, Ct);
        var other = await store.CreateBoardAsync(Project, "Other", Ct);
        await store.MoveCardAsync(Project, card.Id, (await store.GetColumnsAsync(Project, Ct, other.Id))[0].Id, null, Ct);
        await Service().DrainAsync(Ct);
        await Service().DrainAsync(Ct);
        Assert.Single(sharing.Invocations);
        client.Verify(c => c.AddCommentAsync("https://jira.example", "test@example.com", "test-only-token", "100",
            "VibeRails session linked: Working session", It.Is<IReadOnlyList<string>>(l => l.Count == 1 && l[0] == ShareUrl), Ct), Times.Once);
        var delivery = Assert.Single(await store.GetJiraDeliveriesAsync(Project, card.Id, Ct));
        Assert.Equal("sent", delivery.Status);
        Assert.Equal(ShareUrl, delivery.Url);
    }

    [Theory]
    [InlineData("delete-comment")]
    [InlineData("unlink")]
    public async Task RemovedActivityOrConnectionIsNeverPosted(string action)
    {
        var card = await CardAsync();
        var comment = await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Do not send", Ct);
        if (action == "unlink") await store.DeleteJiraConnectionAsync(Project, card.BoardId, "jira", Ct);
        else await boards.DeleteCommentAsync(Project, card.Id, comment!.Id, BoardAuthor.User(), Ct);
        await Service().DrainAsync(Ct);
        Assert.Empty(client.Invocations);
        Assert.Equal("cancelled", Assert.Single(await store.GetJiraDeliveriesAsync(Project, card.Id, Ct)).Status);
    }

    [Theory]
    [InlineData(true, "uncertain")]
    [InlineData(false, "failed")]
    public async Task UnconfirmedAndRejectedWritesAreVisibleAndNeverBlindlyRetried(bool mayHavePosted, string status)
    {
        var card = await CardAsync();
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Update", Ct);
        client.Setup(c => c.AddCommentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JiraCommentResult(false, mayHavePosted, "Check Jira"));
        await Service().DrainAsync(Ct);
        await Service().DrainAsync(Ct);
        Assert.Single(client.Invocations);
        Assert.Equal(status, Assert.Single((await boards.GetCardAsync(Project, card.Id, Ct))!.JiraDeliveries).Status);
    }

    [Fact]
    public async Task CrashAfterClaimDoesNotRecreateShareOrRepost()
    {
        var card = await CardAsync();
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Update", Ct);
        var pending = Assert.Single(await store.GetPendingJiraDeliveriesAsync(Ct));
        Assert.True(await store.SetJiraDeliveryAsync(pending.Id, "pending", "sending", null, null, Ct));
        Assert.False(await store.SetJiraDeliveryAsync(pending.Id, "pending", "sending", null, null, Ct));
        await Service().DrainAsync(Ct);
        Assert.Empty(client.Invocations);
        Assert.Equal("uncertain", Assert.Single(await store.GetJiraDeliveriesAsync(Project, card.Id, Ct)).Status);
    }

    [Fact]
    public async Task ShareFailureNeverPostsAnEmptyOrInventedLink()
    {
        var card = await CardAsync();
        await boards.LinkSessionAsync(Project, card.Id, Guid.NewGuid().ToString(), null, "base:codex", "codex", "Session", "launch", Ct);
        sharing.Setup(s => s.CreateAsync(It.IsAny<Guid>(), It.IsAny<string>(), Ct))
            .ReturnsAsync(new SessionShareResponse(false, "no_api_key", "Sign in before sharing."));
        await Service().DrainAsync(Ct);
        Assert.Empty(client.Invocations);
        Assert.Equal("Sign in before sharing.", Assert.Single(await store.GetJiraDeliveriesAsync(Project, card.Id, Ct)).Message);
    }

    /// <summary>
    /// A local "busy" share response sent nothing, so the event waits for the next drain; any
    /// other share failure stays failed (VIBE-125 review P2).
    /// </summary>
    [Fact]
    public async Task ALocalBusyShareIsRetriedOnTheNextDrain()
    {
        var card = await CardAsync();
        await boards.LinkSessionAsync(Project, card.Id, Guid.NewGuid().ToString(), null, "base:codex", "codex", "Session", "launch", Ct);
        sharing.SetupSequence(s => s.CreateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionShareResponse(false, "busy", "Another sharing link is being created. Try again shortly."))
            .ReturnsAsync(new SessionShareResponse(true, "pending_upload", "Available after upload", ShareUrl));

        await Service().DrainAsync(Ct);
        Assert.Empty(client.Invocations);
        var waiting = Assert.Single(await store.GetJiraDeliveriesAsync(Project, card.Id, Ct));
        Assert.Equal("pending", waiting.Status);
        Assert.Contains("Another sharing link", waiting.Message);

        await Service().DrainAsync(Ct);
        Assert.Equal(2, sharing.Invocations.Count);
        Assert.Single(client.Invocations);
        var sent = Assert.Single(await store.GetJiraDeliveriesAsync(Project, card.Id, Ct));
        Assert.Equal("sent", sent.Status);
        Assert.Equal(ShareUrl, sent.Url);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, true);
    }
}
