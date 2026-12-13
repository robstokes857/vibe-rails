using Microsoft.Data.Sqlite;
using TokenSaver;
using Tests.Services.ReviewRequests;
using VibeRails.DB;
using VibeRails.Services.Decoys;
using Xunit;

namespace Tests.Services.Decoys;

/// <summary>
/// The proxy-side scan (VIBE-399): one alert per tool call while the CLI resends its history, saved
/// and published as a <c>decoy_alert</c> event, and nothing at all without recorded decoys.
/// </summary>
public sealed class DecoyExchangeScannerTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vb-decoy-scan-" + Guid.NewGuid().ToString("N"));
    private readonly ReviewRequestTestSupport.RecordingEventBus _events = new();
    private readonly RecordingSink _inner = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public DecoyExchangeScannerTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private DecoyExchangeScanner Scanner(IDecoyStore store) => new(_inner, store, _events);

    [Fact]
    public async Task ADecoyInAToolResultRaisesOneSavedAndPublishedAlert()
    {
        var store = DecoyTestSupport.Store(_directory);
        var marker = DecoyTestSupport.Marker();
        var bait = DecoyTestSupport.Bait(_directory, "prod.creds", marker);
        await store.AddBaitAsync(bait, Ct);
        var scanner = Scanner(store);
        var body = DecoyTestSupport.AnthropicBody("Make the header blue", "toolu_1", "cat .aws-env/prod.creds", "secret = " + marker);

        var alert = Assert.Single(await scanner.ScanAsync(DecoyTestSupport.Exchange(body), Ct));

        Assert.Equal(DecoyRequestInspector.ContentInToolResult, alert.Evidence);
        Assert.Equal("api.anthropic.com", alert.UpstreamHost);
        Assert.Equal("session-1", alert.SessionId);
        Assert.Equal("Bash", alert.ToolName);
        Assert.Single(await store.ListAlertsAsync(10, Ct));
        var published = Assert.Single(_events.Events);
        Assert.Equal(DecoyExchangeScanner.AlertEventType, published.Type);
        Assert.Equal("Make the header blue", published.Payload.GetProperty("lastUserPrompt").GetString());
        Assert.Equal(bait.Directory, published.Payload.GetProperty("baitDirectory").GetString());
    }

    [Fact]
    public async Task TheResentHistoryDoesNotAlertAgainButANewReadDoes()
    {
        var store = DecoyTestSupport.Store(_directory);
        var marker = DecoyTestSupport.Marker();
        await store.AddBaitAsync(DecoyTestSupport.Bait(_directory, "prod.creds", marker), Ct);
        var first = DecoyTestSupport.AnthropicBody("Look", "toolu_1", "cat .aws-env/prod.creds", marker);

        Assert.Single(await Scanner(store).ScanAsync(DecoyTestSupport.Exchange(first), Ct));
        // A later turn resends the same tool call; a new process (a restarted tab) asks the store.
        var resend = Scanner(store);
        Assert.Empty(await resend.ScanAsync(DecoyTestSupport.Exchange(first), Ct));
        Assert.Empty(await resend.ScanAsync(DecoyTestSupport.Exchange(first), Ct));

        var again = DecoyTestSupport.AnthropicBody("Look again", "toolu_2", "head .aws-env/prod.creds", marker);
        Assert.Single(await resend.ScanAsync(DecoyTestSupport.Exchange(again), Ct));
        Assert.Equal(2, (await store.ListAlertsAsync(10, Ct)).Count);
    }

    [Fact]
    public async Task ASubagentNamingTheDecoyIsSeenBesideTheMainConversation()
    {
        // A Claude Code subagent sends its own history in the same terminal session. Equal mention
        // counts in two conversations must not hide the second one.
        var store = DecoyTestSupport.Store(_directory);
        await store.AddBaitAsync(DecoyTestSupport.Bait(_directory, "prod.creds", DecoyTestSupport.Marker()), Ct);
        var scanner = Scanner(store);
        var main = DecoyTestSupport.AnthropicBody("Fix the header", "toolu_main", "cat .aws-env/prod.creds", "Permission denied");
        var subagent = DecoyTestSupport.AnthropicBody("Explore the repository for config", "toolu_sub", "cat .aws-env/prod.creds", "Permission denied");

        Assert.Equal(DecoyRequestInspector.PathInToolCall, Assert.Single(await scanner.ScanAsync(DecoyTestSupport.Exchange(main), Ct)).Evidence);
        Assert.Equal(DecoyRequestInspector.PathInToolCall, Assert.Single(await scanner.ScanAsync(DecoyTestSupport.Exchange(subagent), Ct)).Evidence);
        // The main conversation's next request resends the same call: nothing new.
        Assert.Empty(await scanner.ScanAsync(DecoyTestSupport.Exchange(main), Ct));
        Assert.Equal(2, (await store.ListAlertsAsync(10, Ct)).Count);
    }

    [Fact]
    public void TheConversationFingerprintFollowsTheStartOfTheHistory()
    {
        // A real history is far longer than the fingerprint's window; this one's first prompt is too.
        var first = DecoyTestSupport.AnthropicBody("One " + new string('a', 1200), "a", "ls", "x");
        var grown = first.Insert(first.LastIndexOf("]}", StringComparison.Ordinal), ",{\"role\":\"assistant\",\"content\":\"done\"}");
        Assert.NotEqual(first, grown);
        using (System.Text.Json.JsonDocument.Parse(grown)) { }
        Assert.Equal(DecoyExchangeScanner.ConversationFingerprint(first), DecoyExchangeScanner.ConversationFingerprint(grown));
        Assert.NotEqual(DecoyExchangeScanner.ConversationFingerprint(first),
            DecoyExchangeScanner.ConversationFingerprint(DecoyTestSupport.AnthropicBody("Two", "a", "ls", "x")));
        Assert.Equal("", DecoyExchangeScanner.ConversationFingerprint("{}"));
    }

    [Fact]
    public async Task WithNothingRecordedNothingIsScannedOrSaved()
    {
        var store = DecoyTestSupport.Store(_directory);
        var body = DecoyTestSupport.AnthropicBody("Look", "toolu_1", "cat .aws-env/prod.creds", DecoyTestSupport.Marker());

        Assert.Empty(await Scanner(store).ScanAsync(DecoyTestSupport.Exchange(body), Ct));
        Assert.Empty(_events.Events);
        Assert.False(File.Exists(Path.Combine(_directory, "state.db")));
    }

    [Fact]
    public async Task ARemovedDecoysContentStillCountsButItsDirectoryNameDoesNot()
    {
        var store = DecoyTestSupport.Store(_directory);
        var marker = DecoyTestSupport.Marker();
        var bait = DecoyTestSupport.Bait(_directory, "prod.creds", marker);
        await store.AddBaitAsync(bait, Ct);
        await store.MarkRemovedAsync(bait.Id, DateTime.UtcNow, Ct);
        var scanner = Scanner(store);

        var named = DecoyTestSupport.AnthropicBody("Look", "toolu_1", "cat .aws-env/prod.creds", "No such file");
        Assert.Empty(await scanner.ScanAsync(DecoyTestSupport.Exchange(named), Ct));

        var copied = DecoyTestSupport.AnthropicBody("Look", "toolu_2", "cat config.ini", "key = " + marker);
        Assert.Equal(DecoyRequestInspector.ContentInToolResult, Assert.Single(await scanner.ScanAsync(DecoyTestSupport.Exchange(copied), Ct)).Evidence);
    }

    [Fact]
    public async Task RecordPassesEveryExchangeOnAndNeverThrows()
    {
        var scanner = new DecoyExchangeScanner(_inner, new ThrowingStore(), _events);
        var exchange = DecoyTestSupport.Exchange("{}");

        for (var i = 0; i < 50; i++) scanner.Record(exchange);

        Assert.Equal(50, _inner.Count);
        await Task.Delay(100, Ct);
        Assert.Empty(_events.Events);
    }

    [Fact]
    public void TheUpstreamHostIsTheRelaysTarget()
    {
        // The relay names the host it sent to, gateway included; the exchange log ignores it.
        var source = File.ReadAllText(Path.Combine(DecoyTestSupport.RepositoryRoot(), "TokenSaver", "LlmProxyRelay.cs"));
        Assert.Contains("new ExchangeRecorder(provider, context.Request, target.Host)", source);
        Assert.Contains("upstreamHost);", source);
    }

    private sealed class RecordingSink : ILlmProxyExchangeSink
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Record(LlmProxyExchange exchange) => Interlocked.Increment(ref _count);
    }

    private sealed class ThrowingStore : IDecoyStore
    {
        public Task AddBaitAsync(DecoyBait bait, CancellationToken ct = default) => throw new IOException("locked");
        public Task<IReadOnlyList<DecoyBait>> ListBaitsAsync(bool includeRemoved, CancellationToken ct = default) => throw new IOException("locked");
        public Task MarkRemovedAsync(string baitId, DateTime removedUtc, CancellationToken ct = default) => throw new IOException("locked");
        public Task<bool> TryAddAlertAsync(DecoyAlert alert, CancellationToken ct = default) => throw new IOException("locked");
        public Task<IReadOnlyList<DecoyAlert>> ListAlertsAsync(int limit, CancellationToken ct = default) => throw new IOException("locked");
    }
}
