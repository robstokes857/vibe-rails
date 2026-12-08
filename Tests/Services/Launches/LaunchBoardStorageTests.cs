using Microsoft.Data.Sqlite;
using Moq;
using VibeRails.Launches;
using VibeRails.Data.Sqlite;
using VibeRails.Services.Board;
using VibeRails.Services.Jobs;
using VibeRails.Services.Launches;
using Xunit;

namespace Tests.Services.Launches;

public sealed class LaunchBoardStorageTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "viberails-launch-board-" + Guid.NewGuid().ToString("N"));
    private readonly BoardStore board;
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    public LaunchBoardStorageTests()
    {
        Directory.CreateDirectory(root);
        board = new BoardStore($"Data Source={Path.Combine(root, "board.db")};Pooling=False", $"Data Source={Path.Combine(root, "state.db")};Pooling=False");
    }

    [Fact]
    public async Task PendingResearchDefersLaneWorkWithoutConsumingItsEntry()
    {
        var runs = new LaunchStore($"Data Source={Path.Combine(root, "launches.db")};Pooling=False");
        var launches = new LaunchService(runs, Mock.Of<IAutomationScriptService>(), board);
        var preset = (await launches.SavePresetAsync(null, new("After research", "", "codex", InitialPrompt: "Work"), Ct)).Preset;
        await board.EnsureDefaultColumnsAsync(root, Ct);
        var lane = (await board.GetColumnsAsync(root, Ct))[0];
        await board.SaveResearchSettingsAsync(root, lane.BoardId, true, Ct);
        await board.SaveLaunchLaneAsync(root, lane.Id, new([new(preset.Id, "preset")], 0), Ct);
        var card = await board.CreateCardAsync(root, new(lane.Id, "New card", "", null, "medium", null, [], false), Ct);
        await using (var db = new SqliteConnection($"Data Source={Path.Combine(root, "board.db")};Pooling=False"))
        {
            await db.OpenAsync(Ct);
            await using var due = db.CreateCommand();
            due.CommandText = "UPDATE BoardLaunchEvents SET DueUnixMs = 1;";
            await due.ExecuteNonQueryAsync(Ct);
        }
        var workflow = new BoardLaunchWorkflow(board, runs, launches, null!);
        await workflow.TickAsync(Ct);
        Assert.Null(Assert.Single(await board.GetLaunchEventsAsync(root, card.Id, Ct)).RunId);
        await board.SetResearchActionAsync(root, card.Id, false, Ct);
        await workflow.TickAsync(Ct);
        Assert.NotNull(Assert.Single(await board.GetLaunchEventsAsync(root, card.Id, Ct)).RunId);
    }

    [Fact]
    public async Task PendingResearchBlocksManualEnqueueAndRechecksAtExecution()
    {
        var runs = new LaunchStore($"Data Source={Path.Combine(root, "launches.db")};Pooling=False");
        var launches = new LaunchService(runs, Mock.Of<IAutomationScriptService>(), board);
        var preset = (await launches.SavePresetAsync(null, new("After research", "", "codex", InitialPrompt: "Work"), Ct)).Preset;
        await board.EnsureDefaultColumnsAsync(root, Ct);
        var lane = (await board.GetColumnsAsync(root, Ct))[0];
        await board.SaveResearchSettingsAsync(root, lane.BoardId, true, Ct);
        var card = await board.CreateCardAsync(root, new(lane.Id, "New card", "", null, "medium", null, [], false), Ct);
        var workflow = new BoardLaunchWorkflow(board, runs, launches, null!);
        var error = await Assert.ThrowsAsync<LaunchConflictException>(() => workflow.EnqueueCardAsync(root, card.Id, new(preset.Id), Ct));
        Assert.Contains("being researched", error.Message);
        await board.SetResearchActionAsync(root, card.Id, false, Ct);
        var run = (await workflow.EnqueueCardAsync(root, card.Id, new(preset.Id), Ct))!;
        await LaunchBoardValidation.ValidateAsync(board, run, Ct);
        await board.SetResearchActionAsync(root, card.Id, true, Ct);
        var blocked = await Assert.ThrowsAsync<LaunchValidationException>(() => LaunchBoardValidation.ValidateAsync(board, run, Ct));
        Assert.Contains("being researched", blocked.Message);
        await board.SetResearchActionAsync(root, card.Id, false, Ct);
        await LaunchBoardValidation.ValidateAsync(board, run, Ct);
    }

    [Fact]
    public async Task CardTypesFilterEachStepOnCreationAndReentryAndMatchMovePreviews()
    {
        await board.EnsureDefaultColumnsAsync(root, Ct);
        var columns = await board.GetColumnsAsync(root, Ct);
        var lane = columns[1];
        var typesWithCode = BoardCardTypes.All.Where(type => type != BoardCardTypes.ResearchSpike).ToArray();
        await board.SaveLaunchLaneAsync(root, lane.Id, new([
            new("code", "action", CardTypes: typesWithCode), new("disabled", "preset", CardTypes: []),
            new("everyone", "preset"), new("research", "action", CardTypes: [BoardCardTypes.ResearchSpike])], 0), Ct);
        var service = new BoardService(board, Mock.Of<IBoardCommitService>(), new NullBoardLiveSessionProbe());
        foreach (var type in BoardCardTypes.All)
        {
            string[] expected = type == BoardCardTypes.ResearchSpike ? ["everyone", "research"] : ["code", "everyone"];
            var card = await board.CreateCardAsync(root, new(lane.Id, type, "", null, "medium", null, [], false, Type: type), Ct);
            Assert.Equal(expected, (await board.GetLaunchEventsAsync(root, card.Id, Ct)).Select(e => e.DefinitionId));
            await board.MoveCardAsync(root, card.Id, columns[0].Id, null, false, Ct);
            var preview = await service.PreviewMoveAsync(root, card.Id, lane.Id, cancellationToken: Ct);
            Assert.Equal(expected, preview!.Automations.Select(a => a.DefinitionId));
            var move = await service.MoveCardAsync(root, card.Id, new BoardCardMoveRequest(lane.Id), Ct);
            Assert.Equal(expected, move!.LaneEntry.Automations.Select(a => a.DefinitionId));
            Assert.Equal(expected, (await board.GetLaunchEventsAsync(root, card.Id, Ct)).Where(e => e.Current).Select(e => e.DefinitionId));
        }
    }

    [Fact]
    public async Task CardTypeUpgradeDefaultsExistingStepsAndPreservesFiltersOnOlderWrites()
    {
        await board.EnsureDefaultColumnsAsync(root, Ct);
        var lane = (await board.GetColumnsAsync(root, Ct))[0];
        await board.SaveLaunchLaneAsync(root, lane.Id, new([new("check", "action")], 0), Ct);
        var dbPath = $"Data Source={Path.Combine(root, "board.db")};Pooling=False";
        await using var db = new SqliteConnection(dbPath);
        await db.OpenAsync(Ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            DROP TABLE BoardLaunchCardTypeFilters;
            DELETE FROM SchemaMigrations WHERE Component='board-launches' AND Version=2;
            """;
        await cmd.ExecuteNonQueryAsync(Ct);
        var upgraded = new BoardStore(dbPath, $"Data Source={Path.Combine(root, "state.db")};Pooling=False");
        var original = (await upgraded.GetLaunchLaneAsync(root, lane.Id, Ct))!;
        Assert.Equal(BoardCardTypes.All, Assert.Single(original.Selections).CardTypes);
        var spike = await upgraded.CreateCardAsync(root, new(lane.Id, "Research", "", null, "medium", null, [], false, Type: BoardCardTypes.ResearchSpike), Ct);
        Assert.Single(await upgraded.GetLaunchEventsAsync(root, spike.Id, Ct));
        await upgraded.SaveLaunchLaneAsync(root, lane.Id, new([new("check", "action", CardTypes: ["bug"])], original.Revision), Ct);
        // Independent old binaries delete/reinsert the whole order and use the original five-column insert.
        cmd.CommandText = """
            DELETE FROM BoardLaunchSelections WHERE ColumnId=$lane;
            INSERT INTO BoardLaunchSelections VALUES($lane,0,'check','action','result');
            """;
        cmd.Parameters.AddWithValue("$lane", lane.Id);
        await cmd.ExecuteNonQueryAsync(Ct);
        var saved = await upgraded.SaveLaunchLaneAsync(root, lane.Id, new([new("check", "action")], original.Revision + 1), Ct);
        Assert.Equal(new[] { "bug" }, Assert.Single(saved!.Selections).CardTypes);
        var nextSpike = await upgraded.CreateCardAsync(root, new(lane.Id, "Next", "", null, "medium", null, [], false, Type: BoardCardTypes.ResearchSpike), Ct);
        Assert.Empty(await upgraded.GetLaunchEventsAsync(root, nextSpike.Id, Ct));
        Assert.Single(await upgraded.GetLaunchEventsAsync(root, spike.Id, Ct));
        await Assert.ThrowsAsync<BoardValidationException>(() => upgraded.SaveLaunchLaneAsync(root, lane.Id,
            new([new("check", "action", CardTypes: ["unknown"])], saved.Revision), Ct));
    }

    [Fact]
    public async Task LaneEntriesRetainOrderAndMoveSkipIsAtomic()
    {
        await board.EnsureDefaultColumnsAsync(root, Ct);
        var columns = await board.GetColumnsAsync(root, Ct);
        var lane = columns[1];
        await board.SaveLaunchLaneAsync(root, lane.Id, new([new("preset_a", "preset", "review"), new("action_b", "action")], 0), Ct);
        var card = await board.CreateCardAsync(root, new(columns[0].Id, "Card", "", null, "medium", null, [], false), Ct);
        await board.MoveCardAsync(root, card.Id, lane.Id, null, false, Ct);
        var events = await board.GetLaunchEventsAsync(root, card.Id, Ct);
        Assert.Equal(new[] { "preset_a", "action_b" }, events.Select(e => e.DefinitionId));
        Assert.All(events, e => Assert.True(e.Current));
        Assert.All(events, e => Assert.False(BoardLaunchWorkflow.ReleasesNext(e)));
        await board.MoveCardAsync(root, card.Id, columns[0].Id, null, false, Ct);
        await board.MoveCardAsync(root, card.Id, lane.Id, null, true, Ct);
        events = await board.GetLaunchEventsAsync(root, card.Id, Ct);
        Assert.Equal(2, events.Count(e => e.Current));
        Assert.All(events.Where(e => e.Current), e => Assert.True(e.SkipRequested));
    }

    [Fact]
    public async Task AcknowledgmentAndRetryAreCompareAndSwapAndDoNotLoseReports()
    {
        await board.EnsureDefaultColumnsAsync(root, Ct);
        var lane = (await board.GetColumnsAsync(root, Ct))[0];
        await board.SaveLaunchLaneAsync(root, lane.Id, new([new("preset_a", "preset")], 0), Ct);
        var card = await board.CreateCardAsync(root, new(lane.Id, "Card", "", null, "medium", null, [], false), Ct);
        var entry = Assert.Single(await board.GetLaunchEventsAsync(root, card.Id, Ct));
        Assert.True(await board.AcknowledgeLaunchEventAsync(entry.Id, "run_original", Ct));
        Assert.True(await board.AcknowledgeLaunchEventAsync(entry.Id, "run_original", Ct));
        Assert.False(await board.AcknowledgeLaunchEventAsync(entry.Id, "run_wrong", Ct));
        await board.ReportLaunchEventAsync(root, card.Id, entry.Id, "failed", "Needs work", "session", null, ct: Ct);
        Assert.True(await board.RetryLaunchEventAsync(entry.Id, "run_original", "run_retry", Ct));
        Assert.False(await board.RetryLaunchEventAsync(entry.Id, "run_original", "run_duplicate", Ct));
        Assert.False(await board.ReportLaunchEventAsync(root, card.Id, entry.Id, "passed", "Late original report",
            "old-session", null, ct: Ct, expectedRunId: "run_original"));
        var retried = Assert.Single(await board.GetLaunchEventsAsync(root, card.Id, Ct));
        Assert.Equal("run_retry", retried.RunId);
        Assert.Null(retried.Verdict);
        await board.ReportLaunchEventAsync(root, card.Id, entry.Id, "skipped", "Skip", null, null, true, Ct);
        Assert.False(await board.RetryLaunchEventAsync(entry.Id, "run_retry", "run_too_late", Ct));
    }

    [Fact]
    public async Task LaneSavesConflictAndDoNotRewriteExistingEntries()
    {
        await board.EnsureDefaultColumnsAsync(root, Ct);
        var lane = (await board.GetColumnsAsync(root, Ct))[0];
        await board.SaveLaunchLaneAsync(root, lane.Id, new([new("preset_a", "preset")], 0), Ct);
        var card = await board.CreateCardAsync(root, new(lane.Id, "Card", "", null, "medium", null, [], false), Ct);
        await Assert.ThrowsAsync<BoardConflictException>(() => board.SaveLaunchLaneAsync(root, lane.Id, new([], 0), Ct));
        await board.SaveLaunchLaneAsync(root, lane.Id, new([new("preset_b", "preset")], 1), Ct);
        Assert.Equal("preset_a", Assert.Single(await board.GetLaunchEventsAsync(root, card.Id, Ct)).DefinitionId);
    }

    [Fact]
    public async Task CompletedReviewsReleaseBothCardsRegardlessOfVerdict()
    {
        var runs = new LaunchStore($"Data Source={Path.Combine(root, "launches.db")};Pooling=False");
        var launches = new LaunchService(runs, Mock.Of<IAutomationScriptService>(), board);
        var next = (await launches.SavePresetAsync(null, new("Next step", "", "codex", InitialPrompt: "Work"), Ct)).Preset;
        await board.EnsureDefaultColumnsAsync(root, Ct);
        var lane = (await board.GetColumnsAsync(root, Ct))[0];
        await board.SaveLaunchLaneAsync(root, lane.Id, new([new("review", "preset", "review"), new(next.Id, "preset")], 0), Ct);
        var older = await board.CreateCardAsync(root, new(lane.Id, "Older", "", null, "medium", null, [], false), Ct);
        var newer = await board.CreateCardAsync(root, new(lane.Id, "Newer", "", null, "medium", null, [], false), Ct);
        foreach (var card in new[] { older, newer })
        {
            var review = (await board.GetLaunchEventsAsync(root, card.Id, Ct))[0];
            var runId = "review-" + card.Id;
            await board.AcknowledgeLaunchEventAsync(review.Id, runId, Ct);
            await board.UpdateLaunchEventAsync(review.Id, runId, "succeeded", Ct);
            await board.ReportLaunchEventAsync(root, card.Id, review.Id,
                card.Id == older.Id ? "failed" : "passed", "Review result", null, null, ct: Ct);
        }
        await using (var db = new SqliteConnection($"Data Source={Path.Combine(root, "board.db")};Pooling=False"))
        {
            await db.OpenAsync(Ct);
            await using var due = db.CreateCommand();
            due.CommandText = "UPDATE BoardLaunchEvents SET DueUnixMs = CASE WHEN CardId = $older THEN 1 ELSE 2 END;";
            due.Parameters.AddWithValue("$older", older.Id);
            await due.ExecuteNonQueryAsync(Ct);
        }

        await new BoardLaunchWorkflow(board, runs, launches, null!).TickAsync(Ct);

        var continued = (await board.GetLaunchEventsAsync(root, older.Id, Ct))[1];
        var queued = (await board.GetLaunchEventsAsync(root, newer.Id, Ct))[1];
        Assert.NotNull(continued.RunId);
        Assert.NotNull(queued.RunId);
        var run = (await runs.GetRunAsync(queued.RunId, Ct))!;
        Assert.Equal(next.Id, run.DefinitionId);
        Assert.Equal(newer.Id, run.Snapshot.Context.CardId);
        Assert.Equal("queued", run.Status);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("timed-out")]
    [InlineData("interrupted")]
    [InlineData("succeeded")]
    public async Task LaneRunsInOrderAfterAnyOutcomeAndWithoutAReportedResult(string outcome)
    {
        var runs = new LaunchStore($"Data Source={Path.Combine(root, "launches.db")};Pooling=False");
        var launches = new LaunchService(runs, Mock.Of<IAutomationScriptService>(), board);
        var first = (await launches.SavePresetAsync(null, new("Review", "", "codex", InitialPrompt: "Review"), Ct)).Preset;
        var second = (await launches.SavePresetAsync(null, new("Work", "", "codex", InitialPrompt: "Work"), Ct)).Preset;
        var third = (await launches.SavePresetAsync(null, new("Check", "", "codex", InitialPrompt: "Check"), Ct)).Preset;
        await board.EnsureDefaultColumnsAsync(root, Ct);
        var lane = (await board.GetColumnsAsync(root, Ct))[0];
        await board.SaveLaunchLaneAsync(root, lane.Id, new([
            new(first.Id, "preset", "review"), new(second.Id, "preset", "result"), new(third.Id, "preset", "process")], 0), Ct);
        var card = await board.CreateCardAsync(root, new(lane.Id, "Card", "", null, "medium", null, [], false), Ct);
        var workflow = new BoardLaunchWorkflow(board, runs, launches, null!);

        await workflow.TickAsync(Ct);
        Assert.All(await board.GetLaunchEventsAsync(root, card.Id, Ct), entry => Assert.Null(entry.RunId));
        await using (var db = new SqliteConnection($"Data Source={Path.Combine(root, "board.db")};Pooling=False"))
        {
            await db.OpenAsync(Ct);
            await using var due = db.CreateCommand();
            due.CommandText = "UPDATE BoardLaunchEvents SET DueUnixMs=1;";
            await due.ExecuteNonQueryAsync(Ct);
        }

        await workflow.TickAsync(Ct);
        var entries = await board.GetLaunchEventsAsync(root, card.Id, Ct);
        var firstRun = entries[0].RunId!;
        Assert.NotNull(firstRun);
        Assert.All(entries.Skip(1), entry => Assert.Null(entry.RunId));
        var claim = (await runs.TryClaimAsync(firstRun, 3, 11, DateTime.UtcNow, Ct))!;
        Assert.True(await runs.StartAsync(claim, "session_first", "Review", root, 11, DateTime.UtcNow, ct: Ct));
        await board.ReportLaunchEventAsync(root, card.Id, entries[0].Id, "failed", "Review found issues", "session_first", null, ct: Ct);
        await workflow.TickAsync(Ct);
        Assert.All((await board.GetLaunchEventsAsync(root, card.Id, Ct)).Skip(1), entry => Assert.Null(entry.RunId));

        Assert.True(await runs.CompleteAsync(claim, outcome, ct: Ct));
        // A new scheduler instance must pick up the stored outcome without a settings save.
        workflow = new BoardLaunchWorkflow(board, runs, launches, null!);
        await workflow.TickAsync(Ct);
        entries = await board.GetLaunchEventsAsync(root, card.Id, Ct);
        Assert.Equal(outcome, entries[0].ProcessStatus);
        Assert.Equal("failed", entries[0].Verdict);
        var secondRun = (await runs.GetRunAsync(entries[1].RunId!, Ct))!;
        Assert.NotNull(secondRun);
        Assert.Null(entries[2].RunId);
        await LaunchBoardValidation.ValidateAsync(board, secondRun, Ct);

        claim = (await runs.TryClaimAsync(secondRun.Id, 3, 11, DateTime.UtcNow, Ct))!;
        Assert.True(await runs.CompleteAsync(claim, "succeeded", ct: Ct));
        await workflow.TickAsync(Ct);
        entries = await board.GetLaunchEventsAsync(root, card.Id, Ct);
        Assert.Null(entries[1].Verdict);
        Assert.NotNull(entries[2].RunId);
        Assert.Equal(firstRun, entries[0].RunId);
        Assert.Equal(lane.Id, (await board.FindCardAsync(root, card.Id, Ct))!.ColumnId);
    }

    [Fact]
    public async Task ComponentInitializationNeverChangesLegacyDatabaseOrFolders()
    {
        var state = Path.Combine(root, "state.db");
        await using var old = new SqliteConnection($"Data Source={state};Pooling=False");
        await old.OpenAsync(Ct);
        await using var cmd = old.CreateCommand();
        cmd.CommandText = "CREATE TABLE Environments(Id INTEGER PRIMARY KEY, CustomPrompt TEXT); CREATE TABLE Jobs(Id INTEGER PRIMARY KEY, Name TEXT); INSERT INTO Environments VALUES(1,'{{step:old}}'); INSERT INTO Jobs VALUES(1,'old schedule');";
        await cmd.ExecuteNonQueryAsync(Ct);
        var folder = Directory.CreateDirectory(Path.Combine(root, "envs", "legacy"));
        var config = Path.Combine(folder.FullName, "settings.json");
        await File.WriteAllTextAsync(config, "retained config", Ct);
        var launches = SqliteStorage.CreateLaunchStore(state);
        Assert.Empty(await launches.ListPresetsAsync(Ct));
        cmd.CommandText = "SELECT CustomPrompt FROM Environments WHERE Id=1;";
        Assert.Equal("{{step:old}}", await cmd.ExecuteScalarAsync(Ct));
        cmd.CommandText = "INSERT INTO Jobs VALUES(2,'older version still writes'); SELECT count(*) FROM Jobs;";
        Assert.Equal(2L, await cmd.ExecuteScalarAsync(Ct));
        Assert.Equal("retained config", await File.ReadAllTextAsync(config, Ct));
        Assert.Equal(Path.Combine(root, "launches.db"), new SqliteStoragePaths(state).LaunchDatabasePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(root, true); } catch (IOException) { }
    }
}
