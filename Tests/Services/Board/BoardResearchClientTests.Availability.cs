using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VibeRails.Services.Board.Research;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services.Board;

public sealed partial class BoardResearchClientTests
{
    [Fact]
    public async Task BudgetIsNegotiatedPerAccountAndMissingLimitsKeepLegacyRequestsUnchanged()
    {
        var clock = new Clock();
        var settings = new Settings { RemoteAccess = true, ApiKey = "test-only-key" };
        var budget = new ResearchBudget(12, 32, 180_000);
        var legacy = false;
        using var handler = new Handler(request =>
        {
            Assert.Equal("1", Assert.Single(request.Headers.GetValues("X-Board-Research-Budget")));
            return new(HttpStatusCode.OK)
            {
                Content = legacy ? JsonContent.Create(new { enabled = true }) :
                    JsonContent.Create(new { enabled = true, sources = true, budget })
            };
        });
        using var http = new HttpClient(handler);
        var client = new BoardResearchClient(http, () => settings, new(directory), clock);
        var account = client.AccountFingerprint()!;
        Assert.Null(client.GetBudget(account));
        Assert.True(await client.IsEnabledAsync(account, Ct));
        Assert.Equal(budget, client.GetBudget(account));
        Assert.Null(client.GetBudget("not-the-same-account"));
        Assert.True(client.SupportsSources(account));
        var request = Request with { Budget = client.GetBudget(account) };
        var limits = JsonSerializer.SerializeToElement(request, ResearchJson.Default.ResearchRequest).GetProperty("budget");
        Assert.Equal("""{"maxTurns":12,"maxCalls":32,"maxTranscriptChars":180000}""", limits.GetRawText());
        legacy = true;
        Assert.True(await client.IsEnabledAsync(account, Ct));
        Assert.Equal(budget, client.GetBudget(account));
        Assert.Equal(1, handler.Calls);
        clock.Now += TimeSpan.FromMinutes(15);
        Assert.Null(client.GetBudget(account));
        Assert.True(await client.IsEnabledAsync(account, Ct));
        Assert.Null(client.GetBudget(account));
        Assert.False(JsonSerializer.SerializeToElement(Request, ResearchJson.Default.ResearchRequest).TryGetProperty("budget", out _));
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"maxTurns":0,"maxCalls":32,"maxTranscriptChars":180000}""")]
    [InlineData("""{"maxTurns":17,"maxCalls":32,"maxTranscriptChars":180000}""")]
    [InlineData("""{"maxTurns":12,"maxCalls":45,"maxTranscriptChars":180000}""")]
    [InlineData("""{"maxTurns":12,"maxCalls":32,"maxTranscriptChars":240001}""")]
    [InlineData("""{"maxTurns":"12","maxCalls":32,"maxTranscriptChars":180000}""")]
    [InlineData("""{"maxTurns":12,"maxTurns":1,"maxCalls":32,"maxTranscriptChars":180000}""")]
    [InlineData("""{"maxTurns":12,"maxCalls":32}""")]
    [InlineData("""{"maxTurns":12,"maxCalls":32,"maxTranscriptChars":180000,"other":1}""")]
    public async Task InvalidNegotiatedBudgetFailsClosedAndCachesTheDenial(string budget)
    {
        using var handler = new Handler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"enabled\":true,\"sources\":true,\"budget\":" + budget + "}")
        });
        using var http = new HttpClient(handler);
        var client = new BoardResearchClient(http, () => new Settings { RemoteAccess = true, ApiKey = "test-only-key" }, new(directory));
        var account = client.AccountFingerprint()!;
        Assert.False(await client.IsEnabledAsync(account, Ct));
        Assert.False(await client.IsEnabledAsync(account, Ct));
        Assert.False(client.SupportsSources(account));
        Assert.Null(client.GetBudget(account));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task NewSourcesIncludeLocalFilesWithNegotiationAndLiveAccountAccess()
    {
        var settings = new Settings { RemoteAccess = true, ApiKey = "test-only-key" };
        var lines = new List<string>();
        using var handler = new Handler(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("1", Assert.Single(request.Headers.GetValues("X-Board-Research-Sources")));
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { enabled = true, sources = true }) };
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ResearchResponse([], "Echoed private-context", 1, 2)) };
        });
        using var http = new HttpClient(handler);
        var client = new BoardResearchClient(http, () => settings, new(directory), log: (_, line) => lines.Add(line));
        var account = client.AccountFingerprint()!;
        Assert.False(client.SupportsSources(account));
        Assert.True(await client.IsEnabledAsync(account, Ct));
        Assert.True(client.SupportsSources(account));
        var request = Request with { Sources = new("project", "board", "private-context",
            [new("a", "file.png", 4, null, null, "data:image/png;base64,AAAA", "included image")], true) };
        Assert.Equal("Echoed private-context", (await client.StepAsync(account, request, Ct)).Brief);
        Assert.DoesNotContain(lines, line => line.Contains("base64") || line.Contains("private-context"));
        settings.RemoteAccess = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StepAsync(account, request, Ct));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task AvailabilityUsesBodylessHeaderAuthenticatedCheckAndCachesForFifteenMinutes()
    {
        var clock = new Clock();
        var enabled = true;
        using var handler = new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://viberails.ai/private/api/v1/board-research/check", request.RequestUri!.AbsoluteUri);
            Assert.Equal("test-only-key", Assert.Single(request.Headers.GetValues("X-Api-Key")));
            Assert.Null(request.Content);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { enabled }) };
        });
        using var http = new HttpClient(handler);
        var client = new BoardResearchClient(http, () => new Settings { RemoteAccess = true, ApiKey = "test-only-key" }, new(directory), clock);
        var account = client.AccountFingerprint()!;
        Assert.Equal(0, handler.Calls);
        Assert.True(await client.IsEnabledAsync(account, Ct));
        Assert.False(client.SupportsSources(account));
        enabled = false;
        clock.Now += TimeSpan.FromMinutes(14);
        for (var i = 0; i < 100; i++) Assert.True(await client.IsEnabledAsync(account, Ct));
        Assert.Equal(1, handler.Calls);
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.False(await client.IsEnabledAsync(account, Ct));
        enabled = true;
        for (var i = 0; i < 100; i++) Assert.False(await client.IsEnabledAsync(account, Ct));
        Assert.Equal(2, handler.Calls);
        clock.Now += TimeSpan.FromMinutes(15);
        Assert.True(await client.IsEnabledAsync(account, Ct));
        Assert.Equal(3, handler.Calls);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("string")]
    [InlineData("duplicate")]
    [InlineData("oversized")]
    [InlineData("redirect")]
    [InlineData("unauthorized")]
    [InlineData("unavailable")]
    [InlineData("network")]
    [InlineData("timeout")]
    public async Task CheckFailuresStopResearchAndAreCachedIncludingAfterAnEarlierSuccess(string failure)
    {
        var clock = new Clock();
        var fail = false;
        using var handler = new Handler(_ =>
        {
            if (!fail) return new(HttpStatusCode.OK) { Content = new StringContent("{\"enabled\":true}") };
            if (failure == "network") throw new HttpRequestException("private diagnostic");
            if (failure == "timeout") throw new TaskCanceledException("timeout");
            var status = failure switch { "redirect" => HttpStatusCode.Redirect, "unauthorized" => HttpStatusCode.Unauthorized,
                "unavailable" => HttpStatusCode.ServiceUnavailable, _ => HttpStatusCode.OK };
            var body = failure switch { "disabled" => "{\"enabled\":false}", "missing" => "{}", "malformed" => "{",
                "string" => "{\"enabled\":\"true\"}", "duplicate" => "{\"enabled\":true,\"enabled\":true}",
                "oversized" => new string(' ', 4097) + "{\"enabled\":true}", _ => "{\"enabled\":true}" };
            return new(status) { Content = new StringContent(body) };
        });
        using var http = new HttpClient(handler);
        var client = new BoardResearchClient(http, () => new Settings { RemoteAccess = true, ApiKey = "test-only-key" }, new(directory), clock);
        var account = client.AccountFingerprint()!;
        Assert.True(await client.IsEnabledAsync(account, Ct));
        fail = true;
        clock.Now += TimeSpan.FromMinutes(15);
        Assert.False(await client.IsEnabledAsync(account, Ct));
        fail = false;
        for (var i = 0; i < 100; i++) Assert.False(await client.IsEnabledAsync(account, Ct));
        Assert.Equal(2, handler.Calls);
        clock.Now += TimeSpan.FromMinutes(15);
        Assert.True(await client.IsEnabledAsync(account, Ct));
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task CacheRespectsConsentAndAccountChangesButSurvivesSameAccountKeyRotation()
    {
        var current = new Settings { RemoteAccess = true, ApiKey = "first-test-key" };
        var accounts = new HostedAccountKeys(directory);
        accounts.RecordKey(current.ApiKey, new("https://viberails.ai", 7));
        accounts.RecordKey("rotated-test-key", new("https://viberails.ai", 7));
        accounts.RecordKey("other-test-key", new("https://viberails.ai", 8));
        using var handler = new Handler(_ => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { enabled = true }) });
        using var http = new HttpClient(handler);
        var client = new BoardResearchClient(http, () => current, accounts);
        var first = client.AccountFingerprint()!;
        Assert.True(await client.IsEnabledAsync(first, Ct));
        current.ApiKey = "rotated-test-key";
        Assert.True(await client.IsEnabledAsync(client.AccountFingerprint()!, Ct));
        Assert.Equal(1, handler.Calls);
        current.RemoteAccess = false;
        Assert.False(await client.IsEnabledAsync(first, Ct));
        current = new Settings { RemoteAccess = true, ApiKey = "other-test-key" };
        Assert.False(await client.IsEnabledAsync(first, Ct));
        Assert.True(await client.IsEnabledAsync(client.AccountFingerprint()!, Ct));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task ConcurrentChecksCoalesceAndCancelledWaiterDoesNotCancelTheSharedRequest()
    {
        using var handler = new DelayedCheck();
        using var http = new HttpClient(handler);
        var client = new BoardResearchClient(http, () => new Settings { RemoteAccess = true, ApiKey = "test-only-key" }, new(directory));
        var account = client.AccountFingerprint()!;
        using var cancel = new CancellationTokenSource();
        var cancelled = client.IsEnabledAsync(account, cancel.Token);
        var others = Enumerable.Range(0, 50).Select(_ => client.IsEnabledAsync(account, Ct)).ToArray();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(1, handler.Calls);
        Assert.False(handler.RequestToken.IsCancellationRequested);
        handler.Reply.SetResult();
        Assert.All(await Task.WhenAll(others), value => Assert.True(value));
    }

    [Fact]
    public async Task AccountChangeWhileCheckIsInFlightCannotEnableOldAccount()
    {
        using var handler = new DelayedCheck();
        using var http = new HttpClient(handler);
        var current = new Settings { RemoteAccess = true, ApiKey = "test-only-first" };
        var client = new BoardResearchClient(http, () => current, new(directory));
        var check = client.IsEnabledAsync(client.AccountFingerprint()!, Ct);
        current.ApiKey = "test-only-other";
        handler.Reply.SetResult();
        Assert.False(await check);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class DelayedCheck : HttpMessageHandler
    {
        public int Calls;
        public CancellationToken RequestToken;
        public TaskCompletionSource Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            RequestToken = ct;
            await Reply.Task.WaitAsync(ct);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { enabled = true }) };
        }
    }
}
