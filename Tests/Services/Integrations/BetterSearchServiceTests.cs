using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VibeRails.Services.Integrations.VibeCodeRemote;
using Xunit;

namespace Tests.Services.Integrations;

public sealed class BetterSearchServiceTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\r\n")]
    public async Task SearchAsync_RejectsBlankSearchBeforeSending(string? search)
    {
        using var handler = new StubHandler((_, _) =>
            throw new InvalidOperationException("An invalid search must not send a request."));
        using var client = new HttpClient(handler);
        var service = CreateService(client);

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            service.SearchAsync(search!, TestContext.Current.CancellationToken));
        Assert.Equal(0, handler.RequestCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task SearchAsync_DisposesResponsesAndKeepsCallerClientUsable(
        HttpStatusCode statusCode, bool expectedSuccess)
    {
        var contents = new List<TrackingContent>();
        using var handler = new StubHandler((_, _) =>
        {
            var content = new TrackingContent();
            contents.Add(content);
            return Task.FromResult(new HttpResponseMessage(statusCode) { Content = content });
        });
        using var client = new HttpClient(handler);
        var service = CreateService(client);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await service.SearchAsync("example", TestContext.Current.CancellationToken);
            Assert.Equal(expectedSuccess, result.Success);
            Assert.True(contents[attempt].Disposed);
        }

        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task SearchAsync_PropagatesCancellationDuringRequest()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        using var handler = new StubHandler(async (_, token) =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = new HttpClient(handler);
        var service = CreateService(client);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.SearchAsync("example", cancellation.Token));
    }

    [Fact]
    public async Task SearchAsync_PropagatesTransportFailure()
    {
        var failure = new HttpRequestException("Simulated transport failure.");
        using var handler = new StubHandler((_, _) => throw failure);
        using var client = new HttpClient(handler);
        var service = CreateService(client);

        var actual = await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.SearchAsync("example", TestContext.Current.CancellationToken));

        Assert.Same(failure, actual);
    }

    private static BetterSearchService CreateService(HttpClient client) =>
        new(client, Mock.Of<IClientAPIKeyService>(), NullLogger<BetterSearchService>.Instance);

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return send(request, cancellationToken);
        }
    }

    private sealed class TrackingContent() : ByteArrayContent([])
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
