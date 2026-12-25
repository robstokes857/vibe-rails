using VibeRails.Services.Board;
using VibeRails.Services.Board.Research;
using Xunit;

namespace Tests.Services.Board;

public sealed partial class BoardResearchTests
{
    [Fact]
    public async Task OnDemandResearchAdmitsOnlyTheSelectedOlderCardAndOnlyOnceAcrossWindows()
    {
        var card = await CardAsync();
        var other = await CardAsync();
        await PredateResearchAsync(card.Id);
        await PredateResearchAsync(other.Id);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        var status = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal("off", status.State);
        Assert.NotNull(status.RequestToken);
        Assert.Null(await store.RequestResearchAsync(root + "-other", card.Id, status.RequestToken, Ct));

        async Task<BoardResearchStatus?> RequestAsync()
        {
            try { return await store.RequestResearchAsync(root, card.Id, status.RequestToken, Ct); }
            catch (BoardConflictException) { return null; }
        }
        var replies = await Task.WhenAll(Task.Run(RequestAsync, Ct), Task.Run(RequestAsync, Ct));
        var accepted = Assert.Single(replies, reply => reply is not null)!;
        Assert.Equal(new BoardResearchProgress("queued"), accepted.Progress);
        Assert.Null(accepted.RequestToken);
        Assert.Equal(accepted.Progress, await ProgressAsync(card));
        Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(root, Ct));

        var claims = await Task.WhenAll(store.ClaimResearchAsync(root, card.Id, Ct), store.ClaimResearchAsync(root, card.Id, Ct));
        var claim = Assert.Single(claims, c => c is not null)!;
        Assert.Null((await store.GetResearchStatusAsync(root, card.Id, Ct))!.RequestToken);
        await Assert.ThrowsAsync<BoardConflictException>(() => store.RequestResearchAsync(root, card.Id, status.RequestToken, Ct));
        Assert.True(await store.FinishResearchAsync(claim, "complete", "First findings", [], 1, 2, null, Ct));
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        Assert.Null(await ProgressAsync(other));
    }

    [Fact]
    public async Task RetryingAnExhaustedRoundWakesTheWorkerAndAllowsOneMoreAutomaticRetry()
    {
        var card = await CardAsync();
        var client = new ScriptedClient((_, _) => throw new IOException("Offline"));
        var service = new BoardResearchService(store, client, null!);
        await service.RunOnceAsync(root, Ct);
        await EndedLongAgoAsync(card.Id);
        await service.RunOnceAsync(root, Ct);
        var failed = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal("failed", failed.State);
        Assert.NotNull(failed.RequestToken);
        var unlinked = new BoardResearchService(store, new ScriptedClient((_, _) => throw new InvalidOperationException()) { Account = null }, null!);
        await Assert.ThrowsAsync<BoardConflictException>(() => unlinked.RequestAsync(root, card.Id, failed.RequestToken, Ct));
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));

        var wake = service.WaitForNextPassAsync(Ct);
        await service.RequestAsync(root, card.Id, failed.RequestToken, Ct);
        await wake.WaitAsync(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(2, client.Count);
        await service.RunOnceAsync(root, Ct);
        var retry = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.True(retry.Progress!.Retry);
        Assert.NotNull(retry.Progress.DueUtc);
        Assert.Null(retry.RequestToken);
        await service.RunOnceAsync(root, Ct);
        Assert.Equal(3, client.Count);
        await EndedLongAgoAsync(card.Id);
        await service.RunOnceAsync(root, Ct);
        await EndedLongAgoAsync(card.Id);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        Assert.Equal(4, client.Count);
        var exhausted = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal("failed", exhausted.State);
        Assert.NotNull(exhausted.RequestToken);
        // The saved card is unchanged, but a delayed click from the earlier failure is stale.
        await Assert.ThrowsAsync<BoardConflictException>(() => service.RequestAsync(root, card.Id, failed.RequestToken, Ct));
    }

    [Fact]
    public async Task RefreshingUnchangedResearchPreservesHistoryThroughFailureAndAppendsOnSuccess()
    {
        var card = await CardAsync();
        var first = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.True(await store.FinishResearchAsync(first, "complete", "Original", [], 1, 2, null, Ct));
        var original = (await store.GetResearchHistoryAsync(root, card.Id, 1, Ct))!.Latest!;
        var complete = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.NotNull(complete.RequestToken);
        await store.RequestResearchAsync(root, card.Id, complete.RequestToken, Ct);
        var refresh = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.Equal(original.Id, refresh.ExpectedLatestId);
        Assert.Equal(original, (await store.GetResearchHistoryAsync(root, card.Id, 1, Ct))!.Latest);
        Assert.True(await store.FinishResearchAsync(refresh, "failed", null, [], 3, 4, "unavailable", Ct));
        var deadline = (await ProgressAsync(card))!.DueUtc!.Value;
        await store.SendResearchNowAsync(root, card.Id, deadline, Ct);
        var retry = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.True(await store.FinishResearchAsync(retry, "failed", null, [], 5, 6, "unavailable", Ct));
        Assert.Equal(original, Assert.Single((await store.GetResearchHistoryAsync(root, card.Id, 10, Ct))!.Versions));

        var failed = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.NotNull(failed.RequestToken);
        await store.RequestResearchAsync(root, card.Id, failed.RequestToken, Ct);
        var next = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.True(await store.FinishResearchAsync(next, "complete", "Fresh", [], 7, 8, null, Ct));
        var history = (await store.GetResearchHistoryAsync(root, card.Id, 10, Ct))!;
        Assert.Equal(new[] { "Original", "Fresh" }, history.Versions.Select(v => v.Text));
        Assert.Equal(16, (await store.GetResearchStatusAsync(root, card.Id, Ct))!.InputTokens);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("work")]
    [InlineData("remote-without-marker")]
    [InlineData("short")]
    public async Task ManualRequestsRecheckTheSavedCardAtSubmissionAndClaim(string change)
    {
        var card = await CardAsync();
        await PredateResearchAsync(card.Id);
        var token = (await store.GetResearchStatusAsync(root, card.Id, Ct))!.RequestToken;
        Assert.NotNull(token);
        await store.RequestResearchAsync(root, card.Id, token, Ct);
        if (change == "edit") await store.UpdateCardAsync(root, card.Id, new(Title: "New title"), Ct);
        if (change == "work") await store.LinkSessionAsync(root, card.Id, "work", null, "base:codex", "codex", "Coder", "manual", Ct);
        if (change == "remote-without-marker") await SqlAsync("UPDATE BoardCards SET RemoteCreated = 1 WHERE Id = $id", ("$id", card.Id));
        if (change == "short") await store.UpdateCardAsync(root, card.Id, new(Description: "   Only a few words    "), Ct);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
        var current = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.False(current.Pending);
        if (change == "edit") Assert.NotNull(current.RequestToken);
        else Assert.Null(current.RequestToken);
        await Assert.ThrowsAsync<BoardConflictException>(() => store.RequestResearchAsync(root, card.Id, token, Ct));
    }
}
