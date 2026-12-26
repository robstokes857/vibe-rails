using Serilog.Events;
using TokenSaver;
using VibeRails.Utils;

namespace VibeRails.Services.Board.Research;

/// <summary>
/// Research runs only in the open root backend. The store decides when an attempt is due (VIBE-402): a
/// failed attempt is tried once more after a minute, but a provider call itself is never replayed.
/// </summary>
public sealed class BoardResearchService(IBoardStore store, IBoardResearchClient client, BoardSearchService search,
    BoardResearchLog? log = null, ILlmProxySettingsService? proxy = null, DesktopFlags? flags = null,
    IServiceScopeFactory? scopes = null)
{
    private readonly BoardResearchLog write = log ?? BoardResearchClient.FileLog;
    private readonly SemaphoreSlim wake = new(0);

    /// <summary>Skips the rest of the displayed countdown for an existing attempt.</summary>
    public Task<BoardResearchStatus?> SendNowAsync(string projectPath, string card, DateTime dueUtc, CancellationToken ct) =>
        QueueAsync(() => store.SendResearchNowAsync(projectPath, card, dueUtc, ct));

    /// <summary>Queues a fresh research round for the saved card, including a retry after a final failure.</summary>
    public Task<BoardResearchStatus?> RequestAsync(string projectPath, string card, string requestToken, CancellationToken ct) =>
        QueueAsync(() => store.RequestResearchAsync(projectPath, card, requestToken, ct));

    // Wake the worker after commit. The browser connection never owns a provider request.
    private async Task<BoardResearchStatus?> QueueAsync(Func<Task<BoardResearchStatus?>> enqueue)
    {
        if (client.AccountFingerprint() is null)
            throw new BoardConflictException("Link your viberails.ai account to research cards.");
        var status = await enqueue();
        if (status is not null) wake.Release();
        return status;
    }

    internal Task WaitForNextPassAsync(CancellationToken ct) => wake.WaitAsync(TimeSpan.FromSeconds(5), ct);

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

    /// <summary>One attempt's running result: what is stored when it ends, and the detail only the log gets.</summary>
    private sealed class Attempt(BoardResearchClaim claim)
    {
        public readonly long Started = System.Diagnostics.Stopwatch.GetTimestamp();
        public readonly string Label = $"{claim.Card.Key} ({claim.Card.Id}) attempt {claim.RunId}";
        public ResearchBudget? Negotiated { get; private set; }
        public ResearchBudget Limits => Negotiated ?? ResearchBudget.Legacy;
        public int InputTokens, OutputTokens, Rounds;
        public string State = "failed";
        public string? Brief;
        public string? Reason = "unavailable";
        public string? Detail;

        public BoardResearchClaim ApplyBudget(ResearchBudget? budget, CancellationTokenSource deadline)
        {
            if (budget is { IsValid: false }) throw new InvalidOperationException("Invalid research limits.");
            Negotiated = budget;
            if (Limits.Deadline <= ResearchBudget.Legacy.Deadline) return claim;
            var remaining = Limits.Deadline - System.Diagnostics.Stopwatch.GetElapsedTime(Started);
            deadline.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            return claim with { RenewLease = true };
        }

        public void End(string? reason, string? detail = null) { Reason = reason; Detail = detail; }

        public string Outcome(bool saved) =>
            $"[BoardResearch] {Label} ended {(saved ? State : "stale (card, research or attempt changed)")}"
            + (saved && Reason is not null ? $", reason {Reason}" : "") + (Detail is null ? "" : $": {Detail}")
            + $". {Rounds} provider step(s), {InputTokens} input / {OutputTokens} output tokens, "
            + $"{System.Diagnostics.Stopwatch.GetElapsedTime(Started).TotalSeconds:0.0} s.";
    }

    private async Task ResearchAsync(BoardResearchClaim claim, CancellationToken ct)
    {
        var attempt = new Attempt(claim);
        write(LogEventLevel.Information, $"[BoardResearch] Researching {attempt.Label}.");
        var tools = new BoardResearchTools(store, search, claim);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ResearchBudget.Legacy.Deadline);
        using var monitorStop = new CancellationTokenSource();
        var fingerprint = client.AccountFingerprint();
        var monitor = WatchAsync(claim, fingerprint, deadline, monitorStop.Token);
        try
        {
            if (fingerprint is null) attempt.End("account_required", "no linked account with remote access");
            else if (!await client.IsEnabledAsync(fingerprint, deadline.Token))
                attempt.End("unavailable", "the availability check did not allow research");
            else
            {
                claim = attempt.ApplyBudget(client.GetBudget(fingerprint), deadline);
                await RunStepsAsync(attempt, claim, tools, fingerprint, deadline.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Failed either way, so an attempt cut short by a closing backend gets the same one retry.
            attempt.End("interrupted", ct.IsCancellationRequested ? "the backend is stopping"
                : "stopped by the deadline, a large description change, a research edit, lost eligibility or an account change");
        }
        // The stored reason stays generic; the outcome line and the client's request/response lines carry the detail.
        catch (Exception ex) { attempt.End("unavailable", $"{ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            await monitorStop.CancelAsync();
            await monitor;
            using var saveDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var saved = await store.FinishResearchAsync(claim, attempt.State, attempt.Brief, tools.Links,
                attempt.InputTokens, attempt.OutputTokens, attempt.Reason, saveDeadline.Token);
            write(saved && attempt.State == "complete" ? LogEventLevel.Information : LogEventLevel.Warning, attempt.Outcome(saved));
        }
    }

    private async Task RunStepsAsync(Attempt attempt, BoardResearchClaim claim, BoardResearchTools tools, string fingerprint, CancellationToken ct)
    {
        var limits = attempt.Limits;
        var transcriptChars = 0;
        var turns = new List<ResearchTurn>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var card = new ResearchCard(claim.Card.Key, claim.Card.Title,
            BoardResearchTools.Bound(claim.Card.Description, 30_000), claim.Card.Type);
        tools.Enhanced = client.SupportsSources(fingerprint);
        var sources = tools.Enhanced
            ? await BoardResearchSources.PrepareAsync(store, claim.Card, tools, proxy, flags, scopes, write, ct)
            : null;
        for (var round = 0; round <= limits.MaxTurns; round++)
        {
            ct.ThrowIfCancellationRequested();
            if (!client.CanContinue(fingerprint)) { attempt.End("access_revoked"); return; }
            if (!await store.IsResearchCurrentAsync(claim, ct)) { attempt.End("card_changed"); return; }
            if (!await store.ReportResearchStepAsync(claim, round + 1, tools.Sources.Count, ct))
            { attempt.End("card_changed"); return; }
            attempt.Rounds = round + 1;
            var response = await client.StepAsync(fingerprint, new(card, turns, claim.RunId, round + 1)
                { Sources = sources, Budget = attempt.Negotiated }, ct);
            attempt.InputTokens += response.InputTokens;
            attempt.OutputTokens += response.OutputTokens;
            using (var usageDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                await store.RecordResearchUsageAsync(claim, attempt.InputTokens, attempt.OutputTokens, usageDeadline.Token);
            if (response.Brief is { Length: > 0 })
            {
                attempt.Brief = ComposeBrief(response.Brief, tools);
                attempt.State = "complete";
                attempt.End(null);
                return;
            }
            if (!limits.AllowsBatch(round, ids.Count, transcriptChars, attempt.InputTokens + attempt.OutputTokens, response.Calls.Count))
            { attempt.End("budget_reached"); return; }
            var results = await ExecuteCallsAsync(response.Calls, ids, claim, tools, fingerprint, ct);
            if (results is null) { attempt.End("card_changed"); return; }
            transcriptChars += response.Calls.Sum(call => call.Arguments.Length) + results.Sum(result => result.Output.Length);
            turns.Add(new(response.Calls, results));
        }
    }

    /// <summary>Runs one round's tool calls, or returns null when the card changed part way.</summary>
    private async Task<List<ResearchResult>?> ExecuteCallsAsync(IReadOnlyList<ResearchCall> calls, HashSet<string> ids,
        BoardResearchClaim claim, BoardResearchTools tools, string fingerprint, CancellationToken ct)
    {
        var results = new List<ResearchResult>();
        foreach (var call in calls)
        {
            if (call?.Arguments is not { Length: <= ResearchBudget.MaxArguments } || !ids.Add(call.Id))
                throw new InvalidOperationException("Invalid or repeated tool call.");
            if (!client.CanContinue(fingerprint)) return null;
            ct.ThrowIfCancellationRequested();
            if (!await store.IsResearchCurrentAsync(claim, ct)) return null;
            results.Add(new(call.Id, await tools.ExecuteAsync(call, ct)));
        }
        return results;
    }

    private static string ComposeBrief(string brief, BoardResearchTools tools) => BoardResearchTools.Bound(brief + "\n\nSources read:\n"
        + (tools.Sources.Count == 0 ? "No sources could be verified." : string.Join('\n', tools.Sources.Select(s => "- " + s)))
        + (tools.Links.Count == 0 ? "" : "\n\nRelated cards:\n" + string.Join('\n', tools.Links.Select(l => "- " + l.Reason))), 19_000);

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
public sealed class BoardResearchJob(BoardResearchService service) : BackgroundService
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
            // Serilog, not ILogger: the host clears MEL providers, so an ILogger warning never reached a file.
            catch (Exception ex) { Serilog.Log.Warning(ex, "[BoardResearch] Card research could not finish a pass."); }
            try { await service.WaitForNextPassAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
