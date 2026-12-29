using System.Net;
using System.Net.Http.Json;
using VibeRails.Services.Board.Research;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Utils;
using Xunit;
using TimerClock = Tests.Services.Terminal.AgentSessionEndSchedulerTests.TimerClock;

namespace Tests.Services.Board;

public sealed partial class BoardResearchClientTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "board-research-client-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static ResearchRequest Request => new(new("VB-ABCDE-1", "Task", "Details", "task"), []);

    [Theory]
    [InlineData(119, false)]
    [InlineData(120, false)]
    [InlineData(1, true)]
    public async Task StepAllowsTwoMinutesUnlessTheCallerCancelsFirst(int seconds, bool cancel)
    {
        var clock = new TimerClock();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var handler = new StepHandler(() =>
        {
            clock.Advance(seconds);
            if (cancel) caller.Cancel();
        });
        using var http = new HttpClient(handler) { Timeout = BoardResearchClient.StepTimeout };
        var client = new BoardResearchClient(http, () => new Settings { RemoteAccess = true, ApiKey = "test-only-key" }, new(directory), clock);

        var step = client.StepAsync(client.AccountFingerprint()!, Request, caller.Token);
        if (cancel || seconds >= 120)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => step);
        else
            Assert.Equal("Result", (await step).Brief);
    }

    private sealed class StepHandler(Action beforeReply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            beforeReply();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = JsonContent.Create(new ResearchResponse([], "Result", 10, 2)) });
        }
    }

    [Fact]
    public async Task SendsOnlyToFixedOriginWithHeaderKeyAndRejectsAccountChange()
    {
        var current = new Settings { RemoteAccess = true, ApiKey = "test-only-first-key" };
        using var handler = new Handler(request =>
        {
            Assert.Equal("https://viberails.ai/api/v1/board-research/step", request.RequestUri!.AbsoluteUri);
            Assert.Equal("test-only-first-key", Assert.Single(request.Headers.GetValues("X-Api-Key")));
            current = new Settings { RemoteAccess = true, ApiKey = "test-only-other-key" };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ResearchResponse([], "Result", 10, 2)) };
        });
        using var http = new HttpClient(handler);
        var accounts = new HostedAccountKeys(directory);
        var client = new BoardResearchClient(http, () => current, accounts);
        var fingerprint = client.AccountFingerprint()!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StepAsync(fingerprint, Request, Ct));
        Assert.False(client.CanContinue(fingerprint));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task RelinkingSameAccountKeepsResearchAndUsesCurrentKey()
    {
        var current = new Settings { RemoteAccess = true, ApiKey = "test-only-first-key" };
        var accounts = new HostedAccountKeys(directory);
        accounts.RecordKey(current.ApiKey, new HostedAccount("https://viberails.ai", 7));
        accounts.RecordKey("test-only-relinked-key", new HostedAccount("https://viberails.ai", 7));
        using var handler = new Handler(request =>
        {
            Assert.Equal("test-only-relinked-key", Assert.Single(request.Headers.GetValues("X-Api-Key")));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ResearchResponse([], "Result", 10, 2)) };
        });
        using var http = new HttpClient(handler);
        var client = new BoardResearchClient(http, () => current, accounts);
        var fingerprint = client.AccountFingerprint()!;
        current = new Settings { RemoteAccess = true, ApiKey = "test-only-relinked-key" };

        Assert.True(client.CanContinue(fingerprint));
        var response = await client.StepAsync(fingerprint, Request, Ct);

        Assert.Equal("Result", response.Brief);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task RefusalsAreNotRetriedAndNeverReflectProviderBodies(HttpStatusCode status)
    {
        using var handler = new Handler(_ => new(status) { Content = new StringContent("PRIVATE PROVIDER DETAIL") });
        using var http = new HttpClient(handler);
        var client = new BoardResearchClient(http, () => new Settings { RemoteAccess = true, ApiKey = "test-only-key" }, new HostedAccountKeys(directory));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.StepAsync(client.AccountFingerprint()!, Request, Ct));
        Assert.DoesNotContain("PRIVATE", error.ToString());
        Assert.Equal(1, handler.Calls);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Calls++; return Task.FromResult(reply(request)); }
    }
}
