using Microsoft.Data.Sqlite;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Services.Board;
using Xunit;

namespace Tests.Services.Board;

/// <summary>
/// The board's SQLite store against a real temp-file database: key allocation, dense positions,
/// lane deletion, cascades and project isolation — the invariants board-controller.js relies on.
/// </summary>
public sealed partial class BoardStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"viberails-board-store-{Guid.NewGuid():N}");
    private readonly string _connectionString;
    private readonly BoardStore _store;
    private readonly string _project;
    private readonly string _otherProject;

    public BoardStoreTests()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "project-a");
        _otherProject = Path.Combine(_root, "project-b");
        // Pooling=False gives this fixture connections no other test class can disturb: several
        // parallel fixtures call the process-wide SqliteConnection.ClearAllPools() from Dispose,
        // which closes pooled handles out from under concurrently running database tests. Every
        // connection here is opened, used and closed within one call, so an unpooled handle costs
        // nothing and leaves the shared pool out of this class entirely.
        _connectionString = $"Data Source={Path.Combine(_root, "state.db")};Mode=ReadWriteCreate;Cache=Shared;Pooling=False";
        _store = new BoardStore(_connectionString, _connectionString);
    }

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AgentWorkflow_PersistsIndependentManagerSettings_AndPartialUpdatesPreserveThem()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var workerOptions = new BaseLlmOptions(Model: "worker-model", Effort: "medium");
        var managerOptions = new BaseLlmOptions(Model: "manager-model", Effort: "high", Yolo: true);
        var card = await _store.CreateCardAsync(_project, NewCard("Managed") with
        {
            Assignee = "base:claude", BaseLlmOptions = workerOptions,
            WorkflowMode = BoardWorkflowModes.Agent, ManagerSelection = "base:codex", ManagerBaseLlmOptions = managerOptions
        }, Ct);
        await _store.UpdateCardAsync(_project, card.Id, new BoardCardPatch(Title: "Renamed"), Ct);

        var reopened = new BoardStore(_connectionString, _connectionString);
        var loaded = (await reopened.FindCardAsync(_project, card.Id, Ct))!;
        Assert.Equal(BoardWorkflowModes.Agent, loaded.WorkflowMode);
        Assert.Equal("base:codex", loaded.ManagerSelection);
        Assert.Equal(managerOptions, loaded.ManagerBaseLlmOptions);
        Assert.Equal("base:claude", loaded.Assignee);
        Assert.Equal(workerOptions, loaded.BaseLlmOptions);
        var history = await reopened.GetCardHistoryAsync(_project, card.Id, Ct);
        Assert.Contains(history, entry => entry.Body.Contains("Workflow: manual → agent", StringComparison.Ordinal));
        var activity = Assert.Single(await reopened.GetCardActivityAsync(_project, loaded.BoardId, [loaded.Id], [], Ct));
        Assert.Equal(BoardWorkflowModes.Agent, activity.WorkflowMode);

        // Launch settings are local; unchanged hosted sync must never receive new settings fields.
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM BoardSyncLog WHERE CardId = $card AND RemoteSeq IS NULL AND (json_extract(Changes, '$.workflowMode') IS NOT NULL OR json_extract(Changes, '$.managerSelection') IS NOT NULL OR json_extract(Changes, '$.managerBaseLlmOptions') IS NOT NULL);";
        command.Parameters.AddWithValue("$card", card.Id);
        Assert.Equal(0L, await command.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task AgentWorkflow_ClearManagerRequiresManualMode_AndRollsBackInvalidPatch()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var card = await _store.CreateCardAsync(_project, NewCard("Managed") with
        {
            WorkflowMode = BoardWorkflowModes.Agent, ManagerSelection = "base:codex",
            ManagerBaseLlmOptions = new BaseLlmOptions(Model: "manager-model")
        }, Ct);
        await Assert.ThrowsAsync<BoardValidationException>(() => _store.UpdateCardAsync(_project, card.Id,
            new BoardCardPatch(Title: "Must roll back", ClearManagerSelection: true), Ct));
        var unchanged = (await _store.FindCardAsync(_project, card.Id, Ct))!;
        Assert.Equal("Managed", unchanged.Title);
        Assert.Equal("base:codex", unchanged.ManagerSelection);
        var cleared = (await _store.UpdateCardAsync(_project, card.Id, new BoardCardPatch(
            WorkflowMode: BoardWorkflowModes.Manual, ClearManagerSelection: true, ClearManagerBaseLlmOptions: true), Ct))!;
        Assert.Equal(BoardWorkflowModes.Manual, cleared.WorkflowMode);
        Assert.Null(cleared.ManagerSelection);
        Assert.Null(cleared.ManagerBaseLlmOptions);
        var loaded = (await _store.FindCardAsync(_project, card.Id, Ct))!;
        Assert.Null(loaded.ManagerBaseLlmOptions);
        await Assert.ThrowsAsync<BoardValidationException>(() => _store.CreateCardAsync(_project,
            NewCard("Invalid") with { WorkflowMode = BoardWorkflowModes.Agent }, Ct));
        await Assert.ThrowsAsync<BoardValidationException>(() => _store.CreateCardAsync(_project,
            NewCard("Invalid") with { WorkflowMode = "unknown" }, Ct));
    }

    [Fact]
    public async Task AgentWorkflowUpgrade_IsAdditiveWithoutBackfill_AndOldWritersPreserveManager()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var legacyCard = await _store.CreateCardAsync(_project, NewCard("Legacy"), Ct);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        // Disposable fixture models the schema before this component was added.
        command.CommandText = "ALTER TABLE BoardCards DROP COLUMN WorkflowMode; ALTER TABLE BoardCards DROP COLUMN ManagerSelection; ALTER TABLE BoardCards DROP COLUMN ManagerOptionsJson; DELETE FROM SchemaMigrations WHERE Component = 'board-agent-workflow';";
        await command.ExecuteNonQueryAsync(Ct);
        var upgraded = new BoardStore(_connectionString, _connectionString);
        var loaded = (await upgraded.FindCardAsync(_project, legacyCard.Id, Ct))!;
        Assert.Equal(BoardWorkflowModes.Manual, loaded.WorkflowMode);
        Assert.Null(loaded.ManagerSelection);
        command.CommandText = "SELECT WorkflowMode FROM BoardCards WHERE Id = $card;";
        command.Parameters.AddWithValue("$card", legacyCard.Id);
        Assert.Equal(DBNull.Value, await command.ExecuteScalarAsync(Ct));

        var managerOptions = new BaseLlmOptions(Model: "manager-model");
        await upgraded.UpdateCardAsync(_project, legacyCard.Id, new BoardCardPatch(
            WorkflowMode: BoardWorkflowModes.Agent, ManagerSelection: "base:codex", ManagerBaseLlmOptions: managerOptions), Ct);
        command.CommandText = "UPDATE BoardCards SET Title = 'Old writer title', Assignee = 'base:claude' WHERE Id = $card;";
        await command.ExecuteNonQueryAsync(Ct);
        loaded = (await upgraded.FindCardAsync(_project, legacyCard.Id, Ct))!;
        Assert.Equal("Old writer title", loaded.Title);
        Assert.Equal("base:claude", loaded.Assignee);
        Assert.Equal(BoardWorkflowModes.Agent, loaded.WorkflowMode);
        Assert.Equal("base:codex", loaded.ManagerSelection);
        Assert.Equal(managerOptions, loaded.ManagerBaseLlmOptions);
        command.CommandText = "PRAGMA user_version;";
        Assert.Equal(3L, await command.ExecuteScalarAsync(Ct));
        command.CommandText = "SELECT COUNT(*) FROM SchemaMigrations WHERE Component = 'board-agent-workflow' AND Version = 1;";
        Assert.Equal(1L, await command.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task EnsureDefaultColumns_ExistingBoard_AnswersWhileAnotherWriterHoldsTheLock()
    {
        // Its own unshared-cache files: shared-cache table locks would hide the file write lock.
        var boardDb = $"Data Source={Path.Combine(_root, "probe-board.db")};Pooling=False";
        var stateDb = $"Data Source={Path.Combine(_root, "probe-state.db")};Pooling=False";
        var store = new BoardStore(boardDb, stateDb);
        Assert.True(await store.EnsureDefaultColumnsAsync(_project, Ct));

        await using var writer = new SqliteConnection(boardDb);
        await writer.OpenAsync(Ct);
        await using var transaction = writer.BeginTransaction(deferred: false);

        // Every Board read calls this. With the board present it is a plain WAL read, so a
        // writer holding board.db's lock no longer makes it wait out the 5 s busy timeout.
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(await store.EnsureDefaultColumnsAsync(_project, Ct));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(3), $"waited {timer.Elapsed} for the write lock");

        await transaction.RollbackAsync(Ct);
        Assert.True(await store.EnsureDefaultColumnsAsync(_otherProject, Ct));
        Assert.Single(await store.GetBoardsAsync(_otherProject, Ct));
    }

    [Fact]
    public async Task HistorySessionCards_ReturnOnlyRequestedActiveCards_DefaultFirst_AcrossBatches()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        await _store.EnsureDefaultColumnsAsync(_otherProject, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("Primary"), Ct);
        var second = await _store.CreateCardAsync(_project, NewCard("Additional"), Ct);
        var foreign = await _store.CreateCardAsync(_otherProject, NewCard("Another project"), Ct);
        foreach (var card in new[] { first, second })
            await _store.LinkSessionAsync(_project, card.Id, "shared", null, "base:codex", "codex", "Name", BoardSessionRecord.LaunchOrigin, Ct);
        await _store.LinkSessionAsync(_otherProject, foreign.Id, "foreign", null, "base:claude", "claude", "Name", BoardSessionRecord.LaunchOrigin, Ct);

        var ids = new[] { "shared" }.Concat(Enumerable.Range(0, 100).Select(i => $"absent-{i}"))
            .Concat(["foreign", "shared", "' OR 1=1 --"]).ToArray();
        var labels = await _store.GetSessionCardsAsync(ids, Ct);
        Assert.Equal(new[] { first.Id, second.Id, foreign.Id }, labels.Select(card => card.CardId));
        Assert.Equal(new[] { first.Key, second.Key, foreign.Key }, labels.Select(card => card.Key));
        Assert.Equal(new[] { "Primary", "Additional", "Another project" }, labels.Select(card => card.Title));
        Assert.Equal(new[] { first.DisplayId, second.DisplayId, foreign.DisplayId }, labels.Select(card => card.DisplayId));
        await _store.UpdateCardAsync(_project, second.Id, new(DisplayId: "LABEL-9"), Ct);
        Assert.Equal("LABEL-9", (await _store.GetSessionCardsAsync(["shared"], Ct))[1].DisplayId);
        Assert.Empty(await _store.GetSessionCardsAsync(["unrelated"], Ct));
        Assert.Empty(await _store.GetSessionCardsAsync([], Ct));

        await _store.DeleteCardAsync(_project, first.Id, Ct);
        var remaining = Assert.Single(await _store.GetSessionCardsAsync(["shared"], Ct));
        Assert.Equal(second.Id, remaining.CardId);
        await _store.UnlinkSessionAsync(_project, second.Id, "shared", Ct);
        Assert.Empty(await _store.GetSessionCardsAsync(["shared"], Ct));
    }

    [Fact]
    public async Task AdditionalSessions_PreserveDefault_AndSurvivePrimaryDeletion()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        await _store.EnsureDefaultColumnsAsync(_otherProject, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("A"), Ct);
        var board = await _store.CreateBoardAsync(_project, "Second board", Ct);
        var second = await _store.CreateCardAsync(_project, NewCard("B") with { BoardId = board.Id }, Ct);
        var third = await _store.CreateCardAsync(_project, NewCard("C"), Ct);
        var foreign = await _store.CreateCardAsync(_otherProject, NewCard("Foreign"), Ct);
        foreach (var card in new[] { first, second })
            await _store.LinkSessionAsync(_project, card.Id, "sess-shared", "tab-1", "base:codex", "codex", "Codex", BoardSessionRecord.McpOrigin, Ct);
        // VIBE-352: another project's card can take the session too, without changing its default.
        Assert.NotNull(await _store.LinkSessionAsync(_otherProject, foreign.Id, "sess-shared", null, "", "", "", BoardSessionRecord.McpOrigin, Ct));
        Assert.Equal(first.Id, (await _store.FindSessionLinkAsync("sess-shared", Ct))!.CardId);
        Assert.Equal(foreign.Id, (await _store.FindSessionLinkInProjectAsync("sess-shared", _otherProject, Ct))!.CardId);
        await Assert.ThrowsAsync<BoardConflictException>(() => _store.LinkSessionAsync(_otherProject, foreign.Id, "sess-shared", null, "", "", "", BoardSessionRecord.McpOrigin, Ct));
        Assert.True(await _store.UnlinkSessionAsync(_otherProject, foreign.Id, "sess-shared", Ct));
        Assert.False(await _store.UnlinkSessionAsync(_otherProject, second.Id, "sess-shared", Ct));
        Assert.Null(await _store.RenameSessionAsync(_otherProject, second.Id, "sess-shared", "Wrong project", Ct));
        Assert.Equal(first.Id, (await _store.FindSessionLinkAsync("sess-shared", Ct))!.CardId);

        Assert.True(await _store.DeleteCardAsync(_project, first.Id, Ct));
        var reopened = new BoardStore(_connectionString, _connectionString);
        Assert.Equal(second.Id, (await reopened.FindSessionLinkAsync("sess-shared", Ct))!.CardId);
        await reopened.LinkSessionAsync(_project, third.Id, "sess-shared", "tab-1", "", "codex", "Codex", BoardSessionRecord.McpOrigin, Ct);
        Assert.Equal(second.Id, (await reopened.FindSessionLinkAsync("sess-shared", Ct))!.CardId);
        Assert.True(await reopened.UnlinkSessionAsync(_project, second.Id, "sess-shared", Ct));
        Assert.Equal(third.Id, (await reopened.FindSessionLinkAsync("sess-shared", Ct))!.CardId);
        Assert.Equal("Codex", (await reopened.FindSessionAuthorAsync("sess-shared", Ct))!.Label);
        Assert.True(await reopened.DeleteCardAsync(_project, third.Id, Ct));
        Assert.Null(await reopened.FindSessionLinkAsync("sess-shared", Ct));
    }

    [Fact]
    public async Task AdditionalSessionMigration_IsAutomatic_AndLegacyWritesStillWork()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("A"), Ct);
        var second = await _store.CreateCardAsync(_project, NewCard("B"), Ct);
        await _store.LinkSessionAsync(_project, first.Id, "sess-old", null, "base:codex", "codex", "Codex", BoardSessionRecord.LaunchOrigin, Ct);
        await using var legacy = new SqliteConnection(_connectionString);
        await legacy.OpenAsync(Ct);
        await using var command = legacy.CreateCommand();
        // Model board/9 in this disposable fixture; the old table and its data remain in place.
        command.CommandText = """
            DROP TABLE BoardAdditionalCardSessions;
            DELETE FROM SchemaMigrations WHERE Component = 'board' AND Version = 10;
            DELETE FROM SchemaMigrations WHERE Component = 'board-research' AND Version = 8;
            """;
        await command.ExecuteNonQueryAsync(Ct);
        var upgraded = new BoardStore(_connectionString, _connectionString);
        await upgraded.LinkSessionAsync(_project, second.Id, "sess-old", null, "base:codex", "codex", "Codex", BoardSessionRecord.McpOrigin, Ct);
        command.CommandText = "SELECT CardId FROM BoardCardSessions WHERE SessionId = 'sess-old';";
        Assert.Equal(first.Id, await command.ExecuteScalarAsync(Ct));
        // An older open connection can still rename/unlink/relink its original-format row.
        command.CommandText = "UPDATE BoardCardSessions SET DisplayName = 'Legacy name' WHERE SessionId = 'sess-old';";
        await command.ExecuteNonQueryAsync(Ct);
        Assert.Equal("Legacy name", Assert.Single((await upgraded.GetCardDetailAsync(_project, first.Id, Ct))!.Sessions).DisplayName);
        command.CommandText = """
            DELETE FROM BoardCardSessions WHERE SessionId = 'sess-old';
            INSERT INTO BoardCardSessions (SessionId, CardId, TabId, Selection, Cli, DisplayName, Origin, CreatedUTC)
            SELECT SessionId, CardId, TabId, Selection, Cli, DisplayName, Origin, CreatedUTC FROM BoardAdditionalCardSessions;
            """;
        await command.ExecuteNonQueryAsync(Ct);
        Assert.Single((await upgraded.GetCardDetailAsync(_project, second.Id, Ct))!.Sessions);
        Assert.True(await upgraded.UnlinkSessionAsync(_project, second.Id, "sess-old", Ct));
        Assert.Null(await upgraded.FindSessionLinkAsync("sess-old", Ct));
    }

    [Fact]
    public async Task DefaultLanes_AreSeededOnce_PerProject()
    {
        Assert.True(await _store.EnsureDefaultColumnsAsync(_project, Ct));
        Assert.False(await _store.EnsureDefaultColumnsAsync(_project, Ct));
        var columns = await _store.GetColumnsAsync(_project, Ct);
        Assert.Equal(BoardStore.DefaultLanes.Select(l => l.Name), columns.Select(c => c.Name));
        Assert.Equal(Enumerable.Range(0, columns.Count), columns.Select(c => c.Position));

        // Another project starts empty until it asks.
        Assert.Empty(await _store.GetColumnsAsync(_otherProject, Ct));
    }

    [Fact]
    public async Task Keys_AreAllocatedPerProject_AndLookupsAcceptIdOrKey()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        await _store.EnsureDefaultColumnsAsync(_otherProject, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("First"), Ct);
        var second = await _store.CreateCardAsync(_project, NewCard("Second") with { Type = BoardCardTypes.Bug }, Ct);
        var elsewhere = await _store.CreateCardAsync(_otherProject, NewCard("Elsewhere"), Ct);

        Assert.Equal("PA-1", BoardKeyText.Short(first.Key));
        Assert.Equal("PA-2", BoardKeyText.Short(second.Key));
        Assert.Equal("PB-1", BoardKeyText.Short(elsewhere.Key));
        Assert.Equal(0, first.Position);
        Assert.Equal(0, second.Position);
        Assert.Equal(1, (await _store.FindCardAsync(_project, first.Id, Ct))!.Position);
        Assert.Equal(BoardCardTypes.Task, first.Type);
        Assert.Equal(BoardCardTypes.Bug, second.Type);

        Assert.Equal(second.Id, (await _store.FindCardAsync(_project, "pa-2", Ct))!.Id);
        Assert.Equal(BoardCardTypes.Bug, (await _store.FindCardAsync(_project, "pa-2", Ct))!.Type);
        Assert.Equal(second.Id, (await _store.FindCardAsync(_project, second.Id, Ct))!.Id);
        // Keys never cross projects.
        Assert.Equal(elsewhere.Id, (await _store.FindCardAsync(_otherProject, "PB-1", Ct))!.Id);
        Assert.Null(await _store.FindCardAsync(_otherProject, "PB-2", Ct));
        Assert.Null(await _store.FindCardAsync(_project, first.Id + "x", Ct));

        var retyped = await _store.UpdateCardAsync(_project, first.Id, new BoardCardPatch(Type: BoardCardTypes.Feature), Ct);
        Assert.Equal(BoardCardTypes.Feature, retyped!.Type);
    }

    [Fact]
    public async Task CardTypeMigration_BackfillsLegacyCardsAsTask()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var existing = await _store.CreateCardAsync(_project, NewCard("Legacy"), Ct);
        await using (var connection = new SqliteConnection(_connectionString))
        {
            await connection.OpenAsync(Ct);
            await using var legacy = connection.CreateCommand();
            // The pre-Type schema also predates lane launches. Remove their newer triggers
            // before dropping the column they reference, then let startup recreate them.
            legacy.CommandText = """
                DROP TRIGGER BoardCards_Launch_Insert;
                DROP TRIGGER BoardCards_Launch_Move;
                DROP TRIGGER BoardCards_Launch_Delete;
                DROP TRIGGER BoardCards_Launch_Retire;
                DROP TABLE BoardLaunchCardTypeFilters;
                DROP TABLE BoardLaunchSelections;
                DROP TABLE BoardLaunchLanes;
                DROP TABLE BoardLaunchReports;
                DROP TABLE BoardLaunchEvents;
                DELETE FROM SchemaMigrations WHERE Component='board-launches';
                ALTER TABLE BoardCards DROP COLUMN Type;
                DELETE FROM SchemaMigrations WHERE Component='board' AND Version=3;
                """;
            await legacy.ExecuteNonQueryAsync(Ct);
        }

        var migrated = new BoardStore(_connectionString, _connectionString);
        Assert.Equal(BoardCardTypes.Task, (await migrated.FindCardAsync(_project, existing.Id, Ct))!.Type);
    }

    [Fact]
    public async Task Move_KeepsPositionsDense_InBothLanes()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var columns = await _store.GetColumnsAsync(_project, Ct);
        var backlog = columns[0];
        var build = columns[2];
        var a = await _store.CreateCardAsync(_project, NewCard("A"), Ct);
        var b = await _store.CreateCardAsync(_project, NewCard("B"), Ct);
        var c = await _store.CreateCardAsync(_project, NewCard("C"), Ct);

        // Move B to Build at position 0, then A to the end of Build (position past the end clamps).
        var movedB = await _store.MoveCardAsync(_project, b.Id, build.Id, 0, Ct);
        Assert.Equal(build.Id, movedB!.ColumnId);
        Assert.Equal(0, movedB.Position);
        var movedA = await _store.MoveCardAsync(_project, a.Id, build.Id, 99, Ct);
        Assert.Equal(1, movedA!.Position);

        var cards = await _store.GetCardsAsync(_project, Ct);
        Assert.Equal(0, cards.Single(x => x.Id == c.Id).Position);
        Assert.Equal(backlog.Id, cards.Single(x => x.Id == c.Id).ColumnId);
        Assert.Equal([b.Id, a.Id], cards.Where(x => x.ColumnId == build.Id).OrderBy(x => x.Position).Select(x => x.Id));

        // Reorder within the same lane.
        await _store.MoveCardAsync(_project, a.Id, build.Id, 0, Ct);
        cards = await _store.GetCardsAsync(_project, Ct);
        Assert.Equal([a.Id, b.Id], cards.Where(x => x.ColumnId == build.Id).OrderBy(x => x.Position).Select(x => x.Id));

        // A form/MCP lane update goes to the top and renumbers the old lane.
        var updated = await _store.UpdateCardAsync(_project, c.Id, new BoardCardPatch(ColumnId: build.Id), Ct);
        Assert.Equal(0, updated!.Position);
        Assert.Equal([c.Id, a.Id, b.Id], (await _store.GetCardsAsync(_project, Ct)).OrderBy(x => x.Position).Select(x => x.Id));
        Assert.Empty((await _store.GetCardsAsync(_project, Ct)).Where(x => x.ColumnId == backlog.Id));
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("comment")]
    [InlineData("note")]
    [InlineData("session")]
    [InlineData("rename-session")]
    [InlineData("unlink-session")]
    [InlineData("commit")]
    [InlineData("unlink-commit")]
    public async Task CardActivity_PromotesOnlyTheUpdatedCard_AndKeepsPositionsDense(string activity)
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("First"), Ct);
        const string sha = "89abcdef0123456789abcdef0123456789abcdef";
        if (activity is "rename-session" or "unlink-session")
            await _store.LinkSessionAsync(_project, first.Id, "session", null, "", "codex", "Session", BoardSessionRecord.ManualOrigin, Ct);
        if (activity == "unlink-commit")
            await _store.AddCommitAsync(_project, first.Id, sha, "Rob", "Fix", DateTime.UtcNow, Snapshot(), Ct);
        var second = await _store.CreateCardAsync(_project, NewCard("Second"), Ct);
        var third = await _store.CreateCardAsync(_project, NewCard("Third"), Ct);
        Assert.Equal([third.Id, second.Id, first.Id], (await _store.GetCardsAsync(_project, Ct)).Select(card => card.Id));

        switch (activity)
        {
            case "edit": await _store.UpdateCardAsync(_project, first.Id, new BoardCardPatch(Flagged: true), Ct); break;
            case "comment": await _store.AddCommentAsync(_project, first.Id, BoardAuthor.User(), "Update", Ct); break;
            case "note": await _store.AddNoteAsync(_project, first.Id, BoardAuthor.Agent("Codex", "codex", null), "Note", Ct); break;
            case "session": await _store.LinkSessionAsync(_project, first.Id, "session", null, "", "codex", "Session", BoardSessionRecord.ManualOrigin, Ct); break;
            case "rename-session": await _store.RenameSessionAsync(_project, first.Id, "session", "Renamed", Ct); break;
            case "unlink-session": await _store.UnlinkSessionAsync(_project, first.Id, "session", Ct); break;
            case "commit": await _store.AddCommitAsync(_project, first.Id, sha, "Rob", "Fix", DateTime.UtcNow, Snapshot(), Ct); break;
            case "unlink-commit": await _store.RemoveCommitAsync(_project, first.Id, sha, Ct); break;
        }

        var cards = await _store.GetCardsAsync(_project, Ct);
        Assert.Equal([first.Id, third.Id, second.Id], cards.Select(card => card.Id));
        Assert.Equal([0, 1, 2], cards.Select(card => card.Position));
        Assert.Equal(second.UpdatedUtc, cards.Single(card => card.Id == second.Id).UpdatedUtc);
        Assert.Equal(third.UpdatedUtc, cards.Single(card => card.Id == third.Id).UpdatedUtc);
    }

    [Fact]
    public async Task MoveWithoutPosition_GoesToTheTop_WhileExplicitDragOrderSurvives()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("First"), Ct);
        var second = await _store.CreateCardAsync(_project, NewCard("Second"), Ct);
        await _store.MoveCardAsync(_project, first.Id, first.ColumnId, null, Ct);
        Assert.Equal([first.Id, second.Id], (await _store.GetCardsAsync(_project, Ct)).Select(card => card.Id));
        await _store.MoveCardAsync(_project, first.Id, first.ColumnId, 1, Ct);
        Assert.Equal([second.Id, first.Id], (await _store.GetCardsAsync(_project, Ct)).Select(card => card.Id));
    }

    [Fact]
    public async Task Keys_NeverReuseDeletedNumbers_EvenAfterEmptyingAndReopeningBoard()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("First"), Ct);
        var second = await _store.CreateCardAsync(_project, NewCard("Second"), Ct);
        Assert.True(await _store.DeleteCardAsync(_project, second.Id, Ct));

        var reopened = new BoardStore(_connectionString, _connectionString);
        var third = await reopened.CreateCardAsync(_project, NewCard("Third"), Ct);
        Assert.Equal("PA-3", BoardKeyText.Short(third.Key));
        Assert.True(await reopened.DeleteCardAsync(_project, first.Id, Ct));
        Assert.True(await reopened.DeleteCardAsync(_project, third.Id, Ct));
        Assert.Empty(await reopened.GetCardsAsync(_project, Ct));

        var afterEmpty = new BoardStore(_connectionString, _connectionString);
        Assert.Equal("PA-4", BoardKeyText.Short((await afterEmpty.CreateCardAsync(_project, NewCard("Fourth"), Ct)).Key));
        Assert.Null(await afterEmpty.FindCardAsync(_project, "PA-1", Ct));
        Assert.Null(await afterEmpty.FindCardAsync(_project, "PA-2", Ct));
        Assert.Null(await afterEmpty.FindCardAsync(_project, "PA-3", Ct));
    }

    [Fact]
    public async Task Keys_MigrateExistingNumbers_BeforeAnyCardCanBeDeleted()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var existing = await _store.CreateCardAsync(_project, NewCard("Existing"), Ct);
        await using (var connection = new SqliteConnection(_connectionString))
        {
            await connection.OpenAsync(Ct);
            await using var legacy = connection.CreateCommand();
            // Reproduce the old schema, which predates the migration receipt as well.
            legacy.CommandText = "UPDATE BoardCards SET Number = 42, CardKey = NULL WHERE Id = $id; DROP TABLE BoardCardSequences; DELETE FROM SchemaMigrations WHERE Component='board';";
            legacy.Parameters.AddWithValue("$id", existing.Id);
            await legacy.ExecuteNonQueryAsync(Ct);
        }

        var migrated = new BoardStore(_connectionString, _connectionString);
        Assert.Equal("PA-42", BoardKeyText.Short((await migrated.FindCardAsync(_project, existing.Id, Ct))!.Key));
        Assert.True(await migrated.DeleteCardAsync(_project, existing.Id, Ct));
        var reopened = new BoardStore(_connectionString, _connectionString);
        Assert.Equal("PA-43", BoardKeyText.Short((await reopened.CreateCardAsync(_project, NewCard("Next"), Ct)).Key));
    }

    [Fact]
    public async Task Keys_AllocateAtomically_AcrossStoreInstances()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var otherStore = new BoardStore(_connectionString, _connectionString);
        var cancellationToken = Ct;
        var cards = await Task.WhenAll(Enumerable.Range(0, 12).Select(index => Task.Run(() =>
            (index % 2 == 0 ? _store : otherStore).CreateCardAsync(_project, NewCard($"Card {index}"), cancellationToken),
            cancellationToken)));

        Assert.Equal(Enumerable.Range(1, 12), cards.Select(card => card.Number).Order());
    }

    [Fact]
    public async Task Keys_UseTheSameProjectCaseRules_AsCardLookups()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("First"), Ct);
        Assert.True(await _store.DeleteCardAsync(_project, first.Id, Ct));
        var alternate = _project.ToUpperInvariant();
        await _store.EnsureDefaultColumnsAsync(alternate, Ct);

        var next = await _store.CreateCardAsync(alternate, NewCard("Next"), Ct);
        // Linux treats the upper-cased path as a second project, whose initials PA are taken.
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? "PA-2" : "PROJ-1", BoardKeyText.Short(next.Key));
    }

    [Fact]
    public async Task Keys_TakeTheProjectPrefixFromItsFolderName_OnceForTheProject()
    {
        // Initials of the folder's words (camelCase splits); a one-word name uses its first letters.
        var camel = Path.Combine(_root, "MyRepoName");
        var single = Path.Combine(_root, "monolith");
        await _store.EnsureDefaultColumnsAsync(camel, Ct);
        await _store.EnsureDefaultColumnsAsync(single, Ct);
        Assert.Equal("MRN-1", BoardKeyText.Short((await _store.CreateCardAsync(camel, NewCard("A"), Ct)).Key));
        Assert.Equal("MRN-2", BoardKeyText.Short((await _store.CreateCardAsync(camel, NewCard("B"), Ct)).Key));
        Assert.Equal("MONO-1", BoardKeyText.Short((await _store.CreateCardAsync(single, NewCard("C"), Ct)).Key));
        // The prefix is read back with the card, not recomputed from the path.
        Assert.Equal(["MRN-2", "MRN-1"], (await _store.GetCardsAsync(camel, Ct)).Select(c => BoardKeyText.Short(c.Key)));
        Assert.Equal("MRN-2", BoardKeyText.Short((await _store.FindCardAsync(camel, "mrn-2", Ct))!.Key));
        Assert.Equal("MONO-1", BoardKeyText.Short((await _store.GetCardDetailAsync(single, "MONO-1", Ct))!.Card.Key));
    }

    [Fact]
    public async Task Keys_NeverShareAPrefixBetweenProjects_FallingBackToLettersThenRandom()
    {
        var first = Path.Combine(_root, "pretty-cool");
        var second = Path.Combine(_root, "plain-cake");
        var third = Path.Combine(_root, "p-c");
        foreach (var project in new[] { first, second, third })
            await _store.EnsureDefaultColumnsAsync(project, Ct);

        Assert.Equal("PC-1", BoardKeyText.Short((await _store.CreateCardAsync(first, NewCard("A"), Ct)).Key));
        // Same initials as the first project: the next candidate is the folder's first letters.
        Assert.Equal("PLAI-1", BoardKeyText.Short((await _store.CreateCardAsync(second, NewCard("B"), Ct)).Key));
        // Nothing usable is left: four random letters, still checked against every project.
        var random = BoardKeyText.Short((await _store.CreateCardAsync(third, NewCard("C"), Ct)).Key);
        Assert.Matches("^[A-Z]{4}-1$", random);
        Assert.NotEqual("PLAI-1", random);
        Assert.Equal(random[..4] + "-2", BoardKeyText.Short((await _store.CreateCardAsync(third, NewCard("D"), Ct)).Key));
    }

    [Fact]
    public async Task Keys_KeepVB_ForProjectsNumberedBeforePrefixesExisted()
    {
        // A project that numbers cards but has no prefix row was numbered by a build that predates
        // prefixes, or by an older binary running beside this one. Those keys have been shown as
        // VB-n and stay that way, whichever binary numbers the next card.
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("First"), Ct);
        Assert.Equal("PA-1", BoardKeyText.Short(first.Key));
        await using (var connection = new SqliteConnection(_connectionString))
        {
            await connection.OpenAsync(Ct);
            await using var forget = connection.CreateCommand();
            // Such a binary also stored no key on its cards (VB-51).
            forget.CommandText = "DELETE FROM BoardProjectKeys; UPDATE BoardCards SET CardKey = NULL;";
            await forget.ExecuteNonQueryAsync(Ct);
        }

        Assert.Equal("VB-1", BoardKeyText.Short((await _store.FindCardAsync(_project, first.Id, Ct))!.Key));
        Assert.Equal("VB-2", BoardKeyText.Short((await _store.CreateCardAsync(_project, NewCard("Second"), Ct)).Key));
        Assert.Equal("VB-1", BoardKeyText.Short((await _store.FindCardAsync(_project, "VB-1", Ct))!.Key));
        Assert.Null(await _store.FindCardAsync(_project, "PA-1", Ct));
        // Reopening (the migration pass) leaves the VB decision in place.
        var reopened = new BoardStore(_connectionString, _connectionString);
        Assert.Equal("VB-3", BoardKeyText.Short((await reopened.CreateCardAsync(_project, NewCard("Third"), Ct)).Key));
    }

    [Fact]
    public async Task Keys_ResolveByTheProjectPrefixOrLegacyVB_NeverByAnotherProjects()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        await _store.EnsureDefaultColumnsAsync(_otherProject, Ct);
        var card = await _store.CreateCardAsync(_project, NewCard("Mine"), Ct);
        await _store.CreateCardAsync(_otherProject, NewCard("Theirs"), Ct);

        Assert.Equal(card.Id, (await _store.FindCardAsync(_project, "PA-1", Ct))!.Id);
        Assert.Equal(card.Id, (await _store.FindCardAsync(_project, "pa-1", Ct))!.Id);
        // What an older binary displays for the same card still resolves...
        Assert.Equal(card.Id, (await _store.FindCardAsync(_project, "VB-1", Ct))!.Id);
        // ...but another project's key does not quietly become this project's number 1.
        Assert.Null(await _store.FindCardAsync(_project, "PB-1", Ct));
        Assert.Null(await _store.GetCardDetailAsync(_project, "PB-1", Ct));
        Assert.Empty(await _store.GetNotesAsync(_project, "PB-1", Ct));
    }

    [Fact]
    public async Task DeleteCard_RenumbersItsLane_AndRemovesTheCardAndItsRails()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var a = await _store.CreateCardAsync(_project, NewCard("A"), Ct);
        var b = await _store.CreateCardAsync(_project, NewCard("B"), Ct);
        await _store.AddCommentAsync(_project, a.Id, BoardAuthor.User(), "note", Ct);
        await _store.LinkSessionAsync(_project, a.Id, "session-1", "tab-1", "base:claude", "claude", "Claude · PA-1", BoardSessionRecord.LaunchOrigin, Ct);
        await _store.AddCommitAsync(_project, a.Id, "0123456789abcdef", "Rob", "msg", DateTime.UtcNow, Snapshot(), Ct);
        await _store.AddAttachmentContentAsync(_project, a.Id, "shot.png", "image/png", [137, 80, 78, 71, 13, 10, 26, 10], Ct);

        Assert.True(await _store.DeleteCardAsync(_project, a.Id, Ct));
        Assert.False(await _store.DeleteCardAsync(_project, a.Id, Ct));
        Assert.Equal(0, (await _store.FindCardAsync(_project, b.Id, Ct))!.Position);
        Assert.Null(await _store.FindSessionLinkAsync("session-1", Ct));
        Assert.Null(await _store.FindCardAsync(_project, a.Id, Ct));
        Assert.Null(await _store.FindCardAsync(_project, a.Key, Ct));
        Assert.Null(await _store.GetCardDetailAsync(_project, a.Id, Ct));
        Assert.Equal(b.Id, Assert.Single(await _store.GetCardsAsync(_project, Ct)).Id);

        // VIBE-282: the card and its content are removed, including the former Card Log.
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(Ct);
        foreach (var table in new[] { "BoardCardSessions", "BoardCommits", "BoardCommitSnapshots", "BoardAttachments" })
        {
            await using var count = connection.CreateCommand();
            count.CommandText = $"SELECT COUNT(*) FROM {table} WHERE CardId = $card";
            count.Parameters.AddWithValue("$card", a.Id);
            Assert.Equal(0L, (long)(await count.ExecuteScalarAsync(Ct))!);
        }
        await using var deleted = connection.CreateCommand();
        deleted.CommandText = """
            SELECT (SELECT COUNT(*) FROM BoardCards WHERE Id = $card),
                   (SELECT COUNT(*) FROM BoardComments WHERE CardId = $card AND Kind = 'comment'),
                   (SELECT COUNT(*) FROM BoardComments WHERE CardId = $card AND Kind = 'deleted' AND AuthorKind = 'user');
            """;
        deleted.Parameters.AddWithValue("$card", a.Id);
        await using var reader = await deleted.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal(0L, reader.GetInt64(0));
        Assert.Equal(0L, reader.GetInt64(1));
        Assert.Equal(0L, reader.GetInt64(2));
    }

    [Fact]
    public async Task DeleteColumn_MovesCardsToLeftmostLane_AndRefusesTheLastOne()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var columns = await _store.GetColumnsAsync(_project, Ct);
        var backlog = columns[0];
        var ready = columns[1];
        var inBacklog = await _store.CreateCardAsync(_project, NewCard("stay") with { ColumnId = backlog.Id }, Ct);
        var inReady = await _store.CreateCardAsync(_project, NewCard("move") with { ColumnId = ready.Id }, Ct);

        var result = await _store.DeleteColumnAsync(_project, ready.Id, Ct);
        Assert.Equal(backlog.Id, result!.MovedToColumnId);
        Assert.Equal(1, result.MovedCards);
        var moved = await _store.FindCardAsync(_project, inReady.Id, Ct);
        Assert.Equal(backlog.Id, moved!.ColumnId);
        Assert.Equal(1, moved.Position);
        Assert.Equal(0, (await _store.FindCardAsync(_project, inBacklog.Id, Ct))!.Position);
        Assert.Equal(Enumerable.Range(0, 4), (await _store.GetColumnsAsync(_project, Ct)).Select(c => c.Position));

        for (var remaining = 4; remaining > 1; remaining--)
        {
            var last = (await _store.GetColumnsAsync(_project, Ct)).Last();
            Assert.NotNull(await _store.DeleteColumnAsync(_project, last.Id, Ct));
        }
        var only = Assert.Single(await _store.GetColumnsAsync(_project, Ct));
        await Assert.ThrowsAsync<BoardConflictException>(() => _store.DeleteColumnAsync(_project, only.Id, Ct));
        Assert.Null(await _store.DeleteColumnAsync(_project, "col_missing", Ct));
    }

    [Fact]
    public async Task ReorderColumns_RequiresEveryLaneExactlyOnce()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var ids = (await _store.GetColumnsAsync(_project, Ct)).Select(c => c.Id).ToList();
        ids.Reverse();
        var reordered = await _store.ReorderColumnsAsync(_project, ids, Ct);
        Assert.Equal(ids, reordered.Select(c => c.Id));

        await Assert.ThrowsAsync<BoardValidationException>(() => _store.ReorderColumnsAsync(_project, ids.Take(2).ToList(), Ct));
        await Assert.ThrowsAsync<BoardValidationException>(() => _store.ReorderColumnsAsync(_project, [.. ids, ids[0]], Ct));
    }

    [Fact]
    public async Task Sessions_LinkOnce_AndResolveBackToTheirCardAndProject()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var card = await _store.CreateCardAsync(_project, NewCard("A"), Ct);
        var link = await _store.LinkSessionAsync(_project, card.Id, "sess-1", null, "env:3:codex", "codex", "Codex", BoardSessionRecord.McpOrigin, Ct);
        Assert.NotNull(link);
        await Assert.ThrowsAsync<BoardConflictException>(() =>
            _store.LinkSessionAsync(_project, card.Id, "sess-1", null, "env:3:codex", "codex", "Codex", BoardSessionRecord.McpOrigin, Ct));

        var found = await _store.FindSessionLinkAsync("sess-1", Ct);
        Assert.Equal(card.Id, found!.CardId);
        Assert.Equal(BoardStore.NormalizeProjectPath(_project), found.ProjectPath);

        var renamed = await _store.RenameSessionAsync(_project, card.Id, "sess-1", "Codex · PA-1", Ct);
        Assert.Equal("Codex · PA-1", BoardKeyText.Short(renamed!.DisplayName));
        Assert.True(await _store.UnlinkSessionAsync(_project, card.Id, "sess-1", Ct));
        Assert.Null(await _store.FindSessionLinkAsync("sess-1", Ct));
    }

    [Fact]
    public async Task Commits_RejectDuplicates_AndExactShaUnlinks()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var card = await _store.CreateCardAsync(_project, NewCard("A"), Ct);
        const string sha = "89abcdef0123456789abcdef0123456789abcdef";
        Assert.NotNull(await _store.AddCommitAsync(_project, card.Id, sha, "Rob", "Fix it", DateTime.UtcNow, Snapshot(), Ct));
        await Assert.ThrowsAsync<BoardConflictException>(() => _store.AddCommitAsync(_project, card.Id, sha, "Rob", "Fix it", DateTime.UtcNow, new SandboxDiffResponse([], 0), Ct));
        var reopened = new BoardStore(_connectionString, _connectionString);
        var saved = await reopened.GetCommitSnapshotAsync(_project, card.Id, sha, Ct);
        Assert.Equal(Snapshot().Files, saved!.Files);
        Assert.Equal(1, saved.TotalChanges);
        Assert.Null(await reopened.GetCommitSnapshotAsync(_otherProject, card.Id, sha, Ct));
        Assert.True(await _store.RemoveCommitAsync(_project, card.Id, sha, Ct));
        Assert.Empty(await _store.GetCommitsAsync(_project, card.Id, Ct));
        Assert.Null(await _store.GetCommitSnapshotAsync(_project, card.Id, sha, Ct));
    }

    [Fact]
    public async Task RemoveCommit_DeletesOnlyTheExactSha()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var card = await _store.CreateCardAsync(_project, NewCard("A"), Ct);
        const string first = "abc1234aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string second = "abc1234bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        Assert.NotNull(await _store.AddCommitAsync(_project, card.Id, first, "Rob", "One", DateTime.UtcNow, Snapshot(), Ct));
        Assert.NotNull(await _store.AddCommitAsync(_project, card.Id, second, "Rob", "Two", DateTime.UtcNow, Snapshot(), Ct));

        Assert.False(await _store.RemoveCommitAsync(_project, card.Id, "abc1234", Ct));
        Assert.Equal(2, (await _store.GetCommitsAsync(_project, card.Id, Ct)).Count);

        Assert.True(await _store.RemoveCommitAsync(_project, card.Id, first, Ct));
        var remaining = Assert.Single(await _store.GetCommitsAsync(_project, card.Id, Ct));
        Assert.Equal(second, remaining.Sha);
        Assert.NotNull(await _store.GetCommitSnapshotAsync(_project, card.Id, second, Ct));
        Assert.Null(await _store.GetCommitSnapshotAsync(_project, card.Id, first, Ct));
    }

    [Fact]
    public async Task SessionCommitSharing_IsProjectScoped_AndPreservesExistingSnapshots()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        await _store.EnsureDefaultColumnsAsync(_otherProject, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("A"), Ct);
        var second = await _store.CreateCardAsync(_project, NewCard("B"), Ct);
        var outside = await _store.CreateCardAsync(_otherProject, NewCard("Foreign"), Ct);
        await _store.LinkSessionAsync(_project, first.Id, "shared", null, "", "codex", "Codex", BoardSessionRecord.McpOrigin, Ct);
        await _store.LinkSessionAsync(_project, second.Id, "shared", null, "", "codex", "Codex", BoardSessionRecord.McpOrigin, Ct);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(Ct);
        await using var legacy = connection.CreateCommand();
        // Even inconsistent links written outside the service must not fan out across projects.
        legacy.CommandText = """
            INSERT INTO BoardAdditionalCardSessions (SessionId, CardId, TabId, Selection, Cli, DisplayName, Origin, CreatedUTC)
            SELECT SessionId, $foreign, TabId, Selection, Cli, DisplayName, Origin, CreatedUTC FROM BoardCardSessions WHERE SessionId = 'shared';
            """;
        legacy.Parameters.AddWithValue("$foreign", outside.Id);
        await legacy.ExecuteNonQueryAsync(Ct);
        const string sha = "89abcdef0123456789abcdef0123456789abcdef";
        var original = await _store.AddCommitAsync(_project, second.Id, sha, "Rob", "Fix", DateTime.UtcNow, Snapshot(), Ct);
        await _store.AddCommitAsync(_project, second.Id, sha, "Rob", "Fix", DateTime.UtcNow, new SandboxDiffResponse([], 0), Ct, sessionId: "shared");
        Assert.Single(await _store.GetCommitsAsync(_project, first.Id, Ct));
        Assert.Equal(original, Assert.Single(await _store.GetCommitsAsync(_project, second.Id, Ct)));
        Assert.Equal(Snapshot().Files, (await _store.GetCommitSnapshotAsync(_project, second.Id, sha, Ct))!.Files);
        Assert.Empty(await _store.GetCommitsAsync(_otherProject, outside.Id, Ct));
    }

    [Fact]
    public async Task SessionCommitSharing_SnapshotFailureRollsBackEveryCard()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("A"), Ct);
        var second = await _store.CreateCardAsync(_project, NewCard("B"), Ct);
        foreach (var card in new[] { first, second })
            await _store.LinkSessionAsync(_project, card.Id, "shared", null, "", "codex", "Codex", BoardSessionRecord.McpOrigin, Ct);
        var before = (await _store.GetCardsAsync(_project, Ct)).ToDictionary(c => c.Id, c => c.UpdatedUtc);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(Ct);
        await using var trigger = connection.CreateCommand();
        trigger.CommandText = $"""
            CREATE TRIGGER FailSecondSnapshot BEFORE INSERT ON BoardCommitSnapshots
            WHEN NEW.CardId = '{second.Id}'
            BEGIN SELECT RAISE(ABORT, 'snapshot failure'); END;
            """;
        await trigger.ExecuteNonQueryAsync(Ct);
        const string sha = "89abcdef0123456789abcdef0123456789abcdef";
        await Assert.ThrowsAsync<SqliteException>(() => _store.AddCommitAsync(_project, first.Id, sha, "Rob", "Fix", DateTime.UtcNow, Snapshot(), Ct, sessionId: "shared"));
        foreach (var card in new[] { first, second })
        {
            Assert.Empty(await _store.GetCommitsAsync(_project, card.Id, Ct));
            Assert.Null(await _store.GetCommitSnapshotAsync(_project, card.Id, sha, Ct));
            Assert.Equal(before[card.Id], (await _store.FindCardAsync(_project, card.Id, Ct))!.UpdatedUtc);
        }
    }

    [Fact]
    public async Task SnapshotWriteFailure_RollsBackTheCommitLink()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var card = await _store.CreateCardAsync(_project, NewCard("A"), Ct);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(Ct);
        await using var trigger = connection.CreateCommand();
        trigger.CommandText = """
            CREATE TRIGGER FailSnapshot BEFORE INSERT ON BoardCommitSnapshots
            BEGIN SELECT RAISE(ABORT, 'Simulated snapshot write failure'); END;
            """;
        await trigger.ExecuteNonQueryAsync(Ct);

        await Assert.ThrowsAsync<SqliteException>(() => _store.AddCommitAsync(
            _project, card.Id, "89abcdef0123456789abcdef0123456789abcdef", "Rob", "Fix", DateTime.UtcNow, Snapshot(), Ct));

        Assert.Empty(await _store.GetCommitsAsync(_project, card.Id, Ct));
    }

    private static SandboxDiffResponse Snapshot() =>
        new([new SandboxDiffFileResponse("a.cs", "csharp", "old\n", "new\n")], 1);

    [Fact]
    public async Task ProjectPaths_AreNormalised_ForLookups()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var card = await _store.CreateCardAsync(_project, NewCard("A"), Ct);
        var withTrailingSeparator = _project + Path.DirectorySeparatorChar;
        Assert.NotNull(await _store.FindCardAsync(withTrailingSeparator, card.Key, Ct));
        Assert.Single(await _store.GetCardsAsync(withTrailingSeparator, Ct));
    }

    [Fact]
    public async Task Notes_AreCompatibilityAliasesForComments()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var card = await _store.CreateCardAsync(_project, NewCard("A"), Ct);
        var note = await _store.AddNoteAsync(_project, card.Id, BoardAuthor.Agent("Codex", "codex", "sess-1"), "scratch", Ct);
        var comment = await _store.AddCommentAsync(_project, card.Id, BoardAuthor.User(), "visible", Ct);

        Assert.StartsWith("cm_", note!.Id);
        Assert.Equal(BoardCommentKinds.Comment, note.Kind);
        Assert.StartsWith("cm_", comment!.Id);
        Assert.Equal(BoardCommentKinds.Comment, comment.Kind);

        var detail = (await _store.GetCardDetailAsync(_project, card.Id, Ct))!;
        Assert.Equal(2, detail.Comments.Count);
        Assert.Contains(detail.Comments, c => c.Body == "visible");
        Assert.Contains(detail.Comments, c => c.Body == "scratch");
        Assert.Empty(detail.Notes);
        Assert.Equal(2, detail.Card.CommentCount);
        Assert.Equal(2, (await _store.GetNotesAsync(_project, card.Key, Ct)).Count);
        Assert.Empty(await _store.GetNotesAsync(_project, "PA-99", Ct));

        // Permanent deletion removes both discussion kinds.
        Assert.True(await _store.DeleteCardAsync(_project, card.Id, Ct));
        Assert.Empty(await _store.GetNotesAsync(_project, card.Key, Ct));
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(Ct);
        await using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM BoardComments WHERE CardId = $card AND Kind IN ('comment','note')";
        count.Parameters.AddWithValue("$card", card.Id);
        Assert.Equal(0L, (long)(await count.ExecuteScalarAsync(Ct))!);
    }

    [Fact]
    public async Task ABoardVersion1Database_GainsTheKindColumn_AndKeepsOldCommentsAsComments()
    {
        // A file the previous build left behind: board/1 applied, BoardComments without Kind.
        var legacyRoot = Path.Combine(_root, "legacy");
        Directory.CreateDirectory(legacyRoot);
        // Pooling=False like the fixture string: no parallel ClearAllPools() can touch it.
        var connectionString = $"Data Source={Path.Combine(legacyRoot, "state.db")};Mode=ReadWriteCreate;Cache=Shared;Pooling=False";
        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync(Ct);
            await using var setup = connection.CreateCommand();
            setup.CommandText = """
                CREATE TABLE SchemaMigrations (Component TEXT NOT NULL, Version INTEGER NOT NULL CHECK (Version > 0), AppliedUTC TEXT NOT NULL, AppliedBy TEXT, PRIMARY KEY (Component, Version));
                INSERT INTO SchemaMigrations VALUES ('board', 1, '2026-09-16T13:38:52Z', NULL);
                CREATE TABLE BoardColumns (Id TEXT PRIMARY KEY, ProjectPath TEXT NOT NULL, Name TEXT NOT NULL, WipLimit INTEGER NULL, Position INTEGER NOT NULL, Color TEXT NOT NULL, CreatedUTC TEXT NOT NULL, UpdatedUTC TEXT NOT NULL);
                CREATE TABLE BoardCards (Id TEXT PRIMARY KEY, ProjectPath TEXT NOT NULL, Number INTEGER NOT NULL, ColumnId TEXT NOT NULL REFERENCES BoardColumns(Id), Position INTEGER NOT NULL, Title TEXT NOT NULL, Description TEXT NOT NULL DEFAULT '', Assignee TEXT NULL, Priority TEXT NOT NULL DEFAULT 'medium', Points INTEGER NULL, Tags TEXT NOT NULL DEFAULT '[]', Blocked INTEGER NOT NULL DEFAULT 0, CreatedUTC TEXT NOT NULL, UpdatedUTC TEXT NOT NULL, UNIQUE(ProjectPath, Number));
                CREATE TABLE BoardCardSequences (ProjectPath TEXT PRIMARY KEY COLLATE NOCASE, LastNumber INTEGER NOT NULL);
                CREATE TABLE BoardComments (Id TEXT PRIMARY KEY, CardId TEXT NOT NULL REFERENCES BoardCards(Id) ON DELETE CASCADE, AuthorKind TEXT NOT NULL, AuthorLabel TEXT NOT NULL, AuthorCli TEXT NULL, SessionId TEXT NULL, Body TEXT NOT NULL, CreatedUTC TEXT NOT NULL);
                CREATE TABLE BoardCardSessions (SessionId TEXT PRIMARY KEY, CardId TEXT NOT NULL REFERENCES BoardCards(Id) ON DELETE CASCADE, TabId TEXT NULL, Selection TEXT NOT NULL, Cli TEXT NOT NULL, DisplayName TEXT NOT NULL, Origin TEXT NOT NULL, CreatedUTC TEXT NOT NULL);
                CREATE TABLE BoardAttachments (Id TEXT PRIMARY KEY, CardId TEXT NOT NULL REFERENCES BoardCards(Id) ON DELETE CASCADE, Name TEXT NOT NULL, MimeType TEXT NOT NULL, Bytes INTEGER NOT NULL, DataUrl TEXT NOT NULL, CreatedUTC TEXT NOT NULL, DeletedUTC TEXT);
                CREATE TABLE BoardAttachmentContents (AttachmentId TEXT PRIMARY KEY REFERENCES BoardAttachments(Id) ON DELETE CASCADE, Content BLOB NOT NULL);
                CREATE TABLE BoardCommits (CardId TEXT NOT NULL REFERENCES BoardCards(Id) ON DELETE CASCADE, Sha TEXT NOT NULL, Author TEXT NOT NULL, Message TEXT NOT NULL, CommittedUTC TEXT NOT NULL, LinkedUTC TEXT NOT NULL, PRIMARY KEY (CardId, Sha));
                CREATE TABLE BoardCommitSnapshots (CardId TEXT NOT NULL, Sha TEXT NOT NULL, SnapshotJson TEXT NOT NULL, PRIMARY KEY (CardId, Sha), FOREIGN KEY (CardId, Sha) REFERENCES BoardCommits(CardId, Sha) ON DELETE CASCADE);
                CREATE TABLE BoardCardOptions (CardId TEXT PRIMARY KEY REFERENCES BoardCards(Id) ON DELETE CASCADE, OptionsJson TEXT NOT NULL);
                CREATE TABLE BoardDescriptionRevisions (CardId TEXT NOT NULL REFERENCES BoardCards(Id) ON DELETE CASCADE, Revision INTEGER NOT NULL, Description TEXT NOT NULL, CreatedUTC TEXT NOT NULL, Source TEXT NOT NULL, AuthorKind TEXT NOT NULL, AuthorLabel TEXT NOT NULL, AuthorCli TEXT NULL, AuthorSessionId TEXT NULL, PRIMARY KEY (CardId, Revision));
                CREATE TABLE BoardDescriptionSessionEvents (CardId TEXT NOT NULL, Revision INTEGER NOT NULL, SessionId TEXT NOT NULL, Kind TEXT NOT NULL, Status TEXT NOT NULL, CreatedUTC TEXT NOT NULL, UpdatedUTC TEXT NOT NULL, Message TEXT NULL, PRIMARY KEY (CardId, Revision, SessionId, Kind), FOREIGN KEY (CardId, Revision) REFERENCES BoardDescriptionRevisions(CardId, Revision) ON DELETE CASCADE);
                CREATE TABLE BoardDescriptionRevisionAttachments (CardId TEXT NOT NULL, Revision INTEGER NOT NULL, AttachmentId TEXT NOT NULL REFERENCES BoardAttachments(Id) ON DELETE CASCADE, PRIMARY KEY (CardId, Revision, AttachmentId), FOREIGN KEY (CardId, Revision) REFERENCES BoardDescriptionRevisions(CardId, Revision) ON DELETE CASCADE);
                INSERT INTO BoardColumns VALUES ('col_1', $project, 'Backlog', NULL, 0, '#64748b', '2026-09-16T00:00:00Z', '2026-09-16T00:00:00Z');
                INSERT INTO BoardCards (Id, ProjectPath, Number, ColumnId, Position, Title, CreatedUTC, UpdatedUTC) VALUES ('card_1', $project, 1, 'col_1', 0, 'Old', '2026-09-16T00:00:00Z', '2026-09-16T00:00:00Z');
                INSERT INTO BoardComments VALUES ('cm_1', 'card_1', 'user', 'You', NULL, NULL, 'written before Kind existed', '2026-09-16T00:00:00Z');
                """;
            setup.Parameters.AddWithValue("$project", BoardStore.NormalizeProjectPath(_project));
            await setup.ExecuteNonQueryAsync(Ct);
        }

        var store = new BoardStore(connectionString, connectionString);
        var detail = (await store.GetCardDetailAsync(_project, "VB-1", Ct))!;
        // Numbered before prefixes existed: board/11 seeds VB, so the key it always had stays.
        Assert.Equal("VB-1", BoardKeyText.Short(detail.Card.Key));
        Assert.Equal("written before Kind existed", Assert.Single(detail.Comments).Body);
        Assert.Equal(BoardCommentKinds.Comment, detail.Comments[0].Kind);
        Assert.Empty(detail.Notes);
        Assert.Equal(1, detail.Card.CommentCount);
        Assert.NotNull(await store.AddNoteAsync(_project, "card_1", BoardAuthor.User(), "new note", Ct));

        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync(Ct);
            await using var ledger = connection.CreateCommand();
            ledger.CommandText = "SELECT COUNT(*) FROM SchemaMigrations WHERE Component = 'board' AND Version = 2;";
            Assert.Equal(1L, (long)(await ledger.ExecuteScalarAsync(Ct))!);
        }
    }

    [Fact]
    public async Task BoardOrder_PersistsDefaultAndRejectsInvalidOrStaleListsAtomically()
    {
        var first = await _store.CreateBoardAsync(_project, "First", Ct);
        var second = await _store.CreateBoardAsync(_project, "Second", Ct);
        var third = await _store.CreateBoardAsync(_project, "Third", Ct);
        var foreign = await _store.CreateBoardAsync(_otherProject, "Foreign", Ct);
        var ids = new[] { third.Id, first.Id, second.Id };

        var ordered = await _store.ReorderBoardsAsync(_project, ids, Ct);
        Assert.Equal(ids, ordered.Select(board => board.Id));
        Assert.Equal([0, 1, 2], ordered.Select(board => board.Position));
        var reopened = new BoardStore(_connectionString, _connectionString);
        Assert.Equal(ids, (await reopened.GetBoardsAsync(_project, Ct)).Select(board => board.Id));
        Assert.All(await reopened.GetColumnsAsync(_project, Ct), lane => Assert.Equal(third.Id, lane.BoardId));

        foreach (var invalid in new[] { new[] { first.Id, second.Id }, new[] { first.Id, first.Id, third.Id },
            new[] { first.Id, second.Id, foreign.Id }, new[] { first.Id, second.Id, "missing" } })
        {
            await Assert.ThrowsAsync<BoardValidationException>(() => _store.ReorderBoardsAsync(_project, invalid, Ct));
            Assert.Equal(ids, (await _store.GetBoardsAsync(_project, Ct)).Select(board => board.Id));
        }
        var added = await _store.CreateBoardAsync(_project, "Added elsewhere", Ct);
        await Assert.ThrowsAsync<BoardValidationException>(() => _store.ReorderBoardsAsync(_project, ids, Ct));
        Assert.Equal(ids.Append(added.Id), (await _store.GetBoardsAsync(_project, Ct)).Select(board => board.Id));
        Assert.Equal(foreign, Assert.Single(await _store.GetBoardsAsync(_otherProject, Ct)));
    }

    [Fact]
    public async Task Boards_ScopeLanesAndCards_AndKeysStayPerProject()
    {
        Assert.True(await _store.EnsureDefaultColumnsAsync(_project, Ct));
        var main = Assert.Single(await _store.GetBoardsAsync(_project, Ct));
        Assert.Equal("project-a", main.Name);
        Assert.All(await _store.GetColumnsAsync(_project, Ct), column => Assert.Equal(main.Id, column.BoardId));

        var sprint = await _store.CreateBoardAsync(_project, "Sprint 2", Ct);
        Assert.Equal(1, sprint.Position);
        Assert.Equal(BoardStore.DefaultLanes.Select(l => l.Name), (await _store.GetColumnsAsync(_project, Ct, sprint.Id)).Select(c => c.Name));
        // Null still means the first board; the second board's lanes are separate rows.
        Assert.Equal(await _store.GetColumnsAsync(_project, Ct), await _store.GetColumnsAsync(_project, Ct, main.Id));
        Assert.Equal(10, (await _store.GetAllColumnsAsync(_project, Ct)).Count);
        await Assert.ThrowsAsync<BoardValidationException>(() => _store.GetColumnsAsync(_project, Ct, "brd_missing"));

        var onMain = await _store.CreateCardAsync(_project, NewCard("Main card"), Ct);
        var onSprint = await _store.CreateCardAsync(_project, NewCard("Sprint card") with { BoardId = sprint.Id }, Ct);
        Assert.Equal("PA-1", BoardKeyText.Short(onMain.Key));
        Assert.Equal("PA-2", BoardKeyText.Short(onSprint.Key));
        Assert.Equal(main.Id, onMain.BoardId);
        Assert.Equal(sprint.Id, onSprint.BoardId);
        Assert.Equal([onMain.Id], (await _store.GetCardsAsync(_project, Ct)).Select(c => c.Id));
        Assert.Equal([onSprint.Id], (await _store.GetCardsAsync(_project, Ct, sprint.Id)).Select(c => c.Id));
        Assert.Equal(sprint.Id, (await _store.FindCardAsync(_project, "PA-2", Ct))!.BoardId);
        var counts = await _store.CountCardsByBoardAsync(_project, Ct);
        Assert.Equal(2, counts.Count);
        Assert.Equal(1, counts[main.Id]);
        Assert.Equal(1, counts[sprint.Id]);

        // Cards retain their identity when moving to another board.
        var sprintDone = (await _store.GetColumnsAsync(_project, Ct, sprint.Id)).Last();
        await _store.UpdateCardAsync(_project, onMain.Id, new BoardCardPatch(ColumnId: sprintDone.Id), Ct);
        Assert.Empty(await _store.GetCardsAsync(_project, Ct, main.Id));
        Assert.Equal(onMain.Key, (await _store.FindCardAsync(_project, onMain.Id, Ct))!.Key);

        // Lane operations stay on their board: a new lane appends to its board, a reorder names its board's lanes.
        var extra = await _store.CreateColumnAsync(_project, "QA", "#ffffff", Ct, sprint.Id);
        Assert.Equal(sprint.Id, extra.BoardId);
        Assert.Equal(5, extra.Position);
        var sprintIds = (await _store.GetColumnsAsync(_project, Ct, sprint.Id)).Select(c => c.Id).ToList();
        sprintIds.Reverse();
        Assert.Equal(sprintIds, (await _store.ReorderColumnsAsync(_project, sprintIds, Ct)).Select(c => c.Id));
        await Assert.ThrowsAsync<BoardValidationException>(() => _store.ReorderColumnsAsync(_project, sprintIds, Ct, main.Id));

        Assert.Equal("Sprint 2 (closed)", (await _store.RenameBoardAsync(_project, sprint.Id, "Sprint 2 (closed)", null, Ct))!.Name);
        Assert.Null(await _store.RenameBoardAsync(_project, "brd_missing", "x", null, Ct));

        var deleted = await _store.DeleteBoardAsync(_project, sprint.Id, Ct);
        Assert.Equal(2, deleted!.DeletedCards);
        Assert.Equal(6, deleted.DeletedColumns);
        Assert.Null(await _store.FindCardAsync(_project, "PA-2", Ct));
        Assert.Equal(main.Id, Assert.Single(await _store.GetBoardsAsync(_project, Ct)).Id);
        await Assert.ThrowsAsync<BoardConflictException>(() => _store.DeleteBoardAsync(_project, main.Id, Ct));
        Assert.Null(await _store.DeleteBoardAsync(_project, "brd_missing", Ct));
        // Numbers were consumed by the deleted board's cards and never come back.
        Assert.Equal("PA-3", BoardKeyText.Short((await _store.CreateCardAsync(_project, NewCard("Next"), Ct)).Key));
    }

    [Fact]
    public async Task LanesWithoutABoard_AreAdoptedIntoADefaultBoard_OnReopen()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var card = await _store.CreateCardAsync(_project, NewCard("Old"), Ct);
        await using (var connection = new SqliteConnection(_connectionString))
        {
            await connection.OpenAsync(Ct);
            await using var legacy = connection.CreateCommand();
            // What a pre-board/4 file (or an older binary writing lanes today) leaves behind.
            legacy.CommandText = "UPDATE BoardColumns SET BoardId = NULL; DELETE FROM Boards;";
            await legacy.ExecuteNonQueryAsync(Ct);
        }

        var reopened = new BoardStore(_connectionString, _connectionString);
        var board = Assert.Single(await reopened.GetBoardsAsync(_project, Ct));
        Assert.Equal("project-a", board.Name);
        Assert.StartsWith("brd_", board.Id);
        Assert.All(await reopened.GetColumnsAsync(_project, Ct), column => Assert.Equal(board.Id, column.BoardId));
        Assert.Equal(board.Id, (await reopened.FindCardAsync(_project, card.Key, Ct))!.BoardId);
        Assert.Equal([card.Id], (await reopened.GetCardsAsync(_project, Ct)).Select(c => c.Id));
        Assert.False(await reopened.EnsureDefaultColumnsAsync(_project, Ct));
    }

    [Fact]
    public async Task FirstBoard_UsesTheCustomProjectName_ThenTheFolder_AndNeverMain()
    {
        Assert.Equal("Vibe Rails", BoardStore.ChooseDefaultBoardName("  Vibe Rails  ", "repo"));
        Assert.Equal("repo", BoardStore.ChooseDefaultBoardName("   ", "repo"));
        Assert.Equal("repo", BoardStore.ChooseDefaultBoardName("Main", "repo"));
        Assert.Equal(BoardStore.FallbackBoardName, BoardStore.ChooseDefaultBoardName(null, "main"));
        Assert.Equal(new string('n', 60), BoardStore.ChooseDefaultBoardName(new string('n', 80), "repo"));

        var named = Path.Combine(_root, "named-repo");
        await using (var state = new SqliteConnection(_connectionString))
        {
            await state.OpenAsync(Ct);
            await using var sessions = state.CreateCommand();
            sessions.CommandText = SqlStrings.CreateSessionsTable;
            await sessions.ExecuteNonQueryAsync(Ct);
            await using var insert = state.CreateCommand();
            insert.CommandText = """
                INSERT INTO Sessions (Id, Cli, WorkingDirectory, ProjectDisplayName, StartedUTC)
                VALUES ('sess', 'grok', $dir, '  My Project  ', '2026-09-30T00:00:00.0000000Z');
                """;
            insert.Parameters.AddWithValue("$dir", BoardStore.NormalizeProjectPath(named));
            await insert.ExecuteNonQueryAsync(Ct);
        }

        Assert.True(await _store.EnsureDefaultColumnsAsync(named, Ct));
        Assert.Equal("My Project", Assert.Single(await _store.GetBoardsAsync(named, Ct)).Name);

        // A board that already exists keeps the name it has, including one a person called Main.
        var kept = Path.Combine(_root, "kept");
        await _store.CreateBoardAsync(kept, "Main", Ct);
        Assert.False(await _store.EnsureDefaultColumnsAsync(kept, Ct));
        Assert.Equal("Main", Assert.Single(await _store.GetBoardsAsync(kept, Ct)).Name);

        var calledMain = Path.Combine(_root, "Main");
        Assert.True(await _store.EnsureDefaultColumnsAsync(calledMain, Ct));
        Assert.Equal(BoardStore.FallbackBoardName, Assert.Single(await _store.GetBoardsAsync(calledMain, Ct)).Name);
    }

    [Fact]
    public async Task CardLinks_AreBidirectional_Idempotent_AndSurviveReopening()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("First"), Ct);
        var sprint = await _store.CreateBoardAsync(_project, "Sprint", Ct);
        var second = await _store.CreateCardAsync(_project, NewCard("Second") with { BoardId = sprint.Id }, Ct);
        var linked = await _store.LinkCardAsync(_project, first.Key, second.Id, Ct);
        Assert.Equal(sprint.Id, linked!.BoardId);
        Assert.Equal("Sprint", linked.BoardName);
        Assert.Equal("Backlog", linked.ColumnName);
        await _store.LinkCardAsync(_project, second.Key, first.Id, Ct);
        await _store.LinkCardAsync(_project, first.Id, second.Key, Ct);

        var reopened = new BoardStore(_connectionString, _connectionString);
        Assert.Equal(second.Id, Assert.Single((await reopened.GetCardDetailAsync(_project, first.Id, Ct))!.LinkedCards).Id);
        Assert.Equal(first.Id, Assert.Single((await reopened.GetCardDetailAsync(_project, second.Id, Ct))!.LinkedCards).Id);
        Assert.Empty((await reopened.GetCardLinkCandidatesAsync(_project, first.Id, "", Ct))!);
        await _store.UpdateCardAsync(_project, second.Id, new BoardCardPatch(Title: "Renamed"), Ct);
        Assert.Equal("Renamed", Assert.Single((await reopened.GetCardDetailAsync(_project, first.Id, Ct))!.LinkedCards).Title);

        Assert.True(await reopened.UnlinkCardAsync(_project, second.Key, first.Key, Ct));
        Assert.Empty((await reopened.GetCardDetailAsync(_project, first.Id, Ct))!.LinkedCards);
        Assert.Empty((await reopened.GetCardDetailAsync(_project, second.Id, Ct))!.LinkedCards);
        Assert.False(await reopened.UnlinkCardAsync(_project, first.Id, second.Id, Ct));
    }

    [Fact]
    public async Task CardLinks_AllowLocalProjectTargets_ButKeepTheSourceScoped()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        await _store.EnsureDefaultColumnsAsync(_otherProject, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("First"), Ct);
        var second = await _store.CreateCardAsync(_project, NewCard("Second"), Ct);
        var outside = await _store.CreateCardAsync(_otherProject, NewCard("Outside"), Ct);
        await Assert.ThrowsAsync<BoardValidationException>(() => _store.LinkCardAsync(_project, first.Id, first.Key, Ct));
        Assert.Equal(outside.Id, (await _store.LinkCardAsync(_project, first.Id, outside.Id, Ct))!.Id);
        Assert.Null(await _store.LinkCardAsync(_otherProject, first.Id, outside.Id, Ct));
        Assert.Null(await _store.GetCardLinkCandidatesAsync(_otherProject, first.Id, "", Ct));
        Assert.Equal(second.Id, Assert.Single((await _store.GetCardLinkCandidatesAsync(_project, first.Id, "", Ct))!).Id);
        await _store.LinkCardAsync(_project, first.Id, second.Id, Ct);
        Assert.False(await _store.UnlinkCardAsync(_otherProject, first.Id, second.Id, Ct));
        Assert.Equal(2, (await _store.GetCardDetailAsync(_project, first.Id, Ct))!.LinkedCards.Count);
        Assert.Equal(first.Id, Assert.Single((await _store.GetCardDetailAsync(_otherProject, outside.Id, Ct))!.LinkedCards).Id);
        Assert.True(await _store.UnlinkCardAsync(_otherProject, outside.Id, first.Key, Ct));
        Assert.Single((await _store.GetCardDetailAsync(_project, first.Id, Ct))!.LinkedCards);
    }

    [Fact]
    public async Task CardLinks_CascadeWhenEitherCardOrItsBoardIsDeleted()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("First"), Ct);
        var second = await _store.CreateCardAsync(_project, NewCard("Second"), Ct);
        var third = await _store.CreateCardAsync(_project, NewCard("Third"), Ct);
        await _store.LinkCardAsync(_project, first.Id, second.Id, Ct);
        await _store.LinkCardAsync(_project, second.Id, third.Id, Ct);
        await _store.DeleteCardAsync(_project, second.Id, Ct);
        Assert.Empty((await _store.GetCardDetailAsync(_project, first.Id, Ct))!.LinkedCards);
        Assert.Empty((await _store.GetCardDetailAsync(_project, third.Id, Ct))!.LinkedCards);

        var sprint = await _store.CreateBoardAsync(_project, "Sprint", Ct);
        var otherBoardCard = await _store.CreateCardAsync(_project, NewCard("Sprint work") with { BoardId = sprint.Id }, Ct);
        await _store.LinkCardAsync(_project, first.Id, otherBoardCard.Id, Ct);
        await _store.DeleteBoardAsync(_project, sprint.Id, Ct);
        Assert.Empty((await _store.GetCardDetailAsync(_project, first.Id, Ct))!.LinkedCards);
    }

    [Fact]
    public async Task CardLinkSearch_IsBounded_SearchesKeysAndTitles_AndTreatsWildcardsLiterally()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("First"), Ct);
        var target = await _store.CreateCardAsync(_project, NewCard("Fix 100% coverage"), Ct);
        for (var i = 0; i < 51; i++)
            await _store.CreateCardAsync(_project, NewCard($"Other {i}"), Ct);
        Assert.Equal(50, (await _store.GetCardLinkCandidatesAsync(_project, first.Id, "", Ct))!.Count);
        Assert.Equal(target.Id, Assert.Single((await _store.GetCardLinkCandidatesAsync(_project, first.Id, "COVERAGE", Ct))!).Id);
        Assert.Equal(target.Id, Assert.Single((await _store.GetCardLinkCandidatesAsync(_project, first.Id, "%", Ct))!).Id);
        Assert.Equal(target.Id, (await _store.GetCardLinkCandidatesAsync(_project, first.Id, "pa-2", Ct))![0].Id);
        Assert.Empty((await _store.GetCardLinkCandidatesAsync(_project, first.Id, "' OR 1=1 --", Ct))!);
    }

    [Fact]
    public async Task CardLinksMigration_UpgradesAnExistingBoardWithoutChangingItsCards()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var first = await _store.CreateCardAsync(_project, NewCard("Existing"), Ct);
        await using (var connection = new SqliteConnection(_connectionString))
        {
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE BoardCardLinks; DELETE FROM SchemaMigrations WHERE Component='board' AND Version=5;";
            await command.ExecuteNonQueryAsync(Ct);
        }
        var upgraded = new BoardStore(_connectionString, _connectionString);
        var second = await upgraded.CreateCardAsync(_project, NewCard("New"), Ct);
        await upgraded.LinkCardAsync(_project, first.Id, second.Id, Ct);
        Assert.Equal("Existing", (await upgraded.GetCardDetailAsync(_project, first.Id, Ct))!.Card.Title);
        Assert.Single((await upgraded.GetCardDetailAsync(_project, first.Id, Ct))!.LinkedCards);
    }

    private static NewBoardCard NewCard(string title) =>
        new(null, title, "", null, "medium", null, [], false);

    public void Dispose()
    {
        // Connections are unpooled (see the constructor), so nothing is left to clear before
        // deleting the directory.
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A still-open WAL handle on Windows; the temp directory is disposable either way.
        }
    }
}
