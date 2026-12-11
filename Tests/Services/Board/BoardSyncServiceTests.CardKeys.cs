using System.Text.Json;
using VibeRails.Services.Board;
using VibeRails.Services.Board.Sync;
using VibeRails.Services.Diagnostics;
using Xunit;

namespace Tests.Services.Board;

public sealed partial class BoardSyncServiceTests
{
    [Theory]
    [InlineData(5, false)]
    [InlineData(6, false)]
    [InlineData(10, false)]
    [InlineData(10, true)]
    public async Task ExtendedKeysRoundTrip_AndDiagnosticsCannotBlockSync(int length, bool failLog)
    {
        var local = await Card();
        await service.SetPublishedAsync(root, local.BoardId, true, Ct);
        var key = "VB-" + new string('A', length) + "-42";
        var remoteId = "card_000000000099";
        var changes = JsonSerializer.SerializeToElement(new
        {
            title = new { to = "Extended identity" },
            lane = new { to = local.ColumnId }
        });
        client.Entries.Add(new("log_extended", remoteId, key, "created", new("user", "Web", null),
            "Created", changes, DateTime.UtcNow, client.Entries.Count + 1, "web"));
        var log = new KeyCompatibilityLog(failLog);
        var reader = new BoardSyncService(store, client, new BoardSyncLock(Path.Combine(root, "sync.lock")), log, activityCache);
        var status = await reader.SyncNowAsync(root, local.BoardId, Ct);
        Assert.Null(status!.LastError);
        Assert.Equal(0, status.Skipped);
        Assert.Equal(remoteId, (await store.FindCardAsync(root, key, Ct))!.Id);
        Assert.Equal(key, (await store.FindCardAsync(root, remoteId, Ct))!.Key);
        await store.AddCommentAsync(root, remoteId, BoardAuthor.User(), "Round trip", Ct);
        Assert.Null((await reader.SyncNowAsync(root, local.BoardId, Ct))!.LastError);
        Assert.Equal(key, Assert.Single(client.Entries, e => e.Body == "Round trip").CardKey);
        Assert.Equal(length > 5 ? 1 : 0, log.CompatibilityCalls);
        Assert.DoesNotContain(key, string.Join(" ", log.Messages));
        var next = await Card();
        Assert.Equal(10, next.Key.Split('-')[1].Length);
    }

    private sealed class KeyCompatibilityLog(bool fail) : IFeatureLog
    {
        public int CompatibilityCalls;
        public List<string> Messages { get; } = [];
        public void Write(string feature, string eventName, string message, string? operationId = null,
            string? subject = null, string? status = null,
            Microsoft.Extensions.Logging.LogLevel level = Microsoft.Extensions.Logging.LogLevel.Information)
        {
            if (eventName != "key-compatibility") return;
            CompatibilityCalls++;
            Messages.Add(message);
            if (fail) throw new InvalidOperationException("Diagnostic sink unavailable");
        }
    }
}
