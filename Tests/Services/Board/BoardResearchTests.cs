using Microsoft.Data.Sqlite;
using VibeRails.Services.Board;
using VibeRails.Services.Board.Research;
using VibeRails.Services.Git;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services.Board;

[Collection("ProcessEnvIsolation")]
public sealed partial class BoardResearchTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "board-research-" + Guid.NewGuid().ToString("N"));
    private readonly BoardStore store;
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    public BoardResearchTests()
    {
        Directory.CreateDirectory(root);
        store = new BoardStore($"Data Source={Path.Combine(root, "board.db")};Pooling=False", $"Data Source={Path.Combine(root, "state.db")};Pooling=False");
    }
    private const string Request = "Original request with enough detail";

    /// <summary>A card due for research: described, and unchanged for longer than the quiet period.</summary>
    private async Task<BoardCardRecord> CardAsync(bool agent = false, string description = Request)
    {
        await store.EnsureDefaultColumnsAsync(root, Ct);
        var card = await store.CreateCardAsync(root, new(null, "Research me", description, null, "medium", null, [], false,
            AgentMade: agent), Ct);
        await SettleAsync(card.Id);
        return card;
    }

    private async Task SqlAsync(string sql, params (string Key, object Value)[] values)
    {
        await using var db = new SqliteConnection($"Data Source={Path.Combine(root, "board.db")};Pooling=False");
        await db.OpenAsync(Ct);
        await using var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static string Ago(TimeSpan time) => (DateTime.UtcNow - time).ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Past the 15-second quiet period, still inside the separate retry delay.</summary>
    private Task SettleAsync(string cardId) =>
        SqlAsync("UPDATE BoardCards SET UpdatedUTC = $at WHERE Id = $id", ("$at", Ago(TimeSpan.FromSeconds(20))), ("$id", cardId));

    private async Task<BoardResearchProgress?> ProgressAsync(BoardCardRecord card)
    {
        var tile = Assert.Single(await store.GetCardActivityAsync(root, card.BoardId, [card.Id], [], Ct));
        Assert.Equal((await store.GetResearchStatusAsync(root, card.Id, Ct))!.Progress, tile.ResearchProgress);
        return tile.ResearchProgress;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendNowPrioritizesOnlyTheSelectedCardAndConsumesTheExistingRetry(bool agent)
    {
        var ordinary = await CardAsync();
        var card = await CardAsync(agent);
        await store.UpdateCardAsync(root, card.Id, new(Title: "Just saved"), Ct);
        var due = (await ProgressAsync(card))!.DueUtc!.Value;
        Assert.Equal([ordinary.Id], await store.GetResearchCandidatesAsync(root, Ct));
        var client = new ScriptedClient((_, _) => throw new InvalidOperationException("Offline"));
        var service = new BoardResearchService(store, client, null!);
        var wake = service.WaitForNextPassAsync(Ct);
        var requested = await service.SendNowAsync(root, card.Id, due, Ct);
        await wake.WaitAsync(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(new BoardResearchProgress("queued"), requested!.Progress);
        Assert.Equal(requested.Progress, await ProgressAsync(card));
        Assert.Equal([card.Id, ordinary.Id], await store.GetResearchCandidatesAsync(root, Ct));
        await Assert.ThrowsAsync<BoardConflictException>(() => service.SendNowAsync(root, card.Id, due, Ct));
        await service.RunOnceAsync(root, Ct);
        var retry = (await ProgressAsync(card))!;
        Assert.True(retry.Retry);
        Assert.NotNull(retry.DueUtc);
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
        await Assert.ThrowsAsync<BoardConflictException>(() => service.SendNowAsync(root, card.Id, due, Ct));
        await service.SendNowAsync(root, card.Id, retry.DueUtc.Value, Ct);
        Assert.Equal(new BoardResearchProgress("queued", Retry: true), await ProgressAsync(card));
        await service.RunOnceAsync(root, Ct);
        Assert.Equal(2, client.Count);
        Assert.Equal("failed", (await ProgressAsync(card))!.State);
        await Assert.ThrowsAsync<BoardConflictException>(() => service.SendNowAsync(root, card.Id, retry.DueUtc.Value, Ct));
        Assert.Equal([ordinary.Id], await store.GetResearchCandidatesAsync(root, Ct));
    }

    [Fact]
    public async Task SendNowRequiresALinkedAccountAndCannotResurrectAnIneligibleCard()
    {
        var card = await CardAsync();
        await store.UpdateCardAsync(root, card.Id, new(Title: "Ready for research"), Ct);
        var due = (await ProgressAsync(card))!.DueUtc!.Value;
        var unlinked = new ScriptedClient((_, _) => throw new InvalidOperationException()) { Account = null };
        var service = new BoardResearchService(store, unlinked, null!);
        await Assert.ThrowsAsync<BoardConflictException>(() => service.SendNowAsync(root, card.Id, due, Ct));
        Assert.Equal(due, (await ProgressAsync(card))!.DueUtc);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        await SqlAsync("UPDATE BoardCards SET RemoteCreated = 1 WHERE Id = $id", ("$id", card.Id));
        await Assert.ThrowsAsync<BoardConflictException>(() => store.SendResearchNowAsync(root, card.Id, due, Ct));
        Assert.Null(await ProgressAsync(card));
    }

    [Fact]
    public async Task SendNowCannotFollowAnotherEditOrStartOnceAnAgentTakesTheCard()
    {
        var card = await CardAsync();
        await store.UpdateCardAsync(root, card.Id, new(Title: "First edit"), Ct);
        var due = (await ProgressAsync(card))!.DueUtc!.Value;
        await store.SendResearchNowAsync(root, card.Id, due, Ct);
        await store.UpdateCardAsync(root, card.Id, new(Title: "Second edit"), Ct);
        var next = (await ProgressAsync(card))!.DueUtc!.Value;
        Assert.NotEqual(due, next);
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
        await Assert.ThrowsAsync<BoardConflictException>(() => store.SendResearchNowAsync(root, card.Id, due, Ct));
        await store.SendResearchNowAsync(root, card.Id, next, Ct);
        await store.LinkSessionAsync(root, card.Id, "session", null, "base:codex", "codex", "Codex", "mcp", Ct);
        Assert.Null(await ProgressAsync(card));
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
        await Assert.ThrowsAsync<BoardConflictException>(() => store.SendResearchNowAsync(root, card.Id, next, Ct));
    }

    [Fact]
    public async Task TileAndDialogUseTheSameFifteenSecondDeadlineAndIndependentRetry()
    {
        var card = await CardAsync();
        var updated = DateTime.UtcNow.AddSeconds(-10);
        await SqlAsync("UPDATE BoardCards SET UpdatedUTC = $at WHERE Id = $id", ("$at", updated.ToString("O")), ("$id", card.Id));
        Assert.Equal(new BoardResearchProgress("queued", updated.AddSeconds(15)), await ProgressAsync(card));
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));

        await store.UpdateCardAsync(root, card.Id, new(Title: "Reset the clock"), Ct);
        var edited = (await store.GetCardDetailAsync(root, card.Id, Ct))!.Card;
        Assert.Equal(edited.UpdatedUtc.AddSeconds(15), (await ProgressAsync(card))!.DueUtc);
        await SettleAsync(card.Id);
        Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(root, Ct));
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.Equal("running", (await ProgressAsync(card))!.State);
        await store.FinishResearchAsync(claim, "failed", null, [], 0, 0, "unavailable", Ct);
        var ended = DateTime.UtcNow.AddSeconds(-25);
        await SqlAsync("UPDATE BoardResearchRuns SET EndedUTC = $at WHERE CardId = $id", ("$at", ended.ToString("O")), ("$id", card.Id));
        Assert.Equal(new BoardResearchProgress("queued", ended.AddMinutes(1), Retry: true), await ProgressAsync(card));
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
        await EditAsync(card.Id, "A wholly different request starts a new round of research");
        Assert.Equal(new BoardResearchProgress("queued", (await store.GetCardDetailAsync(root, card.Id, Ct))!.Card.UpdatedUtc.AddSeconds(15)),
            await ProgressAsync(card));
        Assert.NotNull(await store.ClaimResearchAsync(root, card.Id, Ct));
        Assert.Equal("running", (await ProgressAsync(card))!.State);
    }

    /// <summary>Moves the end of the card's last attempt two minutes back, past the retry delay.</summary>
    private Task EndedLongAgoAsync(string cardId) =>
        SqlAsync("UPDATE BoardResearchRuns SET EndedUTC = $at WHERE CardId = $id", ("$at", Ago(TimeSpan.FromMinutes(2))), ("$id", cardId));

    private async Task EditAsync(string cardId, string description)
    {
        await store.UpdateCardAsync(root, cardId, new(Description: description), Ct);
        await SettleAsync(cardId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticResearchIncludesNewCardsAndClaimsOnceAcrossConnections(bool agent)
    {
        var old = await CardAsync(agent);
        await SqlAsync("""
            UPDATE BoardCards SET CreatedUTC = $old WHERE Id = $id;
            INSERT INTO BoardResearchSettings(BoardId, Enabled, EnabledUTC) VALUES ($board, 0, $old);
            """, ("$old", Ago(TimeSpan.FromDays(1))), ("$id", old.Id), ("$board", old.BoardId));
        var card = await CardAsync(agent);
        Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(root, Ct));
        if (OperatingSystem.IsWindows())
            Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(root.ToUpperInvariant(), Ct));
        var other = new BoardStore($"Data Source={Path.Combine(root, "board.db")};Pooling=False", $"Data Source={Path.Combine(root, "state.db")};Pooling=False");
        var claims = await Task.WhenAll(store.ClaimResearchAsync(root, card.Id, Ct), other.ClaimResearchAsync(root, card.Id, Ct));
        Assert.Single(claims, c => c is not null);
        Assert.Equal("running", (await store.GetResearchStatusAsync(root, card.Id, Ct))!.State);
        Assert.Equal("off", (await store.GetResearchStatusAsync(root, old.Id, Ct))!.State);
        Assert.Null(await ProgressAsync(old));
        Assert.Null(await store.ClaimResearchAsync(root, old.Id, Ct));
        Assert.Null(await store.ClaimResearchAsync(root + "other", card.Id, Ct));
    }

    [Fact]
    public async Task AgentUpgradePreservesTheExistingQueueWithoutSendingOlderAgentCards()
    {
        var older = await CardAsync(agent: true);
        var person = await CardAsync();
        await SqlAsync("""
            UPDATE SchemaMigrations SET AppliedUTC = $start WHERE Component = 'board-research' AND Version = 4;
            UPDATE BoardCards SET CreatedUTC = $between WHERE Id IN ($person, $agent);
            """, ("$start", Ago(TimeSpan.FromDays(2))), ("$between", Ago(TimeSpan.FromDays(1))),
            ("$person", person.Id), ("$agent", older.Id));
        Assert.Equal([person.Id], await store.GetResearchCandidatesAsync(root, Ct));
        var status = (await store.GetResearchStatusAsync(root, older.Id, Ct))!;
        Assert.Equal("off", status.State);
        Assert.NotNull(status.RequestToken);
        await store.RequestResearchAsync(root, older.Id, status.RequestToken, Ct);
        Assert.Equal([older.Id, person.Id], await store.GetResearchCandidatesAsync(root, Ct));
        Assert.NotNull(await store.ClaimResearchAsync(root, older.Id, Ct));
    }

    [Fact]
    public async Task ResearchDiscussionIsScopedRecentAndBounded()
    {
        var card = await CardAsync();
        await store.AddCommentAsync(root, card.Id, BoardAuthor.User(), "Oldest discussion is omitted", Ct);
        for (var i = 0; i < 3; i++)
            await store.AddCommentAsync(root, card.Id, BoardAuthor.User(), $"Recent {i}: " + new string('x', 2000), Ct);
        var excerpts = await store.GetResearchDiscussionAsync(root, card.Id, Ct);
        Assert.Equal(3, excerpts.Count);
        Assert.All(excerpts, text => { Assert.StartsWith("Recent", text); Assert.True(text.Length <= 600); Assert.EndsWith("[truncated]", text); });
        Assert.Empty(await store.GetResearchDiscussionAsync(root + "other", card.Id, Ct));
    }

    [Fact]
    public async Task ImportedDiscussionDoesNotDeclareLocalWork()
    {
        var card = await CardAsync();
        var stamp = new BoardSyncStamp("remote_comment", 1, DateTime.UtcNow, "Discussion", "{}", card.BoardId);
        await store.AddSyncedCommentAsync(root, card.Id, BoardAuthor.Agent("Agent", "codex", "remote"),
            "Remote discussion", BoardCommentKinds.Comment, stamp, Ct);
        await store.AddCommentAsync(root, card.Id, BoardAuthor.Agent("Jira", null, null), "Imported description overflow", Ct, syncToJira: false);
        await SettleAsync(card.Id);
        Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(root, Ct));
        Assert.NotNull(await store.ClaimResearchAsync(root, card.Id, Ct));
    }

    [Fact]
    public async Task HostedCreationsRequireThePortableCreationMarker()
    {
        var local = await CardAsync();
        var index = 0;
        foreach (var agent in new[] { false, true })
        foreach (var eligible in new[] { true, false })
        {
            var id = $"card_{++index:D12}";
            var stamp = new BoardSyncStamp("log_" + id, index, DateTime.UtcNow, "Created remotely",
                eligible ? "{\"researchEligible\":{\"to\":true}}" : "{}", local.BoardId);
            var card = await store.CreateSyncedCardAsync(root, id, $"VB-ZZZZZ-{index + 10}",
                new(local.ColumnId, "Hosted", "", null, "medium", null, [], false, BoardId: local.BoardId, AgentMade: agent), BoardAuthor.User(), stamp, Ct);
            Assert.Equal(eligible ? "waiting" : "off", (await store.GetResearchStatusAsync(root, card!.Id, Ct))!.State);
            await EditAsync(card.Id, Request);
            Assert.Equal(eligible, await store.ClaimResearchAsync(root, card.Id, Ct) is not null);
        }
    }

    /// <summary>
    /// Items pulled from Jira or Azure DevOps are new cards on their board (owner decision, 2026-12-11):
    /// researched from the first pull. The Research comment is never queued for the tracker.
    /// </summary>
    [Fact]
    public async Task JiraAndAzureDevOpsImportsAreResearched_AndTheFindingsAreNotSentToTheTracker()
    {
        var jiraBoard = await store.CreateBoardAsync(root, "Jira", Ct);
        var adoBoard = await store.CreateBoardAsync(root, "Azure DevOps", Ct);
        await store.SaveJiraConnectionAsync(new BoardJiraConnectionRecord("jira_aaaaaaaaaaaa", root, jiraBoard.Id,
            "https://acme.atlassian.net", "ada@example.com", true, "saved", null, "project = PROJ", true,
            null, null, null, null, null), Ct);
        await store.SaveAdoConnectionAsync(new BoardAdoConnectionRecord("ado_aaaaaaaaaaaa", root, adoBoard.Id,
            "contoso", "Web", "Web Team", "Stories", null, "https://dev.azure.com/contoso/Web/_boards/board/t/Web%20Team/Stories",
            null, null, null, null, null, true, BoardAdoAuthStatus.Saved, true, null, null, false, null, null, null), Ct);
        var jiraLane = (await store.GetColumnsAsync(root, Ct, jiraBoard.Id))[0].Id;
        var adoLane = (await store.GetColumnsAsync(root, Ct, adoBoard.Id))[0].Id;
        NewBoardCard Pulled(string lane, string title) => new(lane, title, Request, null, "medium", null, [], false);
        BoardJiraLinkRecord Issue(int number) =>
            new("", "jira_aaaaaaaaaaaa", (100 + number).ToString(System.Globalization.CultureInfo.InvariantCulture), $"PROJ-{number}", null, DateTime.UtcNow, DateTime.UtcNow);

        var jira = (await store.CreateJiraCardAsync(root, Pulled(jiraLane, "From Jira"), Issue(1), Ct))!;
        var ado = (await store.CreateAdoCardAsync(root, Pulled(adoLane, "From Azure DevOps"),
            new("", "ado_aaaaaaaaaaaa", 42, 1, DateTime.UtcNow, null, DateTime.UtcNow), Ct))!;
        foreach (var card in new[] { jira, ado }) await SettleAsync(card.Id);

        Assert.Equal([jira.Id, ado.Id], await store.GetResearchCandidatesAsync(root, Ct));
        foreach (var card in new[] { jira, ado })
        {
            Assert.Equal("queued", (await ProgressAsync(card))!.State);
            var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
            Assert.Equal("running", (await ProgressAsync(card))!.State);
            Assert.True(await store.FinishResearchAsync(claim, "complete", "Findings for " + card.Title, [], 10, 2, null, Ct));
            Assert.True(await ProgressAsync(card) is { State: "complete", EndedUtc: not null });
            Assert.Contains((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments, c => c.Body.Contains("Findings for " + card.Title));
            await store.AddCommentAsync(root, card.Id, BoardAuthor.User(), "Posted to " + card.Title, Ct);
        }
        // Only the person's comments are queued for each tracker; the findings never are.
        Assert.Equal("You: Posted to From Jira", Assert.Single(await store.GetPendingJiraDeliveriesAsync(Ct)).Body);
        Assert.Equal("You: Posted to From Azure DevOps", Assert.Single(await store.GetPendingAdoDeliveriesAsync(Ct)).Body);
    }

    [Fact]
    public async Task CompletionPreservesDescriptionAndAtomicallySavesCommentUsageAndValidLinks()
    {
        var card = await CardAsync();
        var related = await CardAsync();
        var foreign = await store.CreateBoardAsync(root + "-foreign", "Foreign", Ct);
        var foreignCard = await store.CreateCardAsync(root + "-foreign", new(null, "Foreign", "Secret", null, "medium", null, [], false, BoardId: foreign.Id), Ct);
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.True(await store.FinishResearchAsync(claim, "complete", "Read @src/file.cs:1.",
            [new(related.Id, "related"), new(foreignCard.Id, "must not link")], 120, 30, null, Ct));
        Assert.False(await store.FinishResearchAsync(claim, "complete", "Duplicate", [], 120, 30, null, Ct));
        var saved = (await store.GetCardDetailAsync(root, card.Id, Ct))!;
        Assert.Equal(Request, saved.Card.Description);
        Assert.Contains("## Research", Assert.Single(saved.Comments).Body);
        Assert.Equal(related.Id, Assert.Single(saved.LinkedCards).Id);
        Assert.Equal(120, (await store.GetResearchStatusAsync(root, card.Id, Ct))!.InputTokens);
        Assert.Empty(await store.GetResearchCandidatesAsync(root + "-foreign", Ct));
    }

    [Fact]
    public async Task ReadOnlyLinkTargetsDoNotPreventSavingTheResearch()
    {
        var card = await CardAsync();
        var shared = await store.ImportSharedBoardAsync(root,
            new(Guid.NewGuid().ToString("D"), "Shared", "VB", null, [new("col_shared", "Todo", null, 0)], false, 0), "test-account", Ct);
        var target = (await store.CreateSyncedCardAsync(root, "card_000000000077", "VB-ZZZZZ-7",
            new("col_shared", "Read-only evidence", Request, null, "medium", null, [], false, BoardId: shared.Id),
            BoardAuthor.User(), new("log_shared_created", 1, DateTime.UtcNow, "Created remotely",
                """{"researchEligible":{"to":true}}""", shared.Id), Ct))!;
        await SettleAsync(target.Id);
        var status = (await store.GetResearchStatusAsync(root, target.Id, Ct))!;
        Assert.Equal("off", status.State);
        Assert.Null(status.RequestToken);
        await Assert.ThrowsAsync<BoardConflictException>(() => store.RequestResearchAsync(root, target.Id, "invalid", Ct));
        Assert.Null(await store.ClaimResearchAsync(root, target.Id, Ct));
        Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(root, Ct));
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        var tools = new BoardResearchTools(store, null!, claim);
        await tools.ExecuteAsync(new("read", "read_card", "{\"key\":\"" + target.Key + "\"}"), Ct);
        var result = await tools.ExecuteAsync(new("link", "link_card", "{\"key\":\"" + target.Key + "\",\"reason\":\"Related\"}"), Ct);
        Assert.Contains("read-only", result);
        Assert.Empty(tools.Links);
        Assert.True(await store.FinishResearchAsync(claim, "complete", "Verified findings", [new(target.Id, "Related")], 10, 2, null, Ct));
        var saved = (await store.GetCardDetailAsync(root, card.Id, Ct))!;
        Assert.Single(saved.Comments);
        Assert.Empty(saved.LinkedCards);
    }

    [Fact]
    public async Task LateResultsCannotOverwriteALargeEdit()
    {
        var card = await CardAsync();
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        await store.UpdateCardAsync(root, card.Id, new(Description: "Something else entirely: rewrite the export"), Ct);
        Assert.False(await store.IsResearchCurrentAsync(claim, Ct));
        Assert.False(await store.FinishResearchAsync(claim, "complete", "STALE RESEARCH", [], 10, 2, null, Ct));
        Assert.DoesNotContain((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments, c => c.Body.Contains("STALE RESEARCH"));
    }

    [Fact]
    public async Task AutomaticFindingsCannotSupersedeResearchAnAgentSavedDuringTheAttempt()
    {
        var card = await CardAsync();
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        var agent = BoardAuthor.Agent("Codex", "codex", "session-codex");
        var saved = await store.SaveResearchVersionAsync(root, card.Id, new(agent, "Verified findings", "Checked the code", null), Ct);

        Assert.False(await store.IsResearchCurrentAsync(claim, Ct));
        Assert.False(await store.FinishResearchAsync(claim, "complete", "Late result", [], 10, 2, null, Ct));
        Assert.Equal(saved, (await store.GetResearchHistoryAsync(root, card.Id, 1, Ct))!.Latest);
        var status = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal(("stale", "research_changed", 10, 2), (status.State, status.Reason, status.InputTokens, status.OutputTokens));
        Assert.Null(status.Brief);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
    }

    [Fact]
    public async Task AutomaticRefreshCannotBringBackResearchTheOwnerJustDeleted()
    {
        var card = await CardAsync();
        var first = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.True(await store.FinishResearchAsync(first, "complete", "First brief", [], 10, 2, null, Ct));
        await EditAsync(card.Id, "Rewrite the export so it streams rows instead of buffering");
        var second = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        var id = (await store.GetResearchHistoryAsync(root, card.Id, 1, Ct))!.Latest!.Id;
        var removed = await store.SaveResearchVersionAsync(root, card.Id, new(BoardAuthor.User(), null, null, id), Ct);

        Assert.False(await store.FinishResearchAsync(second, "complete", "Restored without permission", [], 10, 2, null, Ct));
        var history = (await store.GetResearchHistoryAsync(root, card.Id, 1, Ct))!;
        Assert.Equal(removed, history.Latest);
        Assert.Null(history.Text);
        Assert.Equal(2, history.Total);
    }

    [Fact]
    public async Task SmallEditsDuringResearchKeepTheAttempt()
    {
        var card = await CardAsync();
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        await store.UpdateCardAsync(root, card.Id, new(Title: "Renamed", Description: Request + ", please"), Ct);
        await store.AddCommentAsync(root, card.Id, BoardAuthor.User(), "New information", Ct);
        Assert.True(await store.IsResearchCurrentAsync(claim, Ct));
        Assert.True(await store.FinishResearchAsync(claim, "complete", "Findings", [], 10, 2, null, Ct));
        Assert.Equal("complete", (await store.GetResearchStatusAsync(root, card.Id, Ct))!.State);
    }

    [Theory]
    [InlineData("", "Anything at all", true)]
    [InlineData("0123456789", "0123456789abcde", false)] // 5 of 10 added: exactly half is not more than half
    [InlineData("0123456789", "0123456789abcdef", true)]
    [InlineData("0123456789", "01234", false)]
    [InlineData("0123456789", "0123", true)]
    [InlineData("Fix the login page", "Fix the login page.", false)]
    [InlineData("Fix the login page", "Rewrite billing", true)]
    [InlineData("Keep this text but delete most of the rest of it", "Keep this text", true)]
    [InlineData("  same text  ", "same text", false)]
    public void ALargeChangeIsMoreThanHalfOfTheResearchedText(string researched, string current, bool large) =>
        Assert.Equal(large, BoardResearchChange.IsLarge(researched, current));

    [Fact]
    public async Task ShortOrRecentlyChangedCardsWait_WithoutHoldingAnything()
    {
        var card = await CardAsync(description: "Too short");
        Assert.Equal("waiting", (await store.GetResearchStatusAsync(root, card.Id, Ct))!.State);
        Assert.False((await store.GetResearchStatusAsync(root, card.Id, Ct))!.Pending);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));

        await store.UpdateCardAsync(root, card.Id, new(Description: "Now the card says what it needs"), Ct);
        var countdown = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal("queued", countdown.State);
        Assert.Null(countdown.RequestToken);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct)); // edited less than 15 seconds ago
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));

        await SettleAsync(card.Id);
        Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(root, Ct));
        Assert.NotNull(await store.ClaimResearchAsync(root, card.Id, Ct));
    }

    [Theory]
    [InlineData("chat")]
    [InlineData("automation")]
    [InlineData("mcp")]
    public async Task StartedWorkEndsResearch_ButAnAttemptAlreadyRunningSavesItsFindings(string origin)
    {
        var waiting = await CardAsync();
        var running = await CardAsync();
        var claim = (await store.ClaimResearchAsync(root, running.Id, Ct))!;
        foreach (var card in new[] { waiting, running })
            await store.LinkSessionAsync(root, card.Id, Guid.NewGuid().ToString(), null, "base:codex", "codex", "Codex", origin, Ct);
        Assert.Equal("skipped", (await store.GetResearchStatusAsync(root, waiting.Id, Ct))!.State);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        Assert.Null(await store.ClaimResearchAsync(root, waiting.Id, Ct));

        Assert.True(await store.FinishResearchAsync(claim, "complete", "Findings for the agent", [], 10, 2, null, Ct));
        Assert.Contains((await store.GetCardDetailAsync(root, running.Id, Ct))!.Comments, c => c.Body.Contains("Findings for the agent"));
        await EditAsync(running.Id, "A completely different task now");
        Assert.Equal("complete", (await store.GetResearchStatusAsync(root, running.Id, Ct))!.State);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
    }

    [Fact]
    public async Task CompletedCardIsAutomaticallyResearchedAgainOnlyAfterALargeChange_AndASmallEditIsJudgedOnce()
    {
        var card = await CardAsync();
        var first = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.True(await store.FinishResearchAsync(first, "complete", "First brief", [], 10, 2, null, Ct));
        await SettleAsync(card.Id);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));

        await EditAsync(card.Id, Request + ", thanks");
        Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(root, Ct));
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct)); // small: recorded, not researched
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        Assert.Equal("complete", (await store.GetResearchStatusAsync(root, card.Id, Ct))!.State);

        await EditAsync(card.Id, "Rewrite the export so it streams rows instead of buffering");
        Assert.Equal(("queued", "changed"), ((await store.GetResearchStatusAsync(root, card.Id, Ct))!.State,
            (await store.GetResearchStatusAsync(root, card.Id, Ct))!.Reason));
        var second = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.Equal("Rewrite the export so it streams rows instead of buffering", second.Card.Description);
        Assert.True(await store.FinishResearchAsync(second, "complete", "Second brief", [], 10, 2, null, Ct));
        Assert.Equal(2, (await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments.Count(c => c.Body.Contains("## Research")));
    }

    [Fact]
    public async Task LargeChangeDuringResearchStartsAgainAfterFifteenQuietSeconds()
    {
        var card = await CardAsync();
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        await store.UpdateCardAsync(root, card.Id, new(Description: "Rewrite the export so it streams rows"), Ct);
        Assert.False(await store.FinishResearchAsync(claim, "complete", "Old findings", [], 10, 2, null, Ct));
        Assert.Equal("queued", (await store.GetResearchStatusAsync(root, card.Id, Ct))!.State);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        await SettleAsync(card.Id);
        var again = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.Equal("Rewrite the export so it streams rows", again.Card.Description);
    }

    [Fact]
    public async Task ConfirmedUsageSurvivesTheRetryWithoutDoubleCounting()
    {
        var card = await CardAsync();
        var first = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        await store.RecordResearchUsageAsync(first, 20, 5, Ct);
        await store.FinishResearchAsync(first, "failed", null, [], 20, 5, "unavailable", Ct);
        await EndedLongAgoAsync(card.Id);
        var second = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        await store.FinishResearchAsync(second, "complete", "New research", [], 30, 10, null, Ct);
        await store.FinishResearchAsync(second, "complete", "duplicate", [], 30, 10, null, Ct);
        var status = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal(50, status.InputTokens);
        Assert.Equal(15, status.OutputTokens);
        Assert.Equal("complete", status.State);
        Assert.Single((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments);
    }

    [Fact]
    public async Task FailedAttemptIsRetriedOnceAfterAMinute_ThenOnlyALargeChangeStartsAgainAutomatically()
    {
        var card = await CardAsync();
        var client = new ScriptedClient((_, _) => throw new IOException("Private upstream error"));
        var service = new BoardResearchService(store, client, null!);
        await service.RunOnceAsync(root, Ct);
        await service.RunOnceAsync(root, Ct);
        Assert.Equal(1, client.Count); // the retry waits a minute
        var status = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal(("queued", "retry"), (status.State, status.Reason));

        await EndedLongAgoAsync(card.Id);
        await service.RunOnceAsync(root, Ct);
        Assert.Equal(2, client.Count);
        await EndedLongAgoAsync(card.Id);
        await service.RunOnceAsync(root, Ct);
        Assert.Equal(2, client.Count); // two tries, then it stops
        status = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal(("failed", "unavailable"), (status.State, status.Reason));

        await EditAsync(card.Id, "Rewrite the export so it streams rows");
        await service.RunOnceAsync(root, Ct);
        Assert.Equal(3, client.Count);
    }

    [Fact]
    public async Task StepsCarryTheAttemptIdAndStepNumber()
    {
        var card = await CardAsync();
        var related = await CardAsync(agent: true);
        var requests = new List<ResearchRequest>();
        var progress = new List<BoardResearchProgress>();
        var client = new ScriptedClient(async (request, _) =>
        {
            progress.Add((await ProgressAsync(card))!);
            requests.Add(request with { Turns = [.. request.Turns] });
            return request.Turns.Count == 0
                ? new ResearchResponse([new("read", "read_card", "{\"key\":\"" + related.Key + "\"}")], null, 1, 1)
                : new ResearchResponse([], "Findings", 1, 1);
        });
        await new BoardResearchService(store, client, null!).RunOnceAsync(root, Ct);
        Assert.Equal([1, 2], requests.Select(r => r.Step!.Value));
        Assert.Equal([1, 2], progress.Select(p => p.Step!.Value));
        Assert.Equal([0, 1], progress.Select(p => p.SourceCount!.Value));
        Assert.NotNull(Assert.Single(progress.Select(p => p.StartedUtc).Distinct()));
        Assert.Null((await ProgressAsync(card))!.Step);
        Assert.Single(requests.Select(r => r.AttemptId).Distinct());
        Assert.StartsWith("research_", requests[0].AttemptId);
        Assert.Equal(card.Key, requests[0].Card.Key);
    }

    [Fact]
    public async Task AttemptsAnOlderVersionStoredAreNeverRestartedAutomatically()
    {
        var card = await CardAsync();
        await SqlAsync("""
            INSERT INTO BoardResearchRuns (CardId, RunId, State, Snapshot, StartedUTC, Reason)
            VALUES ($id, 'research_old', 'failed', '', $at, 'unavailable');
            """, ("$id", card.Id), ("$at", Ago(TimeSpan.FromHours(1))));
        await EditAsync(card.Id, "Rewrite the export so it streams rows");
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        var failed = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal("failed", failed.State);
        Assert.NotNull(failed.RequestToken);
        await store.RequestResearchAsync(root, card.Id, failed.RequestToken, Ct);
        Assert.NotNull(await store.ClaimResearchAsync(root, card.Id, Ct));
    }

    [Fact]
    public async Task FailedAttemptLogsItsCardAndTheErrorThatEndedIt()
    {
        var card = await CardAsync();
        var lines = new List<(Serilog.Events.LogEventLevel Level, string Line)>();
        var client = new ScriptedClient((_, _) => throw new InvalidOperationException("Research request failed: HTTP 504."));
        await new BoardResearchService(store, client, null!, (level, line) => lines.Add((level, line))).RunOnceAsync(root, Ct);

        Assert.Contains(lines, l => l.Line.StartsWith($"[BoardResearch] Researching {card.Key} ({card.Id}) attempt research_", StringComparison.Ordinal));
        var outcome = Assert.Single(lines, l => l.Line.Contains(" ended ", StringComparison.Ordinal));
        Assert.Equal(Serilog.Events.LogEventLevel.Warning, outcome.Level);
        Assert.Contains($"{card.Key} ({card.Id})", outcome.Line);
        Assert.Contains("ended failed, reason unavailable: InvalidOperationException: Research request failed: HTTP 504.", outcome.Line);
        Assert.Contains("1 provider step(s)", outcome.Line);
    }

    [Fact]
    public async Task ToolLoopReturnsBoundedResultsAndSavesASourcedBrief()
    {
        var card = await CardAsync();
        var related = await CardAsync();
        var client = new ScriptedClient((request, _) =>
        {
            if (request.Turns.Count == 0) return Task.FromResult(new ResearchResponse(
                [new("read", "read_card", "{\"key\":\"" + related.Key + "\"}")], null, 20, 5));
            Assert.Contains(related.Key, Assert.Single(Assert.Single(request.Turns).Results).Output);
            return Task.FromResult(new ResearchResponse([], "Findings: see " + related.Key, 30, 10));
        });
        await new BoardResearchService(store, client, null!).RunOnceAsync(root, Ct);
        var status = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal("complete", status.State);
        Assert.Equal(50, status.InputTokens);
        Assert.Equal(15, status.OutputTokens);
        Assert.Contains("Sources read", status.Brief);
        Assert.Contains(related.Key, status.Brief);
        Assert.Equal(1, client.Checks);
    }

    [Fact]
    public async Task AgentCreatedCardRunsThroughTheWorkerAndCanBeRefreshed()
    {
        var card = await CardAsync(agent: true);
        Assert.Equal("queued", (await ProgressAsync(card))!.State);
        var client = new ScriptedClient(async (request, _) =>
        {
            Assert.Equal(card.Key, request.Card.Key);
            Assert.Equal("running", (await ProgressAsync(card))!.State);
            return new ResearchResponse([], "Agent card findings", 10, 2);
        });
        var service = new BoardResearchService(store, client, null!);
        await service.RunOnceAsync(root, Ct);
        Assert.Equal(1, client.Count);
        var status = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal("complete", status.State);
        Assert.Contains("Agent card findings", status.Brief);
        Assert.Equal(10, status.InputTokens);
        var saved = (await store.GetCardDetailAsync(root, card.Id, Ct))!;
        Assert.True(saved.Card.AgentMade);
        Assert.Equal(Request, saved.Card.Description);
        Assert.Contains("Agent card findings", Assert.Single(saved.Comments).Body);
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
        Assert.NotNull(status.RequestToken);
        await service.RequestAsync(root, card.Id, status.RequestToken, Ct);
        await service.RunOnceAsync(root, Ct);
        Assert.Equal(2, client.Count);
        Assert.Equal(2, (await store.GetResearchHistoryAsync(root, card.Id, 10, Ct))!.Versions.Count);

        // 10.14.15 researched a new agent card only when it carried this marker; it is no longer written.
        await using var db = new SqliteConnection($"Data Source={Path.Combine(root, "board.db")};Pooling=False");
        await db.OpenAsync(Ct);
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT ResearchAgentEligible FROM BoardCards WHERE Id = $id";
        command.Parameters.AddWithValue("$id", card.Id);
        Assert.Equal(DBNull.Value, await command.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task ReconnectedDesktopAppCanFinishDraftingButCannotUndoWork()
    {
        var card = await CardAsync(agent: true);
        var expires = DateTime.UtcNow.AddMinutes(1);
        Task<bool> Track(string id, string app, BoardDesktopActivityKind kind) =>
            store.StartDesktopActivityAsync(root, card.Id, id, app, expires, Ct, kind: kind);
        Assert.True(await Track("initial", "Editor", BoardDesktopActivityKind.Creation));
        await store.EndDesktopActivityAsync("initial", card.Id, Ct);
        Assert.True(await Track("reconnected", "Editor", BoardDesktopActivityKind.EditOrLink));
        Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(root, Ct));
        Assert.True(await Track("other", "Other app", BoardDesktopActivityKind.EditOrLink));
        Assert.True(await Track("again", "Editor", BoardDesktopActivityKind.EditOrLink));
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
    }

    [Fact]
    public async Task CreatorHeartbeatDoesNotBlockResearchButALaterWriteCannotBeUndoneByALateLease()
    {
        var card = await CardAsync(agent: true);
        var expires = DateTime.UtcNow.AddMinutes(1);
        Task<bool> Track(BoardDesktopActivityKind kind) =>
            store.StartDesktopActivityAsync(root, card.Id, "app", "Desktop app", expires, Ct, kind: kind);
        Assert.True(await Track(BoardDesktopActivityKind.Creation));
        await store.RenewDesktopActivityAsync("app", expires.AddMinutes(1), Ct);
        Assert.True(await Track(BoardDesktopActivityKind.EditOrLink));
        Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(root, Ct));
        Assert.True(await Track(BoardDesktopActivityKind.Work));
        Assert.True(await Track(BoardDesktopActivityKind.Creation));
        Assert.True(await Track(BoardDesktopActivityKind.EditOrLink));
        Assert.Equal("skipped", (await store.GetResearchStatusAsync(root, card.Id, Ct))!.State);
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
    }

    [Fact]
    public async Task OlderQueueScanCannotCancelAgentResearchAndExpiredClaimsStillRetryOnce()
    {
        var card = await CardAsync(agent: true);
        var first = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        // Older roots reconcile these states on every pass, even when another root holds the claim.
        await SqlAsync("""
            UPDATE BoardResearchRuns SET State = 'cancelled', Reason = 'ineligible'
            WHERE State IN ('queued','running') AND CardId IN (SELECT Id FROM BoardCards WHERE AgentMade = 1);
            """);
        Assert.True(await store.IsResearchCurrentAsync(first, Ct));
        Assert.True(await store.ReportResearchStepAsync(first with { RenewLease = true }, 2, 1, Ct));
        Assert.Equal("running", (await ProgressAsync(card))!.State);
        await SqlAsync("UPDATE BoardResearchRuns SET StartedUTC = $expired WHERE CardId = $id",
            ("$expired", Ago(TimeSpan.FromMinutes(6))), ("$id", card.Id));
        Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(root, Ct));
        var retry = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.False(await store.IsResearchCurrentAsync(first, Ct));
        Assert.True(await store.FinishResearchAsync(retry, "failed", null, [], 0, 0, "unavailable", Ct));
        await EndedLongAgoAsync(card.Id);
        Assert.Equal("failed", (await ProgressAsync(card))!.State);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
    }

    [Fact]
    public async Task AgentResearchStartedBy10_14_15IsCancelledAsIneligible()
    {
        var agent = await CardAsync(agent: true);
        await using var db = new SqliteConnection($"Data Source={Path.Combine(root, "board.db")};Pooling=False");
        await db.OpenAsync(Ct);
        await using var command = db.CreateCommand();
        // What 10.14.15 wrote: the marker at creation, then a running attempt in the agent table.
        command.CommandText = """
            UPDATE BoardCards SET ResearchAgentEligible = 1 WHERE Id = $id;
            INSERT INTO BoardAgentResearchRuns (CardId, RunId, State, Snapshot, StartedUTC)
            VALUES ($id, 'research_old', 'running', '', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'));
            """;
        command.Parameters.AddWithValue("$id", agent.Id);
        await command.ExecuteNonQueryAsync(Ct);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        var status = (await store.GetResearchStatusAsync(root, agent.Id, Ct))!;
        Assert.Equal("cancelled", status.State);
        Assert.Equal("ineligible", status.Reason);
        Assert.NotNull(status.RequestToken);
        await store.RequestResearchAsync(root, agent.Id, status.RequestToken, Ct);
        var claim = (await store.ClaimResearchAsync(root, agent.Id, Ct))!;
        Assert.True(await store.FinishResearchAsync(claim, "complete", "Current findings", [], 1, 2, null, Ct));
        Assert.Equal("Current findings", (await store.GetResearchStatusAsync(root, agent.Id, Ct))!.Brief);
    }

    [Fact]
    public async Task UnavailablePreflightStopsBeforeSendingCardOrExecutingTools()
    {
        var card = await CardAsync();
        var client = new ScriptedClient((_, _) => throw new InvalidOperationException("Must not send card")) { Enabled = false };
        await new BoardResearchService(store, client, null!).RunOnceAsync(root, Ct);
        var status = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal(0, client.Count);
        Assert.Equal(1, client.Checks);
        Assert.Equal(("queued", "retry"), (status.State, status.Reason)); // a failure is tried once more
        Assert.Equal(0, status.InputTokens);
        Assert.Empty((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments);
    }

    [Fact]
    public async Task WorkerProcessesCardsOutsideGit()
    {
        var originalRoot = ParserConfigs.GetRootPath();
        var originalGit = ParserConfigs.GetIsInGit();
        var originalBranch = ParserConfigs.GetGitBranch();
        var originalRemote = ParserConfigs.GetGitRemoteUrl();
        var card = await CardAsync();
        var client = new ScriptedClient((_, _) => Task.FromResult(new ResearchResponse([], "No file sources available", 10, 2)));
        using var job = new BoardResearchJob(new(store, client, null!));
        try
        {
            ParserConfigs.SetGitState(root, false);
            await job.StartAsync(Ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while ((await store.GetResearchStatusAsync(root, card.Id, timeout.Token))!.Pending)
                await Task.Delay(10, timeout.Token);
            Assert.Equal("complete", (await store.GetResearchStatusAsync(root, card.Id, Ct))!.State);
            Assert.Equal(1, client.Count);
        }
        finally
        {
            await job.StopAsync(CancellationToken.None);
            ParserConfigs.SetGitState(originalRoot, originalGit, originalBranch, originalRemote);
        }
    }

    [Fact]
    public async Task ExistingAttemptSurvivesUpgradeAndMoveToAnotherLocalBoard()
    {
        var card = await CardAsync();
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        await SqlAsync("UPDATE BoardCards SET CreatedUTC = $old WHERE Id = $id", ("$old", Ago(TimeSpan.FromDays(1))), ("$id", card.Id));
        var other = await store.CreateBoardAsync(root, "Another board", Ct);
        var lane = (await store.GetColumnsAsync(root, Ct, other.Id))[0];
        await store.MoveCardAsync(root, card.Id, lane.Id, null, Ct);
        Assert.True(await store.IsResearchCurrentAsync(claim, Ct));
        Assert.Equal("running", (await store.GetResearchStatusAsync(root, card.Id, Ct))!.State);
        Assert.True(await store.FinishResearchAsync(claim, "complete", "Findings", [], 1, 2, null, Ct));
        await EditAsync(card.Id, "A completely different request for another round of research");
        Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(root, Ct));
    }

    [Theory]
    [InlineData("status")]
    [InlineData("candidates")]
    [InlineData("claim")]
    public async Task RunningAttemptsLosingEligibilityArePersistentlyCancelled(string entry)
    {
        var card = await CardAsync();
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        await store.RecordResearchUsageAsync(claim, 20, 5, Ct);
        // Simulate a source correction by a sync writer. A remote card without a creation marker is excluded.
        await SqlAsync("UPDATE BoardCards SET RemoteCreated = 1 WHERE Id = $id", ("$id", card.Id));
        if (entry == "status") Assert.False((await store.GetResearchStatusAsync(root, card.Id, Ct))!.Pending);
        if (entry == "candidates") Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        if (entry == "claim") Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
        await SqlAsync("UPDATE BoardCards SET RemoteCreated = 0 WHERE Id = $id", ("$id", card.Id));
        var status = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal("cancelled", status.State);
        Assert.Equal("ineligible", status.Reason);
        Assert.Equal(20, status.InputTokens);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
    }

    [Fact]
    public async Task FileToolsUseOnlyCommittedTextBlobsAndRefuseTraversalCommandsAndSecrets()
    {
        var card = await CardAsync();
        foreach (var args in new[] { new[] { "init" }, ["config", "user.name", "Test"], ["config", "user.email", "test@example.invalid"] })
            Assert.True((await GitCli.RunAsync(root, args, Ct, TimeSpan.FromSeconds(10))).Succeeded);
        await File.WriteAllTextAsync(Path.Combine(root, "source.cs"), "committed code\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(root, "secrets.txt"), "PRIVATE_SECRET", Ct);
        Assert.True((await GitCli.RunAsync(root, ["add", "source.cs", "secrets.txt"], Ct, TimeSpan.FromSeconds(10))).Succeeded);
        Assert.True((await GitCli.RunAsync(root, ["-c", "core.hooksPath=", "commit", "-m", "fixture"], Ct, TimeSpan.FromSeconds(10))).Succeeded);
        await File.WriteAllTextAsync(Path.Combine(root, "source.cs"), "uncommitted sensitive data", Ct);
        var tool = new BoardResearchTools(store, null!, (await store.ClaimResearchAsync(root, card.Id, Ct))!);
        var text = await tool.ExecuteAsync(new("one", "read_file", "{\"path\":\"source.cs\",\"startLine\":1}"), Ct);
        Assert.Contains("1: committed code", text);
        Assert.DoesNotContain("uncommitted", text);
        Assert.DoesNotContain("PRIVATE_SECRET", await tool.ExecuteAsync(new("two", "read_file", "{\"path\":\"secrets.txt\",\"startLine\":1}"), Ct));
        foreach (var path in new[] { "../source.cs", "C:/secret.cs", "a/../../source.cs", ".env", "key\\file.cs" }) Assert.False(BoardResearchTools.AllowedPath(path));
        Assert.Contains("not allowed", await tool.ExecuteAsync(new("shell", "exec", "{\"cmd\":\"calc\"}"), Ct));
    }

    [Fact]
    public async Task HiddenAndSecretLookingFilesAreListedButNeverRead()
    {
        var card = await CardAsync();
        string[] guarded = [".env", ".config/notes.md", "passwords.txt", "docs/api_key.md", "deploy/Password/reset.ps1", "keys/id_rsa", "notes.json"];
        await CommitAsync(root, ["source.cs", .. guarded], "PRIVATE_SECRET");
        var tool = new BoardResearchTools(store, null!, (await store.ClaimResearchAsync(root, card.Id, Ct))!);

        foreach (var path in guarded)
        {
            var listed = await tool.ExecuteAsync(new("list-" + path, "find_files", $"{{\"query\":\"{path}\",\"content\":false}}"), Ct);
            Assert.Contains($"@{path} (listed only", listed);
            Assert.False(BoardResearchTools.AllowedPath(path), path);
            var read = await tool.ExecuteAsync(new("read-" + path, "read_file", $"{{\"path\":\"{path}\",\"startLine\":1}}"), Ct);
            Assert.DoesNotContain("PRIVATE_SECRET", read);
        }
        var readable = await tool.ExecuteAsync(new("list-source", "find_files", "{\"query\":\"source.cs\",\"content\":false}"), Ct);
        Assert.Contains("@source.cs\n", readable.Replace("\r\n", "\n"));
        // A content search reads files, so it opens only readable ones.
        var searched = await tool.ExecuteAsync(new("scan", "find_files", "{\"query\":\"PRIVATE_SECRET\",\"content\":true}"), Ct);
        Assert.Contains("@source.cs:1", searched);
        Assert.DoesNotContain(guarded, path => searched.Contains("@" + path));
        Assert.Empty(tool.Sources.Where(source => guarded.Any(source.Contains)));
    }

    [Fact]
    public async Task FileToolsStayInsideTheProjectDirectoryOfALargerRepository()
    {
        await CommitAsync(root, ["outside.cs", "app/inside.cs"], "code");
        var app = Path.Combine(root, "app");
        await store.EnsureDefaultColumnsAsync(app, Ct);
        var card = await store.CreateCardAsync(app, new(null, "Research me", Request, null, "medium", null, [], false), Ct);
        await SettleAsync(card.Id);
        var tool = new BoardResearchTools(store, null!, (await store.ClaimResearchAsync(app, card.Id, Ct))!);

        var listed = await tool.ExecuteAsync(new("list", "find_files", "{\"query\":\".cs\",\"content\":false}"), Ct);
        Assert.Contains("@inside.cs", listed);
        Assert.DoesNotContain("outside", listed);
        Assert.Contains("1: code", await tool.ExecuteAsync(new("in", "read_file", "{\"path\":\"inside.cs\",\"startLine\":1}"), Ct));
        foreach (var path in new[] { "outside.cs", "../outside.cs", "app/inside.cs" })
            Assert.DoesNotContain("1: code", await tool.ExecuteAsync(new("out-" + path, "read_file", $"{{\"path\":\"{path}\",\"startLine\":1}}"), Ct));
    }

    /// <summary>Commits each file, holding <paramref name="text"/>, to a new repository at <paramref name="repository"/>.</summary>
    private async Task CommitAsync(string repository, IReadOnlyList<string> paths, string text)
    {
        foreach (var args in new[] { new[] { "init" }, ["config", "user.name", "Test"], ["config", "user.email", "test@example.invalid"] })
            Assert.True((await GitCli.RunAsync(repository, args, Ct, TimeSpan.FromSeconds(10))).Succeeded);
        foreach (var path in paths)
        {
            var full = Path.Combine(repository, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, text + "\n", Ct);
        }
        Assert.True((await GitCli.RunAsync(repository, ["add", "--", .. paths], Ct, TimeSpan.FromSeconds(10))).Succeeded);
        Assert.True((await GitCli.RunAsync(repository, ["-c", "core.hooksPath=", "commit", "-m", "fixture"], Ct, TimeSpan.FromSeconds(10))).Succeeded);
    }

    private sealed class ScriptedClient(Func<ResearchRequest, CancellationToken, Task<ResearchResponse>> next) : IBoardResearchClient
    {
        public int Count { get; private set; }
        public int Checks { get; private set; }
        public bool Enabled { get; init; } = true;
        public bool Enhanced { get; init; }
        public ResearchBudget? Budget { get; set; }
        public ResearchBudget? GetBudget(string accountFingerprint) => Budget;
        public bool SupportsSources(string accountFingerprint) => Enhanced;
        public string? Account { get; init; } = "account";
        public string? AccountFingerprint() => Account;
        public bool CanContinue(string accountFingerprint) => true;
        public Task<bool> IsEnabledAsync(string accountFingerprint, CancellationToken ct) { Checks++; return Task.FromResult(Enabled); }
        public Task<ResearchResponse> StepAsync(string account, ResearchRequest request, CancellationToken ct) { Count++; return next(request, ct); }
    }
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
