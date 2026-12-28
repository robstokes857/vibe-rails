using Microsoft.Data.Sqlite;
using VibeRails.Data.Abstractions;
using VibeRails.Data.Sqlite;
using VibeRails.Services.Board;
using Xunit;

namespace Tests.Services.Board;

public sealed class BoardSimplificationMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "board-retirement-" + Guid.NewGuid().ToString("N"));
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ExistingDatabaseOpensNormallyAndAppliesPendingBoardMigrations()
    {
        var connectionString = await LegacyDatabaseAsync();
        var store = new BoardStore(connectionString, connectionString);
        Assert.Single(await store.GetBoardsAsync(_root, Ct));
        var card = (await store.GetCardDetailAsync(_root, "VB-1", Ct))!;
        Assert.Equal("Current description", card.Card.Description);
        Assert.False(card.Card.Flagged);
        // board/11: a project that already numbered cards keeps VB, so its keys do not change.
        Assert.Equal("VB-1", card.Card.Key);
        using var db = SqliteConnectionFactory.Open(connectionString);
        Assert.Equal(3L, Scalar(db, "PRAGMA user_version;"));
        Assert.Equal(2L, Scalar(db, "SELECT COUNT(*) FROM SchemaMigrations WHERE Component='board' AND Version IN (8,9);"));
        Assert.Equal(1L, Scalar(db, "SELECT COUNT(*) FROM SchemaMigrations WHERE Component='board' AND Version = 11;"));
        Assert.Equal(1L, Scalar(db, "SELECT COUNT(*) FROM SchemaMigrations WHERE Component='board-desktop-activity' AND Version = 1;"));
        Assert.Equal(0L, Scalar(db, "SELECT COUNT(*) FROM BoardDesktopActivity;"));
        Assert.Equal(5L, Scalar(db, "SELECT COUNT(*) FROM SchemaMigrations WHERE Component='board-research' AND Version IN (4,5,6,7,8);"));
        Assert.True(SqliteSchema.HasColumn(db, null, "BoardCardSessions", "CreationOnly"));
        Assert.True(SqliteSchema.HasColumn(db, null, "BoardAdditionalCardSessions", "CreationOnly"));
        Assert.True(SqliteSchema.HasColumn(db, null, "BoardCards", "ResearchWorkStarted"));
        Assert.True(SqliteSchema.HasColumn(db, null, "BoardDesktopActivity", "CreationOnly"));
        Assert.True(SqliteSchema.HasColumn(db, null, "BoardResearchRuns", "AttemptRunId"));
        Assert.True(SqliteSchema.HasColumn(db, null, "BoardResearchRuns", "AttemptStartedUTC"));
        Assert.Equal(0L, Scalar(db, "SELECT COUNT(*) FROM BoardResearchProgress;"));
        Assert.Equal(0L, Scalar(db, "SELECT COUNT(*) FROM BoardPrunedChanges;"));
        Assert.Equal("VB", Scalar(db, "SELECT Prefix FROM BoardProjectKeys;"));
    }

    [Fact]
    public async Task MigrationBacksUpOldState_DropsHistoryAndRemovedFiles_PreservesCurrentCardAndRails()
    {
        var connectionString = await LegacyDatabaseAsync();
        using var policy = SchemaUpgradePolicy.Scope(backup: true);
        var store = new BoardStore(connectionString, connectionString);
        var card = (await store.GetCardDetailAsync(_root, "VB-1", Ct))!;
        Assert.Equal("Current description", card.Card.Description);
        Assert.False(card.Card.Flagged);
        Assert.Equal(2, card.Comments.Count);
        Assert.Empty(card.Notes);
        Assert.Single(card.Sessions);
        Assert.Single(card.Attachments);
        Assert.Equal("current.txt", card.Attachments[0].Name);
        Assert.Equal("current", System.Text.Encoding.UTF8.GetString((await store.GetAttachmentContentAsync(_root, "VB-1", "current", Ct))!.Content));
        Assert.Null(await store.GetAttachmentContentAsync(_root, "VB-1", "removed", Ct));
        using var db = SqliteConnectionFactory.Open(connectionString);
        Assert.Equal(0L, Scalar(db, "SELECT COUNT(*) FROM sqlite_schema WHERE name LIKE 'BoardDescription%';"));
        Assert.False(SqliteSchema.HasColumn(db, null, "BoardColumns", "WipLimit"));
        Assert.False(SqliteSchema.HasColumn(db, null, "BoardAttachments", "DeletedUTC"));
        Assert.Equal(1L, Scalar(db, "SELECT COUNT(*) FROM BoardAttachmentContents;"));
        Assert.Null(Scalar(db, "PRAGMA foreign_key_check;"));
        Assert.Equal(3L, Scalar(db, "PRAGMA user_version;"));
        Assert.Throws<StorageException>(() => SqliteMigrationRunner.RequireGenerationAtMost(db, 2, "state.db"));
        var schema = Scalar(db, "PRAGMA schema_version;");
        _ = new BoardStore(connectionString, connectionString);
        Assert.Equal(schema, Scalar(db, "PRAGMA schema_version;"));
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(_root, "backups"), "*", SearchOption.AllDirectories));
        using var saved = SqliteConnectionFactory.Open(ConnectionString(backup));
        Assert.Equal("Old description", Scalar(saved, "SELECT Description FROM BoardDescriptionRevisions;"));
        Assert.Equal(2L, Scalar(saved, "SELECT COUNT(*) FROM BoardAttachmentContents;"));
    }

    private async Task<string> LegacyDatabaseAsync()
    {
        Directory.CreateDirectory(_root);
        var seed = ConnectionString(Path.Combine(_root, "seed.db"));
        var store = new BoardStore(seed, seed);
        await store.EnsureDefaultColumnsAsync(_root, Ct);
        var card = await store.CreateCardAsync(_root, new(null, "Preserved card", "Current description", null, "medium", null, [], false), Ct);
        await store.AddCommentAsync(_root, card.Id, BoardAuthor.User(), "Comment", Ct);
        await store.AddNoteAsync(_root, card.Id, BoardAuthor.Agent("Codex", "codex", null), "Note", Ct);
        await store.LinkSessionAsync(_root, card.Id, "session", null, "base:codex", "codex", "Session", BoardSessionRecord.LaunchOrigin, Ct);
        using var db = SqliteConnectionFactory.Open(seed);
        using var command = db.CreateCommand();
        command.CommandText = """
            -- Remove newer-only objects before reconstructing the old installed schema.
            DROP INDEX IX_BoardComments_History;
            DROP INDEX IX_BoardComments_SettledChanges;
            DROP TABLE BoardPrunedChanges;
            DELETE FROM SchemaMigrations WHERE Component = 'board-history';
            DROP TABLE BoardResearchProgress;
            DROP INDEX IX_BoardCards_ResearchQueue;
            DROP INDEX IX_BoardCards_ResearchAll;
            ALTER TABLE BoardCardSessions DROP COLUMN CreationOnly;
            ALTER TABLE BoardAdditionalCardSessions DROP COLUMN CreationOnly;
            ALTER TABLE BoardCards DROP COLUMN ResearchWorkStarted;
            ALTER TABLE BoardResearchRuns DROP COLUMN AttemptRunId;
            ALTER TABLE BoardResearchRuns DROP COLUMN AttemptStartedUTC;
            DELETE FROM SchemaMigrations WHERE Component = 'board-research' AND Version IN (4,5,6,7,8);
            DROP TRIGGER BoardCards_Launch_Insert;
            DROP TRIGGER BoardCards_Launch_Move;
            DROP TRIGGER BoardCards_Launch_Delete;
            DROP TRIGGER BoardCards_Launch_Retire;
            DROP TABLE BoardLaunchCardTypeFilters;
            DROP TABLE BoardLaunchSelections;
            DROP TABLE BoardLaunchLanes;
            DROP TABLE BoardLaunchReports;
            DROP TABLE BoardLaunchEvents;
            DELETE FROM SchemaMigrations WHERE Component = 'board-launches';
            DROP TRIGGER BoardCards_EndDesktopActivity;
            DROP TRIGGER BoardCards_DeleteDesktopActivity;
            DROP TRIGGER BoardColumns_EndDesktopActivity;
            DROP TABLE BoardDesktopActivity;
            DELETE FROM SchemaMigrations WHERE Component = 'board-desktop-activity';
            DROP TRIGGER BoardComments_QueueAdo;
            DROP TABLE BoardAdoDeliveries;
            DELETE FROM SchemaMigrations WHERE Component = 'board-ado-delivery';
            DROP TRIGGER Boards_DeleteAdoConnection;
            DROP TABLE BoardAdoLinks;
            DROP TABLE BoardAdoConnections;
            DELETE FROM SchemaMigrations WHERE Component = 'board-ado';
            DROP TRIGGER BoardComments_QueueJira;
            DROP TABLE BoardJiraDeliveries;
            DELETE FROM SchemaMigrations WHERE Component = 'board-jira-delivery';
            DROP TRIGGER BoardCards_ResolveAttention;
            DROP TABLE BoardAttentionRequests;
            DELETE FROM SchemaMigrations WHERE Component = 'board-attention';
            DROP TRIGGER BoardPendingAutomations_RecordCancellation;
            DROP TRIGGER BoardPendingAdditionalAutomations_RecordCancellation;
            DROP TABLE BoardLaneAutomationDispatch;
            DELETE FROM SchemaMigrations WHERE Component = 'board-lane-dispatch';
            DROP VIEW BoardSyncLog;
            DROP TRIGGER TR_BoardComments_KeepTransferLocal;
            DROP INDEX IX_BoardComments_TransferRemoteSeq;
            DROP TABLE BoardDeletedComments;
            ALTER TABLE BoardComments DROP COLUMN SyncBoardId;
            ALTER TABLE BoardComments DROP COLUMN DiscussionHidden;
            ALTER TABLE BoardComments DROP COLUMN TransferRemoteSeq;
            UPDATE BoardComments SET Kind = 'note' WHERE Body = 'Note' AND CardId = $card;
            ALTER TABLE BoardColumns ADD COLUMN WipLimit INTEGER;
            UPDATE BoardColumns SET WipLimit=1;
            ALTER TABLE BoardAttachments ADD COLUMN DeletedUTC TEXT;
            ALTER TABLE BoardCards DROP COLUMN Flagged;
            CREATE TABLE BoardDescriptionRevisions(CardId TEXT PRIMARY KEY REFERENCES BoardCards(Id) ON DELETE CASCADE, Description TEXT);
            CREATE TABLE BoardDescriptionSessionEvents(CardId TEXT REFERENCES BoardDescriptionRevisions(CardId) ON DELETE CASCADE);
            CREATE TABLE BoardDescriptionRevisionAttachments(CardId TEXT REFERENCES BoardDescriptionRevisions(CardId) ON DELETE CASCADE, AttachmentId TEXT REFERENCES BoardAttachments(Id) ON DELETE CASCADE);
            INSERT INTO BoardDescriptionRevisions VALUES($card, 'Old description');
            INSERT INTO BoardDescriptionSessionEvents VALUES($card);
            INSERT INTO BoardAttachments(Id,CardId,Name,MimeType,Bytes,DataUrl,CreatedUTC,DeletedUTC)
                VALUES('current',$card,'current.txt','text/plain',7,'','2026-01-01',NULL),
                      ('removed',$card,'removed.txt','text/plain',7,'','2026-01-01','2026-01-02');
            INSERT INTO BoardAttachmentContents VALUES('current',CAST('current' AS BLOB)),('removed',CAST('removed' AS BLOB));
            INSERT INTO BoardDescriptionRevisionAttachments VALUES($card,'removed');
            DELETE FROM BoardComments WHERE Kind NOT IN ('comment','note');
            DROP INDEX UX_BoardCards_CardKey;
            DROP INDEX IX_BoardComments_Unsent;
            DROP INDEX IX_BoardComments_RemoteSeq;
            DROP TABLE BoardSyncRejectedFields;
            DROP TABLE BoardSyncLinks;
            ALTER TABLE BoardCards DROP COLUMN CardKey;
            ALTER TABLE BoardCards DROP COLUMN DeletedUTC;
            ALTER TABLE BoardComments DROP COLUMN Changes;
            ALTER TABLE BoardComments DROP COLUMN RemoteSeq;
            DELETE FROM SchemaMigrations WHERE Component='board' AND Version>=8;
            DROP TABLE IF EXISTS BoardProjectKeys;
            PRAGMA user_version=2;
            """;
        command.Parameters.AddWithValue("$card", card.Id);
        command.ExecuteNonQuery();
        // A different file models an installed database present before this process opened it.
        var legacy = ConnectionString(Path.Combine(_root, "legacy.db"));
        using var destination = SqliteConnectionFactory.Open(legacy);
        db.BackupDatabase(destination);
        return legacy;
    }

    private static string ConnectionString(string path) => new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
