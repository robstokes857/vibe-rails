using System.Text.Json;
using VibeRails.Services.Board;
using VibeRails.Services.Board.Sync;
using VibeRails.Services.Diagnostics;
using Xunit;

namespace Tests.Services.Board;

/// <summary>
/// VIBE-88: linking, unlinking and linking the account again, many times. Every "Link account" mints
/// a new key and keys expire, so the destination (SHA-256 of endpoint and key) changes while the
/// account does not. These run the real sync service and store against a stand-in for viberails.ai
/// with several accounts, each reachable through any of its keys, and check that nothing is lost,
/// sent twice, published into the wrong account or reset along the way.
/// </summary>
public sealed class BoardAccountRelinkTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "board-relink-" + Guid.NewGuid().ToString("N"));
    private readonly BoardStore store;
    private readonly Accounts host = new();
    private readonly BoardSyncActivityCache cache = new();
    private readonly BoardSyncService sync;
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private const int Rob = 1, Other = 2;

    public BoardAccountRelinkTests()
    {
        Directory.CreateDirectory(root);
        var cs = $"Data Source={Path.Combine(root, "board.db")};Pooling=False";
        store = new(cs, cs);
        sync = new(store, host, new BoardSyncLock(Path.Combine(root, "sync.lock")), NullFeatureLog.Instance, cache);
    }

    private async Task<BoardCardRecord> PublishedCardAsync()
    {
        await store.EnsureDefaultColumnsAsync(root, Ct);
        var card = await store.CreateCardAsync(root, new(null, "Relink", "Local description", null, "medium", null, [], false), Ct);
        host.Key = host.Mint(Rob);
        var status = (await sync.SetPublishedAsync(root, card.BoardId, true, Ct))!;
        Assert.Null(status.LastError);
        return card;
    }

    [Fact]
    public async Task LinkUnlinkAndRelinkTheSameAccountRepeatedly_KeepsOneHostedBoardAndEveryMark()
    {
        var card = await PublishedCardAsync();
        var first = (await sync.GetStatusAsync(root, card.BoardId, Ct))!;
        var hosted = host.Single(Rob);

        for (var cycle = 1; cycle <= 3; cycle++)
        {
            // Unlink: the key is removed. Nothing is asked of the host and nothing local is dropped.
            host.Key = null;
            await store.UpdateCardAsync(root, card.Id, new(Title: $"Offline edit {cycle}"), Ct);
            await store.AddCommentAsync(root, card.Id, BoardAuthor.User(), $"Offline note {cycle}", Ct);
            var calls = host.Calls;
            await sync.SyncDueAsync(Ct);
            Assert.Equal(calls, host.Calls);
            var signedOut = (await sync.GetStatusAsync(root, card.BoardId, Ct))!;
            Assert.False(signedOut.Configured);
            Assert.Equal(first.RemoteBoardId, signedOut.RemoteBoardId);
            Assert.True(signedOut.Unsent >= 2);

            // The website changes another field meanwhile.
            host.Web(hosted, card, "change", DescriptionChange($"Web edit {cycle}"));

            // Link the same account again: a brand-new key.
            var cursorBefore = (await store.GetSyncLinkAsync(root, card.BoardId, Ct))!.Cursor;
            host.Key = host.Mint(Rob);
            await sync.SyncDueAsync(Ct);

            var relinked = (await sync.GetStatusAsync(root, card.BoardId, Ct))!;
            Assert.Null(relinked.LastError);
            Assert.True(relinked.Configured);
            Assert.Equal(first.RemoteBoardId, relinked.RemoteBoardId);
            Assert.Equal(0, relinked.Unsent);
            Assert.True(relinked.Cursor > cursorBefore);
            Assert.Equal(host.DestinationKey, (await store.GetSyncLinkAsync(root, card.BoardId, Ct))!.DestinationKey);
            var local = (await store.FindCardAsync(root, card.Id, Ct))!;
            Assert.Equal($"Offline edit {cycle}", local.Title);
            Assert.Equal($"Web edit {cycle}", local.Description);
        }

        // One hosted board for the account, and no entry was ever sent twice: the sent marks survived
        // every relink (nothing was reset), so only new entries crossed after each one.
        Assert.Single(host.Boards);
        Assert.Equal(0, host.Resent);
        Assert.Equal(hosted.Entries.Count, hosted.Entries.Select(e => e.Id).Distinct().Count());
        Assert.Contains(hosted.Entries, e => e.Kind == "comment" && e.Body == "Offline note 3");
        Assert.Equal($"Offline edit 3", LastTitle(hosted, card.Id));
    }

    [Fact]
    public async Task SwitchingToAnotherAccountAndBackRepeatedly_LosesNothingAndDuplicatesNothing()
    {
        var card = await PublishedCardAsync();
        var robs = host.Single(Rob);
        var original = robs.Id.ToString("D");

        for (var cycle = 1; cycle <= 2; cycle++)
        {
            // Another account: this board is published as that account's own copy, as any owned board is.
            host.Key = host.Mint(Other);
            await store.UpdateCardAsync(root, card.Id, new(Title: $"Edited under the other account {cycle}"), Ct);
            await sync.SyncDueAsync(Ct);
            var other = host.Single(Other);
            var away = (await sync.GetStatusAsync(root, card.BoardId, Ct))!;
            Assert.Null(away.LastError);
            Assert.Equal(other.Id.ToString("D"), away.RemoteBoardId);
            Assert.Equal(0, away.Unsent);
            Assert.Equal(2, host.Boards.Count);

            // The first account's website keeps going while this desktop is elsewhere.
            host.Web(robs, card, "change", DescriptionChange($"Rob's web edit {cycle}"));

            // Back to the first account, with yet another new key.
            host.Key = host.Mint(Rob);
            await sync.SyncDueAsync(Ct);
            var back = (await sync.GetStatusAsync(root, card.BoardId, Ct))!;
            Assert.Null(back.LastError);
            Assert.Equal(original, back.RemoteBoardId);
            Assert.Equal(0, back.Unsent);
            Assert.Equal(2, host.Boards.Count);

            // The first account's copy holds every local entry exactly once, including the edit made
            // while the other account was linked, and its own web edit reached this desktop.
            Assert.Equal(robs.Entries.Count, robs.Entries.Select(e => e.Id).Distinct().Count());
            Assert.Equal($"Edited under the other account {cycle}", LastTitle(robs, card.Id));
            Assert.Equal($"Rob's web edit {cycle}", (await store.FindCardAsync(root, card.Id, Ct))!.Description);
        }
        Assert.Equal(2, host.Boards.Count);
        Assert.Equal(2, host.Boards.Select(b => b.Owner).Distinct().Count());
        // Returning to an account its copy already knows: what that copy stores is recorded as sent
        // first, so nothing crosses twice and no acknowledgement arrives out of local order.
        Assert.Equal(0, host.Resent);
    }

    [Fact]
    public async Task AnExpiredOrRevokedKeyStopsAskingUntilTheAccountIsLinkedAgain()
    {
        var card = await PublishedCardAsync();
        var remote = host.Single(Rob).Id.ToString("D");
        await store.UpdateCardAsync(root, card.Id, new(Title: "Waiting for a key"), Ct);
        host.Expire(host.Key!);

        await sync.SyncDueAsync(Ct);
        var expired = (await sync.GetStatusAsync(root, card.BoardId, Ct))!;
        Assert.Equal(BoardSyncCredentials.ExpiredMessage, expired.LastError);
        Assert.Equal(1, expired.Unsent);

        // The host said that key is finished: the next ticks ask nothing of it.
        var calls = host.Calls;
        await sync.SyncDueAsync(Ct);
        await sync.SyncDueAsync(Ct);
        Assert.Equal(calls, host.Calls);
        // An explicit Sync now still tries (and says the same thing).
        await sync.SyncNowAsync(root, card.BoardId, Ct);
        Assert.True(host.Calls > calls);
        Assert.Equal(BoardSyncCredentials.ExpiredMessage, (await sync.GetStatusAsync(root, card.BoardId, Ct))!.LastError);

        host.Key = host.Mint(Rob);
        await sync.SyncDueAsync(Ct);
        var resumed = (await sync.GetStatusAsync(root, card.BoardId, Ct))!;
        Assert.Null(resumed.LastError);
        Assert.Equal(remote, resumed.RemoteBoardId);
        Assert.Equal(0, resumed.Unsent);
        Assert.Equal("Waiting for a key", LastTitle(host.Single(Rob), card.Id));
        Assert.Equal(0, host.Resent);
    }

    [Fact]
    public async Task ARetainedImportedCopyIsUntouchedByEveryLinkChange()
    {
        await store.EnsureDefaultColumnsAsync(root, Ct);
        host.Key = host.Mint(Rob);
        var shared = new BoardRemoteDescriptor(Guid.NewGuid().ToString("D"), "Shared with me", "VB", "VB",
            [new("col_shared_relink", "Todo", null, 0)], false, 0);
        var copy = await store.ImportSharedBoardAsync(root, shared, host.DestinationKey!, Ct);
        await store.CreateSyncedCardAsync(root, "card_0000000000a1", "VB-RLINK-1",
            new("col_shared_relink", "Owner card", "Shared", null, "medium", null, [], false, BoardId: copy.Id),
            BoardAuthor.User(), new("log_shared_relink", 1, DateTime.UtcNow, BoardId: copy.Id), Ct);
        await sync.SyncDueAsync(Ct);
        var before = (await store.GetSyncLinkAsync(root, copy.Id, Ct))!;
        var unsent = await store.CountUnsentLogEntriesAsync(copy.Id, Ct);

        string?[] keys = [null, host.Mint(Rob), host.Mint(Other), null, host.Mint(Rob)];
        foreach (var key in keys)
        {
            host.Key = key;
            await sync.SyncDueAsync(Ct);
            Assert.DoesNotContain(host.Requests, r => r.Board == shared.RemoteBoardId);
            Assert.DoesNotContain(host.Boards, b => b.LocalBoardId == copy.Id);
            var link = (await store.GetSyncLinkAsync(root, copy.Id, Ct))!;
            Assert.Equal((before.RemoteBoardId, before.DestinationKey, before.Cursor, BoardStore.ImportedLinkActivitySchema),
                (link.RemoteBoardId, link.DestinationKey, link.Cursor, link.ActivitySchema));
            Assert.Equal(unsent, await store.CountUnsentLogEntriesAsync(copy.Id, Ct));
            Assert.Equal("Owner card", (await store.FindCardAsync(root, "card_0000000000a1", Ct))!.Title);
        }
    }

    private static string DescriptionChange(string to) =>
        new System.Text.Json.Nodes.JsonObject { ["description"] = new System.Text.Json.Nodes.JsonObject { ["to"] = to } }.ToJsonString();

    private static string? LastTitle(Accounts.Hosted board, string cardId) => board.Entries
        .Where(e => e.CardId == cardId && e.Changes is { } c && c.TryGetProperty("title", out _))
        .Select(e => e.Changes!.Value.GetProperty("title").GetProperty("to").GetString()).LastOrDefault();

    public void Dispose() { cache.Dispose(); try { Directory.Delete(root, true); } catch (IOException) { } }

    /// <summary>
    /// viberails.ai for this purpose: accounts own boards; any active key of an account reaches them;
    /// publish is idempotent per (account, local board); pushes dedupe by entry id; another account's
    /// board is a 404; an expired key is refused with <c>api_key_expired</c>.
    /// </summary>
    private sealed class Accounts : IBoardSyncClient
    {
        public sealed class Hosted(Guid id, int owner, string localBoardId)
        {
            public Guid Id { get; } = id;
            public int Owner { get; } = owner;
            public string LocalBoardId { get; } = localBoardId;
            public List<BoardSyncPulledEntryWire> Entries { get; } = [];
        }

        private readonly Dictionary<string, int> _keys = new(StringComparer.Ordinal);
        private readonly HashSet<string> _expired = new(StringComparer.Ordinal);
        public List<Hosted> Boards { get; } = [];
        public List<(string Method, string? Board)> Requests { get; } = [];
        public int Calls => Requests.Count;
        /// <summary>Entries pushed that the board already held: a reset of sent marks shows up here.</summary>
        public int Resent;
        public string? Key { get; set; }

        public bool IsConfigured => Key is not null;
        // The production fingerprint covers endpoint and key; any value unique per key will do here.
        public string? DestinationKey => Key is null ? null : "https://viberails.test\n" + Key;

        public string Mint(int account)
        {
            var key = $"vr_{account}_{Guid.NewGuid():N}";
            _keys[key] = account;
            return key;
        }

        public void Expire(string key) => _expired.Add(key);
        public Hosted Single(int account) => Assert.Single(Boards, b => b.Owner == account);

        public void Web(Hosted board, BoardCardRecord card, string kind, string changes) => board.Entries.Add(new(
            "log_" + Guid.NewGuid().ToString("N"), card.Id, card.Key, kind, new("user", "Web", null), "Web edit",
            JsonDocument.Parse(changes).RootElement.Clone(), DateTime.UtcNow, board.Entries.Count + 1, "web"));

        private int Account(string method, string? board, string? expected)
        {
            Requests.Add((method, board));
            if (Key is null) throw new BoardSyncClientException("No key", "no_api_key");
            if (expected is not null && expected != DestinationKey)
                throw new BoardSyncClientException("The destination changed", "destination_changed");
            if (_expired.Contains(Key)) throw BoardSyncCredentials.Failure(401, BoardSyncCredentials.CodeKeyExpired)!;
            return _keys[Key];
        }

        private Hosted Visible(string id, int account) =>
            Boards.FirstOrDefault(b => b.Owner == account && string.Equals(b.Id.ToString("D"), id, StringComparison.OrdinalIgnoreCase))
            ?? throw new BoardSyncClientException("Missing", BoardSyncWire.CodeBoardNotFound, 404);

        public Task<BoardSyncPublishResponse> PublishAsync(BoardSyncPublishRequest request, CancellationToken ct, string? expectedDestination = null)
        {
            var account = Account("publish", null, expectedDestination);
            var board = Boards.FirstOrDefault(b => b.Owner == account && b.LocalBoardId == request.LocalBoardId);
            if (board is null) Boards.Add(board = new(Guid.NewGuid(), account, request.LocalBoardId));
            return Task.FromResult(new BoardSyncPublishResponse(board.Id, request.Name, board.Entries.Count));
        }

        public Task<BoardSyncPushResponse> PushAsync(string remoteBoardId, BoardSyncPushRequest request, CancellationToken ct, string? expectedDestination = null)
        {
            var board = Visible(remoteBoardId, Account("push", remoteBoardId, expectedDestination));
            var accepted = new List<BoardSyncAcceptedWire>();
            foreach (var entry in request.Entries)
            {
                var stored = board.Entries.FirstOrDefault(e => e.Id == entry.Id);
                if (stored is null)
                    board.Entries.Add(stored = new(entry.Id, entry.CardId, entry.CardKey, entry.Kind, entry.Author, entry.Body,
                        entry.Changes, entry.CreatedUtc, board.Entries.Count + 1, "desktop"));
                else Resent++;
                accepted.Add(new(entry.Id, stored.Seq));
            }
            return Task.FromResult(new BoardSyncPushResponse(accepted, board.Entries.Count));
        }

        public Task<BoardSyncPullResponse> PullAsync(string remoteBoardId, long after, int limit, CancellationToken ct, string? expectedDestination = null)
        {
            var board = Visible(remoteBoardId, Account("pull", remoteBoardId, expectedDestination));
            var page = board.Entries.Where(e => e.Seq > after).Take(limit).ToList();
            return Task.FromResult(new BoardSyncPullResponse(page, board.Entries.Count, board.Entries.Count(e => e.Seq > after) > limit));
        }

        public Task<BoardSyncActivityAck> PutActivityAsync(string remoteBoardId, string cardId, BoardSyncActivityWire activity,
            CancellationToken ct, string? expectedDestination = null)
        {
            Visible(remoteBoardId, Account("activity", remoteBoardId, expectedDestination));
            return Task.FromResult(new BoardSyncActivityAck(activity.Schema, cardId));
        }

        public Task PutContentPartAsync(BoardSyncContentPartWire part, ReadOnlyMemory<byte> bytes, CancellationToken ct, string? destination = null)
        {
            Account("content", null, destination);
            return Task.CompletedTask;
        }
    }
}
