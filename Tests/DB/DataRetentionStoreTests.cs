using Microsoft.Data.Sqlite;
using VibeRails.DB;
using VibeRails.Data.Sqlite;
using Xunit;

namespace Tests.DB;

public sealed class DataRetentionStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"viberails-retention-{Guid.NewGuid():N}");
    private readonly DateTime _now = new(2026, 9, 16, 12, 0, 0, DateTimeKind.Utc);
    private string State => new SqliteConnectionStringBuilder { DataSource = Path.Combine(_directory, "state.db"), Pooling = false }.ToString();
    private string Proxy => Path.Combine(_directory, "proxy.db");

    [Fact]
    public async Task HandoffIsImmutableAndExpiresWithTheReceivingSessionOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var source = await Session(repository, "source", _now.AddMonths(-2), exported: true);
        var child = await Session(repository, "child", _now.AddDays(-2), exported: true);
        var text = "A\r\n" + new string('x', 19_990) + "\n'😀'";
        Assert.Null(await repository.GetSessionHandoffAsync(child, ct));
        await repository.SaveSessionHandoffAsync(source, null, "earlier", ct);
        await repository.SaveSessionHandoffAsync(child, source, text, ct);
        await Assert.ThrowsAsync<SqliteException>(() => repository.SaveSessionHandoffAsync(child, null, "replaced", ct));

        var retention = new SqliteDataRetentionStore(State, Proxy);
        Assert.Equal(1, (await retention.PruneAsync(_now, ct)).SessionsDeleted);
        Assert.Null(await repository.GetSessionHandoffAsync(source, ct));
        Assert.Equal(text, await new Repository(State).GetSessionHandoffAsync(child, ct));
        using (var connection = SqliteConnectionFactory.Open(State))
        {
            using var query = connection.CreateCommand();
            query.CommandText = "SELECT SourceSessionId FROM SessionHandoffs WHERE SessionId=$id";
            query.Parameters.AddWithValue("$id", child);
            Assert.Equal(source, query.ExecuteScalar());
        }
        Assert.Equal(1, (await retention.PruneAsync(_now.AddMonths(2), ct)).SessionsDeleted);
        Assert.Null(await repository.GetSessionHandoffAsync(child, ct));
    }

    [Fact]
    public async Task PendingSharingUpload_PreventsRetentionOfPreviouslyExportedSession()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var id = await Session(repository, "pending-share", _now.AddMonths(-2), exported: true);
        await repository.InsertUserInputAsync(id, 1, "retain for replay", null);
        SeedProxy(("pending", id, _now.AddMonths(-2)));
        await repository.QueueSessionShareUploadAsync(id, "new-account-key", _now, ct);
        var result = await new SqliteDataRetentionStore(State, Proxy).PruneAsync(_now, ct);
        Assert.Equal(0, result.ProxyExchangesDeleted);
        Assert.Equal(0, result.SessionsDeleted);
        Assert.Equal(0, result.StateRowsDeleted);
        Assert.NotNull(await repository.GetSessionByIdAsync(id, ct));
    }

    [Fact]
    public async Task DeletesOnlyOldAcknowledgedCompletedDataAndPreservesNewerReferences()
    {
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var expired = await Session(repository, "expired", _now.AddMonths(-2), exported: true);
        var unexported = await Session(repository, "unexported", _now.AddMonths(-2), exported: false);
        var recent = await Session(repository, "recent", _now.AddDays(-2), exported: true);
        var recentProxy = await Session(repository, "recent-proxy", _now.AddMonths(-2), exported: false);
        var open = await Session(repository, "open", _now.AddMonths(-2), exported: true, ended: false);
        var oldInput = await repository.InsertUserInputAsync(expired, 1, "old input", null);
        var newInput = await repository.InsertUserInputAsync(recent, 1, "recent input", null);
        using (var connection = SqliteConnectionFactory.Open(State))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO InputFileChanges(UserInputId,PreviousInputId,FilePath,ChangeType) VALUES ($new,$old,'kept.txt','modified');";
            command.Parameters.AddWithValue("$new", newInput);
            command.Parameters.AddWithValue("$old", oldInput);
            command.ExecuteNonQuery();
        }
        using (var proxy = SqliteConnectionFactory.Open(new SqliteConnectionStringBuilder { DataSource = Proxy, Pooling = false }.ToString()))
        {
            using var create = proxy.CreateCommand();
            create.CommandText = "CREATE TABLE ProxyExchanges(Id TEXT PRIMARY KEY,SessionId TEXT,CreatedUTC TEXT);";
            create.ExecuteNonQuery();
            foreach (var (id, session, time) in new[]
            {
                ("old", expired, _now.AddDays(-10)), ("not-uploaded", unexported, _now.AddDays(-10)),
                ("still-open", open, _now.AddDays(-10)), ("recent", recentProxy, _now.AddDays(-2)),
                ("unknown", (string?)null, _now.AddDays(-10))
            })
            {
                using var insert = proxy.CreateCommand();
                insert.CommandText = "INSERT INTO ProxyExchanges VALUES ($id,$session,$utc);";
                insert.Parameters.AddWithValue("$id", id);
                insert.Parameters.AddWithValue("$session", (object?)session ?? DBNull.Value);
                insert.Parameters.AddWithValue("$utc", time.ToString("O"));
                insert.ExecuteNonQuery();
            }
        }

        Assert.True(await repository.MarkSessionExportedAsync(recentProxy, _now.AddHours(-1), "included", 4,
            TestContext.Current.CancellationToken));
        var store = new SqliteDataRetentionStore(State, Proxy);
        var result = await store.PruneAsync(_now, TestContext.Current.CancellationToken);
        Assert.Equal(1, result.SessionsDeleted);
        Assert.Equal(1, result.ProxyExchangesDeleted);
        Assert.Null(await repository.GetSessionByIdAsync(expired, TestContext.Current.CancellationToken));
        foreach (var id in new[] { unexported, recent, recentProxy, open })
            Assert.NotNull(await repository.GetSessionByIdAsync(id, TestContext.Current.CancellationToken));
        using var check = SqliteConnectionFactory.Open(State);
        using var query = check.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM InputFileChanges WHERE UserInputId=$id AND PreviousInputId IS NULL;";
        query.Parameters.AddWithValue("$id", newInput);
        Assert.Equal(1L, query.ExecuteScalar());
        query.CommandText = "PRAGMA foreign_key_check;";
        Assert.Null(query.ExecuteScalar());
        var again = await store.PruneAsync(_now, TestContext.Current.CancellationToken);
        Assert.Equal(0, again.SessionsDeleted);
        Assert.Equal(0, again.ProxyExchangesDeleted);
    }

    [Fact]
    public async Task LegacyCleanedInputReferencesAreUnlinkedBeforeDeletionWithoutLosingSurvivingPrompts()
    {
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var expired = await Session(repository, "expired-cleaned", _now.AddMonths(-2), exported: true);
        var recent = await Session(repository, "recent-cleaned", _now.AddDays(-2), exported: true);
        var oldInput = await repository.InsertUserInputAsync(expired, 1, "old original prompt", null);
        var recentInput = await repository.InsertUserInputAsync(recent, 1, "keep original prompt", null);
        using (var connection = SqliteConnectionFactory.Open(State))
        using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                CREATE TABLE CleanedUserInput (
                    Id INTEGER PRIMARY KEY, SessionId TEXT NOT NULL REFERENCES Sessions(Id),
                    UserInputId INTEGER NOT NULL REFERENCES UserInputs(Id) ON DELETE CASCADE,
                    CleanedText TEXT NOT NULL);
                ALTER TABLE UserInputs ADD COLUMN CleanedId INTEGER REFERENCES CleanedUserInput(Id);
                CREATE INDEX idx_user_inputs_cleaned_id ON UserInputs(CleanedId);
                INSERT INTO CleanedUserInput VALUES(1,$oldSession,$oldInput,'old derived text');
                INSERT INTO CleanedUserInput VALUES(2,$newSession,$newInput,'keep derived text');
                UPDATE UserInputs SET CleanedId=1 WHERE Id=$oldInput;
                UPDATE UserInputs SET CleanedId=2 WHERE Id=$newInput;
                INSERT INTO UserInputs(SessionId,Sequence,InputText,TimestampUTC,CleanedId)
                    VALUES($newSession,2,'surviving cross-reference','2026-09-14',1);
                """;
            seed.Parameters.AddWithValue("$oldSession", expired);
            seed.Parameters.AddWithValue("$newSession", recent);
            seed.Parameters.AddWithValue("$oldInput", oldInput);
            seed.Parameters.AddWithValue("$newInput", recentInput);
            seed.ExecuteNonQuery();
        }

        var result = await new SqliteDataRetentionStore(State, Proxy).PruneAsync(_now, TestContext.Current.CancellationToken);
        Assert.Equal(1, result.SessionsDeleted);
        Assert.Null(await repository.GetSessionByIdAsync(expired, TestContext.Current.CancellationToken));
        using var check = SqliteConnectionFactory.Open(State);
        using var query = check.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM UserInputs WHERE InputText='surviving cross-reference' AND CleanedId IS NULL;";
        Assert.Equal(1L, query.ExecuteScalar());
        query.CommandText = "SELECT COUNT(*) FROM UserInputs WHERE InputText='keep original prompt' AND CleanedId=2;";
        Assert.Equal(1L, query.ExecuteScalar());
        query.CommandText = "SELECT CleanedText FROM CleanedUserInput;";
        Assert.Equal("keep derived text", query.ExecuteScalar());
        query.CommandText = "PRAGMA foreign_key_check;";
        Assert.Null(query.ExecuteScalar());
    }

    [Fact]
    public async Task LargeSessionResumesAcrossBoundedBatches()
    {
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var session = await Session(repository, "large", _now.AddMonths(-2), exported: true);
        using (var state = SqliteConnectionFactory.Open(State))
        {
            using var command = state.CreateCommand();
            command.CommandText = """
                WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x < $count)
                INSERT INTO SessionLogs(SessionId,Timestamp,Content,IsError) SELECT $session,'2026-07-01',X'00',0 FROM n;
                """;
            command.Parameters.AddWithValue("$count", SqliteDataRetentionStore.StateBatchSize * SqliteDataRetentionStore.MaxStateBatches + 1);
            command.Parameters.AddWithValue("$session", session);
            command.ExecuteNonQuery();
        }
        var store = new SqliteDataRetentionStore(State, Proxy);
        var first = await store.PruneAsync(_now, TestContext.Current.CancellationToken);
        Assert.Equal(0, first.SessionsDeleted);
        Assert.Equal(SqliteDataRetentionStore.StateBatchSize * SqliteDataRetentionStore.MaxStateBatches, first.StateRowsDeleted);
        var second = await store.PruneAsync(_now, TestContext.Current.CancellationToken);
        Assert.Equal(1, second.SessionsDeleted);
        Assert.Equal(1, second.StateRowsDeleted);
    }

    [Fact]
    public async Task ProxyExpiryIsExactlyOneDayAfterBackupConfirmationEvenForDelayedUploads()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var delayed = await Session(repository, "delayed", _now.AddDays(-12), exported: false);
        var prompt = await Session(repository, "prompt", _now.AddHours(-25), exported: false);
        SeedProxy(("old", delayed, _now.AddDays(-12)), ("new", prompt, _now.AddHours(-25)));
        Assert.True(await repository.MarkSessionExportedAsync(delayed, _now.AddHours(-24), "included", 1, ct));
        Assert.True(await repository.MarkSessionExportedAsync(prompt, _now.AddHours(-23), "included", 2, ct));
        var store = new SqliteDataRetentionStore(State, Proxy);

        var waiting = await store.PruneAsync(_now.AddTicks(-1), ct);
        Assert.Equal(0, waiting.ProxyExchangesDeleted);
        Assert.True(waiting.ProxyPruneComplete);
        Assert.Equal(_now, waiting.NextProxyExpiryUtc);
        var first = await store.PruneAsync(_now, ct);
        Assert.Equal(1, first.ProxyExchangesDeleted);
        Assert.Equal(_now.AddHours(1), first.NextProxyExpiryUtc);
        Assert.Equal(0, (await store.PruneAsync(_now.AddMinutes(59), ct)).ProxyExchangesDeleted);
        Assert.Equal(1, (await store.PruneAsync(_now.AddHours(1), ct)).ProxyExchangesDeleted);
        Assert.NotNull(await repository.GetSessionByIdAsync(delayed, ct));
        Assert.NotNull(await repository.GetSessionByIdAsync(prompt, ct));
    }

    [Theory]
    // Only an "included" snapshot is proof a row was uploaded, and only for rows up to its largest
    // rowid (the helper models a snapshot taken after this row was written).
    [InlineData("included", 0)]
    // An "empty" snapshot contained nothing, so a row present now arrived after it.
    [InlineData("empty", 1)]
    // A v2 envelope whose proxy read failed is still acknowledged and still sets ExportedUTC.
    [InlineData("unavailable", 1)]
    // A historical or frozen schema-v1 acknowledgement carries no proxy data at all.
    [InlineData(null, 1)]
    public async Task ProxyRowsSurviveUnlessTheAcknowledgedEnvelopeProvesTheyWereBackedUp(
        string? coverage, int expectedSurvivors)
    {
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var session = await Session(repository, "acknowledged", _now.AddMonths(-2),
            exported: true, proxyCoverage: coverage);
        using (var proxy = SqliteConnectionFactory.Open(
            new SqliteConnectionStringBuilder { DataSource = Proxy, Pooling = false }.ToString()))
        {
            using var create = proxy.CreateCommand();
            create.CommandText = "CREATE TABLE ProxyExchanges(Id TEXT PRIMARY KEY,SessionId TEXT,CreatedUTC TEXT);";
            create.ExecuteNonQuery();
            create.CommandText = "INSERT INTO ProxyExchanges VALUES ('ex',$session,$utc);";
            create.Parameters.AddWithValue("$session", session);
            create.Parameters.AddWithValue("$utc", _now.AddDays(-10).ToString("O"));
            create.ExecuteNonQuery();
        }

        var store = new SqliteDataRetentionStore(State, Proxy);
        await store.PruneAsync(_now, TestContext.Current.CancellationToken);

        using var check = SqliteConnectionFactory.Open(
            new SqliteConnectionStringBuilder { DataSource = Proxy, Pooling = false }.ToString());
        using var count = check.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM ProxyExchanges;";
        Assert.Equal((long)expectedSurvivors, count.ExecuteScalar());
    }

    [Fact]
    public async Task MissingRowBoundaryOrInvalidConfirmationTimeCannotExpireAnExchange()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var old = _now.AddDays(-10);
        var noBoundary = await Session(repository, "no-boundary", old, exported: false);
        var badTime = await Session(repository, "bad-time", old, exported: true);
        SeedProxy(("one", noBoundary, old), ("two", badTime, old));
        Assert.True(await repository.MarkSessionExportedAsync(noBoundary, old, "included", null, ct));
        using (var state = SqliteConnectionFactory.Open(State))
        {
            using var corrupt = state.CreateCommand();
            corrupt.CommandText = "UPDATE Sessions SET ExportedUTC='' WHERE Id=$id";
            corrupt.Parameters.AddWithValue("$id", badTime);
            Assert.Equal(1, corrupt.ExecuteNonQuery());
        }

        var result = await new SqliteDataRetentionStore(State, Proxy).PruneAsync(_now, ct);
        Assert.Equal(0, result.ProxyExchangesDeleted);
        Assert.Null(result.NextProxyExpiryUtc);
    }

    [Fact]
    public async Task IncludedSnapshotOnlyCoversRowsUpToItsHighWaterMark()
    {
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var session = Guid.NewGuid().ToString("D");
        await repository.CreateSessionAsync(session, "test", "late-write", _directory, Environment.ProcessId);
        await repository.CompleteSessionAsync(session, 0);
        using (var state = SqliteConnectionFactory.Open(State))
        {
            using var age = state.CreateCommand();
            age.CommandText = "UPDATE Sessions SET EndedUTC=$ended WHERE Id=$id;";
            age.Parameters.AddWithValue("$ended", _now.AddMonths(-2).ToString("O"));
            age.Parameters.AddWithValue("$id", session);
            age.ExecuteNonQuery();
        }
        using (var proxy = SqliteConnectionFactory.Open(new SqliteConnectionStringBuilder { DataSource = Proxy, Pooling = false }.ToString()))
        {
            using var create = proxy.CreateCommand();
            create.CommandText = "CREATE TABLE ProxyExchanges(Id TEXT PRIMARY KEY,SessionId TEXT,CreatedUTC TEXT);";
            create.ExecuteNonQuery();
            create.CommandText = "INSERT INTO ProxyExchanges VALUES ('uploaded',$session,$utc);";
            create.Parameters.AddWithValue("$session", session);
            create.Parameters.AddWithValue("$utc", _now.AddDays(-10).ToString("O"));
            create.ExecuteNonQuery();
        }
        // The acknowledged envelope's snapshot ended at rowid 1. The proxy then writes a queued
        // exchange it had stamped before the snapshot, so by CreatedUTC alone it looks uploaded.
        Assert.True(await repository.MarkSessionExportedAsync(
            session, _now.AddMonths(-2), "included", 1, TestContext.Current.CancellationToken));
        using (var proxy = SqliteConnectionFactory.Open(new SqliteConnectionStringBuilder { DataSource = Proxy, Pooling = false }.ToString()))
        {
            using var late = proxy.CreateCommand();
            late.CommandText = "INSERT INTO ProxyExchanges VALUES ('written-after-snapshot',$session,$utc);";
            late.Parameters.AddWithValue("$session", session);
            late.Parameters.AddWithValue("$utc", _now.AddDays(-10).ToString("O"));
            late.ExecuteNonQuery();
        }

        var result = await new SqliteDataRetentionStore(State, Proxy).PruneAsync(_now, TestContext.Current.CancellationToken);

        Assert.Equal(1, result.ProxyExchangesDeleted);
        using var check = SqliteConnectionFactory.Open(new SqliteConnectionStringBuilder { DataSource = Proxy, Pooling = false }.ToString());
        using var remaining = check.CreateCommand();
        remaining.CommandText = "SELECT Id FROM ProxyExchanges;";
        Assert.Equal("written-after-snapshot", remaining.ExecuteScalar());
        var again = await new SqliteDataRetentionStore(State, Proxy).PruneAsync(_now, TestContext.Current.CancellationToken);
        Assert.Equal(0, again.ProxyExchangesDeleted);
    }

    [Fact]
    public async Task ProxyPruneNeverTakesTheStateWriteLock()
    {
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        // Its backup was confirmed over a day ago, but the session is under a month old.
        var session = await Session(repository, "proxy-only", _now.AddDays(-10), exported: true);
        SeedProxy(("old", session, _now.AddDays(-10)));

        // Another process is writing state.db. The proxy pass must never need its write lock:
        // BEGIN IMMEDIATE with state.db ATTACHed used to take it for the whole scan (VB-U2CEM-80).
        using var writer = SqliteConnectionFactory.Open(State);
        using var hold = writer.CreateCommand();
        hold.CommandText = "BEGIN IMMEDIATE;";
        hold.ExecuteNonQuery();

        var result = await new SqliteDataRetentionStore(State, Proxy).PruneAsync(_now, TestContext.Current.CancellationToken);

        Assert.Equal(1, result.ProxyExchangesDeleted);
        Assert.True(result.ProxyPruneComplete);
    }

    [Fact]
    public async Task StateDeletesNeverTakeTheProxyWriteLock()
    {
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var expired = await Session(repository, "expired", _now.AddMonths(-2), exported: true);
        await repository.InsertUserInputAsync(expired, 1, "old input", null);
        // A proxy file exists, so the candidate lookup attaches it, but nothing in it is eligible.
        SeedProxy(("unattributed", null, _now.AddDays(-10)));

        // The TokenSaver proxy in a tab child is writing proxy_exchanges.db. Neither the no-op
        // proxy pass nor the state batches may wait on it.
        using var writer = SqliteConnectionFactory.Open(new SqliteConnectionStringBuilder { DataSource = Proxy, Pooling = false }.ToString());
        using var hold = writer.CreateCommand();
        hold.CommandText = "BEGIN IMMEDIATE;";
        hold.ExecuteNonQuery();

        var result = await new SqliteDataRetentionStore(State, Proxy).PruneAsync(_now, TestContext.Current.CancellationToken);

        Assert.Equal(1, result.SessionsDeleted);
        Assert.Null(await repository.GetSessionByIdAsync(expired, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProxyPassReportsCompletionAndCanBeSkipped()
    {
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var session = await Session(repository, "busy", _now.AddDays(-10), exported: true);
        var cap = SqliteDataRetentionStore.ProxyBatchSize * SqliteDataRetentionStore.MaxProxyBatches;
        SeedProxy(Enumerable.Range(0, cap + 1).Select(i => ($"ex-{i}", (string?)session, _now.AddDays(-10))).ToArray());
        var store = new SqliteDataRetentionStore(State, Proxy);

        var skipped = await store.PruneAsync(_now, includeProxy: false, TestContext.Current.CancellationToken);
        Assert.Equal(0, skipped.ProxyExchangesDeleted);
        Assert.False(skipped.ProxyPruneComplete);

        var capped = await store.PruneAsync(_now, TestContext.Current.CancellationToken);
        Assert.Equal(cap, capped.ProxyExchangesDeleted);
        Assert.False(capped.ProxyPruneComplete);

        var drained = await store.PruneAsync(_now, TestContext.Current.CancellationToken);
        Assert.Equal(1, drained.ProxyExchangesDeleted);
        Assert.True(drained.ProxyPruneComplete);

        var idle = await store.PruneAsync(_now, TestContext.Current.CancellationToken);
        Assert.Equal(0, idle.ProxyExchangesDeleted);
        Assert.True(idle.ProxyPruneComplete);
    }

    /// <summary>
    /// VIBE-388 keeps the seven-day exchange window for skipped uploads and the one-month session
    /// window. An undecided session and one with a pending share are still kept.
    /// </summary>
    [Fact]
    public async Task SkippedSessionsKeepTheirSevenDayExchangeWindow()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var skippedOld = await Skipped(await Session(repository, "skipped-old", _now.AddMonths(-2), exported: false));
        var skippedRecent = await Skipped(await Session(repository, "skipped-recent", _now.AddDays(-10), exported: false));
        var undecided = await Session(repository, "undecided", _now.AddMonths(-2), exported: false);
        var shared = await Skipped(await Session(repository, "skipped-shared", _now.AddMonths(-2), exported: false));
        await repository.QueueSessionShareUploadAsync(shared, "key", _now, ct);
        await repository.InsertUserInputAsync(skippedOld, 1, "commit message prompt", null);
        SeedProxy(("old", skippedOld, _now.AddDays(-10)), ("recent-old", skippedRecent, _now.AddDays(-10)),
            ("recent-fresh", skippedRecent, _now.AddDays(-2)), ("undecided", undecided, _now.AddDays(-10)),
            ("shared", shared, _now.AddDays(-10)));

        var result = await new SqliteDataRetentionStore(State, Proxy).PruneAsync(_now, ct);

        Assert.Equal(2, result.ProxyExchangesDeleted);
        Assert.Equal(1, result.SessionsDeleted);
        Assert.Equal(1, result.StateRowsDeleted);
        Assert.Null(await repository.GetSessionByIdAsync(skippedOld, ct));
        foreach (var id in new[] { skippedRecent, undecided, shared })
            Assert.NotNull(await repository.GetSessionByIdAsync(id, ct));
        using var check = SqliteConnectionFactory.Open(new SqliteConnectionStringBuilder { DataSource = Proxy, Pooling = false }.ToString());
        using var remaining = check.CreateCommand();
        remaining.CommandText = "SELECT group_concat(Id, ',') FROM (SELECT Id FROM ProxyExchanges ORDER BY Id);";
        Assert.Equal("recent-fresh,shared,undecided", remaining.ExecuteScalar());
    }

    [Fact]
    public async Task SkippedSessionLaterSharedUsesConfirmationOnlyForCoveredRows()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var id = await Skipped(await Session(repository, "skipped", _now.AddDays(-10), exported: false));
        SeedProxy(("uploaded", id, _now.AddDays(-10)), ("late", id, _now.AddDays(-2)));
        await repository.QueueSessionShareUploadAsync(id, "key", _now.AddHours(-2), ct);
        Assert.True(await repository.AcknowledgeSessionExportAsync(["key"], id, _now.AddHours(-1), "included", 1, ct));
        var store = new SqliteDataRetentionStore(State, Proxy);

        Assert.Equal(0, (await store.PruneAsync(_now, ct)).ProxyExchangesDeleted);
        Assert.Equal(1, (await store.PruneAsync(_now.AddHours(23), ct)).ProxyExchangesDeleted);
        Assert.Equal(1, (await store.PruneAsync(_now.AddDays(6), ct)).ProxyExchangesDeleted);
    }

    /// <summary>A skipped session a share later uploaded still ages out with all of its exchanges.</summary>
    [Fact]
    public async Task ASkippedSessionUploadedByAShareEventuallyLosesUncoveredRowsToo()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var id = await Skipped(await Session(repository, "shared-then-done", _now.AddMonths(-2), exported: true,
            proxyMaxRowId: 1));
        SeedProxy(("in-envelope", id, _now.AddDays(-10)), ("after-envelope", id, _now.AddDays(-10)));

        var result = await new SqliteDataRetentionStore(State, Proxy).PruneAsync(_now, ct);

        Assert.Equal(2, result.ProxyExchangesDeleted);
        Assert.Equal(1, result.SessionsDeleted);
    }

    /// <summary>
    /// Review of VIBE-421: a spooled request's body lives in ProxyRequestBlocks, which has no
    /// foreign key. Retention deleted the exchange row and left its blocks, up to 500 MiB each.
    /// </summary>
    [Fact]
    public async Task PrunedExchangesTakeTheirRequestBlocksWithThem()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_directory);
        var repository = new Repository(State);
        var old = await Session(repository, "old", _now.AddMonths(-2), exported: true);
        var recent = await Session(repository, "recent", _now.AddHours(-23), exported: true);
        SeedProxy(("pruned", old, _now.AddDays(-10)), ("kept", recent, _now.AddHours(-23)));
        using (var proxy = SqliteConnectionFactory.Open(new SqliteConnectionStringBuilder { DataSource = Proxy, Pooling = false }.ToString()))
        {
            using var blocks = proxy.CreateCommand();
            blocks.CommandText = """
                CREATE TABLE ProxyRequestBlocks (ExchangeId TEXT NOT NULL, Part INTEGER NOT NULL, Body TEXT NOT NULL,
                    PRIMARY KEY (ExchangeId, Part)) WITHOUT ROWID;
                INSERT INTO ProxyRequestBlocks VALUES ('pruned',0,'a'),('pruned',1,'b'),('kept',0,'c');
                """;
            blocks.ExecuteNonQuery();
        }

        var result = await new SqliteDataRetentionStore(State, Proxy).PruneAsync(_now, ct);

        Assert.Equal(1, result.ProxyExchangesDeleted);
        using var check = SqliteConnectionFactory.Open(new SqliteConnectionStringBuilder { DataSource = Proxy, Pooling = false }.ToString());
        using var remaining = check.CreateCommand();
        remaining.CommandText = "SELECT group_concat(ExchangeId || ':' || Part, ',') FROM ProxyRequestBlocks;";
        Assert.Equal("kept:0", remaining.ExecuteScalar());
    }

    private async Task<string> Skipped(string id)
    {
        using var connection = SqliteConnectionFactory.Open(State);
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE Sessions SET ExportSkippedUTC=EndedUTC WHERE Id=$id;";
        update.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, await update.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        return id;
    }

    private void SeedProxy(params (string Id, string? Session, DateTime Time)[] rows)
    {
        using var proxy = SqliteConnectionFactory.Open(new SqliteConnectionStringBuilder { DataSource = Proxy, Pooling = false }.ToString());
        using var create = proxy.CreateCommand();
        create.CommandText = "CREATE TABLE IF NOT EXISTS ProxyExchanges(Id TEXT PRIMARY KEY,SessionId TEXT,CreatedUTC TEXT);";
        create.ExecuteNonQuery();
        foreach (var (id, session, time) in rows)
        {
            using var insert = proxy.CreateCommand();
            insert.CommandText = "INSERT INTO ProxyExchanges VALUES ($id,$session,$utc);";
            insert.Parameters.AddWithValue("$id", id);
            insert.Parameters.AddWithValue("$session", (object?)session ?? DBNull.Value);
            insert.Parameters.AddWithValue("$utc", time.ToString("O"));
            insert.ExecuteNonQuery();
        }
    }

    /// <param name="proxyCoverage">
    /// The acknowledged envelope's proxy coverage. "included" is the ordinary v2 result; null
    /// models a historical or v1 acknowledgement, which is NOT proof the proxy rows were backed up.
    /// </param>
    /// <param name="proxyMaxRowId">
    /// The largest proxy rowid the acknowledged "included" snapshot contained. The default models
    /// a snapshot taken after every proxy row the test writes.
    /// </param>
    private async Task<string> Session(Repository repository, string name, DateTime time, bool exported,
        bool ended = true, string? proxyCoverage = "included", long proxyMaxRowId = long.MaxValue)
    {
        var id = Guid.NewGuid().ToString("D");
        await repository.CreateSessionAsync(id, "test", name, _directory, Environment.ProcessId);
        using var connection = SqliteConnectionFactory.Open(State);
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE Sessions SET StartedUTC=$start, EndedUTC=$end, ExportedUTC=$exported, ExportedProxyCoverage=$coverage, ExportedProxyMaxRowId=$maxRowId WHERE Id=$id;";
        update.Parameters.AddWithValue("$id", id);
        update.Parameters.AddWithValue("$start", time.ToString("O"));
        update.Parameters.AddWithValue("$end", ended ? time.ToString("O") : DBNull.Value);
        update.Parameters.AddWithValue("$exported", exported ? time.ToString("O") : DBNull.Value);
        update.Parameters.AddWithValue("$coverage", exported && proxyCoverage is not null ? proxyCoverage : (object)DBNull.Value);
        update.Parameters.AddWithValue("$maxRowId", exported && proxyCoverage == "included" ? proxyMaxRowId : (object)DBNull.Value);
        update.ExecuteNonQuery();
        return id;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
