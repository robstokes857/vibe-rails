using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using VibeRails.DB;
using VibeRails.Services.UserInOut;

namespace VibeRails.Data.Sqlite;

/// <summary>Adopts existing state.db files once, then applies only new numbered migrations.</summary>
internal static class StateDatabaseSchema
{
    /// <summary>
    /// The state.db schema generation this build writes, stored in PRAGMA user_version. Bumped only
    /// by breaking migrations (state/2 search index: generation 2; board/8 history retirement: 3). A build refuses a
    /// database above its own generation; additive changes never move it. Values stay at or above 1
    /// because the shipped 1.10.10 binary reads user_version &lt; 1 as "rebuild the FTS table".
    /// </summary>
    internal const int Generation = 3;

    internal static void Ensure(string connectionString, ILogger? logger = null)
    {
        using var connection = SqliteConnectionFactory.Open(connectionString);
        SqliteConnectionFactory.EnsureWalMode(connection);
        SqliteMigrationRunner.RequireGenerationAtMost(connection, Generation, "state.db");
        SqliteMigrationRunner.Apply(connection, "state", 1, MigrationKind.Additive, (db, transaction) =>
        {
            using (var steps = db.CreateCommand())
            {
                steps.Transaction = transaction;
                steps.CommandText = "SELECT type FROM pragma_table_info('EnvironmentSteps') WHERE name='Id';";
                if (steps.ExecuteScalar() is string type && type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase))
                    SqliteSchema.Execute(db, transaction, "DROP TABLE EnvironmentSteps;");
            }
            foreach (var sql in SqlStrings.InitStatements)
                SqliteSchema.Execute(db, transaction, sql);
            foreach (var sql in SqlStrings.MigrationStatements)
            {
                if (SqliteSchema.AdoptStatement(db, transaction, sql) && sql == SqlStrings.AddProcessedColumn)
                    SqliteSchema.Execute(db, transaction, SqlStrings.SeedProcessedColumn);
            }

        });
        SqliteMigrationRunner.Apply(connection, "environment-purpose", 1, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.AdoptStatement(db, transaction, SqlStrings.MigrateEnvironmentsAddPurpose));
        SqliteMigrationRunner.Apply(connection, "environment-review-routing", 1, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.AdoptStatement(db, transaction, "ALTER TABLE Environments ADD COLUMN ReviewerRoutingJson TEXT"));
        var queued = 0;
        // Breaking: 1.10.10 writes UserInputs_fts directly over UserInputs; after this the index is
        // fed from UserInputSearchDocuments. Existing databases upgrade automatically with a
        // pre-migration backup, just like every other breaking migration.
        SqliteMigrationRunner.Apply(connection, "state", 2, MigrationKind.Breaking, (db, transaction) =>
        {
            if (SqliteSchema.HasColumn(db, transaction, "UserInputs", "CleanedId"))
                SqliteSchema.Execute(db, transaction,
                    "CREATE INDEX IF NOT EXISTS idx_user_inputs_cleaned_id ON UserInputs(CleanedId);");
            SqliteSchema.Execute(db, transaction, """
                CREATE INDEX IF NOT EXISTS idx_file_changes_previous_input ON InputFileChanges(PreviousInputId);
                CREATE INDEX IF NOT EXISTS idx_sessions_retention ON Sessions(EndedUTC,Id)
                    WHERE EndedUTC IS NOT NULL AND ExportedUTC IS NOT NULL;
                CREATE TABLE IF NOT EXISTS UserInputSearchPending (
                    UserInputId INTEGER PRIMARY KEY REFERENCES UserInputs(Id) ON DELETE CASCADE
                );
                CREATE TABLE IF NOT EXISTS UserInputSearchDocuments (
                    UserInputId INTEGER PRIMARY KEY REFERENCES UserInputs(Id) ON DELETE CASCADE,
                    InputText TEXT NOT NULL
                );
                DROP TRIGGER IF EXISTS UserInputs_fts_ad;
                DROP TABLE IF EXISTS UserInputs_fts;
                CREATE VIRTUAL TABLE UserInputs_fts USING fts5(
                    InputText, content='UserInputSearchDocuments', content_rowid='UserInputId',
                    tokenize='porter unicode61'
                );
                CREATE TRIGGER UserInputSearchDocuments_ai AFTER INSERT ON UserInputSearchDocuments BEGIN
                    INSERT INTO UserInputs_fts(rowid, InputText) VALUES(new.UserInputId, new.InputText);
                END;
                CREATE TRIGGER UserInputSearchDocuments_ad AFTER DELETE ON UserInputSearchDocuments BEGIN
                    INSERT INTO UserInputs_fts(UserInputs_fts,rowid,InputText) VALUES('delete',old.UserInputId,old.InputText);
                END;
                CREATE TRIGGER UserInputSearchDocuments_au AFTER UPDATE ON UserInputSearchDocuments BEGIN
                    INSERT INTO UserInputs_fts(UserInputs_fts,rowid,InputText) VALUES('delete',old.UserInputId,old.InputText);
                    INSERT INTO UserInputs_fts(rowid,InputText) VALUES(new.UserInputId,new.InputText);
                END;
                CREATE TRIGGER UserInputs_fts_ad AFTER DELETE ON UserInputs BEGIN
                    DELETE FROM UserInputSearchDocuments WHERE UserInputId=old.Id;
                    DELETE FROM UserInputSearchPending WHERE UserInputId=old.Id;
                END;
                CREATE TRIGGER UserInputs_search_ai AFTER INSERT ON UserInputs BEGIN
                    INSERT OR IGNORE INTO UserInputSearchPending(UserInputId) VALUES(new.Id);
                END;
                CREATE TRIGGER UserInputs_search_au AFTER UPDATE OF InputText ON UserInputs
                WHEN old.InputText IS NOT new.InputText BEGIN
                    DELETE FROM UserInputSearchDocuments WHERE UserInputId=old.Id;
                    INSERT OR IGNORE INTO UserInputSearchPending(UserInputId) VALUES(new.Id);
                END;
                """);
            // Queue the rebuild instead of performing it here. The old external-content index
            // referred to raw text, so deleting an ETL-skipped or normalized prompt could corrupt
            // its inverted index -- every row therefore has to be re-derived through
            // InputEtlFilter. Doing that inline held this BEGIN IMMEDIATE transaction open for the
            // whole scan while every other vb process kept only its ordinary 5s busy timeout, so on
            // a large database the one-time upgrade produced spurious SQLITE_BUSY failures
            // elsewhere. Seeding the queue is one set-based INSERT; the drain below and
            // SearchIndexMaintenanceJob both go through SearchIndexWriter in bounded batches.
            using (var seed = db.CreateCommand())
            {
                seed.Transaction = transaction;
                seed.CommandText = "INSERT OR IGNORE INTO UserInputSearchPending(UserInputId) SELECT Id FROM UserInputs;";
                queued = seed.ExecuteNonQuery();
            }
            using var version = db.CreateCommand();
            version.Transaction = transaction;
            version.CommandText = "PRAGMA user_version;";
            if (Convert.ToInt32(version.ExecuteScalar()) < 1)
                SqliteSchema.Execute(db, transaction, "PRAGMA user_version=1;");
            logger?.LogInformation("Adopted state database search schema; queued {Count} prompts for indexing.", queued);
        });
        // Legacy search tables/triggers remain for older binaries. Current indexing and replay
        // are owned by search.db; startup never drains or rebuilds the retired state index.
        SqliteMigrationRunner.Apply(connection, "state", 3, MigrationKind.Additive, (db, transaction) =>
        {
            // Retention's proof that a session's proxy exchanges were actually backed up.
            // ExportedUTC alone is not that proof: schema-v1 envelopes carry no proxy data, frozen
            // v1 retries stay v1, and a v2 envelope whose proxy read failed is still acknowledged
            // with coverage "unavailable". Existing rows stay NULL and are therefore never pruned,
            // which is the safe direction -- disk is recoverable, deleted exchanges are not.
            SqliteSchema.AdoptStatement(db, transaction, SqlStrings.MigrateSessionsAddExportedProxyCoverage);
        });
        SqliteMigrationRunner.Apply(connection, "state", 4, MigrationKind.Additive, (db, transaction) =>
        {
            // The boundary of that proof. The proxy queues an exchange stamped with its CreatedUTC
            // and writes it later, so a row can land after the export snapshot was taken while
            // carrying a timestamp from before it. The snapshot's largest rowid is what separates
            // rows the acknowledged envelope contains from rows it does not. Sessions acknowledged
            // before this column existed stay NULL and are therefore never pruned.
            SqliteSchema.AdoptStatement(db, transaction, SqlStrings.MigrateSessionsAddExportedProxyMaxRowId);
        });
        SqliteMigrationRunner.Apply(connection, "state", 5, MigrationKind.Additive, (db, transaction) =>
        {
            // Where each session started (SessionStart), written once when the row is created and
            // carried in the session backup from envelope schema 3 (VIBE-51). Existing rows stay
            // NULL: not recorded. No backfill.
            SqliteSchema.AdoptStatement(db, transaction, SqlStrings.MigrateSessionsAddStartSource);
            SqliteSchema.AdoptStatement(db, transaction, SqlStrings.MigrateSessionsAddStartIntent);
        });
        SqliteMigrationRunner.Apply(connection, "state", 6, MigrationKind.Additive, (db, transaction) =>
        {
            // When the automatic upload decided not to send a session (VIBE-388: Action steps,
            // Automation scripts and LLM Automation runs not linked to a card). Retention keeps their
            // unbacked exchanges for seven days. Older binaries ignore the column and still upload
            // them; existing rows stay NULL and are decided by the drain job as it reaches them.
            SqliteSchema.AdoptStatement(db, transaction, SqlStrings.MigrateSessionsAddExportSkippedUTC);
            SqliteSchema.Execute(db, transaction, SqlStrings.CreateSessionsRetentionSkippedIndex);
        });
        // The receiving session owns the copy. Deleting the source must not break a later read.
        SqliteMigrationRunner.Apply(connection, "state", 7, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                CREATE TABLE SessionHandoffs (
                    SessionId TEXT PRIMARY KEY NOT NULL REFERENCES Sessions(Id) ON DELETE CASCADE,
                    SourceSessionId TEXT,
                    HandoffText TEXT NOT NULL
                );
                """));
        SqliteMigrationRunner.Apply(connection, "search-component-writer", 1, MigrationKind.Additive, (db, transaction) =>
        {
            // Only new writes opt in. Existing records and older binaries retain their legacy
            // queue behavior; no stored text, search rows or completion marks are converted.
            SqliteSchema.AdoptStatement(db, transaction, "ALTER TABLE UserInputs ADD COLUMN SearchComponent TEXT");
            SqliteSchema.Execute(db, transaction, """
                DROP TRIGGER UserInputs_search_ai;
                CREATE TRIGGER UserInputs_search_ai AFTER INSERT ON UserInputs
                WHEN new.SearchComponent IS NULL BEGIN
                    INSERT OR IGNORE INTO UserInputSearchPending(UserInputId) VALUES(new.Id);
                END;
                DROP TRIGGER UserInputs_search_au;
                CREATE TRIGGER UserInputs_search_au AFTER UPDATE OF InputText ON UserInputs
                WHEN old.InputText IS NOT new.InputText AND new.SearchComponent IS NULL BEGIN
                    DELETE FROM UserInputSearchDocuments WHERE UserInputId=old.Id;
                    INSERT OR IGNORE INTO UserInputSearchPending(UserInputId) VALUES(new.Id);
                END;
                """);
        });
        SqliteMigrationRunner.Apply(connection, "session-sharing", 1, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                CREATE TABLE SessionShareUploads (
                    SessionId TEXT NOT NULL REFERENCES Sessions(Id) ON DELETE CASCADE,
                    KeyFingerprint TEXT NOT NULL,
                    RequestedUTC TEXT NOT NULL,
                    CompletedUTC TEXT NULL,
                    PRIMARY KEY (SessionId, KeyFingerprint)
                );
                CREATE INDEX idx_session_share_uploads_pending
                    ON SessionShareUploads(KeyFingerprint, RequestedUTC) WHERE CompletedUTC IS NULL;
                """));
        SqliteMigrationRunner.Apply(connection, "conversation-titles", 1, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                CREATE TABLE ConversationTitleRequests (
                    SessionId TEXT PRIMARY KEY REFERENCES Sessions(Id) ON DELETE CASCADE,
                    UserInputId INTEGER NOT NULL REFERENCES UserInputs(Id) ON DELETE CASCADE,
                    Attempts INTEGER NOT NULL DEFAULT 0,
                    RetryAfterUTC TEXT NOT NULL,
                    Lease TEXT NULL,
                    LeaseUntilUTC TEXT NULL,
                    CompletedUTC TEXT NULL
                );
                CREATE INDEX idx_conversation_titles_pending ON ConversationTitleRequests(RetryAfterUTC, UserInputId)
                    WHERE CompletedUTC IS NULL;
                """));
        SqliteMigrationRunner.Apply(connection, "conversation-titles", 2, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                ALTER TABLE ConversationTitleRequests ADD COLUMN MessageCount INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE ConversationTitleRequests ADD COLUMN CharacterCount INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE ConversationTitleRequests ADD COLUMN LatestInputId INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE ConversationTitleRequests ADD COLUMN GenerationCount INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE ConversationTitleRequests ADD COLUMN LastInputId INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE ConversationTitleRequests ADD COLUMN LastTitle TEXT NULL;
                ALTER TABLE ConversationTitleRequests ADD COLUMN Cancelled INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE ConversationTitleRequests ADD COLUMN SettingsFingerprint TEXT NULL;
                ALTER TABLE Sessions ADD COLUMN ConversationTitleEligible INTEGER NOT NULL DEFAULT 0;
                CREATE TABLE ConversationTitleApiBackoff (
                    Fingerprint TEXT PRIMARY KEY,
                    RetryAfterUTC TEXT NOT NULL
                );
                CREATE INDEX idx_conversation_titles_due ON ConversationTitleRequests(RetryAfterUTC,UserInputId)
                    WHERE Cancelled=0 AND GenerationCount<2
                        AND ((GenerationCount=0 AND (MessageCount>=2 OR CharacterCount>=300))
                            OR (GenerationCount=1 AND LatestInputId>LastInputId
                                AND (MessageCount>=10 OR CharacterCount>=750)));
                CREATE INDEX idx_conversation_titles_updated ON ConversationTitleRequests(CompletedUTC DESC)
                    WHERE LastTitle IS NOT NULL;
                """));
        // Captured once at creation. A later export must never inspect a different checkout.
        SqliteMigrationRunner.Apply(connection, "state", 8, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.AdoptStatement(db, transaction, "ALTER TABLE Sessions ADD COLUMN RepoRemoteHash TEXT NULL"));
        SqliteMigrationRunner.Apply(connection, "conversation-titles", 3, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction,
                "ALTER TABLE ConversationTitleRequests ADD COLUMN LastExcerptHash TEXT NULL;"));
        // One title per conversation, due at the input milestone or when the session ends. The
        // session-end half joins Sessions, so the /2 milestone index cannot serve it; this one keeps
        // every root's idle claim tick to the open rows. The /2 index stays for older binaries.
        SqliteMigrationRunner.Apply(connection, "conversation-titles", 4, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                CREATE INDEX idx_conversation_titles_open ON ConversationTitleRequests(RetryAfterUTC,UserInputId)
                    WHERE Cancelled=0 AND GenerationCount=0;
                """));
        SqliteMigrationRunner.Apply(connection, "conversation-titles", 5, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                CREATE INDEX idx_conversation_titles_queued ON ConversationTitleRequests(RetryAfterUTC,UserInputId)
                    WHERE Cancelled=0;
                """));
        // An older root can refresh the title without writing a summary, even to the same title.
        // Only a summary from the current generation still describes that milestone.
        SqliteMigrationRunner.Apply(connection, "conversation-titles", 6, MigrationKind.Additive, (db, transaction) =>
        {
            SqliteSchema.AdoptStatement(db, transaction, "ALTER TABLE ConversationTitleRequests ADD COLUMN LastSummary TEXT");
            SqliteSchema.AdoptStatement(db, transaction, "ALTER TABLE ConversationTitleRequests ADD COLUMN SummaryGeneration INTEGER");
        });
        SqliteMigrationRunner.Apply(connection, "session-agents", 1, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                CREATE TABLE SessionAgents (
                    SessionId TEXT PRIMARY KEY NOT NULL REFERENCES Sessions(Id) ON DELETE CASCADE,
                    AgentName TEXT NOT NULL,
                    Repository TEXT NOT NULL,
                    TabTitle TEXT NOT NULL,
                    McpSeen INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX idx_sessions_open ON Sessions(StartedUTC, Id) WHERE EndedUTC IS NULL;
                """));
        SqliteMigrationRunner.Apply(connection, "managed-worktrees", 1, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                CREATE TABLE ManagedWorktrees (
                    Id TEXT PRIMARY KEY,
                    Path TEXT NOT NULL UNIQUE,
                    GitCommonDirectory TEXT NOT NULL,
                    GitDirectory TEXT NOT NULL,
                    Branch TEXT NOT NULL,
                    CreatedUTC TEXT NOT NULL,
                    DeleteAfterUTC TEXT NULL
                );
                """));
        // Review requests before a commit (VB-50): what a reviewer reads (BundleJson) beside the tree
        // id their signature covers. Decisions keep the verified trailer fields so the commit hook can
        // apply an approval it finds here, then recheck it with viberails.ai like any other trailer.
        SqliteMigrationRunner.Apply(connection, "review-requests", 1, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                CREATE TABLE ReviewRequests (
                    Id TEXT PRIMARY KEY,
                    ProjectPath TEXT NOT NULL,
                    Scope TEXT NOT NULL,
                    TreeId TEXT NOT NULL,
                    BaseCommit TEXT NULL,
                    CardKey TEXT NULL,
                    Status TEXT NOT NULL,
                    BundleJson TEXT NOT NULL,
                    CreatedUTC TEXT NOT NULL,
                    UpdatedUTC TEXT NOT NULL
                );
                CREATE INDEX idx_review_requests_project ON ReviewRequests(ProjectPath, CreatedUTC DESC);
                CREATE INDEX idx_review_requests_tree ON ReviewRequests(TreeId);
                CREATE TABLE ReviewDecisions (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    RequestId TEXT NOT NULL REFERENCES ReviewRequests(Id) ON DELETE CASCADE,
                    Reviewer TEXT NOT NULL,
                    Decision TEXT NOT NULL,
                    Comment TEXT NULL,
                    KeyId TEXT NULL,
                    Fingerprint TEXT NULL,
                    TreeId TEXT NULL,
                    SignatureBase64 TEXT NULL,
                    DecidedUTC TEXT NOT NULL,
                    VerifiedUTC TEXT NULL
                );
                CREATE INDEX idx_review_decisions_request ON ReviewDecisions(RequestId, DecidedUTC);
                CREATE INDEX idx_review_decisions_tree ON ReviewDecisions(TreeId) WHERE VerifiedUTC IS NOT NULL;
                """));
        // VB-50 slice C: the hosted copy of a request (sent time, reference, the key it was sent
        // with, its expiry, cancellation receipt) and the hosted id of a polled decision. Nullable
        // columns only; a slice A binary keeps reading and writing both tables.
        SqliteMigrationRunner.Apply(connection, "review-requests", 2, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                ALTER TABLE ReviewRequests ADD COLUMN SentUTC TEXT NULL;
                ALTER TABLE ReviewRequests ADD COLUMN RemoteId TEXT NULL;
                ALTER TABLE ReviewRequests ADD COLUMN SentKeyFingerprint TEXT NULL;
                ALTER TABLE ReviewRequests ADD COLUMN ExpiresUTC TEXT NULL;
                ALTER TABLE ReviewRequests ADD COLUMN RemoteCancelledUTC TEXT NULL;
                ALTER TABLE ReviewDecisions ADD COLUMN RemoteId INTEGER NULL;
                CREATE INDEX idx_review_requests_sent ON ReviewRequests(Status) WHERE RemoteId IS NOT NULL;
                """));
        // Slice C review (F3): the receipt that every attached session was queued, so a send that
        // was interrupted after the hosted confirmation is finished by a retry or the poller.
        SqliteMigrationRunner.Apply(connection, "review-requests", 3, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                ALTER TABLE ReviewRequests ADD COLUMN SessionsQueuedUTC TEXT NULL;
                """));
        // Slice F (VIBE-210): a reviewer's per-line comments, as JSON beside the decision's comment.
        // Nullable; an older version keeps reading and writing the row without it.
        SqliteMigrationRunner.Apply(connection, "review-requests", 4, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                ALTER TABLE ReviewDecisions ADD COLUMN LineCommentsJson TEXT NULL;
                """));
        // VIBE-212 (Codex VIBE-209 fourth pass, F2): when a send was attempted, written together
        // with the sending key's fingerprint BEFORE the hosted POST, so a request whose answer was
        // lost (the host may hold a copy) is never mistaken for an unsent one: Delete refuses it and
        // the poller re-posts the stored bundle idempotently to recover the reference. Nullable; an
        // older version keeps reading and writing the row without it.
        SqliteMigrationRunner.Apply(connection, "review-requests", 5, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                ALTER TABLE ReviewRequests ADD COLUMN SendAttemptedUTC TEXT NULL;
                """));
        // Decoy credentials (VIBE-399): what was planted where, the random values that identify its
        // contents, and what the proxy saw. New tables only; markers are kept after the files are
        // removed so a value copied into a real file is still recognised.
        SqliteMigrationRunner.Apply(connection, "decoys", 1, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                CREATE TABLE DecoyBaits (
                    Id TEXT PRIMARY KEY,
                    RootPath TEXT NOT NULL,
                    Directory TEXT NOT NULL,
                    CreatedUTC TEXT NOT NULL,
                    RemovedUTC TEXT NULL
                );
                CREATE INDEX idx_decoy_baits_live ON DecoyBaits(RootPath) WHERE RemovedUTC IS NULL;
                CREATE TABLE DecoyMarkers (
                    BaitId TEXT NOT NULL REFERENCES DecoyBaits(Id) ON DELETE CASCADE,
                    Marker TEXT NOT NULL,
                    RelativePath TEXT NOT NULL,
                    Kind TEXT NOT NULL,
                    PRIMARY KEY (BaitId, Marker)
                );
                CREATE TABLE DecoyAlerts (
                    Id TEXT PRIMARY KEY,
                    DedupeKey TEXT NOT NULL UNIQUE,
                    BaitId TEXT NOT NULL,
                    RelativePath TEXT NOT NULL,
                    Evidence TEXT NOT NULL,
                    SessionId TEXT NULL,
                    Provider TEXT NOT NULL,
                    UpstreamHost TEXT NULL,
                    StatusCode INTEGER NOT NULL,
                    ToolName TEXT NULL,
                    ToolInput TEXT NULL,
                    LastUserPrompt TEXT NULL,
                    CreatedUTC TEXT NOT NULL
                );
                CREATE INDEX idx_decoy_alerts_created ON DecoyAlerts(CreatedUTC);
                """));
        JobStore.EnsureSessionLinkSchema(connection);
        // Every breaking step above has now been applied (or was already), so the file is at this
        // build's generation. Stamping after the fact also covers databases migrated before the
        // generation existed.
        SqliteMigrationRunner.StampGeneration(connection, Generation);
    }

}
