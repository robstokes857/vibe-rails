using VibeRails.Services.Board;
using VibeRails.Services.Board.Research;
using Xunit;

namespace Tests.Services.Board;

public sealed partial class BoardResearchTests
{
    private static ResearchResponse Calls(int step, int count, int tokens = 1) =>
        new(Enumerable.Range(1, count).Select(i =>
            new ResearchCall($"read-{step}-{i}", "read_card", """{"key":"missing"}""")).ToArray(), null, tokens, 0);

    [Fact]
    public async Task NegotiatedAttemptPinsItsLimitsAndCompletesTwelveRoundsAndThirtyTwoCalls()
    {
        var card = await CardAsync();
        var budget = new ResearchBudget(12, 32, 180_000);
        var requests = new List<ResearchRequest>();
        var steps = new List<BoardResearchProgress>();
        ScriptedClient? client = null;
        client = new ScriptedClient(async (request, _) =>
        {
            steps.Add((await ProgressAsync(card))!);
            requests.Add(request with { Turns = [.. request.Turns] });
            client!.Budget = null; // A cache expiry between steps must not change the wire contract.
            var step = request.Step!.Value;
            return step == 13 ? new ResearchResponse([], "Complete", 5, 3) : Calls(step, step <= 8 ? 3 : 2, 20_000);
        }) { Budget = budget };
        await new BoardResearchService(store, client, null!).RunOnceAsync(root, Ct);
        Assert.Equal(Enumerable.Range(1, 13), steps.Select(p => p.Step!.Value));
        Assert.NotNull(Assert.Single(steps.Select(p => p.StartedUtc).Distinct()));
        Assert.All(requests, r => Assert.Equal(budget, r.Budget));
        Assert.Equal(32, requests.Last().Turns.Sum(t => t.Results.Count));
        Assert.Equal(12, requests.Last().Turns.Count);
        var status = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal(("complete", 240_005, 3), (status.State, status.InputTokens, status.OutputTokens));
    }

    [Theory]
    [InlineData("legacy", 7)]
    [InlineData("turns", 3)]
    [InlineData("calls", 2)]
    [InlineData("transcript", 2)]
    [InlineData("tokens", 1)]
    public async Task OverBudgetToolBatchesNeverGetAnotherStep(string limit, int expectedSteps)
    {
        var card = await CardAsync();
        var client = new ScriptedClient((r, _) =>
            Task.FromResult(Calls(r.Step!.Value, 1, limit == "tokens" ? 300_001 : 1)))
        {
            Budget = limit switch
            {
                "legacy" => null,
                "turns" => new(2, 16, 100_000),
                "calls" => new(12, 1, 180_000),
                "transcript" => new(12, 32, 8_000),
                _ => new(12, 32, 180_000)
            }
        };
        await new BoardResearchService(store, client, null!).RunOnceAsync(root, Ct);
        Assert.Equal(expectedSteps, client.Count);
        Assert.Empty((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments);
        Assert.Equal("retry", (await store.GetResearchStatusAsync(root, card.Id, Ct))!.Reason);
    }

    [Fact]
    public async Task ProgressRenewsOnlyAnUnexpiredExtendedClaimAndKeepsTheElapsedClock()
    {
        var card = await CardAsync();
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))! with { RenewLease = true };
        Task AgeLease(int minutes) => SqlAsync("UPDATE BoardResearchRuns SET StartedUTC = $at WHERE CardId = $id",
            ("$at", Ago(TimeSpan.FromMinutes(minutes))), ("$id", card.Id));
        await AgeLease(4);
        var started = (await ProgressAsync(card))!.StartedUtc;
        Assert.True(await store.ReportResearchStepAsync(claim, 5, 2, Ct));
        await AgeLease(3);
        Assert.True(await store.ReportResearchStepAsync(claim, 9, 3, Ct));
        Assert.Equal(new BoardResearchProgress("running", StartedUtc: started, Step: 9, SourceCount: 3), await ProgressAsync(card));
        Assert.True(await store.IsResearchCurrentAsync(claim, Ct));
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));

        // Simulate a crashed worker, then a late step from that worker before and after a reclaim.
        await AgeLease(6);
        Assert.False(await store.ReportResearchStepAsync(claim, 10, 4, Ct));
        Assert.False(await store.IsResearchCurrentAsync(claim, Ct));
        var retry = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.False(await store.ReportResearchStepAsync(claim, 11, 5, Ct));
        Assert.NotEqual(started, (await ProgressAsync(card))!.StartedUtc);
        Assert.Null((await ProgressAsync(card))!.Step);
        await AgeLease(4);
        Assert.True(await store.ReportResearchStepAsync(retry, 1, 0, Ct));
        Assert.True((await ProgressAsync(card))!.StartedUtc < DateTime.UtcNow.AddMinutes(-3));
    }

    [Theory]
    [InlineData(1, 150_000, 4)]
    [InlineData(6, 150_000, 4)]
    [InlineData(12, 300_000, 8)]
    [InlineData(16, 400_000, 10)]
    public void LocalSafeguardsScaleWithTheNegotiatedRounds(int turns, int tokens, int minutes)
    {
        var budget = new ResearchBudget(turns, 32, 180_000);
        Assert.Equal(tokens, budget.MaxTokens);
        Assert.Equal(TimeSpan.FromMinutes(minutes), budget.Deadline);
    }

    [Fact]
    public async Task ExtraLinkProposalsCannotPreventSavingLongerResearch()
    {
        var card = await CardAsync();
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        var tools = new BoardResearchTools(store, null!, claim);
        for (var i = 0; i <= BoardResearchLink.MaxCount; i++)
        {
            var related = await CardAsync(agent: true);
            await tools.ExecuteAsync(new($"read-{i}", "read_card", "{\"key\":\"" + related.Key + "\"}"), Ct);
            var output = await tools.ExecuteAsync(new($"link-{i}", "link_card", "{\"key\":\"" + related.Key + "\",\"reason\":\"Related\"}"), Ct);
            if (i == BoardResearchLink.MaxCount) Assert.Contains("limit", output);
        }
        Assert.Equal(BoardResearchLink.MaxCount, tools.Links.Count);
        Assert.True(await store.FinishResearchAsync(claim, "complete", "Findings", tools.Links, 1, 1, null, Ct));
    }
}
