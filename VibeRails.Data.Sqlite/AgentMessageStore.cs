using System.Globalization;
using Microsoft.Data.Sqlite;
using VibeRails.DB;

namespace VibeRails.Data.Sqlite;

/// <summary>One ordered journal per OS user. A system event is stored once regardless of peer count.</summary>
internal sealed partial class AgentMessageStore(string path) : IAgentMessageStore
{
    internal const string FileName = "agent_messages.db";
    private const int Generation = 1;
    private readonly string connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();

    internal static void EnsureSchema(SqliteConnection db)
    {
        SqliteMigrationRunner.RequireGenerationAtMost(db, Generation, FileName);
        ApplyInitialSchema(db);
        SqliteMigrationRunner.Apply(db, "agent-messages", 2, MigrationKind.Additive, AddExportSchema);
        SqliteMigrationRunner.StampGeneration(db, Generation);
        SqliteConnectionFactory.EnsureWalMode(db);
    }

    internal static void ApplyInitialSchema(SqliteConnection db)
    {
        SqliteMigrationRunner.Apply(db, "agent-messages", 1, MigrationKind.Additive, (connection, tx) =>
            SqliteSchema.Execute(connection, tx, """
                CREATE TABLE AgentChannels (
                    SessionId TEXT PRIMARY KEY,
                    AgentName TEXT NOT NULL,
                    Repository TEXT NOT NULL,
                    Title TEXT NOT NULL,
                    Activity TEXT NOT NULL CHECK (Activity IN ('Running','Idle','Busy','Waiting')),
                    Status TEXT NOT NULL CHECK (Status IN ('Running','Idle','Busy','Waiting','Disconnected','Stopped')),
                    ReadThrough INTEGER NOT NULL
                );
                CREATE INDEX idx_agent_channels_active ON AgentChannels(SessionId) WHERE Status <> 'Stopped';
                CREATE TABLE AgentMessages (
                    Id INTEGER PRIMARY KEY,
                    Kind TEXT NOT NULL,
                    SessionId TEXT NOT NULL REFERENCES AgentChannels(SessionId),
                    AgentName TEXT NOT NULL,
                    Repository TEXT NOT NULL,
                    Title TEXT NOT NULL,
                    Status TEXT NOT NULL,
                    TimestampUtc TEXT NOT NULL,
                    Destination TEXT REFERENCES AgentChannels(SessionId),
                    Text TEXT,
                    ReplyTo INTEGER REFERENCES AgentMessages(Id),
                    CHECK ((Kind='direct' AND Destination IS NOT NULL AND Destination<>SessionId AND Text IS NOT NULL)
                        OR (Kind IN ('started','status','stopped') AND Destination IS NULL AND Text IS NULL AND ReplyTo IS NULL))
                );
                CREATE INDEX idx_agent_messages_inbox ON AgentMessages(Destination, Id);
                CREATE TABLE AgentBackupOwner (
                    Id INTEGER PRIMARY KEY CHECK (Id=1),
                    AccountId INTEGER NOT NULL CHECK (AccountId>0)
                );
                """));
    }

    private SqliteConnection Open()
    {
        var db = SqliteConnectionFactory.Open(connectionString);
        try
        {
            EnsureSchema(db);
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static long Append(SqliteTransaction tx, string id, string kind, AgentDirectMessage? direct = null)
    {
        using var insert = Command(tx.Connection!, tx, """
            INSERT INTO AgentMessages(Kind,SessionId,AgentName,Repository,Title,Status,TimestampUtc,Destination,Text,ReplyTo)
            SELECT $kind,SessionId,AgentName,Repository,COALESCE($title,Title),Status,$now,$destination,$text,$reply
            FROM AgentChannels WHERE SessionId=$id RETURNING Id
            """, ("$id", id), ("$kind", kind), ("$now", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)),
            ("$destination", direct?.Destination), ("$text", direct?.Text), ("$reply", direct?.ReplyTo), ("$title", direct?.Title));
        return (long)insert.ExecuteScalar()!;
    }

    public void Start(AgentSender sender)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var start = Command(db, tx, """
            INSERT INTO AgentChannels(SessionId,AgentName,Repository,Title,Activity,Status,ReadThrough)
            VALUES ($id,$name,$repo,$title,'Running','Running',0) ON CONFLICT(SessionId) DO NOTHING
            """, ("$id", sender.SessionId), ("$name", sender.AgentName), ("$repo", sender.Repository), ("$title", sender.Title));
        if (start.ExecuteNonQuery() == 0) return;
        // Discovery supplies the current snapshot. Only subsequent broadcasts go to this inbox.
        var first = Append(tx, sender.SessionId, "started");
        using var cursor = Command(db, tx, "UPDATE AgentChannels SET ReadThrough=$first WHERE SessionId=$id",
            ("$first", first), ("$id", sender.SessionId));
        cursor.ExecuteNonQuery();
        tx.Commit();
    }

    public void Update(string sessionId, Func<string, AgentLink> presence, string? activity = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var get = Command(db, tx, "SELECT Activity, Status FROM AgentChannels WHERE SessionId=$id AND Status <> 'Stopped'",
            ("$id", sessionId));
        using var row = get.ExecuteReader();
        if (!row.Read()) return;
        var previous = row.GetString(1);
        var lastActivity = row.GetString(0);
        row.Close();
        activity ??= lastActivity;
        var link = presence(sessionId);
        if (link == AgentLink.Unknown) return;
        var status = link switch
        {
            AgentLink.Stopped => "Stopped",
            AgentLink.Disconnected => "Disconnected",
            _ => activity
        };
        if (status == previous && activity == lastActivity) return;
        using var change = Command(db, tx, "UPDATE AgentChannels SET Status=$status, Activity=$activity WHERE SessionId=$id",
            ("$status", status), ("$activity", activity), ("$id", sessionId));
        change.ExecuteNonQuery();
        if (previous != status) Append(tx, sessionId, status == "Stopped" ? "stopped" : "status");
        tx.Commit();
    }

    public IReadOnlyDictionary<string, string> Current()
    {
        var result = new Dictionary<string, string>();
        if (!File.Exists(path)) return result;
        using var db = Open();
        using var get = Command(db, null, "SELECT SessionId,Status FROM AgentChannels WHERE Status <> 'Stopped'");
        using var rows = get.ExecuteReader();
        while (rows.Read()) result.Add(rows.GetString(0), rows.GetString(1));
        return result;
    }

    public long? Send(AgentDirectMessage message, Func<string, bool> available)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var pair = Command(db, tx, """
            SELECT COUNT(*) FROM AgentChannels WHERE SessionId IN ($from,$to) AND Status NOT IN ('Disconnected','Stopped')
            AND ($reply IS NULL OR EXISTS (
                SELECT 1 FROM AgentMessages WHERE Id=$reply AND SessionId=$to AND Destination=$from))
            """, ("$from", message.SenderId), ("$to", message.Destination), ("$reply", message.ReplyTo));
        if ((long)pair.ExecuteScalar()! != 2 || !available(message.SenderId) || !available(message.Destination)) return null;
        var id = Append(tx, message.SenderId, "direct", message);
        tx.Commit();
        return id;
    }

    public List<AgentMessage> Receive(string sessionId, int limit)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var cursor = Command(db, tx, "SELECT ReadThrough FROM AgentChannels WHERE SessionId=$id AND Status NOT IN ('Stopped','Disconnected')",
            ("$id", sessionId));
        if (cursor.ExecuteScalar() is not long after) throw new InvalidOperationException("Inbox unavailable.");
        using var get = Command(db, tx, """
            SELECT Id,Kind,SessionId,AgentName,Repository,Title,Status,TimestampUtc,Destination,Text,ReplyTo
            FROM AgentMessages WHERE Destination=$id AND Id>$after
            UNION ALL
            SELECT Id,Kind,SessionId,AgentName,Repository,Title,Status,TimestampUtc,Destination,Text,ReplyTo
            FROM AgentMessages AS event WHERE Destination IS NULL AND SessionId<>$id AND Id>$after
              AND (Kind <> 'status' OR NOT EXISTS (
                  SELECT 1 FROM AgentMessages newer WHERE newer.SessionId=event.SessionId
                    AND newer.Kind='status' AND newer.Id>event.Id))
            ORDER BY Id LIMIT $limit
            """, ("$id", sessionId), ("$after", after), ("$limit", limit));
        return ReadEntries(get);
    }

    private static List<AgentMessage> ReadEntries(SqliteCommand get)
    {
        using var rows = get.ExecuteReader();
        var result = new List<AgentMessage>();
        while (rows.Read())
            result.Add(new(rows.GetInt64(0), rows.GetString(1),
                new(rows.GetString(2), rows.GetString(3), rows.GetString(4), rows.GetString(5)),
                rows.GetString(6), DateTime.Parse(rows.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                rows.IsDBNull(8) ? null : rows.GetString(8), rows.IsDBNull(9) ? null : rows.GetString(9),
                rows.IsDBNull(10) ? null : rows.GetInt64(10)));
        return result;
    }

    public bool Acknowledge(string sessionId, long through)
    {
        using var db = Open();
        using var ack = Command(db, null, """
            UPDATE AgentChannels SET ReadThrough=MAX(ReadThrough,$through)
            WHERE SessionId=$id AND Status NOT IN ('Stopped','Disconnected') AND EXISTS (
                SELECT 1 FROM AgentMessages WHERE Id=$through AND
                    (Destination=$id OR (Destination IS NULL AND SessionId<>$id)))
            """, ("$id", sessionId), ("$through", through));
        return ack.ExecuteNonQuery() == 1;
    }

    public bool BindBackupOwner(int accountId)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var bind = Command(db, tx, "INSERT INTO AgentBackupOwner(Id,AccountId) VALUES(1,$owner) ON CONFLICT(Id) DO NOTHING",
            ("$owner", accountId));
        bind.ExecuteNonQuery();
        using var owner = Command(db, tx, "SELECT AccountId FROM AgentBackupOwner WHERE Id=1");
        var matches = (long)owner.ExecuteScalar()! == accountId;
        tx.Commit();
        return matches;
    }
}
