using Microsoft.Data.Sqlite;
using Moq;
using VibeRails.Services.AzureDevOps;
using VibeRails.Services.Board;
using VibeRails.Services.Board.Tracker;
using VibeRails.Services.Integrations.VibeCodeRemote;
using Xunit;

namespace Tests.Services.AzureDevOps;

/// <summary>
/// Board activity to the linked work item (VIBE-168), mirroring the Jira drain: the trigger and
/// session queue from board-ado-delivery/1, re-validation before sending, a saved share URL before
/// the POST, and no automatic retry of an uncertain send.
/// </summary>
public sealed class AdoDeliveryServiceTests : IDisposable
{
    private const string ConnectionId = "ado_aaaaaaaaaaaa";
    private const string ShareUrl = "https://viberails.ai/shared/session?key=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private readonly string root = Path.Combine(Path.GetTempPath(), "ado-delivery-" + Guid.NewGuid().ToString("N"));
    private readonly BoardStore store;
    private readonly BoardService boards;
    private readonly Mock<IAdoSecretStore> secrets = new();
    private readonly Mock<IAdoCommentClient> client = new();
    private readonly Mock<IAdoSessionSharing> sharing = new();
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Project => Path.Combine(root, "project");

    public AdoDeliveryServiceTests()
    {
        Directory.CreateDirectory(root);
        var cs = $"Data Source={Path.Combine(root, "board.db")};Pooling=False";
        store = new(cs, cs);
        boards = new(store, Mock.Of<IBoardCommitService>(), new NullBoardLiveSessionProbe());
        secrets.Setup(s => s.ReadToken(ConnectionId)).Returns("test-only-pat");
        client.Setup(c => c.AddCommentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AdoCommentResult(true, false, "Posted", "7"));
        sharing.Setup(s => s.CreateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionShareResponse(true, "pending_upload", "Available after upload", ShareUrl));
    }

    private readonly TrackerDeliveryBackoff backoff = new();

    // One backoff for every drain, as the host's singleton is.
    private AdoDeliveryService Service() => new(store, secrets.Object, client.Object, sharing.Object, new(Path.Combine(root, "ado.lock")), backoff);

    private async Task<BoardCardRecord> SecondOrganizationCardAsync()
    {
        var board = await store.CreateBoardAsync(Project, "Fabrikam", Ct);
        var lane = (await store.GetColumnsAsync(Project, Ct, board.Id))[0];
        var card = await store.CreateCardAsync(Project, new(lane.Id, "Other", "", null, "medium", null, [], false), Ct);
        await store.SaveAdoConnectionAsync(new("ado_bbbbbbbbbbbb", Project, board.Id, "fabrikam", "Web", "Core", "Stories", null,
            "https://dev.azure.com/fabrikam/Web/_boards/board/t/Core/Stories", "Stories", null, null, null, null,
            true, BoardAdoAuthStatus.Saved, true, null, null, false, null, null, null), Ct);
        await store.AddAdoLinkAsync(new(card.Id, "ado_bbbbbbbbbbbb", 77, 1, DateTime.UtcNow, null, DateTime.UtcNow), Ct);
        secrets.Setup(s => s.ReadToken("ado_bbbbbbbbbbbb")).Returns("other-pat");
        return card;
    }

    /// <summary>
    /// A 429 holds back only its organization, for its Retry-After, across drains; the other
    /// organization's updates keep going out (review of 0f9d778).
    /// </summary>
    [Fact]
    public async Task ARateLimitedOrganizationWaitsOutItsRetryAfter_WhileAnotherKeepsSending()
    {
        var card = await CardAsync();
        var other = await SecondOrganizationCardAsync();
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Throttled", Ct);
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Throttled too", Ct);
        await boards.AddCommentAsync(Project, other.Id, BoardAuthor.User(), "Healthy", Ct);
        client.Setup(c => c.AddCommentAsync("contoso", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AdoCommentResult(false, false, "Azure DevOps rate limited the comment.", RateLimited: true, RetryAfter: TimeSpan.FromMinutes(10)));

        for (var drain = 0; drain < 3; drain++)
            await Service().DrainAsync(Ct);

        client.Verify(c => c.AddCommentAsync("contoso", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.All(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct), delivery => Assert.Equal("pending", delivery.Status));
        Assert.Equal("sent", Assert.Single(await store.GetAdoDeliveriesAsync(Project, other.Id, Ct)).Status);
        Assert.Equal([ConnectionId], backoff.Waiting(DateTime.UtcNow));
        Assert.Empty(backoff.Waiting(DateTime.UtcNow.AddMinutes(11)));
    }

    private async Task<BoardCardRecord> CardAsync()
    {
        await store.EnsureDefaultColumnsAsync(Project, Ct);
        var card = await store.CreateCardAsync(Project, new(null, "Test", "", null, "medium", null, [], false), Ct);
        await store.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Before linking", Ct);
        await store.SaveAdoConnectionAsync(new(ConnectionId, Project, card.BoardId, "contoso", "Web App", "Web Team", "Stories", null,
            "https://dev.azure.com/contoso/Web%20App/_boards/board/t/Web%20Team/Stories", "Stories", null, null, null, null,
            true, BoardAdoAuthStatus.Saved, true, null, null, false, null, null, null), Ct);
        await store.AddAdoLinkAsync(new(card.Id, ConnectionId, 42, 3, DateTime.UtcNow, null, DateTime.UtcNow), Ct);
        return card;
    }

    /// <summary>
    /// A 429 posted nothing: the update waits for a later drain (keeping its agent's name) instead
    /// of failing for good, and the drain stops sending.
    /// </summary>
    [Fact]
    public async Task ARateLimitedUpdateWaitsForALaterDrain_AndStopsThisOne()
    {
        var card = await CardAsync();
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.Agent("Codex", "codex", null), "Tests pass", Ct);
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Second", Ct);
        client.Setup(c => c.AddCommentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AdoCommentResult(false, false, "Azure DevOps rate limited the comment. Wait before trying again.", RateLimited: true));

        await Service().DrainAsync(Ct);

        Assert.Single(client.Invocations);
        Assert.All(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct), delivery => Assert.Equal("pending", delivery.Status));

        client.Setup(c => c.AddCommentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AdoCommentResult(true, false, "Posted", "8"));
        // The connection waits out its Retry-After (a minute when none is given): nothing is sent yet.
        await Service().DrainAsync(Ct);
        Assert.All(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct), delivery => Assert.Equal("pending", delivery.Status));
        // Once it has passed (a fresh backoff stands in for the wait), both go out.
        await new AdoDeliveryService(store, secrets.Object, client.Object, sharing.Object, new(Path.Combine(root, "ado.lock")), new TrackerDeliveryBackoff()).DrainAsync(Ct);
        Assert.All(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct), delivery => Assert.Equal("sent", delivery.Status));
        // One refused attempt, then both sent; comments made in the same millisecond drain in either order.
        Assert.Equal(3, client.Invocations.Count);
        client.Verify(c => c.AddCommentAsync("contoso", "Web App", "test-only-pat", 42, "Codex: Tests pass",
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task CommentsQueueAtomically_InternalNotesAndHistoricalDiscussionStayOffAzureDevOps()
    {
        var card = await CardAsync();
        var comment = await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Ready for review", Ct);
        var note = await boards.AddNoteAsync(Project, card.Id, BoardAuthor.Agent("Codex", "codex", null), "Internal scratchpad", Ct, false);
        Assert.False(note!.SyncToJira);
        Assert.True(comment!.SyncToJira);
        Assert.Equal(comment.Id, Assert.Single(await store.GetPendingAdoDeliveriesAsync(Ct)).SourceId);
        Assert.Empty(await store.GetPendingJiraDeliveriesAsync(Ct));

        await Service().DrainAsync(Ct);
        await Service().DrainAsync(Ct);

        // A person's comment goes out as written, never as "You: …" under their own account.
        client.Verify(c => c.AddCommentAsync("contoso", "Web App", "test-only-pat", 42, "Ready for review",
            It.Is<IReadOnlyList<string>>(l => l.Count == 0), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Single(client.Invocations);
        Assert.Empty(sharing.Invocations);
        Assert.Equal("sent", Assert.Single(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct)).Status);
        Assert.Empty(await store.GetAdoDeliveriesAsync(Project + "-foreign", card.Id, Ct));

        var detail = (await boards.GetCardAsync(Project, card.Id, Ct))!;
        Assert.Equal("ado", detail.RemoteProvider);
        Assert.Equal("#42", detail.RemoteIssueKey);
        Assert.Equal("https://dev.azure.com/contoso/Web%20App/_workitems/edit/42", detail.RemoteIssueUrl);
        Assert.Equal("sent", Assert.Single(detail.RemoteDeliveries).Status);
        Assert.Null(detail.JiraIssueKey);
        Assert.Empty(detail.JiraDeliveries);
    }

    [Fact]
    public async Task SessionAttachmentCreatesOneShareAndPostsItToTheOriginalWorkItemAfterAMove()
    {
        var card = await CardAsync();
        var session = Guid.NewGuid().ToString();
        await boards.LinkSessionAsync(Project, card.Id, session, null, "base:codex", "codex", "Working session", "launch", Ct);
        await boards.AttachSessionAsync(Project, card.Id, session, null, Ct);
        var other = await store.CreateBoardAsync(Project, "Other", Ct);
        await store.MoveCardAsync(Project, card.Id, (await store.GetColumnsAsync(Project, Ct, other.Id))[0].Id, null, Ct);

        await Service().DrainAsync(Ct);
        await Service().DrainAsync(Ct);

        sharing.Verify(s => s.CreateAsync(Guid.Parse(session), "#42 · VibeRails session linked: Working session", It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.AddCommentAsync("contoso", "Web App", "test-only-pat", 42,
            "VibeRails session linked: Working session", It.Is<IReadOnlyList<string>>(l => l.Count == 1 && l[0] == ShareUrl),
            It.IsAny<CancellationToken>()), Times.Once);
        var delivery = Assert.Single(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct));
        Assert.Equal("sent", delivery.Status);
        Assert.Equal(ShareUrl, delivery.Url);
    }

    [Theory]
    [InlineData("delete-comment")]
    [InlineData("unlink")]
    [InlineData("other-connection")]
    public async Task RemovedActivityOrConnectionIsNeverPosted(string action)
    {
        var card = await CardAsync();
        var comment = await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Do not send", Ct);
        if (action == "unlink") await store.DeleteAdoConnectionAsync(Project, card.BoardId, ConnectionId, Ct);
        else if (action == "other-connection")
        {
            // A new organization mints a new connection id; the queued event still names the old one.
            var current = (await store.GetAdoConnectionAsync(Project, card.BoardId, Ct))!;
            await store.SaveAdoConnectionAsync(current with { Id = "ado_bbbbbbbbbbbb", Organization = "fabrikam" }, Ct);
        }
        else await boards.DeleteCommentAsync(Project, card.Id, comment!.Id, BoardAuthor.User(), Ct);

        await Service().DrainAsync(Ct);

        Assert.Empty(client.Invocations);
        Assert.Equal("cancelled", Assert.Single(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct)).Status);
    }

    [Fact]
    public async Task AMissingTokenHoldsUpdatesUntilATokenIsSaved()
    {
        var card = await CardAsync();
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Update", Ct);
        secrets.Setup(s => s.ReadToken(ConnectionId)).Returns((string?)null);

        await Service().DrainAsync(Ct);

        // Nothing posted and nothing lost: the update waits instead of failing for good (VIBE-423).
        Assert.Empty(client.Invocations);
        Assert.Equal("pending", Assert.Single(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct)).Status);

        secrets.Setup(s => s.ReadToken(ConnectionId)).Returns("test-only-pat");
        await Service().DrainAsync(Ct);
        Assert.Single(client.Invocations);
        Assert.Equal("sent", Assert.Single(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct)).Status);
    }

    /// <summary>
    /// A refused token posted nothing. The update waits for a new token, the connection shows
    /// Expired, and later updates are not sent with the refused token one by one.
    /// </summary>
    [Fact]
    public async Task ARefusedTokenHoldsUpdates_MarksTheConnectionExpired_AndANewTokenSendsThem()
    {
        var card = await CardAsync();
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "First", Ct);
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Second", Ct);
        client.Setup(c => c.AddCommentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AdoCommentResult(false, false, "Azure DevOps refused the saved personal access token.", Refused: true));

        await Service().DrainAsync(Ct);
        await Service().DrainAsync(Ct);

        Assert.Single(client.Invocations);
        Assert.All(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct), delivery => Assert.Equal("pending", delivery.Status));
        Assert.Equal(BoardAdoAuthStatus.Expired, (await store.GetAdoConnectionAsync(Project, card.BoardId, Ct))!.AuthStatus);

        // Saving a new token marks the connection Saved again; both updates then go out.
        var connection = (await store.GetAdoConnectionAsync(Project, card.BoardId, Ct))!;
        await store.SaveAdoConnectionAsync(connection with { AuthStatus = BoardAdoAuthStatus.Saved }, Ct);
        client.Setup(c => c.AddCommentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AdoCommentResult(true, false, "Posted", "9"));
        await Service().DrainAsync(Ct);
        Assert.All(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct), delivery => Assert.Equal("sent", delivery.Status));
    }

    [Theory]
    [InlineData(true, "uncertain")]
    [InlineData(false, "failed")]
    public async Task UnconfirmedAndRejectedWritesAreVisibleAndNeverBlindlyRetried(bool mayHavePosted, string status)
    {
        var card = await CardAsync();
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Update", Ct);
        client.Setup(c => c.AddCommentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AdoCommentResult(false, mayHavePosted, "Check Azure DevOps"));

        await Service().DrainAsync(Ct);
        await Service().DrainAsync(Ct);

        Assert.Single(client.Invocations);
        Assert.Equal(status, Assert.Single((await boards.GetCardAsync(Project, card.Id, Ct))!.RemoteDeliveries).Status);
    }

    [Fact]
    public async Task AThrowingClientIsUncertainAndNeverRetried()
    {
        var card = await CardAsync();
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Update", Ct);
        client.Setup(c => c.AddCommentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("SECRET local failure"));

        await Service().DrainAsync(Ct);
        await Service().DrainAsync(Ct);

        Assert.Single(client.Invocations);
        var delivery = Assert.Single(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct));
        Assert.Equal("uncertain", delivery.Status);
        Assert.DoesNotContain("SECRET", delivery.Message);
    }

    [Fact]
    public async Task CrashAfterClaimDoesNotRecreateShareOrRepost()
    {
        var card = await CardAsync();
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Update", Ct);
        var pending = Assert.Single(await store.GetPendingAdoDeliveriesAsync(Ct));
        Assert.True(await store.SetAdoDeliveryAsync(pending.Id, "pending", "sending", null, null, Ct));
        Assert.False(await store.SetAdoDeliveryAsync(pending.Id, "pending", "sending", null, null, Ct));

        await Service().DrainAsync(Ct);

        Assert.Empty(client.Invocations);
        Assert.Equal("uncertain", Assert.Single(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct)).Status);
    }

    [Fact]
    public async Task ShareFailureNeverPostsAnEmptyOrInventedLink()
    {
        var card = await CardAsync();
        await boards.LinkSessionAsync(Project, card.Id, Guid.NewGuid().ToString(), null, "base:codex", "codex", "Session", "launch", Ct);
        sharing.Setup(s => s.CreateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionShareResponse(false, "no_api_key", "Sign in before sharing."));

        await Service().DrainAsync(Ct);

        Assert.Empty(client.Invocations);
        var delivery = Assert.Single(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct));
        Assert.Equal("failed", delivery.Status);
        Assert.Equal("Sign in before sharing.", delivery.Message);
    }

    /// <summary>A local "busy" share response sent nothing, so the event waits for the next drain.</summary>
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
        Assert.Equal("pending", Assert.Single(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct)).Status);

        await Service().DrainAsync(Ct);
        Assert.Equal(2, sharing.Invocations.Count);
        Assert.Single(client.Invocations);
        var sent = Assert.Single(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct));
        Assert.Equal("sent", sent.Status);
        Assert.Equal(ShareUrl, sent.Url);
    }

    /// <summary>The pull's own notes and an explicit add_ado_comment receipt are never echoed back.</summary>
    [Fact]
    public async Task PullNotesAndExplicitPostReceiptsAreNotQueued()
    {
        var card = await CardAsync();
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.Agent("Azure DevOps", null, null), "#42 is now \"Active\".", Ct);
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.Agent("Codex", "codex", null), "Posted Azure DevOps comment 7", Ct, syncToJira: false);
        Assert.Empty(await store.GetPendingAdoDeliveriesAsync(Ct));
    }

    [Fact]
    public async Task AHeldLockSkipsTheDrainWithoutTouchingAnything()
    {
        var card = await CardAsync();
        await boards.AddCommentAsync(Project, card.Id, BoardAuthor.User(), "Update", Ct);
        var pullLock = new AdoPullLock(Path.Combine(root, "ado.lock"));
        using (pullLock.TryAcquire())
            await Service().DrainAsync(Ct);
        Assert.Empty(client.Invocations);
        Assert.Equal("pending", Assert.Single(await store.GetAdoDeliveriesAsync(Project, card.Id, Ct)).Status);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, true);
    }
}
