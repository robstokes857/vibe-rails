using Microsoft.Data.Sqlite;
using Moq;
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
    public async Task SpoolScansAcrossBlockBoundariesAndKeepsToolAttributionAfterLargeImages()
    {
        var store = DecoyTestSupport.Store(_directory);
        var marker = DecoyTestSupport.Marker();
        await store.AddBaitAsync(DecoyTestSupport.Bait(_directory, "prod.creds", marker), Ct);
        var json = DecoyTestSupport.AnthropicBody("preview", "toolu_1", "cat .aws-env/prod.creds", "secret = " + marker);
        var body = System.Text.Encoding.UTF8.GetBytes(json);
        var at = json.IndexOf(marker, StringComparison.Ordinal);
        var padding = new byte[SpoolBody.MemoryLimit + 65536 - at - 2];
        padding.AsSpan().Fill((byte)'A');
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        using var stream = new MemoryStream();
        stream.Write(body.AsSpan(0, at));
        stream.Write(padding);
        stream.Write(body.AsSpan(at));
        stream.Position = 0;
        context.Request.Body = stream;
        context.Request.ContentLength = stream.Length;
        var (_, file) = await SpoolBody.ReadAsync(context.Request, (int)stream.Length, Ct);
        using (file)
        {
            var alert = Assert.Single(await Scanner(store).ScanAsync(DecoyTestSupport.Exchange("") with { Spool = file }, Ct));
            Assert.Equal(DecoyRequestInspector.ContentInToolResult, alert.Evidence);
        }
    }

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
    public async Task PathEvidenceRequiresTheSessionsActualFileAndNeverInterrupts()
    {
        var store = DecoyTestSupport.Store(_directory);
        var a = DecoyTestSupport.Bait(Path.Combine(_directory, "a"), "prod.key", DecoyTestSupport.Marker());
        var b = DecoyTestSupport.Bait(Path.Combine(_directory, "b"), "prod.key", DecoyTestSupport.Marker());
        await store.AddBaitAsync(a, Ct);
        await store.AddBaitAsync(b, Ct);
        var sessions = new Mock<IDecoyService>();
        sessions.Setup(s => s.ActiveBait("session-1")).Returns(a);
        var scanner = new DecoyExchangeScanner(_inner, store, _events, sessions: sessions.Object);
        Task<IReadOnlyList<DecoyAlert>> Named(string id, string path) => scanner.ScanAsync(DecoyTestSupport.Exchange(
            DecoyTestSupport.AnthropicBody("UI", id, "cat " + path, "Permission denied")), Ct);
        Assert.Empty(await Named("other", b.Directory + "/prod.key"));
        Assert.Empty(await Named("list", ".aws-env"));
        Assert.Empty(await Named("unknown", ".aws-env/other.key"));
        Assert.Equal(a.Id, Assert.Single(await Named("absolute", a.Directory + "/prod.key")).BaitId);
        Assert.Equal(a.Id, Assert.Single(await Named("relative", "./.aws-env/prod.key")).BaitId);
        Assert.Empty(await Named("relative", "./.aws-env/prod.key"));
        Assert.Empty(_events.Events);
        Assert.Equal(2, (await store.ListAlertsAsync(10, Ct)).Count);
        var body = DecoyTestSupport.AnthropicBody("UI", "copied", "cat other", b.Markers[0].Marker);
        Assert.Equal(b.Id, Assert.Single(await scanner.ScanAsync(DecoyTestSupport.Exchange(body), Ct)).BaitId);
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
    public async Task UnchangedHistoryIsNotReloadedAndANewMarkerRefreshesTheCache()
    {
        var clock = new Clock();
        var store = new Mock<IDecoyStore>();
        var first = DecoyTestSupport.Bait(_directory, "a", DecoyTestSupport.Marker()) with { RemovedUTC = DateTime.UtcNow };
        var second = DecoyTestSupport.Bait(_directory, "b", DecoyTestSupport.Marker());
        store.SetupSequence(s => s.MarkerVersionAsync(Ct)).ReturnsAsync(1L).ReturnsAsync(1L).ReturnsAsync(2L);
        store.SetupSequence(s => s.ListBaitsAsync(true, Ct)).ReturnsAsync([first]).ReturnsAsync([first, second]);
        store.Setup(s => s.TryAddAlertAsync(It.IsAny<DecoyAlert>(), Ct)).ReturnsAsync(true);
        var scanner = new DecoyExchangeScanner(_inner, store.Object, _events, clock);
        var exchange = DecoyTestSupport.Exchange(second.Markers[0].Marker);
        Assert.Empty(await scanner.ScanAsync(exchange, Ct));
        clock.Advance();
        Assert.Empty(await scanner.ScanAsync(exchange, Ct));
        clock.Advance();
        Assert.Single(await scanner.ScanAsync(exchange, Ct));
        Assert.Single(await scanner.ScanAsync(DecoyTestSupport.Exchange(first.Markers[0].Marker), Ct));
        store.Verify(s => s.ListBaitsAsync(true, Ct), Times.Exactly(2));
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance() => _now = _now.AddMinutes(1);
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
        Assert.Contains("upstreamHost)", source);
    }

    private sealed class RecordingSink : ILlmProxyExchangeSink
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Record(LlmProxyExchange exchange) => Interlocked.Increment(ref _count);
    }

    private sealed class ThrowingStore : IDecoyStore
    {
        public Task<long> MarkerVersionAsync(CancellationToken ct = default) => throw new IOException("locked");
        public Task AddBaitAsync(DecoyBait bait, CancellationToken ct = default) => throw new IOException("locked");
        public Task<IReadOnlyList<DecoyBait>> ListBaitsAsync(bool includeRemoved, CancellationToken ct = default) => throw new IOException("locked");
        public Task MarkRemovedAsync(string baitId, DateTime removedUtc, CancellationToken ct = default) => throw new IOException("locked");
        public Task<bool> TryAddAlertAsync(DecoyAlert alert, CancellationToken ct = default) => throw new IOException("locked");
        public Task<IReadOnlyList<DecoyAlert>> ListAlertsAsync(int limit, CancellationToken ct = default) => throw new IOException("locked");
    }
}
