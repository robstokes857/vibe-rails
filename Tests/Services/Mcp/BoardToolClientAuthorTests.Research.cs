using Microsoft.Data.Sqlite;
using VibeRails.Services.Board;
using Xunit;

namespace Tests.Services.Mcp;

public sealed partial class BoardToolClientAuthorTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CreatorCanLinkAndFinishDescribingACardOnANewBoardBeforeResearch(bool desktop, bool additional)
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var board = await _store.CreateBoardAsync(_project, "New project board", Ct);
        if (!desktop)
        {
            await StateAsync($"INSERT INTO Sessions (Id, Cli) VALUES ('{TerminalSession}', 'Codex');");
            _resolver.CurrentSessionId = TerminalSession;
        }
        if (additional) await KnowSessionAsync(TerminalSession, "Codex");
        var client = await ConnectAsync(desktop ? "ChatGPT" : "codex-mcp-client", desktop: desktop);
        Assert.StartsWith("Created ", await CallAsync(client, "create_board_card", new()
        {
            ["board"] = board.Id, ["title"] = "Review the design", ["description"] = "Draft"
        }));
        var card = Assert.Single(await _store.GetCardsAsync(_project, boardId: board.Id, cancellationToken: Ct));
        Assert.DoesNotContain("FAIL:", await CallAsync(client, "attach_board_session", new() { ["card"] = card.Key }));
        Assert.DoesNotContain("FAIL:", await CallAsync(client, "update_board_card", new()
        {
            ["card"] = card.Key, ["description"] = "Compare both designs and identify the gaps."
        }));
        await AssertAutomaticResearchAsync((await _store.GetCardDetailAsync(_project, card.Id, Ct))!.Card);
        Assert.DoesNotContain("FAIL:", await CallAsync(client, "add_board_comment", new()
        {
            ["card"] = card.Key, ["body"] = "Started the review."
        }));
        await AssertResearchSkippedAsync(card);
    }

    [Fact]
    public async Task CreatorWorkOnAnotherProjectMarksOnlyItsOwnAttachment()
    {
        await KnowSessionAsync(TerminalSession, "Codex");
        _resolver.CurrentSessionId = TerminalSession;
        var original = (await _store.FindSessionLinkAsync(TerminalSession, Ct))!.CardId;
        var other = _project + "-other";
        await _store.EnsureDefaultColumnsAsync(other, Ct);
        var board = Assert.Single(await _store.GetBoardsAsync(other, Ct));
        var client = await ConnectAsync("codex-mcp-client");
        Assert.StartsWith("Created ", await CallAsync(client, "create_board_card", new()
        {
            ["board"] = board.Id, ["title"] = "Review", ["description"] = "Review the two available designs."
        }));
        var card = Assert.Single(await _store.GetCardsAsync(other, Ct));
        Assert.Empty((await _store.GetCardDetailAsync(other, card.Id, Ct))!.Sessions);
        Assert.DoesNotContain("FAIL:", await CallAsync(client, "attach_board_session", new() { ["card"] = card.Id }));
        Assert.Equal("queued", (await _store.GetResearchStatusAsync(other, card.Id, Ct))!.State);
        Assert.DoesNotContain("FAIL:", await CallAsync(client, "add_board_comment", new()
        {
            ["card"] = card.Id, ["body"] = "Started reviewing."
        }));
        Assert.Equal("skipped", (await _store.GetResearchStatusAsync(other, card.Id, Ct))!.State);
        Assert.Equal(original, (await _store.FindSessionLinkAsync(TerminalSession, Ct))!.CardId);
    }

    [Theory]
    [InlineData("add_board_comment")]
    [InlineData("append_board_note")]
    public async Task ProgressFromAnotherTerminalStopsResearchWithoutChangingEitherDefault(string tool)
    {
        await KnowSessionAsync(TerminalSession, "Creator");
        await KnowSessionAsync(LaunchSession, "Contributor");
        var creatorDefault = (await _store.FindSessionLinkAsync(TerminalSession, Ct))!.CardId;
        var contributorDefault = (await _store.FindSessionLinkAsync(LaunchSession, Ct))!.CardId;
        _resolver.CurrentSessionId = TerminalSession;
        var client = await ConnectAsync("codex-mcp-client");
        Assert.StartsWith("Created ", await CallAsync(client, "create_board_card", new()
        {
            ["title"] = "Export draft", ["description"] = "Compare the two export designs."
        }));
        var card = await CreatedCardAsync("Export draft");
        Assert.StartsWith("Attached session ", await CallAsync(client, "attach_board_session", new() { ["card"] = card.Key }));
        await AssertAutomaticResearchAsync((await _store.GetCardDetailAsync(_project, card.Id, Ct))!.Card);

        _resolver.CurrentSessionId = LaunchSession;
        Assert.StartsWith("Comment ", await CallAsync(client, tool, new()
        {
            ["card"] = card.Key, ["body"] = "Started testing the first export."
        }));
        var detail = (await _store.GetCardDetailAsync(_project, card.Id, Ct))!;
        Assert.Equal(LaunchSession, Assert.Single(detail.Comments).Author.SessionId);
        Assert.Equal(TerminalSession, Assert.Single(detail.Sessions).SessionId);
        Assert.Equal(creatorDefault, (await _store.FindSessionLinkAsync(TerminalSession, Ct))!.CardId);
        Assert.Equal(contributorDefault, (await _store.FindSessionLinkAsync(LaunchSession, Ct))!.CardId);
        await AssertResearchSkippedAsync(card);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DesktopCreatorInAnotherProjectCanLinkBeforeResearchAndReportWorkWithoutLinking(bool attach)
    {
        var other = _project + "-other";
        await _store.EnsureDefaultColumnsAsync(other, Ct);
        var board = Assert.Single(await _store.GetBoardsAsync(other, Ct));
        var client = await ConnectAsync("ChatGPT", desktop: true);
        Assert.StartsWith("Created ", await CallAsync(client, "create_board_card", new()
        {
            ["board"] = board.Id, ["title"] = "Foreign draft", ["description"] = "Review the export configuration."
        }));
        var card = Assert.Single(await _store.GetCardsAsync(other, Ct));
        var created = (await _service.GetCardAsync(other, card.Id, Ct))!;
        Assert.False(created.HasActiveDesktopAgent);
        Assert.Equal("ChatGPT", created.DesktopAppName);
        if (attach)
        {
            Assert.StartsWith("Linked desktop activity", await CallAsync(client, "attach_board_session", new() { ["card"] = card.Key }));
            Assert.True((await _service.GetCardAsync(other, card.Id, Ct))!.HasActiveDesktopAgent);
        }
        await AssertAutomaticResearchAsync(card);
        Assert.StartsWith("Comment ", await CallAsync(client, "add_board_comment", new()
        {
            ["card"] = card.Key, ["body"] = "Started checking the export configuration."
        }));
        var detail = (await _service.GetCardAsync(other, card.Id, Ct))!;
        Assert.Equal(attach, detail.HasActiveDesktopAgent);
        Assert.Empty(detail.Sessions);
        Assert.Null(Assert.Single(detail.Comments).Author.SessionId);
        await AssertResearchSkippedAsync(card);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreatorAttachmentAndLaneMoveRestartTheQuietPeriodButNeverUndoWork(bool desktop)
    {
        if (!desktop)
        {
            await StateAsync($"INSERT INTO Sessions (Id, Cli) VALUES ('{TerminalSession}', 'Codex');");
            _resolver.CurrentSessionId = TerminalSession;
        }
        var client = await ConnectAsync(desktop ? "ChatGPT" : "codex-mcp-client", desktop: desktop);
        Assert.StartsWith("Created ", await CallAsync(client, "create_board_card", new()
        {
            ["title"] = "Evidence", ["description"] = "Review both versions of the export spec."
        }));
        var card = await CreatedCardAsync("Evidence");
        await AssertAutomaticResearchAsync(card);

        async Task AttachAsync(string name) => Assert.StartsWith("Attached ", await CallAsync(client, "add_board_attachment", new()
        {
            ["card"] = card.Key, ["name"] = name, ["text"] = "Export specifications."
        }));
        await AttachAsync("spec.md");
        Assert.Empty(await _store.GetResearchCandidatesAsync(_project, Ct));
        await AssertAutomaticResearchAsync(await CreatedCardAsync("Evidence"));
        Assert.StartsWith("Moved ", await CallAsync(client, "move_board_card", new() { ["card"] = card.Key, ["column"] = "Ready" }));
        Assert.Empty(await _store.GetResearchCandidatesAsync(_project, Ct));
        await AssertAutomaticResearchAsync(await CreatedCardAsync("Evidence"));

        Assert.DoesNotContain("FAIL:", await CallAsync(client, "attach_board_session", new() { ["card"] = card.Key, ["work"] = true }));
        await AssertResearchSkippedAsync(card);
        await AttachAsync("revised.md");
        await AssertResearchSkippedAsync(card);
    }

    [Theory]
    [InlineData("attach_board_session", true)]
    [InlineData("attach_board_session", false)]
    [InlineData("add_board_comment", true)]
    public async Task TerminalCreatorAutoLinkAllowsResearchUntilWorkStarts(string action, bool sameSession)
    {
        await StateAsync($"INSERT INTO Sessions (Id, Cli) VALUES ('{TerminalSession}', 'Codex');");
        _resolver.CurrentSessionId = TerminalSession;
        var client = await ConnectAsync("codex-mcp-client");
        Assert.StartsWith("Created ", await CallAsync(client, "create_board_card", new()
        {
            ["title"] = "Terminal request", ["description"] = "Investigate the export timeout."
        }));

        var card = await CreatedCardAsync("Terminal request");
        Assert.Equal(TerminalSession, card.AgentMadeSessionId);
        var link = Assert.Single((await _store.GetCardDetailAsync(_project, card.Id, Ct))!.Sessions);
        Assert.Equal((TerminalSession, BoardSessionRecord.McpOrigin), (link.SessionId, link.Origin));
        await AssertAutomaticResearchAsync(card);

        if (!sameSession) _resolver.CurrentSessionId = LaunchSession;
        var args = new Dictionary<string, object?> { ["card"] = card.Key };
        if (action == "attach_board_session" && sameSession) args["work"] = true;
        if (action == "add_board_comment") args["body"] = "Started work on the export.";
        Assert.DoesNotContain("FAIL:", await CallAsync(client, action, args));
        await AssertResearchSkippedAsync(card);
    }

    [Theory]
    [InlineData("attach_board_session")]
    [InlineData("add_board_comment")]
    public async Task DesktopCreatorPresenceAllowsResearchUntilTheAppStartsWork(string action)
    {
        var client = await ConnectAsync("ChatGPT", desktop: true);
        Assert.StartsWith("Created ", await CallAsync(client, "create_board_card", new()
        {
            ["title"] = "Desktop request", ["description"] = "Investigate the export timeout."
        }));

        var card = await CreatedCardAsync("Desktop request");
        var detail = (await _service.GetCardAsync(_project, card.Id, Ct))!;
        Assert.True(detail.HasActiveDesktopAgent);
        Assert.Equal("ChatGPT", detail.DesktopAppName);
        Assert.Empty(detail.Sessions);
        await AssertAutomaticResearchAsync(card);

        var args = new Dictionary<string, object?> { ["card"] = card.Key };
        if (action == "attach_board_session") args["work"] = true;
        if (action == "add_board_comment") args["body"] = "Started work on the export.";
        Assert.DoesNotContain("FAIL:", await CallAsync(client, action, args));
        await AssertResearchSkippedAsync(card);
    }

    private async Task AssertAutomaticResearchAsync(BoardCardRecord card)
    {
        Assert.True(card.AgentMade);
        var status = (await _store.GetResearchStatusAsync(card.ProjectPath, card.Id, Ct))!;
        Assert.Equal(new BoardResearchProgress("queued", card.UpdatedUtc.AddSeconds(15)), status.Progress);
        var tile = Assert.Single(await _store.GetCardActivityAsync(card.ProjectPath, card.BoardId, [card.Id], [], Ct));
        Assert.Equal(status.Progress, tile.ResearchProgress);
        await SettleCardAsync(card.Id);
        Assert.Equal([card.Id], await _store.GetResearchCandidatesAsync(card.ProjectPath, Ct));
    }

    private async Task AssertResearchSkippedAsync(BoardCardRecord card)
    {
        await SettleCardAsync(card.Id);
        var status = (await _store.GetResearchStatusAsync(card.ProjectPath, card.Id, Ct))!;
        Assert.Equal("skipped", status.State);
        Assert.Null(status.RequestToken);
        Assert.Empty(await _store.GetResearchCandidatesAsync(card.ProjectPath, Ct));
        Assert.Null(await _store.ClaimResearchAsync(card.ProjectPath, card.Id, Ct));
    }

    // Advance past the quiet period without sleeping or bypassing automatic scheduling.
    private async Task SettleCardAsync(string cardId)
    {
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync(Ct);
        await using var command = db.CreateCommand();
        command.CommandText = "UPDATE BoardCards SET UpdatedUTC = $at WHERE Id = $id";
        command.Parameters.AddWithValue("$at", DateTime.UtcNow.AddSeconds(-20).ToString("O"));
        command.Parameters.AddWithValue("$id", cardId);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
