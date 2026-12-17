using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using VibeRails.DB;

namespace VibeRails.Data.Sqlite;

internal sealed partial class AgentMessageStore
{
    // Even 64 maximum-length bodies escaped as JSON fit within the transport's 4 MiB limit.
    private const int PageSize = 64;

    private static void AddExportSchema(SqliteConnection db, SqliteTransaction tx)
    {
        SqliteSchema.AdoptStatement(db, tx, "ALTER TABLE AgentChannels ADD COLUMN SentReadThrough INTEGER NOT NULL DEFAULT 0");
        SqliteSchema.AdoptStatement(db, tx, "ALTER TABLE AgentChannels ADD COLUMN PendingReadThrough INTEGER");
        SqliteSchema.Execute(db, tx, """
            CREATE INDEX idx_agent_unsent_reads ON AgentChannels(ReadThrough, SessionId) WHERE ReadThrough>SentReadThrough;
            CREATE INDEX idx_agent_pending_reads ON AgentChannels(SessionId) WHERE PendingReadThrough IS NOT NULL;
            CREATE INDEX idx_agent_status ON AgentMessages(SessionId, Id) WHERE Kind='status';
            CREATE TABLE AgentMessageExport (
                Id INTEGER PRIMARY KEY CHECK (Id=1),
                StreamId TEXT NOT NULL,
                Sequence INTEGER NOT NULL DEFAULT 1,
                SentThrough INTEGER NOT NULL DEFAULT 0,
                PendingThrough INTEGER,
                Sha256 TEXT,
                Payload BLOB
            );
            INSERT INTO AgentMessageExport(Id,StreamId) VALUES (1,lower(hex(randomblob(16))));
            """);
    }

    public AgentMessageUpload? PrepareUpload(Func<AgentMessageDelta, byte[]> encode)
    {
        if (!File.Exists(path)) return null;
        using var db = Open();
        AgentMessageDelta delta;
        using (var read = db.BeginTransaction(deferred: true))
        {
            using var state = Command(db, read, "SELECT StreamId,Sequence,SentThrough,Sha256,Payload FROM AgentMessageExport WHERE Id=1");
            using var row = state.ExecuteReader();
            if (!row.Read()) throw new InvalidDataException("Missing agent delivery position.");
            if (!row.IsDBNull(3)) return new(row.GetString(3), (byte[])row[4]);
            var stream = row.GetString(0);
            var sequence = row.GetInt64(1);
            var after = row.GetInt64(2);
            row.Close();
            using var get = Command(db, read, """
                SELECT Id,Kind,SessionId,AgentName,Repository,Title,Status,TimestampUtc,Destination,Text,ReplyTo
                FROM AgentMessages WHERE Id>$after ORDER BY Id LIMIT $limit
                """, ("$after", after), ("$limit", PageSize));
            var entries = ReadEntries(get);
            var through = entries.Count == 0 ? after : entries[^1].Id;
            using var changes = Command(db, read, """
                SELECT SessionId,ReadThrough FROM AgentChannels
                WHERE ReadThrough>SentReadThrough AND ReadThrough<=$through ORDER BY ReadThrough,SessionId LIMIT $limit
                """, ("$through", through), ("$limit", PageSize));
            using var cursors = changes.ExecuteReader();
            var reads = new Dictionary<string, long>();
            while (cursors.Read()) reads.Add(cursors.GetString(0), cursors.GetInt64(1));
            if (entries.Count == 0 && reads.Count == 0) return null;
            delta = new(1, stream, sequence, after, entries, reads);
        }

        // Release the read snapshot before compression. A peer may append or read ahead
        // during encoding. Only the positions actually encoded are eligible for confirmation.
        var bytes = encode(delta);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        using var tx = db.BeginTransaction();
        using var stage = Command(db, tx, """
            UPDATE AgentMessageExport SET Payload=$payload,Sha256=$hash,PendingThrough=$through
            WHERE Id=1 AND Sequence=$sequence AND Payload IS NULL
            """, ("$payload", bytes), ("$hash", hash), ("$through", delta.Entries.LastOrDefault()?.Id ?? delta.After),
            ("$sequence", delta.Sequence));
        if (stage.ExecuteNonQuery() != 1) return null;
        using var mark = Command(db, tx, "UPDATE AgentChannels SET PendingReadThrough=$value WHERE SessionId=$id",
            ("$value", 0L), ("$id", ""));
        foreach (var (id, value) in delta.ReadThrough)
        {
            mark.Parameters["$value"].Value = value;
            mark.Parameters["$id"].Value = id;
            mark.ExecuteNonQuery();
        }
        tx.Commit();
        return new(hash, bytes);
    }

    public bool ConfirmUpload(string sha256)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var confirm = Command(db, tx, """
            UPDATE AgentMessageExport SET SentThrough=PendingThrough,Sequence=Sequence+1,
                PendingThrough=NULL,Payload=NULL,Sha256=NULL WHERE Id=1 AND Sha256=$hash
            """, ("$hash", sha256));
        if (confirm.ExecuteNonQuery() != 1) return false;
        SqliteSchema.Execute(db, tx, """
            UPDATE AgentChannels SET SentReadThrough=PendingReadThrough,PendingReadThrough=NULL
            WHERE PendingReadThrough IS NOT NULL
            """);
        tx.Commit();
        return true;
    }
}
