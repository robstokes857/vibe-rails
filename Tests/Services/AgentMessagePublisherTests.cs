using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tests.Services.Mcp;
using VibeRails.Data.Sqlite;
using VibeRails.DB;
using VibeRails.Services.Backups;
using Xunit;

namespace Tests.Services;

public sealed class AgentMessagePublisherTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string root = Directory.CreateDirectory(Path.Combine(Tests.DB.RealDataDirectoryIsolation.StateDirectory,
        Guid.NewGuid().ToString("N"))).FullName;
    private readonly Cloud cloud = new();
    private string key = "first-key";
    private AgentMessageStore Store => new(Path.Combine(root, "agent_messages.db"));
    private DateTime now = new(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc);
    private AgentMessagePublisher Publisher => new(Store, new BackupTransport(new HttpClient(cloud)), () => key, root)
        { Clock = () => now };

    [Fact]
    public async Task UnlinkedOrUnusedInstallationMakesNoRequests()
    {
        await Publisher.TickAsync(Ct);
        Assert.False(File.Exists(Path.Combine(root, "agent_messages.db")));
        key = "";
        await using var peer = await AgentMessageToolTests.Peer.Launch(root);
        await Publisher.TickAsync(Ct);
        Assert.Equal(0, cloud.AccountChecks);
        Assert.Empty(cloud.Uploads);
        key = "first-key";
        await Publisher.TickAsync(Ct);
        Assert.Equal(peer.Id, Assert.Single(Assert.Single(cloud.Pages).Entries).Origin.SessionId);
    }

    [Fact]
    public async Task ExistingJournalUpgradesInPlaceAndOlderWriterCanAppendWithoutResendingHistory()
    {
        using var old = SqliteConnectionFactory.Open(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(root, "agent_messages.db") }.ToString());
        AgentMessageStore.ApplyInitialSchema(old);
        SqliteMigrationRunner.StampGeneration(old, 1);
        SqliteConnectionFactory.EnsureWalMode(old);
        using var writer = old.CreateCommand();
        writer.CommandText = """
            INSERT INTO AgentBackupOwner VALUES(1,1);
            INSERT INTO AgentChannels VALUES('a','Codex','app','test','Running','Running',1);
            INSERT INTO AgentChannels VALUES('b','Codex','api','review','Running','Running',2);
            INSERT INTO AgentMessages(Id,Kind,SessionId,AgentName,Repository,Title,Status,TimestampUtc,Destination,Text)
            VALUES(1,'direct','a','Codex','app','test','Running','2026-12-16T00:00:00Z','b','first message'),
                  (2,'status','a','Codex','app','test','Idle','2026-12-16T00:01:00Z',NULL,NULL);
            """;
        writer.ExecuteNonQuery();
        key = "other-account";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Publisher.TickAsync(Ct));
        Assert.Empty(cloud.Uploads);
        key = "first-key";
        await Publisher.TickAsync(Ct);
        Assert.Equal(1, SqliteMigrationRunner.ReadGeneration(old));
        Assert.Equal([1L, 2L], Assert.Single(cloud.Pages).Entries.Select(m => m.Id));
        Assert.Equal(2, cloud.Pages[0].ReadThrough["b"]);
        Assert.Empty(Store.Receive("b", 10));

        // Skip ahead without generating a million rows. The old connection still uses v1 columns.
        writer.CommandText = """
            INSERT INTO AgentMessages(Id,Kind,SessionId,AgentName,Repository,Title,Status,TimestampUtc,Destination,Text,ReplyTo)
            VALUES(1000000,'direct','b','Codex','api','review','Running','2026-12-16T01:00:00Z','a','reply',1);
            """;
        writer.ExecuteNonQuery();
        await Publisher.TickAsync(Ct);
        var increment = cloud.Pages[1];
        Assert.Equal(2, increment.After);
        Assert.Empty(increment.ReadThrough);
        var reply = Assert.Single(increment.Entries);
        Assert.Equal(1_000_000, reply.Id);
        Assert.Equal(1, reply.ReplyTo);
        Assert.Equal(reply, Assert.Single(Store.Receive("a", 10)));
    }

    [Fact]
    public async Task ActiveAgentsSendOnlyNewRowsAndChangedCursorsIncludingCursorOnlyPages()
    {
        await using var alice = await AgentMessageToolTests.Peer.Launch(root);
        await using var bob = await AgentMessageToolTests.Peer.Launch(root, "server");
        await alice.Send(bob, "private request");
        var request = Assert.Single(bob.Inbox().Entries);
        await Publisher.TickAsync(Ct);
        var first = Assert.Single(cloud.Pages);
        Assert.Equal(["started", "started", "direct"], first.Entries.Select(x => x.Kind));
        Assert.Equal(request, first.Entries.Last());
        Assert.Equal(2, first.ReadThrough.Count);
        Assert.Equal(1, first.Sequence);
        Assert.Equal(0, first.After);
        Assert.DoesNotContain("first-key", JsonSerializer.Serialize(first, AgentExportJson.Default.AgentMessageDelta));
        await Publisher.TickAsync(Ct);
        Assert.Single(cloud.Pages);
        Assert.Equal(1, cloud.AccountChecks);

        bob.Ack(request.Id);
        await Publisher.TickAsync(Ct);
        var read = cloud.Pages[1];
        Assert.Empty(read.Entries);
        Assert.Equal(new KeyValuePair<string, long>(bob.Id, request.Id), Assert.Single(read.ReadThrough));
        await bob.Send(alice, "reply", request.Id);
        await using (var other = await AgentMessageToolTests.Peer.Launch(root))
            other.Connection.Dispose();
        await Publisher.TickAsync(Ct);
        var last = cloud.Pages[2];
        Assert.Equal(first.StreamId, last.StreamId);
        Assert.Equal(3, last.Sequence);
        Assert.Equal(request.Id, last.After);
        Assert.Equal(["direct", "started", "status", "stopped"], last.Entries.Select(x => x.Kind));
        Assert.Equal(request.Id, last.Entries.First().ReplyTo);
        Assert.DoesNotContain(last.Entries, x => x.Text == "private request");
        Assert.False(Directory.Exists(Path.Combine(root, "agent-message-backups")));
        Assert.False(Directory.Exists(Path.Combine(root, "complete-backups")));
        Assert.DoesNotContain("agent_messages", BackupFormat.Datasets);
        Assert.Equal("reply", Assert.Single(alice.Inbox().Entries, x => x.Kind == "direct").Text);
    }

    [Fact]
    public async Task LostReplyRetriesExactBytesAcrossRestartAndNeverAdvancesPastConcurrentReads()
    {
        await using var a = await AgentMessageToolTests.Peer.Launch(root);
        await using var b = await AgentMessageToolTests.Peer.Launch(root);
        await a.Send(b, "one");
        b.Ack(Assert.Single(b.Inbox().Entries).Id);
        cloud.LoseReceipt = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => Publisher.TickAsync(Ct));
        await a.Send(b, "two");
        var next = Assert.Single(b.Inbox().Entries);
        b.Ack(next.Id);
        key = "other-account";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Publisher.TickAsync(Ct));
        Assert.Single(cloud.Uploads);
        key = "first-key-renewed";
        await Publisher.TickAsync(Ct);
        Assert.Equal(3, cloud.Uploads.Count);
        Assert.Equal(cloud.Uploads[0], cloud.Uploads[1]);
        Assert.Equal(2, cloud.Pages.Count);
        Assert.Equal(next, Assert.Single(cloud.Pages.Last().Entries));
        Assert.Equal(next.Id, cloud.Pages.Last().ReadThrough[b.Id]);
        Assert.Null(Store.PrepareUpload(_ => throw new InvalidOperationException()));
        Assert.False(Store.ConfirmUpload(BackupFormat.Hash(cloud.Uploads[0])));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("hash")]
    [InlineData("length")]
    [InlineData("verification")]
    public async Task InvalidReceiptCannotAdvanceTheStream(string error)
    {
        await using var peer = await AgentMessageToolTests.Peer.Launch(root);
        cloud.Invalid = error;
        await Assert.ThrowsAsync<InvalidDataException>(() => Publisher.TickAsync(Ct));
        cloud.Invalid = null;
        now += AgentMessagePublisher.FirstRetry;
        await Publisher.TickAsync(Ct);
        Assert.Equal(2, cloud.Uploads.Count);
        Assert.Equal(cloud.Uploads[0], cloud.Uploads[1]);
        Assert.Single(cloud.Pages);
    }

    /// <summary>
    /// Review of VIBE-426: a failed delivery was sent again on every one-minute tick of every root,
    /// forever, and an account mismatch asked viberails.ai for the account each minute. The next
    /// attempt now waits 15 minutes, doubling to 2 hours, across processes; a success resets it.
    /// </summary>
    [Fact]
    public async Task FailedDeliveryBacksOffAcrossProcessesAndASuccessResetsIt()
    {
        await using var a = await AgentMessageToolTests.Peer.Launch(root);
        cloud.Invalid = "hash";
        await Assert.ThrowsAsync<InvalidDataException>(() => Publisher.TickAsync(Ct));
        var attempts = 1;
        foreach (var wait in new[] { 15, 30, 60, 120, 120 })
        {
            now += TimeSpan.FromMinutes(wait - 1);
            await Publisher.TickAsync(Ct); // another root, a minute early: no request
            Assert.Equal(attempts, cloud.Uploads.Count);
            now += TimeSpan.FromMinutes(1);
            await Assert.ThrowsAsync<InvalidDataException>(() => Publisher.TickAsync(Ct));
            Assert.Equal(++attempts, cloud.Uploads.Count);
        }

        // Another account's key is refused once, then waits too, without asking for the account.
        key = "other-account";
        var checks = cloud.AccountChecks;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Publisher.TickAsync(Ct));
        await Publisher.TickAsync(Ct);
        Assert.Equal(checks + 1, cloud.AccountChecks);

        key = "first-key";
        cloud.Invalid = null;
        now += AgentMessagePublisher.MaxRetry;
        await Publisher.TickAsync(Ct);
        Assert.Single(cloud.Pages);
        Assert.False(File.Exists(Path.Combine(root, AgentMessagePublisher.BackoffFileName)));
    }

    [Fact]
    public async Task BoundedPagesAcrossRootsDrainBacklogExactlyOnceAndNeverUseStateWriter()
    {
        await using var a = await AgentMessageToolTests.Peer.Launch(root);
        await using var b = await AgentMessageToolTests.Peer.Launch(root);
        using var db = SqliteConnectionFactory.Open(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "state.db") }.ToString());
        using var transaction = db.BeginTransaction(deferred: false);
        for (var i = 0; i < 135; i++) await a.Send(b, $"item {i}");
        await Task.WhenAll(Publisher.TickAsync(Ct), Publisher.TickAsync(Ct));
        Assert.Equal([64, 64, 9], cloud.Pages.Select(p => p.Entries.Count));
        Assert.Equal(Enumerable.Range(1, 137).Select(i => (long)i), cloud.Pages.SelectMany(p => p.Entries).Select(m => m.Id));
        Assert.Equal([0L, 64L, 128L], cloud.Pages.Select(p => p.After));
        transaction.Rollback();
    }

    private sealed class Cloud : HttpMessageHandler
    {
        public readonly List<byte[]> Uploads = [];
        public readonly List<AgentMessageDelta> Pages = [];
        public int AccountChecks;
        public bool LoseReceipt;
        public string? Invalid;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var account = request.Headers.GetValues("X-Api-Key").Single() == "other-account" ? 2 : 1;
            Assert.Equal("viberails.ai", request.RequestUri!.Host);
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/api/v1/data-exports/backups/account", request.RequestUri.AbsolutePath);
                AccountChecks++;
                return Json(JsonSerializer.Serialize(new BackupAccount(account), BackupJson.Default.BackupAccount));
            }
            Assert.Equal(1, account);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v1/data-exports/backups/agent-messages", request.RequestUri.AbsolutePath);
            var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
            Assert.InRange(bytes.Length, 1, BackupFormat.PartBytes);
            var hash = BackupFormat.Hash(bytes);
            Assert.Equal(hash, request.Headers.GetValues("X-Content-SHA256").Single());
            if (!Uploads.Any(prior => prior.SequenceEqual(bytes)))
            {
                using var payload = new BrotliStream(new MemoryStream(bytes), CompressionMode.Decompress);
                Pages.Add(JsonSerializer.Deserialize(payload, AgentExportJson.Default.AgentMessageDelta)!);
            }
            Uploads.Add(bytes);
            if (LoseReceipt) { LoseReceipt = false; throw new HttpRequestException("Interrupted after commit"); }
            var result = new AgentUploadReceipt(Invalid == "owner" ? 2 : account, Invalid == "hash" ? "wrong" : hash,
                Invalid == "length" ? 0 : bytes.Length, Invalid != "verification");
            return Json(JsonSerializer.Serialize(result, AgentExportJson.Default.AgentUploadReceipt));
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
            { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
