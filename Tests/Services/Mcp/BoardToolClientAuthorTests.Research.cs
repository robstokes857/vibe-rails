using Microsoft.Data.Sqlite;
using VibeRails.Services.Board;
using Xunit;

namespace Tests.Services.Mcp;

public sealed partial class BoardToolClientAuthorTests
{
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
        if (action == "add_board_comment") args["body"] = "Started work on the export.";
        Assert.DoesNotContain("FAIL:", await CallAsync(client, action, args));
        await AssertResearchSkippedAsync(card);
    }

    private async Task AssertAutomaticResearchAsync(BoardCardRecord card)
    {
        Assert.True(card.AgentMade);
        var status = (await _store.GetResearchStatusAsync(_project, card.Id, Ct))!;
        Assert.Equal(new BoardResearchProgress("queued", card.UpdatedUtc.AddSeconds(15)), status.Progress);
        var tile = Assert.Single(await _store.GetCardActivityAsync(_project, card.BoardId, [card.Id], [], Ct));
        Assert.Equal(status.Progress, tile.ResearchProgress);
        await SettleCardAsync(card.Id);
        Assert.Equal([card.Id], await _store.GetResearchCandidatesAsync(_project, Ct));
    }

    private async Task AssertResearchSkippedAsync(BoardCardRecord card)
    {
        await SettleCardAsync(card.Id);
        var status = (await _store.GetResearchStatusAsync(_project, card.Id, Ct))!;
        Assert.Equal("skipped", status.State);
        Assert.Null(status.RequestToken);
        Assert.Empty(await _store.GetResearchCandidatesAsync(_project, Ct));
        Assert.Null(await _store.ClaimResearchAsync(_project, card.Id, Ct));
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
