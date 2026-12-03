using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using VibeRails.Data.Sqlite;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Launches;
using VibeRails.Services;
using Xunit;

namespace Tests.DB;

public sealed partial class SessionDataExportRepositoryTests
{
    [Theory]
    [InlineData("manual")]
    [InlineData("schedule")]
    [InlineData("board-lane")]
    [InlineData("before-commit")]
    [InlineData("after-commit")]
    public async Task ExportCarriesExactLaunchSnapshotAndSessionRelationship(string trigger)
    {
        var ct = TestContext.Current.CancellationToken;
        var launches = new LaunchStore(ConnectionString(Path.Combine(_root, "launches.db")));
        var jobs = new JobStore(_connectionString);
        var repository = new Repository(_connectionString, launchStoreFactory: () => launches, jobStoreFactory: () => jobs);
        var sessionId = Guid.NewGuid().ToString();
        await InsertSessionAsync(_connectionString, sessionId, DateTime.UtcNow.AddMinutes(-2), 0);
        var preset = await launches.SavePresetAsync(new("preset", "Original reviewer", "private description", LLM.Codex,
            new(), ["private-argument"], "private prompt", true, 0, default, default, Purpose: "code_review"), 0, ct);
        var context = new LaunchExecutionContext(_root, _root, trigger, "occurrence",
            BindingId: "binding", BoardId: "board", CardId: "card", LaneEntryId: "entry",
            SessionOrigin: "lane_review", UserMessage: "private user message");
        var run = await launches.EnqueueAsync(new(context, preset), ct: ct);
        var claim = await launches.TryClaimAsync(run.Id, 3, Environment.ProcessId, DateTime.UtcNow, ct);
        Assert.NotNull(claim);
        Assert.True(await launches.StartAsync(claim, sessionId, "private resolved prompt", _root,
            Environment.ProcessId, DateTime.UtcNow, ct: ct));
        await launches.CompleteAsync(claim, "succeeded", ct: ct);
        // A queued run and another recording must never leak into this session's provenance.
        await launches.EnqueueAsync(new(context with { OccurrenceId = "unstarted" }, preset), ct: ct);
        await launches.SavePresetAsync(preset with { Name = "Changed after launch", Purpose = "work" }, preset.Revision, ct);

        using var output = new MemoryStream();
        await repository.WriteSessionExportAsync(sessionId, output, ct);
        using var json = JsonDocument.Parse(output.ToArray());
        var provenance = json.RootElement.GetProperty("launchProvenance");
        Assert.Equal(1, provenance.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(sessionId, provenance.GetProperty("sessionId").GetString());
        var record = Assert.Single(provenance.GetProperty("records").EnumerateArray());
        Assert.Equal(sessionId, record.GetProperty("sessionId").GetString());
        Assert.Equal(run.Id, record.GetProperty("runId").GetString());
        Assert.Equal("launch", record.GetProperty("source").GetString());
        Assert.Equal(trigger, record.GetProperty("triggerKind").GetString());
        Assert.Equal("Original reviewer", record.GetProperty("definitionName").GetString());
        Assert.Equal("code_review", record.GetProperty("purpose").GetString());
        Assert.Equal("lane_review", record.GetProperty("sessionOrigin").GetString());
        Assert.Equal("binding", record.GetProperty("bindingId").GetString());
        Assert.Equal("card", record.GetProperty("cardId").GetString());
        Assert.Equal("entry", record.GetProperty("laneEntryId").GetString());
        Assert.Equal(["main"], record.GetProperty("relationships").EnumerateArray().Select(value => value.GetString()));
        Assert.DoesNotContain("private", provenance.GetRawText());
        Assert.Empty(await launches.GetSessionLaunchesAsync(Guid.NewGuid().ToString(), ct));
        using var repeated = new MemoryStream();
        await repository.WriteSessionExportAsync(sessionId, repeated, ct);
        Assert.Equal(output.ToArray(), repeated.ToArray());
    }

    [Fact]
    public async Task ExportKeepsRetryLinkAndOriginalTriggerInsteadOfAssumingHumanOrigin()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new LaunchStore(ConnectionString(Path.Combine(_root, "launches.db")));
        var preset = await store.SavePresetAsync(new("preset", "Reviewer", "", LLM.Codex,
            new(), [], "Review", true, 0, default, default), 0, ct);
        var context = new LaunchExecutionContext(_root, _root, "schedule", "first");
        var original = await store.EnqueueAsync(new(context, preset), ct: ct);
        await store.CancelAsync(original.Id, _root, ct);
        var retry = await store.EnqueueAsync(new(context with { OccurrenceId = "retry" }, preset), original.Id, ct);
        var claim = (await store.TryClaimAsync(retry.Id, 3, Environment.ProcessId, DateTime.UtcNow, ct))!;
        var sessionId = Guid.NewGuid().ToString();
        await store.StartAsync(claim, sessionId, "Review", _root, Environment.ProcessId, DateTime.UtcNow, ct: ct);
        var result = Assert.Single(await store.GetSessionLaunchesAsync(sessionId, ct));
        Assert.Equal(original.Id, result.SourceRunId);
        Assert.Equal("schedule", result.TriggerKind);
    }

    [Theory]
    [InlineData(JobTriggerKind.Manual)]
    [InlineData(JobTriggerKind.Schedule)]
    [InlineData(JobTriggerKind.BoardLane)]
    public async Task ExportCarriesLegacyJobTriggerAndRecordedReviewSource(JobTriggerKind trigger)
    {
        var ct = TestContext.Current.CancellationToken;
        var launches = new LaunchStore(ConnectionString(Path.Combine(_root, "launches.db")));
        var jobs = new JobStore(_connectionString);
        var repository = new Repository(_connectionString, launchStoreFactory: () => launches, jobStoreFactory: () => jobs);
        var job = await jobs.CreateJobAsync(new("Original automation", _root, LLM.NotSet, null, "", null, true, [],
            Actions: [new(null, JobActionKind.Script, ScriptPath: "check.py", ScriptRuntime: JobScriptRuntime.Python)]), ct);
        var runId = (await jobs.EnqueueManualRunAsync(job.Id, ct))!;
        var sessionId = Guid.NewGuid().ToString();
        await repository.CreateSessionAsync(sessionId, "shell", null, _root, Environment.ProcessId, runId);
        await jobs.StartRunAsync(runId, Environment.ProcessId, ct);
        await jobs.CompleteRunAsync(runId, JobRunStatus.Succeeded, 0, null, ct);
        await repository.CompleteSessionAsync(sessionId, 0);
        // Use the persisted contract: no matching the display name or generated prompt.
        var review = """
            {"resolution":{"source":{"kind":"session","sessionId":"work-session","provider":"codex","description":"private source"},
            "routing":{"mode":"fixed","mappings":[],"fallback":{"selection":"base:codex"}},"selected":{"selection":"base:codex"},
            "provider":"codex","reviewer":"codex","workspace":"private/path","scope":"commits","scopeDescription":"private scope",
            "baseCommit":"base","headCommit":"head","cardKey":"TEST-1"},"workerPrompt":"private prompt"}
            """;
        using (var db = SqliteConnectionFactory.Open(_connectionString))
        using (var command = db.CreateCommand())
        {
            command.CommandText = "UPDATE JobRuns SET TriggerKind=$trigger,Purpose='code_review',ReviewLaunchJson=$review WHERE Id=$run;";
            command.Parameters.AddWithValue("$trigger", (int)trigger);
            command.Parameters.AddWithValue("$review", review);
            command.Parameters.AddWithValue("$run", runId);
            await command.ExecuteNonQueryAsync(ct);
        }
        using var output = new MemoryStream();
        await repository.WriteSessionExportAsync(sessionId, output, ct);
        using var json = JsonDocument.Parse(output.ToArray());
        var record = Assert.Single(json.RootElement.GetProperty("launchProvenance").GetProperty("records").EnumerateArray());
        Assert.Equal("job", record.GetProperty("source").GetString());
        Assert.Equal(runId, record.GetProperty("runId").GetString());
        Assert.Equal(sessionId, record.GetProperty("sessionId").GetString());
        Assert.Equal(trigger.ToString(), record.GetProperty("triggerKind").GetString());
        Assert.Equal("code_review", record.GetProperty("purpose").GetString());
        Assert.Equal("work-session", record.GetProperty("sourceSessionId").GetString());
        Assert.Equal("TEST-1", record.GetProperty("cardKey").GetString());
        Assert.Equal("head", record.GetProperty("headCommit").GetString());
        Assert.Equal(["main"], record.GetProperty("relationships").EnumerateArray().Select(value => value.GetString()));
        Assert.DoesNotContain("private", record.GetRawText());
    }

    [Theory]
    [InlineData(JobTriggerKind.BoardLane, "board-lane:VB-7:column:event", "VB-7")]
    [InlineData(JobTriggerKind.Manual, "board-card:VB-8:manual", "VB-8")]
    [InlineData(JobTriggerKind.Schedule, "schedule:1:2026-11-30T00:00:00.0000000Z", null)]
    public async Task LegacyJobCardComesFromTheRecordedTriggerWhenNoReviewWasSaved(JobTriggerKind trigger, string key, string? cardKey)
    {
        var ct = TestContext.Current.CancellationToken;
        var jobs = new JobStore(_connectionString);
        var repository = new Repository(_connectionString);
        var job = await jobs.CreateJobAsync(new("Lane automation", _root, LLM.NotSet, null, "", null, true, [],
            Actions: [new(null, JobActionKind.Script, ScriptPath: "check.py", ScriptRuntime: JobScriptRuntime.Python)]), ct);
        var runId = (await jobs.EnqueueManualRunAsync(job.Id, ct))!;
        var sessionId = Guid.NewGuid().ToString();
        await repository.CreateSessionAsync(sessionId, "shell", null, _root, Environment.ProcessId, runId);
        using (var db = SqliteConnectionFactory.Open(_connectionString))
        using (var command = db.CreateCommand())
        {
            command.CommandText = "UPDATE JobRuns SET TriggerKind=$trigger,TriggerKey=$key WHERE Id=$run;";
            command.Parameters.AddWithValue("$trigger", (int)trigger);
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$run", runId);
            await command.ExecuteNonQueryAsync(ct);
        }
        var record = Assert.Single(await jobs.GetSessionLaunchesAsync(sessionId, ct));
        Assert.Equal(key, record.TriggerKey);
        Assert.Equal(cardKey, record.CardKey);
        Assert.Null(record.SourceSessionId);
    }

    [Fact]
    public async Task ProductionRegistrationExportsUnknownInsteadOfInventingHumanOrigin()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSqliteStateStorage(_ => new SqliteStoragePaths(_databasePath));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository>();
        var sessionId = Guid.NewGuid().ToString();
        await InsertSessionAsync(_connectionString, sessionId, DateTime.UtcNow.AddMinutes(-2), 0);
        using var output = new MemoryStream();
        await scope.ServiceProvider.GetRequiredService<ISessionArchiveReader>()
            .WriteSessionExportAsync(sessionId, output, TestContext.Current.CancellationToken);
        using var json = JsonDocument.Parse(output.ToArray());
        Assert.Empty(json.RootElement.GetProperty("launchProvenance").GetProperty("records").EnumerateArray());
    }

    /// <summary>
    /// The launch and card-link sections are best effort (VIBE-51): a failed store read writes null
    /// for that section and never blocks the upload, so the recording itself is never lost to them.
    /// </summary>
    [Theory]
    [InlineData("launches")]
    [InlineData("jobs")]
    [InlineData("board")]
    public async Task AFailedProvenanceReadWritesNullForItsSectionAndTheBackupStillPrepares(string failing)
    {
        var launchStore = new Mock<ILaunchStore>();
        launchStore.Setup(s => s.GetSessionLaunchesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(failing == "launches" ? Task.FromException<IReadOnlyList<SessionLaunchReference>>(new IOException("Unavailable"))
                : Task.FromResult<IReadOnlyList<SessionLaunchReference>>([]));
        var jobStore = new Mock<IJobStore>();
        jobStore.Setup(s => s.GetSessionLaunchesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(failing == "jobs" ? Task.FromException<IReadOnlyList<SessionLaunchReference>>(new IOException("Unavailable"))
                : Task.FromResult<IReadOnlyList<SessionLaunchReference>>([]));
        var boardStore = new Mock<VibeRails.Services.Board.IBoardStore>();
        boardStore.Setup(s => s.GetSessionCardsAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        boardStore.Setup(s => s.GetSessionCardLinksAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(failing == "board" ? Task.FromException<IReadOnlyList<VibeRails.Services.Board.BoardSessionCardLink>>(new IOException("Unavailable"))
                : Task.FromResult<IReadOnlyList<VibeRails.Services.Board.BoardSessionCardLink>>([]));
        var repository = new Repository(_connectionString,
            boardStoreFactory: () => boardStore.Object,
            launchStoreFactory: () => launchStore.Object, jobStoreFactory: () => jobStore.Object);
        var sessionId = Guid.NewGuid().ToString();
        await InsertSessionAsync(_connectionString, sessionId, DateTime.UtcNow.AddMinutes(-2), 0);
        using var output = new MemoryStream();
        var descriptor = await repository.WriteSessionExportAsync(sessionId, output, TestContext.Current.CancellationToken);

        Assert.NotNull(descriptor);
        using var json = JsonDocument.Parse(output.ToArray());
        var root = json.RootElement;
        var provenanceFailed = failing is "launches" or "jobs";
        Assert.Equal(provenanceFailed ? JsonValueKind.Null : JsonValueKind.Object, root.GetProperty("launchProvenance").ValueKind);
        Assert.Equal(failing == "board" ? JsonValueKind.Null : JsonValueKind.Array, root.GetProperty("cardLinks").ValueKind);
        Assert.Equal(JsonValueKind.Array, root.GetProperty("userInputs").ValueKind);
    }

    [Fact]
    public async Task CardLinksCarryKeyDisplayIdOriginAndSelectionOfEveryLiveLink()
    {
        var ct = TestContext.Current.CancellationToken;
        var board = new VibeRails.Services.Board.BoardStore(ConnectionString(Path.Combine(_root, "board.db")), _connectionString);
        var repository = new Repository(_connectionString, boardStoreFactory: () => board);
        var project = Path.Combine(_root, "project");
        Directory.CreateDirectory(project);
        await board.EnsureDefaultColumnsAsync(project, ct);
        var primary = await board.CreateCardAsync(project, new(null, "Primary", "private description", "base:codex", "medium", null, [], false), ct);
        var attached = await board.CreateCardAsync(project, new(null, "Attached", "", null, "medium", null, [], false), ct);
        var deleted = await board.CreateCardAsync(project, new(null, "Deleted", "", null, "medium", null, [], false), ct);
        var sessionId = Guid.NewGuid().ToString();
        await InsertSessionAsync(_connectionString, sessionId, DateTime.UtcNow.AddMinutes(-2), 0);
        await board.LinkSessionAsync(project, primary.Id, sessionId, "tab", "base:codex", "codex", "Private title", "chat", ct);
        var service = new VibeRails.Services.Board.BoardService(board, Mock.Of<VibeRails.Services.Board.IBoardCommitService>(),
            new VibeRails.Services.Board.NullBoardLiveSessionProbe());
        Assert.NotNull(await service.AttachSessionAsync(project, attached.Id, sessionId, null, ct));
        Assert.NotNull(await service.AttachSessionAsync(project, deleted.Id, sessionId, null, ct));
        Assert.True(await board.DeleteCardAsync(project, deleted.Id, ct));

        using var output = new MemoryStream();
        await repository.WriteSessionExportAsync(sessionId, output, ct);
        using var json = JsonDocument.Parse(output.ToArray());
        var links = json.RootElement.GetProperty("cardLinks").EnumerateArray().ToList();
        Assert.Equal([primary.Key, attached.Key], links.Select(link => link.GetProperty("cardKey").GetString()));
        Assert.Equal(["cardKey", "displayId", "origin", "selection"], links[0].EnumerateObject().Select(property => property.Name));
        Assert.Equal(primary.DisplayId, links[0].GetProperty("displayId").GetString());
        Assert.Equal("chat", links[0].GetProperty("origin").GetString());
        Assert.Equal("base:codex", links[0].GetProperty("selection").GetString());
        // References only: no card titles or descriptions.
        var text = System.Text.Encoding.UTF8.GetString(output.ToArray());
        Assert.DoesNotContain("Private title", text);
        Assert.DoesNotContain("private description", text);
    }
}
