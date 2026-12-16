using Microsoft.Data.Sqlite;
using VibeRails.Data.Sqlite;
using VibeRails.DB;
using Xunit;

namespace Tests.DB;

public sealed class ConversationTitleStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"conversation-titles-{Guid.NewGuid():N}.db");
    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTime Now = new(2026, 10, 12, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task ExpiredLeaseCanBeReclaimed_AndOldCompletionCannotOverwriteNewTitle()
    {
        var firstStore = new ConversationTitleStore(ConnectionString);
        Seed();
        var secondStore = new ConversationTitleStore(ConnectionString);
        var first = Assert.IsType<ConversationTitleWork>(await firstStore.ClaimAsync(Now, Ct));
        Assert.Null(await secondStore.ClaimAsync(Now.AddSeconds(30), Ct));
        var second = Assert.IsType<ConversationTitleWork>(await secondStore.ClaimAsync(Now.AddMinutes(3), Ct));
        Assert.NotEqual(first.Lease, second.Lease);
        await firstStore.CompleteAsync(first, "Stale title", Now.AddMinutes(3), Ct, "Stale task");
        Assert.Equal("", Scalar("SELECT SessionDisplayName FROM Sessions"));
        Assert.Equal(DBNull.Value, Scalar("SELECT LastSummary FROM ConversationTitleRequests"));
        await secondStore.CompleteAsync(second, "Fix login after refresh", Now.AddMinutes(3), Ct, "New task");
        Assert.Equal("Fix login after refresh", Scalar("SELECT SessionDisplayName FROM Sessions"));
        Assert.Equal("New task", Scalar("SELECT LastSummary FROM ConversationTitleRequests"));
        Assert.Null(await firstStore.ClaimAsync(Now.AddDays(1), Ct));
    }

    [Fact]
    public async Task UpgradePreservesOlderWritesAndNeverPairsASummaryWithAnotherGeneration()
    {
        StateDatabaseSchema.Ensure(ConnectionString);
        Seed();
        // Recreate a pre-discovery file in this disposable fixture. Keep a legacy writer open.
        Execute("""
            UPDATE Sessions SET ConversationTitleEligible=1 WHERE Id='session';
            DROP INDEX idx_sessions_open;
            DROP TABLE SessionAgents;
            ALTER TABLE ConversationTitleRequests DROP COLUMN LastSummary;
            ALTER TABLE ConversationTitleRequests DROP COLUMN SummaryGeneration;
            DELETE FROM SchemaMigrations WHERE Component='session-agents' OR (Component='conversation-titles' AND Version=6);
            """);
        using var legacy = SqliteConnectionFactory.Open(ConnectionString);
        var agents = new AgentSessionStore(ConnectionString);
        Assert.Empty(await agents.GetOpenAsync(Ct));
        var titles = new ConversationTitleStore(ConnectionString);
        await new Repository(ConnectionString).RecordAgentLaunchAsync("session", "Codex", "example", "Initial", Ct);
        var work = Assert.IsType<ConversationTitleWork>(await titles.ClaimAsync(Now, Ct));
        Assert.True(await titles.CompleteAsync(work, "Login", Now, Ct, "Fix login after refresh."));
        Assert.Equal("Fix login after refresh.", Assert.Single(await agents.GetOpenAsync(Ct)).Summary);

        using var oldUpdate = legacy.CreateCommand();
        oldUpdate.CommandText = "UPDATE ConversationTitleRequests SET GenerationCount=GenerationCount+1";
        Assert.Equal(1, oldUpdate.ExecuteNonQuery());
        var refreshed = Assert.Single(await agents.GetOpenAsync(Ct));
        Assert.Equal("Login", refreshed.Title);
        Assert.Null(refreshed.Summary);
        Assert.Equal((long)StateDatabaseSchema.Generation, Scalar("PRAGMA user_version"));
    }

    [Fact]
    public async Task ChangedNameWinsOverInflightTitle_EvenForLegacyWriters()
    {
        var store = new ConversationTitleStore(ConnectionString);
        Seed();
        var work = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(Now, Ct));
        Execute("UPDATE Sessions SET SessionDisplayName='My chosen name' WHERE Id='session'");
        await store.CompleteAsync(work, "Generated name", Now.AddSeconds(1), Ct);
        Assert.Equal("My chosen name", Scalar("SELECT SessionDisplayName FROM Sessions"));
    }

    [Fact]
    public async Task FailedRequestWaitsForRetry_AndCanFinishWithoutChangingName()
    {
        var store = new ConversationTitleStore(ConnectionString);
        Seed();
        var work = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(Now, Ct));
        await store.DeferAsync(work, Now.AddHours(1), Ct);
        Assert.Null(await store.ClaimAsync(Now.AddMinutes(59), Ct));
        var retry = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(Now.AddHours(1), Ct));
        Assert.Equal(2, retry.Attempts);
        await store.CompleteAsync(retry, null, Now.AddHours(1), Ct);
        Assert.Equal("", Scalar("SELECT SessionDisplayName FROM Sessions"));
        Assert.Null(await store.ClaimAsync(Now.AddDays(1), Ct));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("Please fix login after refresh", true)]
    [InlineData("My chosen name", false)]
    public async Task RecognizesOnlyEmptyOrFirstPromptAutomaticNames(string name, bool eligible)
    {
        var store = new ConversationTitleStore(ConnectionString);
        Seed();
        using (var db = SqliteConnectionFactory.Open(ConnectionString))
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "UPDATE Sessions SET SessionDisplayName=$name";
            cmd.Parameters.AddWithValue("$name", name);
            cmd.ExecuteNonQuery();
        }
        var work = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(Now, Ct));
        Assert.Equal(eligible, work.Eligible);
        await store.CompleteAsync(work, "New title", Now, Ct);
        Assert.Equal(eligible ? "New title" : name, Scalar("SELECT SessionDisplayName FROM Sessions"));
    }

    [Fact]
    public void AdditiveSetupDoesNotEnrollExistingHistory_AndLegacyWritesStillWork()
    {
        _ = new ConversationTitleStore(ConnectionString);
        Seed(enqueue: false);
        StateDatabaseSchema.Ensure(ConnectionString);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM ConversationTitleRequests"));
        Execute("UPDATE Sessions SET SessionDisplayName='Legacy name'");
        Assert.Equal("Legacy name", Scalar("SELECT SessionDisplayName FROM Sessions"));
        Assert.Equal((long)StateDatabaseSchema.Generation, Scalar("PRAGMA user_version"));
    }

    [Fact]
    public async Task OpenRequestIndexUpgradePreservesRowsAndLegacyWriterWhileOpen()
    {
        StateDatabaseSchema.Ensure(ConnectionString);
        Seed();
        // Recreate the shipped v3 shape in this disposable fixture only.
        Execute("""
            DROP INDEX idx_conversation_titles_open;
            DELETE FROM SchemaMigrations WHERE Component='conversation-titles' AND Version=4;
            """);
        using var legacy = SqliteConnectionFactory.Open(ConnectionString);
        var store = new ConversationTitleStore(ConnectionString);
        Assert.Equal(1L, Scalar("SELECT count(*) FROM ConversationTitleRequests"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM sqlite_master WHERE name='idx_conversation_titles_open'"));
        Assert.Equal((long)StateDatabaseSchema.Generation, Scalar("PRAGMA user_version"));
        var schemaVersion = Scalar("PRAGMA schema_version");
        _ = new ConversationTitleStore(ConnectionString);
        Assert.Equal(schemaVersion, Scalar("PRAGMA schema_version"));

        // An already-open old writer can keep updating its known columns.
        using var update = legacy.CreateCommand();
        update.CommandText = "UPDATE ConversationTitleRequests SET CharacterCount=750, LatestInputId=LatestInputId+1";
        Assert.Equal(1, await update.ExecuteNonQueryAsync(Ct));
        var work = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(Now, Ct));
        Assert.True(await store.CompleteAsync(work, "First title", Now, Ct));
    }

    [Fact]
    public async Task CompletedMilestoneStaysClosedWithoutMoreCapturedInput_EvenForOlderRoots()
    {
        var store = new ConversationTitleStore(ConnectionString);
        Seed();
        var work = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(Now, Ct));
        Assert.True(await store.CompleteAsync(work, "First title", Now, Ct));
        Execute("UPDATE ConversationTitleRequests SET MessageCount=50, CharacterCount=5000, LatestInputId=LatestInputId+1");
        Execute("UPDATE Sessions SET EndedUTC='2026-10-12T13:00:00.0000000Z'");

        Assert.Null(await store.ClaimAsync(Now.AddDays(1), Ct));
        Assert.Equal(1L, Scalar("SELECT Cancelled FROM ConversationTitleRequests"));
        Assert.Equal(1L, Scalar("SELECT GenerationCount FROM ConversationTitleRequests"));
        // The refresh rule a VIBE-158 root still runs (conversation-titles/2's due index) finds nothing.
        Assert.Equal(0L, Scalar("""
            SELECT count(*) FROM ConversationTitleRequests WHERE Cancelled=0 AND GenerationCount<2
                AND ((GenerationCount=0 AND (MessageCount>=2 OR CharacterCount>=300))
                    OR (GenerationCount=1 AND LatestInputId>LastInputId AND (MessageCount>=10 OR CharacterCount>=750)))
            """));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ShortConversationIsDueOnlyOnceItsSessionEnds(bool ended, bool due)
    {
        var repository = new Repository(ConnectionString);
        var store = new ConversationTitleStore(ConnectionString);
        await repository.CreateSessionAsync("short", "codex", null, ".", 1);
        await repository.InsertUserInputAsync("short", 1, "Fix login", null);
        if (ended) Execute("UPDATE Sessions SET EndedUTC='2026-10-12T13:00:00.0000000Z' WHERE Id='short'");

        var work = await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct);

        Assert.Equal(due, work is not null);
        if (work is null) return;
        Assert.True(await store.CompleteAsync(work, "Fix login", DateTime.UtcNow.AddSeconds(2), Ct));
        Assert.Null(await store.ClaimAsync(DateTime.UtcNow.AddDays(1), Ct));
    }

    [Fact]
    public async Task DeletingCapturedInputRemovesPendingWork()
    {
        var store = new ConversationTitleStore(ConnectionString);
        Seed();
        Execute("DELETE FROM UserInputs WHERE SessionId='session'");
        Assert.Null(await store.ClaimAsync(Now, Ct));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM ConversationTitleRequests"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExplicitSameTextRenameCancelsPendingAndInflightWork(bool useHistoryRename, bool claimFirst)
    {
        var store = new ConversationTitleStore(ConnectionString);
        var repository = new Repository(ConnectionString);
        Seed();
        const string preview = "Please fix login after refresh";
        await repository.SaveSessionOutputAndMarkProcessedAsync("session", "transcript", Ct);
        var work = claimFirst ? await store.ClaimAsync(Now, Ct) : null;

        if (useHistoryRename)
            Assert.True(await repository.UpdateChatHistorySessionNameAsync("session", preview, Ct));
        else
            await repository.SetSessionDisplayNameAsync("session", preview);

        if (work is not null)
        {
            await store.CompleteAsync(work, "Generated name", Now.AddSeconds(1), Ct);
            await store.DeferAsync(work, Now.AddSeconds(2), Ct);
        }
        Assert.Equal(preview, Scalar("SELECT SessionDisplayName FROM Sessions"));
        Assert.NotEqual(DBNull.Value, Scalar("SELECT CompletedUTC FROM ConversationTitleRequests"));
        Assert.Null(await store.ClaimAsync(Now.AddDays(1), Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TranscriptProcessingBeforeOrAfterCompletionPreservesGeneratedTitle(bool processFirst)
    {
        var store = new ConversationTitleStore(ConnectionString);
        var repository = new Repository(ConnectionString);
        Seed();
        var work = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(Now, Ct));
        if (processFirst)
            await repository.SaveSessionOutputAndMarkProcessedAsync("session", "transcript", Ct);

        await store.CompleteAsync(work, "Fix login after refresh", Now.AddSeconds(1), Ct);
        await repository.SaveSessionOutputAndMarkProcessedAsync("session", "transcript", Ct);

        Assert.Equal("Fix login after refresh", Scalar("SELECT SessionDisplayName FROM Sessions"));
        var (_, displayName) = await repository.GetSessionDisplayInfoAsync("session");
        Assert.Equal("Fix login after refresh", displayName);
    }

    [Theory]
    [InlineData("JobRunId='job'")]
    [InlineData("ParentSessionId='parent'")]
    [InlineData("Cli='shell'")]
    public async Task EligibilityIsRecheckedWhenCompletingWork(string assignment)
    {
        var store = new ConversationTitleStore(ConnectionString);
        Seed();
        var work = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(Now, Ct));
        Execute($"UPDATE Sessions SET {assignment} WHERE Id='session'");
        await store.CompleteAsync(work, "Generated name", Now.AddSeconds(1), Ct);
        Assert.Equal("", Scalar("SELECT SessionDisplayName FROM Sessions"));
    }

    [Fact]
    public async Task StaleDeferralCannotReleaseAnotherInstancesLease()
    {
        var store = new ConversationTitleStore(ConnectionString);
        Seed();
        var first = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(Now, Ct));
        var second = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(Now.AddMinutes(3), Ct));
        await store.DeferAsync(first, Now.AddMinutes(4), Ct);
        Assert.Null(await store.ClaimAsync(Now.AddMinutes(4), Ct));
        await store.CompleteAsync(second, "Current title", Now.AddMinutes(4), Ct);
        Assert.Equal("Current title", Scalar("SELECT SessionDisplayName FROM Sessions"));
    }

    [Fact]
    public async Task RenamingMissingSessionReportsFalse()
    {
        var repository = new Repository(ConnectionString);
        Assert.False(await repository.UpdateChatHistorySessionNameAsync("missing", "New name", Ct));
    }

    [Theory]
    [InlineData(299, false)]
    [InlineData(300, true)]
    public async Task FirstMilestoneUsesTrimmedCumulativeUserCharacters(int characters, bool due)
    {
        var repository = new Repository(ConnectionString);
        await repository.CreateSessionAsync("new", "codex", null, ".", 1);
        await repository.InsertUserInputAsync("new", 1, "  " + new string('a', characters) + "  ", null);
        var store = new ConversationTitleStore(ConnectionString);
        Assert.Equal(due, await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct) is not null);
    }

    [Fact]
    public async Task BareSlashCommandsAndBlankInputsDoNotSpendTheFirstTitle()
    {
        // 2026-12-04: a Claude tab opened with "/re" twice (a half-typed /resume) was due at "two
        // messages", the API found no topic in two commands, and the one request was spent before
        // the user said what the conversation was about. Commands and blank lines no longer count.
        var repository = new Repository(ConnectionString);
        var store = new ConversationTitleStore(ConnectionString);
        await repository.CreateSessionAsync("commands", "claude", null, ".", 1);
        await repository.InsertUserInputAsync("commands", 1, "/re", null);
        await repository.InsertUserInputAsync("commands", 2, "  /model  ", null);
        await repository.InsertUserInputAsync("commands", 3, "   ", null);
        Assert.Null(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));
        Assert.Equal(0L, Scalar("SELECT MessageCount FROM ConversationTitleRequests WHERE SessionId='commands'"));
        Assert.Equal(0L, Scalar("SELECT CharacterCount FROM ConversationTitleRequests WHERE SessionId='commands'"));

        await repository.InsertUserInputAsync("commands", 4, "Find the conversation that crashed", null);
        Assert.Null(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));
        // A command with an argument says what it is about, so it counts.
        await repository.InsertUserInputAsync("commands", 5, "/review the title job", null);
        var work = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));
        Assert.Equal("commands", work.SessionId);
        Assert.Equal(2L, Scalar("SELECT MessageCount FROM ConversationTitleRequests WHERE SessionId='commands'"));
    }

    [Fact]
    public async Task AConversationOfOnlyCommandsIsStillDueWhenItsSessionEnds()
    {
        var repository = new Repository(ConnectionString);
        var store = new ConversationTitleStore(ConnectionString);
        await repository.CreateSessionAsync("only-commands", "claude", null, ".", 1);
        await repository.InsertUserInputAsync("only-commands", 1, "/clear", null);
        await repository.InsertUserInputAsync("only-commands", 2, "/model", null);
        Assert.Null(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));

        Execute("UPDATE Sessions SET EndedUTC='2026-10-12T13:00:00.0000000Z' WHERE Id='only-commands'");
        Assert.NotNull(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));
    }

    [Fact]
    public async Task TwoMessagesTriggerFirstTitle_ThenEveryFourInputsRefreshAcrossInstances()
    {
        var repository = new Repository(ConnectionString);
        var store = new ConversationTitleStore(ConnectionString);
        var agents = new AgentSessionStore(ConnectionString);
        await repository.CreateSessionAsync("new", "codex", null, ".", 1);
        await repository.RecordAgentLaunchAsync("new", "Codex", "example", "Initial", Ct);
        await repository.InsertUserInputAsync("new", 1, "Hi", null);
        Assert.Null(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));
        await repository.InsertUserInputAsync("new", 2, "Help with login", null);
        var first = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));
        Assert.True(await store.CompleteAsync(first, "Fix login", DateTime.UtcNow.AddSeconds(2), Ct, "Correct the redirect."));
        Assert.Equal("Correct the redirect.", Assert.Single(await agents.GetOpenAsync(Ct)).Summary);
        for (var message = 3; message <= 14; message++)
        {
            await repository.InsertUserInputAsync("new", message, new string('z', 500), null);
            var other = new ConversationTitleStore(ConnectionString);
            var next = await other.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct);
            if ((message - 2) % 4 != 0)
            {
                Assert.Null(next);
                continue;
            }
            Assert.NotNull(next);
            Assert.Equal((message - 2) / 4, next.Generation);
            Assert.Equal(1, next.Attempts);
            Assert.Null(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));
            Assert.Null(Assert.Single(await agents.GetOpenAsync(Ct)).Summary); // Refresh pending
            Assert.True(await other.CompleteAsync(next, $"Topic {message}", DateTime.UtcNow.AddSeconds(2), Ct));
            Assert.Equal(DBNull.Value, Scalar("SELECT LastSummary FROM ConversationTitleRequests"));
        }
        Assert.Null(await store.ClaimAsync(DateTime.UtcNow.AddDays(1), Ct));
        Assert.Equal(4L, Scalar("SELECT GenerationCount FROM ConversationTitleRequests"));
    }

    [Fact]
    public async Task QueuedIndexUpgradePreservesCompletedTitles_AndNewInputReopensThem()
    {
        var repository = new Repository(ConnectionString);
        var store = new ConversationTitleStore(ConnectionString);
        await repository.CreateSessionAsync("new", "codex", null, ".", 1);
        await repository.InsertUserInputAsync("new", 1, new string('a', 300), null);
        var first = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));
        await store.CompleteAsync(first, "Existing title", DateTime.UtcNow.AddSeconds(2), Ct);
        // Shipped one-shot completion used this same closed row, with Attempts=0.
        Execute("""
            DROP INDEX idx_conversation_titles_queued;
            DELETE FROM SchemaMigrations WHERE Component='conversation-titles' AND Version=5;
            """);
        using var legacy = SqliteConnectionFactory.Open(ConnectionString);
        _ = new ConversationTitleStore(ConnectionString);
        Assert.Equal(1L, Scalar("SELECT Cancelled FROM ConversationTitleRequests"));
        Assert.Equal("Existing title", Scalar("SELECT SessionDisplayName FROM Sessions"));
        Assert.Equal((long)StateDatabaseSchema.Generation, Scalar("PRAGMA user_version"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM sqlite_master WHERE name='idx_conversation_titles_queued'"));
        var schemaVersion = Scalar("PRAGMA schema_version");
        _ = new ConversationTitleStore(ConnectionString);
        Assert.Equal(schemaVersion, Scalar("PRAGMA schema_version"));
        using var oldWrite = legacy.CreateCommand();
        oldWrite.CommandText = "UPDATE ConversationTitleRequests SET CharacterCount=500";
        Assert.Equal(1, await oldWrite.ExecuteNonQueryAsync(Ct));

        for (var message = 2; message <= 4; message++)
            await repository.InsertUserInputAsync("new", message, "Different topic", null);
        Assert.Null(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));
        await repository.InsertUserInputAsync("new", 5, "Finish the new topic", null);
        Assert.NotNull(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));
    }

    [Fact]
    public async Task InputsDuringARequestRemainDueAndOtherSessionsDoNotCount()
    {
        var repository = new Repository(ConnectionString);
        var store = new ConversationTitleStore(ConnectionString);
        await repository.CreateSessionAsync("new", "codex", null, ".", 1);
        await repository.CreateSessionAsync("other", "shell", null, ".", 1);
        await repository.InsertUserInputAsync("new", 1, new string('a', 300), null);
        var first = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));
        for (var message = 2; message <= 5; message++)
        {
            await repository.InsertUserInputAsync("other", message, "Unrelated", null);
            await repository.InsertUserInputAsync("new", message, "Different topic", null);
        }
        Assert.True(await store.CompleteAsync(first, "Initial title", DateTime.UtcNow.AddSeconds(2), Ct));
        var second = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(3), Ct));
        Assert.True(await store.CompleteAsync(second, "Current title", DateTime.UtcNow.AddSeconds(4), Ct));
        Assert.False(await store.CompleteAsync(first, "Stale title", DateTime.UtcNow.AddSeconds(5), Ct));
        for (var message = 6; message <= 20; message++)
            await repository.InsertUserInputAsync("other", message, "Still unrelated", null);
        Assert.Null(await store.ClaimAsync(DateTime.UtcNow.AddDays(1), Ct));
    }

    [Fact]
    public async Task StoppedRefreshIsNotReopenedByMoreInput()
    {
        var repository = new Repository(ConnectionString);
        var store = new ConversationTitleStore(ConnectionString);
        await repository.CreateSessionAsync("new", "codex", null, ".", 1);
        await repository.InsertUserInputAsync("new", 1, new string('a', 300), null);
        var first = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));
        await store.CompleteAsync(first, "Initial title", DateTime.UtcNow.AddSeconds(2), Ct);
        for (var message = 2; message <= 5; message++)
            await repository.InsertUserInputAsync("new", message, "Different topic", null);
        var refresh = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(3), Ct));
        Assert.False(await store.CompleteAsync(refresh, null, DateTime.UtcNow.AddSeconds(4), Ct));
        for (var message = 6; message <= 10; message++)
            await repository.InsertUserInputAsync("new", message, "More context", null);
        Assert.Null(await store.ClaimAsync(DateTime.UtcNow.AddDays(1), Ct));
        Assert.Equal("Initial title", Scalar("SELECT SessionDisplayName FROM Sessions"));
    }

    [Fact]
    public async Task LongOpeningPromptDoesNotTriggerBothGenerationsWithUnchangedInput()
    {
        var repository = new Repository(ConnectionString);
        var store = new ConversationTitleStore(ConnectionString);
        await repository.CreateSessionAsync("new", "codex", null, ".", 1);
        await repository.InsertUserInputAsync("new", 1, new string('a', 1000), null);
        var first = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));
        await store.CompleteAsync(first, "First title", DateTime.UtcNow.AddSeconds(2), Ct);
        Assert.Null(await store.ClaimAsync(DateTime.UtcNow.AddDays(1), Ct));
    }

    [Fact]
    public async Task ManualNameBeforeCaptureAndHistoricalSessionsAreNeverEnrolled()
    {
        var repository = new Repository(ConnectionString);
        Seed(enqueue: false);
        await repository.InsertUserInputAsync("session", 2, new string('h', 1000), null);
        await repository.CreateSessionAsync("manual", "codex", null, ".", 1);
        await repository.SetSessionDisplayNameAsync("manual", "");
        await repository.InsertUserInputAsync("manual", 1, new string('a', 1000), null);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM ConversationTitleRequests"));
    }

    [Fact]
    public async Task SameTextRenameAfterFirstTitlePreventsRefreshAndClearsGeneratedMarker()
    {
        var repository = new Repository(ConnectionString);
        var store = new ConversationTitleStore(ConnectionString);
        await repository.CreateSessionAsync("new", "codex", null, ".", 1);
        await repository.InsertUserInputAsync("new", 1, new string('a', 300), null);
        var first = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(DateTime.UtcNow.AddSeconds(1), Ct));
        await store.CompleteAsync(first, "My title", DateTime.UtcNow.AddSeconds(2), Ct);
        Assert.True((await repository.GetChatHistoryItemAsync("new", Ct))!.SessionTitleGenerated);
        Assert.True(await repository.UpdateChatHistorySessionNameAsync("new", "My title", Ct));
        Assert.False((await repository.GetChatHistoryItemAsync("new", Ct))!.SessionTitleGenerated);
        for (var message = 2; message <= 6; message++)
            await repository.InsertUserInputAsync("new", message, new string('b', 1000), null);
        Assert.Null(await store.ClaimAsync(DateTime.UtcNow.AddDays(1), Ct));
    }

    [Fact]
    public async Task BackoffIsSharedAcrossInstancesAndNewKeysCanRetryImmediately()
    {
        var store = new ConversationTitleStore(ConnectionString);
        Seed();
        var work = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(Now, Ct, "key-a-hash"));
        await store.DeferAsync(work, Now.AddHours(1), Ct, "key-a-hash");
        var other = new ConversationTitleStore(ConnectionString);
        Assert.Null(await other.ClaimAsync(Now.AddMinutes(1), Ct, "key-a-hash"));
        Assert.NotNull(await other.ClaimAsync(Now.AddMinutes(1), Ct, "key-b-hash"));
    }

    [Fact]
    public async Task SavedTitleChangeIsVisibleToOtherRootInstances()
    {
        var store = new ConversationTitleStore(ConnectionString);
        var other = new ConversationTitleStore(ConnectionString);
        Seed();
        Assert.Null(await other.GetChangeStampAsync(Ct));
        var work = Assert.IsType<ConversationTitleWork>(await store.ClaimAsync(Now, Ct));
        await store.CompleteAsync(work, "Generated title", Now.AddSeconds(1), Ct);
        Assert.Equal(Now.AddSeconds(1).ToString("O"), await other.GetChangeStampAsync(Ct));
    }

    private void Seed(bool enqueue = true)
    {
        Execute("""
            INSERT INTO Sessions(Id,Cli,WorkingDirectory,StartedUTC) VALUES('session','codex','.', '2026-10-12T11:00:00.0000000Z');
            INSERT INTO UserInputs(SessionId,Sequence,InputText,TimestampUTC,SearchComponent)
            VALUES('session',1,'Please fix login after refresh','2026-10-12T11:00:01.0000000Z','search/1');
            """);
        if (enqueue) Execute("""
            INSERT INTO ConversationTitleRequests(SessionId,UserInputId,RetryAfterUTC,MessageCount,CharacterCount,LatestInputId)
            SELECT 'session',Id,'2026-10-12T11:00:01.0000000Z',2,29,Id FROM UserInputs;
            """);
    }

    private object? Scalar(string sql)
    {
        using var db = SqliteConnectionFactory.Open(ConnectionString);
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private void Execute(string sql) => Scalar(sql);

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(_path + suffix)) File.Delete(_path + suffix);
    }
}
