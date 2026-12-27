using Xunit;

namespace Tests.Services.Board;

public sealed partial class BoardResearchTests
{
    private Task PredateResearchAsync(string id) =>
        SqlAsync("UPDATE BoardCards SET CreatedUTC = $old WHERE Id = $id",
            ("$old", Ago(TimeSpan.FromDays(1))), ("$id", id));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectTransferRefreshStartsAnUntouchedPreUpgradeCardOnceWithoutQueuingItsNeighbours(bool agent)
    {
        var destination = Path.Combine(root, "website");
        await store.EnsureDefaultColumnsAsync(destination, Ct);
        var lane = (await store.GetMoveLanesAsync(null, Ct)).First(x => x.ProjectPath == destination);
        var card = await CardAsync(agent, description: "short");
        var other = await CardAsync(agent);
        await PredateResearchAsync(card.Id);
        await PredateResearchAsync(other.Id);
        Assert.Equal("off", (await store.GetResearchStatusAsync(root, card.Id, Ct))!.State);
        await store.MoveCardAsync(root, other.Id, lane.ColumnId, null, false, Ct, target: new(lane, false));
        await SettleAsync(other.Id);
        await store.MoveCardAsync(root, card.Id, lane.ColumnId, null, false, Ct, target: new(lane, true));
        Assert.Equal("waiting", (await store.GetResearchStatusAsync(destination, card.Id, Ct))!.State);
        await SettleAsync(card.Id);
        Assert.Empty(await store.GetResearchCandidatesAsync(destination, Ct));

        await store.UpdateCardAsync(destination, card.Id, new(Description: Request), Ct);
        var status = await store.GetResearchStatusAsync(destination, card.Id, Ct);
        var tile = Assert.Single(await store.GetCardActivityAsync(destination, lane.BoardId, [card.Id], [], Ct));
        Assert.Equal(status!.Progress, tile.ResearchProgress);
        Assert.Equal("queued", status.State);
        Assert.Null(await store.ClaimResearchAsync(destination, card.Id, Ct));
        await store.SendResearchNowAsync(destination, card.Id, status.Progress!.DueUtc!.Value, Ct);
        Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(destination, Ct));
        // A new edit resets the countdown, without discarding the explicit transfer refresh.
        await store.UpdateCardAsync(destination, card.Id, new(Title: "Edited after Send now"), Ct);
        Assert.Empty(await store.GetResearchCandidatesAsync(destination, Ct));
        await SettleAsync(card.Id);
        Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(destination, Ct));
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
        var claims = await Task.WhenAll(store.ClaimResearchAsync(destination, card.Id, Ct),
            store.ClaimResearchAsync(destination, card.Id, Ct));
        var claim = Assert.Single(claims, x => x is not null);
        Assert.True(await store.FinishResearchAsync(claim!, "complete", "New findings", [], 1, 1, null, Ct));
        Assert.Empty(await store.GetResearchCandidatesAsync(destination, Ct));
        Assert.Equal("off", (await store.GetResearchStatusAsync(destination, other.Id, Ct))!.State);
    }

    [Theory]
    [InlineData("remote-without-marker")]
    [InlineData("prior-work")]
    [InlineData("later-work")]
    [InlineData("second-move")]
    public async Task ProjectTransferRefreshOnPreUpgradeCardsHonoursSourceAndWorkRules(string condition)
    {
        var destination = Path.Combine(root, "website");
        var card = await CardAsync(agent: true);
        await PredateResearchAsync(card.Id);
        if (condition == "remote-without-marker")
            await SqlAsync("UPDATE BoardCards SET RemoteCreated = 1 WHERE Id = $id", ("$id", card.Id));
        if (condition == "prior-work")
            await store.LinkSessionAsync(root, card.Id, "work", null, "base:codex", "codex", "Coder", "manual", Ct);
        await store.EnsureDefaultColumnsAsync(destination, Ct);
        var lanes = await store.GetMoveLanesAsync(null, Ct);
        var lane = lanes.First(x => x.ProjectPath == destination);
        await store.MoveCardAsync(root, card.Id, lane.ColumnId, null, false, Ct, target: new(lane, true));
        if (condition == "later-work")
            await store.LinkSessionAsync(destination, card.Id, "work", null, "base:codex", "codex", "Coder", "manual", Ct);
        if (condition == "second-move")
        {
            var original = lanes.First(x => x.ProjectPath == root);
            await store.MoveCardAsync(destination, card.Id, original.ColumnId, null, false, Ct, target: new(original, false));
            destination = root;
        }
        await SettleAsync(card.Id);
        Assert.Empty(await store.GetResearchCandidatesAsync(destination, Ct));
        Assert.Null(await store.ClaimResearchAsync(destination, card.Id, Ct));
        Assert.False((await store.GetResearchStatusAsync(destination, card.Id, Ct))!.Pending);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ProjectTransferPreservesResearchVersionsAndHonoursRefreshAndStartedWork(bool refresh, bool started)
    {
        var destination = Path.Combine(root, "website");
        var card = await CardAsync();
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.True(await store.FinishResearchAsync(claim, "complete", "Original findings", [], 3, 2, null, Ct));
        if (started)
            await store.LinkSessionAsync(root, card.Id, "prior-work", null, "base:codex", "codex", "Coder", "manual", Ct);
        await store.EnsureDefaultColumnsAsync(destination, Ct);
        var lane = (await store.GetMoveLanesAsync(null, Ct)).First(x => x.ProjectPath == destination);
        await store.MoveCardAsync(root, card.Id, lane.ColumnId, null, false, Ct, target: new(lane, refresh));
        Assert.Equal("Original findings", (await store.GetResearchHistoryAsync(destination, card.Id, 30, Ct))!.Text);
        Assert.Null(await store.ClaimResearchAsync(destination, card.Id, Ct));
        await SettleAsync(card.Id);
        var next = await store.ClaimResearchAsync(destination, card.Id, Ct);
        Assert.Equal(refresh && !started, next is not null);
        if (next is null) return;
        Assert.True(await store.FinishResearchAsync(next, "complete", "Website findings", [], 4, 2, null, Ct));
        var history = await store.GetResearchHistoryAsync(destination, card.Id, 30, Ct);
        Assert.Equal(2, history!.Total);
        Assert.Equal("Website findings", history.Text);
    }

    [Fact]
    public async Task ProjectTransferCancelsAnInFlightAttemptInTheFormerProject()
    {
        var destination = Path.Combine(root, "website");
        var card = await CardAsync();
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        await store.EnsureDefaultColumnsAsync(destination, Ct);
        var lane = (await store.GetMoveLanesAsync(null, Ct)).First(x => x.ProjectPath == destination);
        await store.MoveCardAsync(root, card.Id, lane.ColumnId, null, false, Ct, target: new(lane, false));
        Assert.False(await store.FinishResearchAsync(claim, "complete", "Stale findings", [], 3, 2, null, Ct));
        Assert.Null((await store.GetResearchHistoryAsync(destination, card.Id, 30, Ct))!.Text);
    }
}
