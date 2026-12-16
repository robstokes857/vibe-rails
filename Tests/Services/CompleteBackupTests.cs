using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VibeRails.Data.Sqlite;
using Tests.Services.Mcp;
using VibeRails.Services.Backups;
using VibeRails.Services.Board;
using VibeRails.Services.Integrations.VibeCodeRemote;
using Xunit;

namespace Tests.Services;

public sealed class CompleteBackupTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "vb-complete-backup-" + Guid.NewGuid().ToString("N"));
    private readonly Cloud cloud = new();
    private DateTime now = DateTime.UtcNow;
    private string key = "account-a";
    private readonly List<BackupFileSource> files = [];
    private Func<CancellationToken, Task<List<BackupFileSource>>>? enumerate;
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    public CompleteBackupTests() => Directory.CreateDirectory(root);
    private CompleteBackupService Service(HostedAccountKeys? accounts = null) => new(new SqliteDatabaseSnapshotStore(), new BackupTransport(new HttpClient(cloud)),
        ct => enumerate?.Invoke(ct) ?? Task.FromResult(files), () => root, () => key, () => now, null, accounts);
    private string DatasetPath(string dataset) => Path.Combine(root, "complete-backups", BackupFormat.Hash("account-a"u8), dataset);
    private BackupCheckpoint State(CompleteBackupService service, string dataset) => service.GetCoverage().Datasets.Single(d => d.Dataset == dataset).State;
    private Task WriteCheckpoint(string dataset, BackupCheckpoint state) => File.WriteAllTextAsync(Path.Combine(DatasetPath(dataset), "checkpoint.json"),
        JsonSerializer.Serialize(state, BackupJson.Default.BackupCheckpoint), Ct);

    [Fact]
    public async Task MessageJobAloneRestoresLiveWalAndCursorAndRejectsAnotherAccount()
    {
        await using var a = await AgentMessageToolTests.Peer.Launch(root);
        await using var b = await AgentMessageToolTests.Peer.Launch(root, "server");
        var service = Service();
        await a.Send(b, "private request");
        var request = Assert.Single(b.Inbox().Entries);
        await b.Send(a, "private reply", request.Id);
        await using (var c = await AgentMessageToolTests.Peer.Launch(root))
            c.Connection.Dispose();
        var stopped = b.Inbox().Entries.Last();
        Assert.Equal("stopped", stopped.Kind);
        b.Ack(stopped.Id);
        await a.Send(b, "unread");
        var before = a.Inbox().Entries;
        Assert.Equal(["started", "direct", "started", "status", "stopped"], before.Select(x => x.Kind));
        Assert.Equal(request.Id, before[1].ReplyTo);
        using var active = Open(Path.Combine(root, "agent_messages.db"));
        Execute(active, "PRAGMA wal_autocheckpoint=0");
        await b.Send(a, "committed in WAL");
        Assert.True(new FileInfo(Path.Combine(root, "agent_messages.db-wal")).Length > 0);
        await service.TickAgentMessagesAsync(a.Store, Ct);
        var archive = Assert.Single(cloud.Manifests.Values);
        Assert.Equal("agent_messages", archive.Dataset);
        Assert.Equal(1, State(service, archive.Dataset).Receipt!.AccountId);
        Assert.DoesNotContain("private request", Encoding.UTF8.GetString(cloud.ManifestBytes[archive.Version]));
        Assert.False(Directory.Exists(Path.Combine(root, "complete-backups")));
        var output = Environment.GetEnvironmentVariable("VIBE_MESSAGE_RECOVERY_OUTPUT");
        if (!string.IsNullOrEmpty(output)) await SaveBundle(archive, output);
        await a.Send(b, "after capture");
        var restored = new AgentMessageStore(await RestoreDatabase(archive));
        Assert.Equal("unread", Assert.Single(restored.Receive(b.Id, 10)).Text);
        var replies = restored.Receive(a.Id, 10);
        Assert.Equal(before, replies.Take(before.Count));
        Assert.Equal("committed in WAL", replies.Last().Text);
        Assert.True(restored.BindBackupOwner(1));
        Assert.False(restored.BindBackupOwner(2));
        key = "account-b";
        await service.TickAgentMessagesAsync(a.Store, Ct);
        Assert.Equal("failed", State(service, archive.Dataset).Status);
        Assert.DoesNotContain(cloud.Parts.Keys, x => x.Account == 2);
        Assert.Single(cloud.Manifests);
        key = "account-a-relinked";
        await service.TickAgentMessagesAsync(a.Store, Ct);
        Assert.Equal(1, State(service, archive.Dataset).Receipt!.AccountId);
    }

    [Fact]
    public async Task PendingMessageArchiveRequiresTheOriginalVerifiedOwnerOnRetry()
    {
        await using var peer = await AgentMessageToolTests.Peer.Launch(root);
        var service = Service();
        cloud.DeliveryOffline = true;
        await service.TickAgentMessagesAsync(peer.Store, Ct);
        var pending = State(service, "agent_messages");
        Assert.NotNull(pending.PendingVersion);
        Assert.Equal(1, pending.PendingMessageOwner);
        cloud.DeliveryOffline = false;
        cloud.AccountOverride = 2;
        now = now.AddHours(1);
        await Service().TickAgentMessagesAsync(peer.Store, Ct);
        Assert.Empty(cloud.Parts);
        Assert.Empty(cloud.Manifests);
        cloud.AccountOverride = null;
        now = now.AddHours(1);
        await Service().TickAgentMessagesAsync(peer.Store, Ct);
        Assert.Equal(pending.PendingVersion, Assert.Single(cloud.Manifests.Values).Version);
    }

    [Fact]
    public async Task BoardRestoresAllBoardsHistoryRelationshipsAndUnboundedOriginalContent()
    {
        SqliteStorage.EnsureAllSchemas(new(Path.Combine(root, "state.db")));
        var jobs = SqliteStorage.CreateJobStore(Path.Combine(root, "state.db"));
        var job1 = await jobs.CreateJobAsync(new("Review", root, VibeRails.Services.LLM.NotSet, null, "", null, true, []), Ct);
        var job2 = await jobs.CreateJobAsync(new("Checks", root, VibeRails.Services.LLM.NotSet, null, "", null, true, []), Ct);
        var store = SqliteStorage.CreateBoardStore(Path.Combine(root, "state.db"));
        var first = await store.CreateBoardAsync(root, "First", Ct);
        var second = await store.CreateBoardAsync(root, "Second", Ct);
        var lane = (await store.GetColumnsAsync(root, Ct, first.Id))[0];
        var otherLane = (await store.GetColumnsAsync(root, Ct, second.Id))[0];
        var card = await store.CreateCardAsync(root, new(lane.Id, "Originals", "Full text", null, "medium", null, [], false), Ct);
        var linked = await store.CreateCardAsync(root, new(otherLane.Id, "Other board", "", null, "medium", null, [], false), Ct);
        await store.LinkCardAsync(root, card.Id, linked.Id, Ct);
        await store.AddCommentAsync(root, card.Id, BoardAuthor.Agent("Codex", "codex", null), "Retained discussion", Ct);
        await store.SaveContextSettingsAsync(root, first.Id, new("User instructions", []), 0, Ct);
        await store.SaveLaneAutomationAsync(root, lane.Id, [job1.Id, job2.Id], 0, Ct);
        var originals = new Dictionary<string, byte[]>();
        foreach (var (name, count) in new[] { ("broken.png", 96773), ("board.png", 149318), ("stop.png", 39897), ("VIBE-12-desktop-companion-0f6a7279.md", 85388) })
        {
            var real = Environment.GetEnvironmentVariable("VIBE_BACKUP_ORIGINAL_FIXTURES");
            var path = real is null ? null : Path.Combine(real, name);
            var bytes = path is not null && File.Exists(path) ? await File.ReadAllBytesAsync(path, Ct) : RandomNumberGenerator.GetBytes(count);
            var attachment = (await store.AddAttachmentContentAsync(root, card.Id, name, "application/octet-stream", bytes, Ct))!;
            originals.Add(attachment.Id, bytes);
        }
        var large = new string('λ', 700_000);
        var sha = new string('a', 40);
        await store.AddCommitAsync(root, card.Id, sha, "Author", "Snapshot", now, new([new("large.cs", "csharp", large, large + "later")], 1), Ct);
        // An attachment larger than the entire hosted activity budget forces multiple transport parts.
        await store.AddAttachmentContentAsync(root, linked.Id, "large.bin", "application/octet-stream", RandomNumberGenerator.GetBytes(9 * 1024 * 1024), Ct);
        await Service().TickAsync(Ct);
        var archive = Assert.Single(cloud.Manifests.Values, m => m.Dataset == "board");
        Assert.True(archive.Parts.Count > 1);
        var restored = await RestoreDatabase(archive);
        var recovered = new BoardStore($"Data Source={restored};Pooling=False", $"Data Source={Path.Combine(root, "state.db")};Pooling=False");
        Assert.Equal(2, (await recovered.GetBoardsAsync(root, Ct)).Count);
        var detail = (await recovered.GetCardDetailAsync(root, card.Id, Ct))!;
        Assert.Contains(detail.Comments, c => c.Body == "Retained discussion");
        Assert.Equal(linked.Id, Assert.Single(detail.LinkedCards).Id);
        Assert.Equal("User instructions", (await recovered.GetContextSettingsAsync(root, first.Id, Ct))!.Context.DefaultMessage);
        foreach (var (id, bytes) in originals)
            Assert.Equal(BackupFormat.Hash(bytes), BackupFormat.Hash((await recovered.GetAttachmentContentAsync(root, card.Id, id, Ct))!.Content));
        var snapshot = (await recovered.GetCommitSnapshotAsync(root, card.Id, sha, Ct))!;
        Assert.Equal(large, snapshot.Files[0].OriginalContent);
        Assert.Equal(large + "later", snapshot.Files[0].ModifiedContent);
        using var restoredDb = Open(restored);
        using var liveDb = Open(Path.Combine(root, "board.db"));
        foreach (var table in new[] { "Boards", "BoardComments", "BoardCardLinks", "BoardLaneAutomations", "BoardLaneAdditionalAutomations", "BoardCardOptions", "BoardContextSettings" })
            Assert.Equal(Scalar(liveDb, $"SELECT COUNT(*) FROM {table}"), Scalar(restoredDb, $"SELECT COUNT(*) FROM {table}"));
        var output = Environment.GetEnvironmentVariable("VIBE_BACKUP_RECOVERY_OUTPUT");
        if (!string.IsNullOrEmpty(output)) await SaveBundle(archive, output);
    }

    [Fact]
    public async Task RetrySurvivesRestartAndLostReceipt_LaterEditsGetIndependentVersions()
    {
        CreateDatabase("board.db", "CREATE TABLE Durable(Id INTEGER PRIMARY KEY, Value BLOB); INSERT INTO Durable VALUES(1,randomblob(9000000));");
        cloud.FailPartOnce = 2;
        var service = Service();
        await service.TickAsync(Ct);
        var failed = service.GetCoverage().Datasets.Single(d => d.Dataset == "board").State;
        Assert.Equal("failed", failed.Status);
        Assert.Equal(1, failed.NextPart);
        Assert.Null(failed.Receipt);
        var pendingVersion = failed.PendingVersion;
        cloud.LoseCommitOnce = true;
        service = Service();
        await Drain(service, 20);
        var receipt = service.GetCoverage().Datasets.Single(d => d.Dataset == "board").State.Receipt;
        Assert.Equal(pendingVersion, receipt!.Version);
        Assert.Single(cloud.Manifests.Values, m => m.Dataset == "board");
        using (var writer = Open(Path.Combine(root, "board.db"))) Execute(writer, "INSERT INTO Durable VALUES(2,'later edit');");
        Assert.Equal("pending", service.GetCoverage().Datasets.Single(d => d.Dataset == "board").State.Status);
        await Drain(service, 20);
        Assert.Equal(2, cloud.Manifests.Values.Count(m => m.Dataset == "board"));
        var latest = cloud.Manifests.Values.Where(m => m.Dataset == "board").MaxBy(m => m.SourceStartedUtc)!;
        using var db = Open(await RestoreDatabase(latest));
        Assert.Equal(2L, Scalar(db, "SELECT COUNT(*) FROM Durable"));
    }

    [Fact]
    public async Task WrongAccountReceiptNeverAcknowledges_ChangingAccountRequiresNewCoverage()
    {
        CreateDatabase("board.db", "CREATE TABLE Durable(Value TEXT); INSERT INTO Durable VALUES('saved');");
        cloud.WrongReceipt = true;
        var service = Service();
        await service.TickAsync(Ct);
        Assert.Null(service.GetCoverage().Datasets.Single(d => d.Dataset == "board").State.Receipt);
        cloud.WrongReceipt = false;
        await Drain(service, 8);
        Assert.NotNull(service.GetCoverage().Datasets.Single(d => d.Dataset == "board").State.Receipt);
        key = "account-b";
        Assert.All(service.GetCoverage().Datasets, d => Assert.Null(d.State.Receipt));
        await service.TickAsync(Ct);
        Assert.Equal(2, service.GetCoverage().Datasets.Single(d => d.Dataset == "board").State.Receipt!.AccountId);
    }

    /// <summary>
    /// VIBE-377: linking the same account again mints a new key and the spool folder is named by the key.
    /// The new key continues the earlier folder, so its receipts still cover an unchanged source and
    /// nothing is uploaded again; the superseded folder is gone. Another account starts its own.
    /// </summary>
    [Fact]
    public async Task TheSameAccountLinkedAgainContinuesItsBackupFolder_AnotherAccountStartsItsOwn()
    {
        CreateDatabase("board.db", "CREATE TABLE Durable(Value TEXT); INSERT INTO Durable VALUES('saved');");
        var accounts = new HostedAccountKeys(Path.Combine(root, "account-keys"));
        var service = Service(accounts);
        await Drain(service, 8);
        var receipt = State(service, "board").Receipt;
        Assert.NotNull(receipt);
        Assert.Equal(new HostedAccount("https://viberails.ai", 1), accounts.Find(HostedAccountKeys.Fingerprint("account-a"))); // from the account check
        var delivered = cloud.Manifests.Count;

        key = "account-a-relinked";
        accounts.RecordKey(key, new("https://viberails.ai", 1)); // as the remote-access status records it
        Assert.Null(State(service, "board").Receipt); // the folder is adopted by the next tick, not by a status read
        await Drain(service, 8);

        Assert.Equal(delivered, cloud.Manifests.Count);
        Assert.Equal(receipt, State(service, "board").Receipt);
        Assert.False(Directory.Exists(Path.Combine(root, "complete-backups", BackupFormat.Hash("account-a"u8))));

        key = "account-b";
        await Drain(service, 8);
        Assert.Equal(2, State(service, "board").Receipt!.AccountId);
        Assert.True(Directory.Exists(Path.Combine(root, "complete-backups", BackupFormat.Hash("account-a-relinked"u8))));
    }

    [Fact]
    public async Task CorruptSpoolIsPreservedAndRebuilt_NeverAcknowledged()
    {
        CreateDatabase("board.db", "CREATE TABLE Durable(Value TEXT); INSERT INTO Durable VALUES('original');");
        cloud.DeliveryOffline = true;
        var service = Service();
        await service.TickAsync(Ct);
        var part = Assert.Single(Directory.GetFiles(Path.Combine(root, "complete-backups"), "*.part", SearchOption.AllDirectories));
        await File.WriteAllBytesAsync(part, "bad"u8.ToArray(), Ct);
        cloud.DeliveryOffline = false;
        await Drain(service, 12);
        Assert.True(File.Exists(part));
        var receipt = service.GetCoverage().Datasets.Single(d => d.Dataset == "board").State.Receipt;
        Assert.NotNull(receipt);
        Assert.NotEqual(Path.GetFileName(Path.GetDirectoryName(part)), receipt.Version);
    }

    [Theory]
    [InlineData("missing-manifest")]
    [InlineData("malformed-manifest")]
    [InlineData("missing-part")]
    public async Task MissingOrMalformedStagingIsRecapturedAfterRestart(string damage)
    {
        CreateDatabase("board.db", "CREATE TABLE Durable(Value TEXT); INSERT INTO Durable VALUES('preserved');");
        cloud.DeliveryOffline = true;
        await Service().TickAsync(Ct);
        var manifest = Assert.Single(Directory.GetFiles(Path.Combine(root, "complete-backups"), "manifest.json", SearchOption.AllDirectories));
        var version = Path.GetFileName(Path.GetDirectoryName(manifest));
        if (damage == "missing-manifest") File.Delete(manifest);
        else if (damage == "malformed-manifest") await File.WriteAllTextAsync(manifest, "{broken", Ct);
        else File.Delete(Assert.Single(Directory.GetFiles(Path.GetDirectoryName(manifest)!, "*.part")));
        cloud.DeliveryOffline = false;
        var restarted = Service();
        await Drain(restarted, 16);
        var receipt = restarted.GetCoverage().Datasets.Single(d => d.Dataset == "board").State.Receipt;
        Assert.NotNull(receipt);
        Assert.NotEqual(version, receipt.Version);
        using var db = Open(await RestoreDatabase(cloud.Manifests[receipt.Version]));
        Assert.Equal("preserved", Scalar(db, "SELECT Value FROM Durable"));
        if (damage == "malformed-manifest") Assert.Equal("{broken", await File.ReadAllTextAsync(manifest, Ct));
    }

    [Fact]
    public async Task RestartCleansAcknowledgedPartsButPreservesReceiptsAndInvalidEvidence()
    {
        CreateDatabase("board.db", "CREATE TABLE Durable(Value TEXT); INSERT INTO Durable VALUES('original');");
        var service = Service();
        await service.TickAsync(Ct);
        var archived = Assert.Single(cloud.Manifests.Values, m => m.Dataset == "board");
        var manifestPath = Assert.Single(Directory.GetFiles(Path.Combine(root, "complete-backups"), "manifest.json", SearchOption.AllDirectories));
        var versionPath = Path.GetDirectoryName(manifestPath)!;
        var part = Assert.Single(archived.Parts);
        var partPath = Path.Combine(versionPath, part.Sha256 + ".part");
        // Exact on-disk residue of a crash after the checkpoint/receipt, before deletion.
        await File.WriteAllBytesAsync(partPath, cloud.Parts[(1, part.Sha256)], Ct);
        var receiptPath = Path.Combine(versionPath, "receipt.json");
        var receipt = await File.ReadAllTextAsync(receiptPath, Ct);
        var mismatched = JsonSerializer.Deserialize(receipt, BackupJson.Default.BackupReceipt)! with { AccountId = 999 };
        await File.WriteAllTextAsync(receiptPath, JsonSerializer.Serialize(mismatched, BackupJson.Default.BackupReceipt), Ct);
        service = Service();
        await Drain(service, 4);
        Assert.True(File.Exists(partPath)); // A foreign or corrupt receipt never authorizes cleanup.
        await File.WriteAllTextAsync(receiptPath, receipt, Ct);
        await Drain(service, 4);
        Assert.False(File.Exists(partPath));
        Assert.True(File.Exists(manifestPath)); Assert.True(File.Exists(receiptPath));
        using (var source = Open(Path.Combine(root, "board.db"))) Assert.Equal("original", Scalar(source, "SELECT Value FROM Durable"));
        now = now.AddDays(1);
        await Drain(service, 4);
        Assert.Equal(2, cloud.Manifests.Values.Count(m => m.Dataset == "board"));
        // Older acknowledged versions are revisited even after newer captures replace the checkpoint receipt.
        await File.WriteAllBytesAsync(partPath, cloud.Parts[(1, part.Sha256)], Ct);
        await Drain(service, 4);
        Assert.False(File.Exists(partPath));
    }

    [Fact]
    public async Task UnreadableCheckpointDoesNotStopOtherDatasetsOrOverwriteItsEvidence()
    {
        CreateDatabase("board.db", "CREATE TABLE Durable(Value TEXT); INSERT INTO Durable VALUES('original');");
        var service = Service();
        await service.TickAsync(Ct);
        var checkpoint = Directory.GetFiles(Path.Combine(root, "complete-backups"), "checkpoint.json", SearchOption.AllDirectories)
            .Single(p => Path.GetFileName(Path.GetDirectoryName(p)) == "board");
        var original = await File.ReadAllBytesAsync(checkpoint, Ct);
        CreateDatabase("state.db", "CREATE TABLE Durable(Value TEXT); INSERT INTO Durable VALUES('state');");
        CreateDatabase("proxy_exchanges.db", "CREATE TABLE Durable(Value TEXT); INSERT INTO Durable VALUES('proxy');");
        service = Service();
        await using (var held = new FileStream(checkpoint, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal("failed", service.GetCoverage().Datasets.Single(d => d.Dataset == "board").State.Status);
            await Drain(service, 8);
            Assert.All(new[] { "state", "proxy", "configuration" }, dataset =>
                Assert.Contains(cloud.Manifests.Values, m => m.Dataset == dataset));
        }
        Assert.Equal(original, await File.ReadAllBytesAsync(checkpoint, Ct));
        now = now.AddDays(1);
        await Drain(service, 4);
        Assert.Equal(2, cloud.Manifests.Values.Count(m => m.Dataset == "board"));
    }

    [Fact]
    public async Task StateProxyAndConfigurationRecoverRecordsWithoutSessionReceipts()
    {
        CreateDatabase("state.db", "CREATE TABLE Environments(Name TEXT); INSERT INTO Environments VALUES('worker'); CREATE TABLE JobRunActions(Output TEXT); INSERT INTO JobRunActions VALUES('result');");
        CreateDatabase("proxy_exchanges.db", "CREATE TABLE ProxyExchanges(Id INTEGER PRIMARY KEY, SessionId TEXT, RequestBody TEXT); INSERT INTO ProxyExchanges VALUES(1,NULL,'unattributed');");
        var settings = Path.Combine(root, "settings.json");
        await File.WriteAllTextAsync(settings, "{\"ApiKey\":\"secret\",\"PinHash\":\"hash\",\"ComputerName\":\"test\",\"RemoveCoAuthorTrailers\":false,\"ClaudeTokenSaverEnabled\":false,\"provider\":{\"access_token\":\"nested-secret\",\"theme\":\"dark\"}}", Ct);
        var script = Path.Combine(root, "script.py"); await File.WriteAllTextAsync(script, "print('preserved')", Ct);
        files.Add(new(settings, "installation/settings.json")); files.Add(new(script, "automation/1/check.py"));
        await Drain(Service(), 8);
        var state = cloud.Manifests.Values.Single(m => m.Dataset == "state");
        using (var db = Open(await RestoreDatabase(state)))
        { Assert.Equal("worker", Scalar(db, "SELECT Name FROM Environments")); Assert.Equal("result", Scalar(db, "SELECT Output FROM JobRunActions")); }
        var proxy = cloud.Manifests.Values.Single(m => m.Dataset == "proxy");
        using (var db = Open(await RestoreDatabase(proxy))) Assert.Equal("unattributed", Scalar(db, "SELECT RequestBody FROM ProxyExchanges WHERE SessionId IS NULL"));
        var config = cloud.Manifests.Values.Single(m => m.Dataset == "configuration");
        using var zip = new ZipArchive(new MemoryStream(Payload(config)));
        using var reader = new StreamReader(zip.GetEntry("installation/settings.json")!.Open());
        var text = await reader.ReadToEndAsync(Ct);
        Assert.DoesNotContain("secret", text); Assert.DoesNotContain("PinHash", text); Assert.Contains("RemoveCoAuthorTrailers", text);
        Assert.Contains("ClaudeTokenSaverEnabled", text); Assert.Contains("theme", text);
        Assert.NotNull(zip.GetEntry("automation/1/check.py")); Assert.NotNull(zip.GetEntry("files.json"));
    }

    [Fact]
    public async Task IncompleteFilesAndCorruptCheckpointNeverMasqueradeAsCompleteCoverage()
    {
        CreateDatabase("board.db", "CREATE TABLE Durable(Value TEXT); INSERT INTO Durable VALUES('saved');");
        files.Add(new(Path.Combine(root, "missing.py"), "automation/missing.py"));
        var service = Service();
        await Drain(service, 4);
        var config = service.GetCoverage().Datasets.Single(d => d.Dataset == "configuration").State;
        Assert.NotNull(config.Receipt); Assert.NotEmpty(config.CoverageIssues); Assert.NotEqual("current", config.Status);
        var checkpoint = Directory.GetFiles(Path.Combine(root, "complete-backups"), "checkpoint.json", SearchOption.AllDirectories)
            .Single(p => Path.GetFileName(Path.GetDirectoryName(p)) == "board");
        await File.WriteAllTextAsync(checkpoint, "broken JSON", Ct);
        Assert.Equal("failed", service.GetCoverage().Datasets.Single(d => d.Dataset == "board").State.Status);
        await Drain(service, 4);
        Assert.NotNull(service.GetCoverage().Datasets.Single(d => d.Dataset == "board").State.Receipt);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(checkpoint)!, "checkpoint.json.corrupt-*"));
    }

    [Fact]
    public async Task SnapshotIncludesCommittedWal_ConcurrentWritersRemainResponsive_AndCancellationWorks()
    {
        var path = Path.Combine(root, "source.db");
        using var source = Open(path);
        Execute(source, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE Payload(Id INTEGER PRIMARY KEY, Value BLOB); INSERT INTO Payload VALUES(1,randomblob(16000000));");
        var snapshotPath = Path.Combine(root, "snapshot.db");
        var task = new SqliteDatabaseSnapshotStore().CreateSnapshotAsync(path, snapshotPath, Ct);
        var writes = 0;
        while (!task.IsCompleted)
        {
            Execute(source, "INSERT INTO Payload(Value) VALUES('concurrent');"); writes++;
            await Task.Delay(2, Ct);
        }
        await task;
        Assert.True(writes > 0);
        using (var snapshot = Open(snapshotPath)) { Assert.Equal("ok", Scalar(snapshot, "PRAGMA integrity_check")); Assert.Equal(16000000L, Scalar(snapshot, "SELECT length(Value) FROM Payload WHERE Id=1")); }
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SqliteDatabaseSnapshotStore().CreateSnapshotAsync(path, Path.Combine(root, "cancelled.db"), cancelled.Token));
    }

    [Fact]
    public async Task RejectedAccountOrMissingServerNeverStagesAnArchive()
    {
        CreateDatabase("board.db", "CREATE TABLE Durable(Value BLOB); INSERT INTO Durable VALUES(randomblob(9000000));");
        cloud.AccountStatus = HttpStatusCode.NotFound;
        var service = Service();
        await service.TickAsync(Ct);

        var state = State(service, "board");
        Assert.Equal("failed", state.Status);
        Assert.Equal("The server does not support complete backups yet.", state.Error);
        Assert.Null(state.PendingVersion);
        // Nothing was snapshotted or compressed for a server that cannot accept it.
        Assert.Empty(Directory.GetDirectories(DatasetPath("board")));
        cloud.AccountStatus = null;
        await Drain(service, 4);
        Assert.NotNull(State(service, "board").Receipt);
    }

    [Fact]
    public async Task CaptureFailuresBackOffInsteadOfEscapingAndStarvingOtherDatasets()
    {
        CreateDatabase("board.db", "CREATE TABLE Durable(Value TEXT); INSERT INTO Durable VALUES('saved');");
        // What IEnvironmentStore/IJobStore throw while DataRetentionJob holds state.db.
        var walks = 0;
        enumerate = _ => { walks++; throw new SqliteException("database is locked", 5); };
        var service = Service();
        await Drain(service, 6);

        var configuration = State(service, "configuration");
        Assert.Equal("failed", configuration.Status);
        Assert.Equal("Backup preparation or delivery failed; it will retry automatically.", configuration.Error);
        Assert.True(configuration.NextAttemptUtc > now);
        Assert.True(walks < 6, $"walked {walks} times in 6 ticks");
        Assert.NotNull(State(service, "board").Receipt);
        Assert.Equal("absent", State(service, "state").Status);
    }

    [Fact]
    public async Task InterruptedPreparationIsForgottenAndItsLeftoversReclaimed()
    {
        CreateDatabase("board.db", "CREATE TABLE Durable(Value TEXT); INSERT INTO Durable VALUES('saved');");
        var version = Guid.NewGuid().ToString("N");
        var leftover = Path.Combine(DatasetPath("board"), version);
        Directory.CreateDirectory(leftover);
        var native = "native-" + Guid.NewGuid().ToString("N") + ".db";
        // A process killed mid-capture: native snapshot sidecars, a large-file copy and a half-written part, no manifest.
        foreach (var name in new[] { "snapshot.db-journal", native, native + "-wal", native + "-shm", "copy-" + Guid.NewGuid().ToString("N") + ".tmp", new string('a', 64) + ".part" })
            await File.WriteAllTextAsync(Path.Combine(leftover, name), "partial", Ct);
        await WriteCheckpoint("board", new BackupCheckpoint { Status = "preparing", PendingVersion = version });

        var service = Service();
        await service.TickAsync(Ct);

        var state = State(service, "board");
        Assert.NotNull(state.Receipt);
        Assert.NotEqual(version, state.Receipt.Version);
        Assert.Equal("current", state.Status);
        Assert.False(Directory.Exists(leftover));
    }

    [Fact]
    public async Task VersionStagedJustBeforeACrashIsDeliveredNotOrphaned()
    {
        CreateDatabase("board.db", "CREATE TABLE Durable(Value TEXT); INSERT INTO Durable VALUES('saved');");
        cloud.DeliveryOffline = true;
        await Service().TickAsync(Ct);
        var staged = Assert.Single(Directory.GetDirectories(DatasetPath("board")));
        var manifest = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(Path.Combine(staged, "manifest.json"), Ct), BackupJson.Default.BackupManifest)!;
        // The checkpoint a crash leaves between writing manifest.json and recording the uploading state.
        await WriteCheckpoint("board", new BackupCheckpoint { Status = "preparing", PendingVersion = manifest.Version });
        cloud.DeliveryOffline = false;

        var service = Service();
        await service.TickAsync(Ct);

        var state = State(service, "board");
        Assert.Equal(manifest.Version, state.Receipt!.Version);
        Assert.Equal(manifest.SourceFingerprint, state.SourceFingerprint);
        Assert.Equal("current", state.Status);
        Assert.Single(cloud.Manifests.Values, m => m.Dataset == "board");
    }

    [Theory]
    [InlineData("snapshot.db", true)]
    [InlineData("snapshot.db-wal", true)]
    [InlineData("snapshot.db-journal", true)]
    [InlineData("native-0123456789abcdef0123456789abcdef.db", true)]
    [InlineData("native-0123456789abcdef0123456789abcdef.db-wal", true)]
    [InlineData("native-0123456789abcdef0123456789abcdef.db-shm", true)]
    [InlineData("native-0123456789abcdef0123456789abcdef.db-journal", true)]
    [InlineData("copy-0123456789abcdef0123456789abcdef.tmp", true)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef.part", true)]
    [InlineData("manifest.json", false)]
    [InlineData("receipt.json", false)]
    [InlineData("native-notes.db", false)]
    [InlineData("copy-notes.tmp", false)]
    [InlineData("snapshot.db.bak", false)]
    [InlineData("notes.part", false)]
    public void OnlyCaptureArtifactsAreReclaimable(string name, bool staging) => Assert.Equal(staging, CompleteBackupService.IsStagingName(name));

    private async Task Drain(CompleteBackupService service, int ticks)
    { for (var i = 0; i < ticks; i++) { now = now.AddMinutes(1); await service.TickAsync(Ct); } }
    private void CreateDatabase(string name, string sql) { using var db = Open(Path.Combine(root, name)); Execute(db, sql); }
    private static SqliteConnection Open(string path) { var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()); db.Open(); return db; }
    private static void Execute(SqliteConnection db, string sql) { using var c = db.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }
    private static object? Scalar(SqliteConnection db, string sql) { using var c = db.CreateCommand(); c.CommandText = sql; return c.ExecuteScalar(); }
    private byte[] Payload(BackupManifest m) => m.Parts.SelectMany(p =>
    {
        var bytes = cloud.Parts[(1, p.Sha256)]; Assert.Equal(p.Bytes, bytes.Length); Assert.Equal(p.Sha256, BackupFormat.Hash(bytes)); return bytes;
    }).ToArray();
    private async Task<string> RestoreDatabase(BackupManifest m)
    {
        var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".db");
        using var input = new BrotliStream(new MemoryStream(Payload(m)), CompressionMode.Decompress);
        await using var output = File.Create(path); await input.CopyToAsync(output, Ct); return path;
    }
    private async Task SaveBundle(BackupManifest m, string directory)
    {
        Directory.CreateDirectory(directory);
        var bytes = cloud.ManifestBytes[m.Version];
        await File.WriteAllTextAsync(Path.Combine(directory, "manifest.sha256"), BackupFormat.Hash(bytes), Ct);
        using var zip = ZipFile.Open(Path.Combine(directory, m.Dataset + ".backup.zip"), ZipArchiveMode.Create);
        await using (var s = zip.CreateEntry("manifest.json").Open()) await s.WriteAsync(bytes, Ct);
        await using (var s = zip.CreateEntry("manifest.sha256").Open()) await s.WriteAsync(Encoding.ASCII.GetBytes(BackupFormat.Hash(bytes)), Ct);
        foreach (var part in m.Parts.DistinctBy(p => p.Sha256))
        { await using var s = zip.CreateEntry(part.Sha256 + ".part", CompressionLevel.NoCompression).Open(); await s.WriteAsync(cloud.Parts[(1, part.Sha256)], Ct); }
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }

    private sealed class Cloud : HttpMessageHandler
    {
        internal readonly Dictionary<(int Account, string Hash), byte[]> Parts = [];
        internal readonly Dictionary<string, BackupManifest> Manifests = [];
        internal readonly Dictionary<string, byte[]> ManifestBytes = [];
        // DeliveryOffline: the account check answers, every part upload and commit fails.
        public bool DeliveryOffline, WrongReceipt, LoseCommitOnce;
        public HttpStatusCode? AccountStatus;
        public int? AccountOverride;
        public int FailPartOnce, PartRequests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // "account-a-..." keys are the same account linked again (VIBE-377).
            var account = AccountOverride ?? (request.Headers.GetValues("X-Api-Key").Single().StartsWith("account-a", StringComparison.Ordinal) ? 1 : 2);
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/account"))
                return AccountStatus is { } status ? new HttpResponseMessage(status) : Json(new BackupAccount(account), BackupJson.Default.BackupAccount);
            if (DeliveryOffline) throw new HttpRequestException("offline");
            var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
            var hash = BackupFormat.Hash(bytes);
            if (request.Method == HttpMethod.Put)
            {
                if (++PartRequests == FailPartOnce) throw new HttpRequestException("interrupted");
                Assert.EndsWith(hash, path); Parts[(account, hash)] = bytes;
                return Json(new BackupPartReceipt(hash, bytes.Length, true), BackupJson.Default.BackupPartReceipt);
            }
            var m = JsonSerializer.Deserialize(bytes, BackupJson.Default.BackupManifest)!;
            Assert.True(BackupFormat.IsValid(m)); Assert.All(m.Parts, p => Assert.True(Parts.ContainsKey((account, p.Sha256))));
            if (ManifestBytes.TryGetValue(m.Version, out var previous)) Assert.Equal(previous, bytes);
            Manifests[m.Version] = m; ManifestBytes[m.Version] = bytes;
            if (LoseCommitOnce) { LoseCommitOnce = false; throw new HttpRequestException("lost reply"); }
            return Json(new BackupReceipt(WrongReceipt ? 999 : account, m.ComputerId, m.Dataset, m.Version, hash,
                m.PayloadBytes, m.SourceStartedUtc, m.SourceCompletedUtc, m.SourceCompletedUtc.AddSeconds(1), true), BackupJson.Default.BackupReceipt);
        }
        private static HttpResponseMessage Json<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value, type), Encoding.UTF8, "application/json") };
    }
}
