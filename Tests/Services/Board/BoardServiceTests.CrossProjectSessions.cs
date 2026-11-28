using Moq;
using VibeRails.DTOs;
using VibeRails.Services.Board;
using Xunit;

namespace Tests.Services.Board;

/// <summary>VIBE-352: a session attached to cards of several local projects.</summary>
public sealed partial class BoardServiceTests
{
    [Fact]
    public async Task AttachSession_AcrossProjects_KeepsTheDefaultAndTheSessionsPurpose()
    {
        var elsewhere = BoardPaths.NormalizeProjectPath(Path.Combine(_root, "elsewhere"));
        var home = await _service.CreateCardAsync(_project, new CreateBoardCardRequest(Title: "Discussed here"), Ct);
        var foreign = await _service.CreateCardAsync(elsewhere, new CreateBoardCardRequest(Title: "Over there"), Ct);
        const string chat = "77777777-7777-4777-8777-777777777777";
        await _store.LinkSessionAsync(_project, home.Id, chat, "tab-1", "base:claude", "claude", "Claude", "chat", Ct);

        // A discussion stays a discussion on the other project's card, and keeps its home default.
        var attached = (await _service.AttachSessionAsync(elsewhere, foreign.Id, chat, null, Ct))!;
        Assert.Equal("chat", attached.Origin);
        Assert.Equal("tab-1", attached.TabId);
        Assert.Equal(home.Id, (await _store.FindSessionLinkAsync(chat, Ct))!.CardId);
        Assert.Equal(foreign.Id, (await _store.FindSessionLinkInProjectAsync(chat, elsewhere, Ct))!.CardId);
        Assert.Equal(home.Id, (await _store.FindSessionLinkInProjectAsync(chat, _project, Ct))!.CardId);
        Assert.Null(await _store.FindSessionLinkInProjectAsync(chat, Path.Combine(_root, "third"), Ct));
        // Repeating is safe; work can still be declared there explicitly.
        Assert.Equal(BoardSessionRecord.ChatWorkOrigin, (await _service.AttachSessionAsync(elsewhere, foreign.Id, chat, null, Ct, work: true))!.Origin);
        Assert.Equal("chat", Assert.Single((await _store.GetCardDetailAsync(_project, home.Id, Ct))!.Sessions).Origin);

        // A session with no card at all gets an ordinary MCP attachment, as before.
        const string fresh = "88888888-8888-4888-8888-888888888888";
        Assert.Equal(BoardSessionRecord.McpOrigin, (await _service.AttachSessionAsync(elsewhere, foreign.Id, fresh, null, Ct))!.Origin);
        Assert.Equal(foreign.Id, (await _store.FindSessionLinkAsync(fresh, Ct))!.CardId);
    }

    [Fact]
    public async Task LinkCommit_LooksInTheCardsProjectRepository_OnlyWhenTheCheckoutLacksTheCommit()
    {
        var checkout = Path.Combine(_root, "terminal-checkout");
        var card = await _service.CreateCardAsync(_project, new CreateBoardCardRequest(Title: "A"), Ct);
        const string sha = "abc1234abc1234abc1234abc1234abc1234abc12";
        _commits.Setup(c => c.DescribeAsync(checkout, "abc1234", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BoardCommitNotFoundException("Commit abc1234 was not found in this project's repository."));
        _commits.Setup(c => c.DescribeAsync(_project, "abc1234", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardCommitInfo(sha, "Rob", "Made in the project checkout", DateTime.UtcNow));
        _commits.Setup(c => c.GetDiffAsync(_project, sha, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BoardCommitDiff([], 0));

        Assert.Equal("Made in the project checkout",
            (await _service.LinkCommitAsync(_project, card.Id, "abc1234", Ct, gitWorkingDirectory: checkout))!.Message);

        // A git timeout or an invalid sha is reported as it is, never retried in the other repository.
        _commits.Setup(c => c.DescribeAsync(checkout, "def5678", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BoardValidationException("Git did not respond within 30s while reading def5678."));
        var timeout = await Assert.ThrowsAsync<BoardValidationException>(() =>
            _service.LinkCommitAsync(_project, card.Id, "def5678", Ct, gitWorkingDirectory: checkout));
        Assert.StartsWith("Git did not respond", timeout.Message);
        _commits.Verify(c => c.DescribeAsync(_project, "def5678", It.IsAny<CancellationToken>()), Times.Never);

        // The card's own checkout (however its path is spelled) has nowhere else to look, and keeps
        // the single-repository message.
        _commits.Setup(c => c.DescribeAsync(It.IsAny<string>(), "0ff1234", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BoardCommitNotFoundException("Commit 0ff1234 was not found in this project's repository."));
        var missing = await Assert.ThrowsAsync<BoardCommitNotFoundException>(() =>
            _service.LinkCommitAsync(_project, card.Id, "0ff1234", Ct, gitWorkingDirectory: _project + Path.DirectorySeparatorChar));
        Assert.Equal("Commit 0ff1234 was not found in this project's repository.", missing.Message);
        _commits.Verify(c => c.DescribeAsync(It.IsAny<string>(), "0ff1234", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Single((await _service.GetCardAsync(_project, card.Id, Ct))!.Commits);
    }
}
