using Microsoft.Data.Sqlite;
using VibeRails.Services.Board;
using VibeRails.Services.Board.Research;
using VibeRails.Services.Git;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services.Board;

[Collection("ProcessEnvIsolation")]
public sealed class BoardResearchTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "board-research-" + Guid.NewGuid().ToString("N"));
    private readonly BoardStore store;
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    public BoardResearchTests()
    {
        Directory.CreateDirectory(root);
        store = new BoardStore($"Data Source={Path.Combine(root, "board.db")};Pooling=False", $"Data Source={Path.Combine(root, "state.db")};Pooling=False");
    }
    private async Task<BoardCardRecord> CardAsync(bool enable = true, bool agent = false)
    {
        await store.EnsureDefaultColumnsAsync(root, Ct);
        var board = (await store.GetBoardsAsync(root, Ct))[0];
        if (enable) await store.SaveResearchSettingsAsync(root, board.Id, true, Ct);
        return await store.CreateCardAsync(root, new(null, "Research me", "Original request", null, "medium", null, [], false,
            AgentMade: agent), Ct);
    }

    [Fact]
    public async Task OptInIncludesFutureHumanAndAgentCards_AndClaimsOnceAcrossConnections()
    {
        var old = await CardAsync(false);
        var oldAgent = await CardAsync(false, agent: true);
        var card = await CardAsync();
        var agent = await CardAsync(agent: true);
        var legacyAgent = await CardAsync(agent: true);
        // An older writer cannot set the new marker, and upgrade never backfills one.
        await using (var db = new SqliteConnection($"Data Source={Path.Combine(root, "board.db")};Pooling=False"))
        {
            await db.OpenAsync(Ct);
            await using var command = db.CreateCommand();
            command.CommandText = "UPDATE BoardCards SET ResearchAgentEligible = NULL WHERE Id = $id";
            command.Parameters.AddWithValue("$id", legacyAgent.Id);
            await command.ExecuteNonQueryAsync(Ct);
        }
        Assert.Equal([card.Id, agent.Id], await store.GetResearchCandidatesAsync(root, Ct));
        if (OperatingSystem.IsWindows())
            Assert.Equal([card.Id, agent.Id], await store.GetResearchCandidatesAsync(root.ToUpperInvariant(), Ct));
        var other = new BoardStore($"Data Source={Path.Combine(root, "board.db")};Pooling=False", $"Data Source={Path.Combine(root, "state.db")};Pooling=False");
        var claims = await Task.WhenAll(store.ClaimResearchAsync(root, card.Id, Ct), other.ClaimResearchAsync(root, card.Id, Ct));
        Assert.Single(claims, c => c is not null);
        Assert.Equal("running", (await store.GetResearchStatusAsync(root, card.Id, Ct))!.State);
        Assert.Equal("off", (await store.GetResearchStatusAsync(root, old.Id, Ct))!.State);
        Assert.Equal("off", (await store.GetResearchStatusAsync(root, oldAgent.Id, Ct))!.State);
        Assert.Equal("off", (await store.GetResearchStatusAsync(root, legacyAgent.Id, Ct))!.State);
        Assert.Equal("queued", (await store.GetResearchStatusAsync(root, agent.Id, Ct))!.State);
        Assert.NotNull(await store.ClaimResearchAsync(root, agent.Id, Ct));
        Assert.Null(await store.ClaimResearchAsync(root + "other", card.Id, Ct));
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
    public async Task HostedCreationsOptInThroughThePortableCreationMarker()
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
            Assert.Equal(eligible ? "queued" : "off", (await store.GetResearchStatusAsync(root, card!.Id, Ct))!.State);
        }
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
        Assert.Equal("Original request", saved.Card.Description);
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
            new("col_shared", "Read-only evidence", "Source", null, "medium", null, [], false, BoardId: shared.Id),
            BoardAuthor.User(), new("log_shared_created", 1, DateTime.UtcNow, BoardId: shared.Id), Ct))!;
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

    [Theory]
    [InlineData("edit")]
    [InlineData("disable")]
    [InlineData("cancel")]
    public async Task LateResultsCannotOverwriteAnEditCancellationOrDisabledSetting(string change)
    {
        var card = await CardAsync();
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        if (change == "edit") await store.AddCommentAsync(root, card.Id, BoardAuthor.User(), "New information", Ct);
        if (change == "disable") await store.SaveResearchSettingsAsync(root, card.BoardId, false, Ct);
        if (change == "cancel") await store.SetResearchActionAsync(root, card.Id, false, Ct);
        Assert.False(await store.IsResearchCurrentAsync(claim, Ct));
        Assert.False(await store.FinishResearchAsync(claim, "complete", "STALE RESEARCH", [], 10, 2, null, Ct));
        Assert.DoesNotContain((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments, c => c.Body.Contains("STALE RESEARCH"));
    }

    [Fact]
    public async Task ConfirmedUsageSurvivesCancellationAndRetryWithoutDoubleCounting()
    {
        var card = await CardAsync();
        var first = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        await store.RecordResearchUsageAsync(first, 20, 5, Ct);
        await store.SetResearchActionAsync(root, card.Id, false, Ct);
        await store.SetResearchActionAsync(root, card.Id, true, Ct);
        var second = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        await store.FinishResearchAsync(first, "cancelled", null, [], 20, 5, "cancelled", Ct);
        await store.FinishResearchAsync(second, "complete", "New research", [], 30, 10, null, Ct);
        await store.FinishResearchAsync(second, "complete", "duplicate", [], 30, 10, null, Ct);
        var status = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal(50, status.InputTokens);
        Assert.Equal(15, status.OutputTokens);
        Assert.Equal("complete", status.State);
        Assert.Single((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments);
    }

    [Fact]
    public async Task PendingResearchBlocksDirectCardLaunchBeforeStartingATerminal()
    {
        var card = await CardAsync();
        var launcher = new BoardLaunchService(store, null!, null!);
        var error = await Assert.ThrowsAsync<BoardConflictException>(() => launcher.LaunchAsync(root, card.Id, "base:codex", Ct));
        Assert.Contains("being researched", error.Message);
        await store.SetResearchActionAsync(root, card.Id, false, Ct);
        Assert.False((await store.GetResearchStatusAsync(root, card.Id, Ct))!.Pending);
    }

    [Fact]
    public async Task FailedProviderIsNotAutomaticallyRetried_ExplicitRetryUsesANewClaim()
    {
        var card = await CardAsync();
        var client = new ScriptedClient((_, _) => throw new IOException("Private upstream error"));
        var service = new BoardResearchService(store, client, null!);
        await service.RunOnceAsync(root, Ct);
        await service.RunOnceAsync(root, Ct);
        Assert.Equal(1, client.Count);
        Assert.Equal("failed", (await store.GetResearchStatusAsync(root, card.Id, Ct))!.State);
        Assert.Equal("unavailable", (await store.GetResearchStatusAsync(root, card.Id, Ct))!.Reason);
        await store.SetResearchActionAsync(root, card.Id, true, Ct);
        await service.RunOnceAsync(root, Ct);
        Assert.Equal(2, client.Count);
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
    public async Task AgentCreatedCardRunsResearchAndSavesTheComment()
    {
        var card = await CardAsync(agent: true);
        var client = new ScriptedClient((request, _) =>
        {
            Assert.Equal(card.Key, request.Card.Key);
            return Task.FromResult(new ResearchResponse([], "Agent card findings", 10, 2));
        });
        await new BoardResearchService(store, client, null!).RunOnceAsync(root, Ct);
        Assert.Equal("complete", (await store.GetResearchStatusAsync(root, card.Id, Ct))!.State);
        Assert.Contains("Agent card findings", Assert.Single((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments).Body);
        Assert.Equal(1, client.Count);
    }

    [Fact]
    public async Task OlderReconcilerCannotCancelAgentResearchButOlderDisableStillCancelsIt()
    {
        var agent = await CardAsync(agent: true);
        var claim = (await store.ClaimResearchAsync(root, agent.Id, Ct))!;
        await using var db = new SqliteConnection($"Data Source={Path.Combine(root, "board.db")};Pooling=False");
        await db.OpenAsync(Ct);
        await using var command = db.CreateCommand();
        // The previous version reconciles only BoardResearchRuns, with its original human-only predicate.
        command.CommandText = """
            UPDATE BoardResearchRuns SET State = 'cancelled', Reason = 'ineligible'
            WHERE State IN ('queued','running') AND CardId IN (SELECT Id FROM BoardCards WHERE ProjectPath = $project COLLATE NOCASE)
                AND NOT EXISTS (
                    SELECT 1 FROM BoardCards c JOIN BoardColumns k ON k.Id = c.ColumnId
                    JOIN BoardResearchSettings s ON s.BoardId = k.BoardId
                    WHERE c.Id = BoardResearchRuns.CardId AND c.DeletedUTC IS NULL AND c.AgentMade = 0
                    AND s.Enabled = 1 AND c.CreatedUTC >= s.EnabledUTC
                    AND (COALESCE(c.RemoteCreated, 0) = 0 OR EXISTS
                        (SELECT 1 FROM BoardComments m WHERE m.CardId = c.Id AND m.Kind = 'created'
                        AND json_valid(m.Changes) AND json_extract(m.Changes, '$.researchEligible.to') = 1))
                    AND NOT EXISTS (SELECT 1 FROM BoardSharedOrigins o WHERE o.BoardId = k.BoardId)
                    AND NOT EXISTS (SELECT 1 FROM BoardJiraConnections j WHERE j.BoardId = k.BoardId)
                    AND NOT EXISTS (SELECT 1 FROM BoardAdoConnections a WHERE a.BoardId = k.BoardId));
            """;
        command.Parameters.AddWithValue("$project", root);
        await command.ExecuteNonQueryAsync(Ct);
        Assert.True(await store.IsResearchCurrentAsync(claim, Ct));
        Assert.Equal("running", (await store.GetResearchStatusAsync(root, agent.Id, Ct))!.State);

        // An old writer can still disable and immediately re-enable research; the trigger
        // persists cancellation even if the new worker never observes the disabled interval.
        command.Parameters.Clear();
        command.CommandText = "UPDATE BoardResearchSettings SET Enabled = 0 WHERE BoardId = $board; UPDATE BoardResearchSettings SET Enabled = 1 WHERE BoardId = $board;";
        command.Parameters.AddWithValue("$board", agent.BoardId);
        await command.ExecuteNonQueryAsync(Ct);
        Assert.False(await store.IsResearchCurrentAsync(claim, Ct));
        var status = (await store.GetResearchStatusAsync(root, agent.Id, Ct))!;
        Assert.Equal("cancelled", status.State);
        Assert.Equal("disabled", status.Reason);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
    }

    [Fact]
    public async Task UnavailablePreflightStopsBeforeSendingCardOrExecutingToolsAndReleasesLaunchGate()
    {
        var card = await CardAsync();
        var client = new ScriptedClient((_, _) => throw new InvalidOperationException("Must not send card")) { Enabled = false };
        await new BoardResearchService(store, client, null!).RunOnceAsync(root, Ct);
        var status = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal(0, client.Count);
        Assert.Equal(1, client.Checks);
        Assert.Equal("failed", status.State);
        Assert.False(status.Pending);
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

    [Theory]
    [InlineData("status", false)]
    [InlineData("candidates", false)]
    [InlineData("claim", false)]
    [InlineData("status", true)]
    public async Task PendingAttemptsLosingEligibilityArePersistentlyCancelled(string entry, bool running)
    {
        var card = await CardAsync();
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        await store.RecordResearchUsageAsync(claim, 20, 5, Ct);
        if (!running)
        {
            await store.FinishResearchAsync(claim, "failed", null, [], 20, 5, "unavailable", Ct);
            await store.SetResearchActionAsync(root, card.Id, true, Ct);
        }
        var other = await store.CreateBoardAsync(root, "No research", Ct);
        var lane = (await store.GetColumnsAsync(root, Ct, other.Id))[0];
        await store.MoveCardAsync(root, card.Id, lane.Id, null, Ct);
        if (entry == "status") Assert.False((await store.GetResearchStatusAsync(root, card.Id, Ct))!.Pending);
        if (entry == "candidates") Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        if (entry == "claim") Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
        await store.MoveCardAsync(root, card.Id, card.ColumnId, null, Ct);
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

    private sealed class ScriptedClient(Func<ResearchRequest, CancellationToken, Task<ResearchResponse>> next) : IBoardResearchClient
    {
        public int Count { get; private set; }
        public int Checks { get; private set; }
        public bool Enabled { get; init; } = true;
        public string AccountFingerprint() => "account";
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
