using VibeRails.Utils;

namespace VibeRails.Services.Board.Research;

/// <summary>Research runs only in the open root backend. An uncertain provider call is never retried automatically.</summary>
public sealed class BoardResearchService(IBoardStore store, IBoardResearchClient client, BoardSearchService search)
{
    /// <summary>Claims and researches at most one eligible card in this project.</summary>
    public async Task RunOnceAsync(string projectPath, CancellationToken ct)
    {
        foreach (var id in await store.GetResearchCandidatesAsync(projectPath, ct))
        {
            var claim = await store.ClaimResearchAsync(projectPath, id, ct);
            if (claim is null) continue;
            await ResearchAsync(claim, ct);
            break; // one card at a time per root, with database claims across roots
        }
    }

    private async Task ResearchAsync(BoardResearchClaim claim, CancellationToken ct)
    {
        var inputTokens = 0;
        var outputTokens = 0;
        var state = "failed";
        string? brief = null;
        string? reason = "unavailable";
        var tools = new BoardResearchTools(store, search, claim);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        using var monitorStop = new CancellationTokenSource();
        var fingerprint = client.AccountFingerprint();
        var monitor = WatchAsync(claim, fingerprint, deadline, monitorStop.Token);
        try
        {
            if (fingerprint is null) { reason = "account_required"; return; }
            if (!await client.IsEnabledAsync(fingerprint, deadline.Token)) { reason = "unavailable"; return; }
            var turns = new List<ResearchTurn>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var card = new ResearchCard(claim.Card.Key, claim.Card.Title,
                BoardResearchTools.Bound(claim.Card.Description, 30_000), claim.Card.Type);
            for (var round = 0; round <= 6; round++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (!await store.IsResearchCurrentAsync(claim, deadline.Token)) { reason = "card_changed"; return; }
                var response = await client.StepAsync(fingerprint, new(card, turns), deadline.Token);
                inputTokens += response.InputTokens;
                outputTokens += response.OutputTokens;
                using (var usageDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    await store.RecordResearchUsageAsync(claim, inputTokens, outputTokens, usageDeadline.Token);
                if (response.Brief is { Length: > 0 })
                {
                    brief = response.Brief + "\n\nSources read:\n"
                        + (tools.Sources.Count == 0 ? "No sources could be verified." : string.Join('\n', tools.Sources.Select(s => "- " + s)))
                        + (tools.Links.Count == 0 ? "" : "\n\nRelated cards:\n" + string.Join('\n', tools.Links.Select(l => "- " + l.Reason)));
                    brief = BoardResearchTools.Bound(brief, 19_000);
                    state = "complete"; reason = null; return;
                }
                if (round == 6 || response.Calls.Count == 0 || ids.Count + response.Calls.Count > 16
                    || inputTokens + outputTokens > 150_000) { reason = "budget_reached"; return; }
                var results = new List<ResearchResult>();
                foreach (var call in response.Calls)
                {
                    if (call is null || !ids.Add(call.Id)) throw new InvalidOperationException("Repeated tool call.");
                    deadline.Token.ThrowIfCancellationRequested();
                    if (!await store.IsResearchCurrentAsync(claim, deadline.Token)) { reason = "card_changed"; return; }
                    results.Add(new(call.Id, await tools.ExecuteAsync(call, deadline.Token)));
                }
                turns.Add(new(response.Calls, results));
            }
        }
        catch (OperationCanceledException) { state = ct.IsCancellationRequested ? "cancelled" : "failed"; reason = "interrupted"; }
        catch (Exception) { reason = "unavailable"; } // never persist provider bodies, file text or credentials as diagnostics
        finally
        {
            await monitorStop.CancelAsync();
            await monitor;
            using var saveDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await store.FinishResearchAsync(claim, state, brief, tools.Links, inputTokens, outputTokens, reason, saveDeadline.Token);
        }
    }

    private async Task WatchAsync(BoardResearchClaim claim, string? fingerprint, CancellationTokenSource run, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                if (fingerprint is null || !client.CanContinue(fingerprint) || !await store.IsResearchCurrentAsync(claim, ct))
                { await run.CancelAsync(); return; }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception) { await run.CancelAsync(); }
    }
}

/// <summary>No daemon: the open root's ordinary hosted-service lifetime owns research.</summary>
public sealed class BoardResearchJob(BoardResearchService service, ILogger<BoardResearchJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await service.RunOnceAsync(ParserConfigs.GetRootPath(), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception) { logger.LogWarning("Card research could not finish a pass."); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
