using Moq;
using VibeRails.DTOs;
using VibeRails.Services.Board;
using VibeRails.Services.Mcp.Tools;
using Xunit;

namespace Tests.Services.Mcp;

/// <summary>
/// VIBE-352: one session working in several repositories attaches to each project's card and links
/// each repository's commits to that project's cards, without moving its own defaults.
/// </summary>
public sealed partial class BoardToolTests
{
    private const string ForeignSha = "fee1234fee1234fee1234fee1234fee1234fee12";

    [Fact]
    public async Task SessionInTwoRepositories_LinksEachCommitToItsOwnProjectsCards()
    {
        await _tool.CreateBoardCard("Home", cancellationToken: Ct);
        var home = (await _store.FindCardAsync(_project, "PROJ-1", Ct))!;
        const string session = "44444444-4444-4444-8444-444444444444";
        _resolver.CurrentSessionId = session;
        await _store.LinkSessionAsync(_project, home.Id, session, null, "base:claude", "claude", "Claude", BoardSessionRecord.LaunchOrigin, Ct);
        var elsewhere = BoardPaths.NormalizeProjectPath(Path.Combine(_root, "elsewhere"));
        var first = await _service.CreateCardAsync(elsewhere, new CreateBoardCardRequest(Title: "Foreign work"), Ct);
        var second = await _service.CreateCardAsync(elsewhere, new CreateBoardCardRequest(Title: "Foreign sibling"), Ct);
        var unattached = await _service.CreateCardAsync(elsewhere, new CreateBoardCardRequest(Title: "Not this session's"), Ct);

        // This terminal's checkout (_project) does not have the commit; the card's project does.
        var commits = new Mock<IBoardCommitService>(MockBehavior.Strict);
        commits.Setup(c => c.DescribeAsync(_project, "fee1234", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BoardCommitNotFoundException("Commit fee1234 was not found in this project's repository."));
        commits.Setup(c => c.DescribeAsync(elsewhere, "fee1234", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardCommitInfo(ForeignSha, "Rob", "Fix the other repository", DateTime.UtcNow));
        commits.Setup(c => c.GetDiffAsync(elsewhere, ForeignSha, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardCommitDiff([new("tool.cs", "csharp", "old", "new")], 1));
        commits.Setup(c => c.DescribeAsync(It.IsAny<string>(), "bad1234", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BoardCommitNotFoundException("Commit bad1234 was not found in this project's repository."));
        var service = new BoardService(_store, commits.Object, new NullBoardLiveSessionProbe());
        var reviews = new BoardReviewService(_store, service, _launches);
        var tool = new BoardTool(service, _resolver, _store,
            new BoardWorkflowService(new VibeRails.Services.Launches.BoardLaunchWorkflow(_store, _launches, _launchService, reviews)), reviews, launches: _launches);

        Assert.StartsWith($"Attached session {session} to {first.Key}", await tool.AttachBoardSession(first.Key, Ct));
        Assert.StartsWith($"Attached session {session} to {second.Key}", await tool.AttachBoardSession(second.Id, Ct));
        Assert.Equal(home.Id, (await _store.FindSessionLinkAsync(session, Ct))!.CardId);
        Assert.Equal(first.Id, (await _store.FindSessionLinkInProjectAsync(session, elsewhere, Ct))!.CardId);
        Assert.StartsWith(home.Key + ": Home", await tool.GetBoardCard(cancellationToken: Ct));

        var linked = await tool.LinkBoardCommit("fee1234", first.Key, Ct);
        Assert.Equal($"Linked fee1234 \"Fix the other repository\" to {first.Key}. Also linked to every card attached to this session in that card's project ({elsewhere}).", linked);
        foreach (var card in new[] { first, second })
        {
            var detail = (await service.GetCardAsync(elsewhere, card.Id, Ct))!;
            Assert.Equal(ForeignSha, Assert.Single(detail.Commits).Sha);
            Assert.Equal("new", Assert.Single((await service.GetCommitDiffAsync(elsewhere, card.Id, "fee1234", Ct))!.Files).ModifiedContent);
        }
        // Only that project's attachments share it: not the session's home card, nor a card it is not on.
        Assert.Empty((await service.GetCardAsync(_project, home.Id, Ct))!.Commits);
        Assert.Empty((await service.GetCardAsync(elsewhere, unattached.Id, Ct))!.Commits);

        // Found in neither place: both are named.
        var missing = await tool.LinkBoardCommit("bad1234", first.Key, Ct);
        Assert.Equal($"FAIL: Commit bad1234 was not found in this terminal's checkout ({_project}) or in the card's project repository ({elsewhere}).", missing);
        commits.Verify(c => c.DescribeAsync(elsewhere, "bad1234", It.IsAny<CancellationToken>()), Times.Once);
        // On this project's card, the failure says how to reach another project's card.
        var home404 = await tool.LinkBoardCommit("bad1234", home.Key, Ct);
        Assert.StartsWith("FAIL: Commit bad1234 was not found in this project's repository. For a commit in another local project's repository, pass that project's card", home404);
        commits.Verify(c => c.DescribeAsync(elsewhere, "bad1234", It.IsAny<CancellationToken>()), Times.Once);

        // A review captures this terminal's checkout, which is not that card's repository.
        var review = await tool.BeginBoardReview("working-tree", "Review the other repository", card: first.Key, cancellationToken: Ct);
        Assert.StartsWith($"FAIL: {first.Key} belongs to another local project ({elsewhere})", review);
        Assert.Empty(await _store.GetReviewsAsync(elsewhere, first.Id, 0, Ct));
    }
}
