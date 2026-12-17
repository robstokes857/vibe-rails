using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Moq;
using TokenSaver;
using Xunit;

namespace Tests.TokenSaver;

[CollectionDefinition("Spool reservations", DisableParallelization = true)]
public sealed class SpoolReservationsCollection { }

[Collection("Spool reservations")]
public sealed class LlmProxyExchangeCaptureTests
{
    [Fact]
    public async Task ServedModel_IsRecordedAfterRelay_EvenWhenTheResponseExceedsTheCaptureCap()
    {
        const int captureCap = 32 * 1024 * 1024;
        byte[] firstEvent = "event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"model\":\"served-snapshot\"}}\n\n"u8.ToArray();
        using var upstream = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new EventThenPaddingStream(firstEvent, captureCap + 1))
        };
        upstream.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        using var http = new HttpClient(new UpstreamHandler(upstream));
        var sink = new RecordingExchangeSink();
        using var client = new CountingClientStream(sink, firstEvent);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/llm/openai/v1/responses";
        byte[] request = "{\"model\":\"requested-alias\"}"u8.ToArray();
        using var requestBody = new MemoryStream(request);
        context.Request.Body = requestBody;
        context.Request.ContentLength = request.Length;
        context.Response.Body = client;
        var auth = new Mock<ILlmProxyAuthGate>();
        auth.Setup(gate => gate.ValidateSessionToken(It.IsAny<string?>())).Returns(true);
        auth.Setup(gate => gate.ValidateTabToken(It.IsAny<string?>())).Returns(true);
        auth.Setup(gate => gate.ValidateTokens(It.IsAny<string?>(), It.IsAny<string?>())).Returns(true);
        var events = new Mock<ILlmProxyEventSink>(MockBehavior.Loose);

        await LlmProxyRelay.HandleAsync(
            context, new ClientFactory(http), auth.Object, events.Object,
            new Uri("https://api.openai.com/v1/responses"), "openai", "test proxy",
            bodyTransform: null, TestContext.Current.CancellationToken, sink);

        // Every upstream byte was delivered, and the sink was untouched during every client write.
        Assert.Equal(firstEvent.Length + captureCap + 1, client.BytesWritten);
        var exchange = Assert.IsType<LlmProxyExchange>(sink.Exchange);
        Assert.True(exchange.ResponseTruncated);
        Assert.Equal(captureCap, Encoding.UTF8.GetByteCount(exchange.Response));
        Assert.StartsWith(Encoding.UTF8.GetString(firstEvent), exchange.Response);
        Assert.Equal("requested-alias", exchange.Model);
        Assert.Equal("served-snapshot", exchange.ServedModel);
        events.Verify(s => s.Diagnostic(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Exception?>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AbortedUploadReleasesItsSpoolAndRecordsTheGap(bool cancellation)
    {
        using var cancel = new CancellationTokenSource();
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/llm/openai/v1/responses";
        context.Request.Body = new InterruptedUpload(cancel, cancellation);
        context.Request.ContentLength = SpoolBody.MemoryLimit + 1;
        context.RequestAborted = cancel.Token;
        context.Response.Body = new MemoryStream();
        var auth = new Mock<ILlmProxyAuthGate>();
        auth.Setup(a => a.ValidateTokens(It.IsAny<string?>(), It.IsAny<string?>())).Returns(true);
        var sink = new RecordingExchangeSink();
        await LlmProxyRelay.HandleAsync(context, Mock.Of<IHttpClientFactory>(), auth.Object, Mock.Of<ILlmProxyEventSink>(),
            new Uri("https://api.openai.com/v1/responses"), "openai", "test proxy", null, cancel.Token, sink);
        Assert.Contains("inspection skipped", sink.Exchange?.CaptureIssue);
        Assert.Null(sink.Exchange?.Spool);
        Assert.Equal(0, SpoolBody.Reserved);
        if (!cancellation) Assert.Equal(502, context.Response.StatusCode);
    }

    [Fact]
    public async Task FourthSpoolWaitsForLastReaderAndCancellationDoesNotLeakAReservation()
    {
        byte[] bytes = new byte[SpoolBody.MemoryLimit + 1];
        var ct = TestContext.Current.CancellationToken;
        async Task<SpoolBody> Upload(CancellationToken token)
        {
            var request = new DefaultHttpContext().Request;
            request.ContentLength = bytes.Length;
            using var source = new MemoryStream(bytes);
            request.Body = source;
            var (_, file) = await SpoolBody.ReadAsync(request, bytes.Length, token);
            return Assert.IsType<SpoolBody>(file);
        }

        var files = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Upload(ct)));
        try
        {
            Assert.Equal(3, SpoolBody.Reserved);
            Assert.Equal(3L * bytes.Length, files.Sum(f => f.Length));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var waiting = Enumerable.Range(0, 4).Select(_ => Upload(timeout.Token)).ToArray();
            Assert.All(waiting, task => Assert.False(task.IsCompleted));
            try
            {
                var small = new DefaultHttpContext().Request;
                small.ContentLength = 1;
                small.Body = new MemoryStream([42]);
                var result = await SpoolBody.ReadAsync(small, bytes.Length, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(new byte[] { 42 }, result.Bytes);
            }
            finally { timeout.Cancel(); }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(waiting));
            Assert.Equal(3, SpoolBody.Reserved);
        }
        finally
        {
            foreach (var file in files) file.Dispose();
        }
        Assert.Equal(0, SpoolBody.Reserved);
        using var next = await Upload(ct);
        Assert.Equal(bytes.Length, next.Length);
    }

    /// <summary>
    /// Review of VIBE-421: a relay slot was held until the whole response had streamed, so with
    /// four model turns streaming a fifth request got no response at all until one of them ended.
    /// </summary>
    [Fact]
    public async Task StreamingResponses_DoNotHoldBackFurtherRequests()
    {
        const int requests = 6;
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstream = new HeldStreamUpstream(requests, release.Task);
        var auth = new Mock<ILlmProxyAuthGate>();
        auth.Setup(a => a.ValidateTokens(It.IsAny<string?>(), It.IsAny<string?>())).Returns(true);
        var relays = Enumerable.Range(0, requests).Select(_ =>
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Request.Path = "/llm/openai/v1/responses";
            byte[] body = "{\"model\":\"m\"}"u8.ToArray();
            context.Request.Body = new MemoryStream(body);
            context.Request.ContentLength = body.Length;
            context.Response.Body = new MemoryStream();
            return LlmProxyRelay.HandleAsync(context, new PerCallClientFactory(upstream), auth.Object,
                Mock.Of<ILlmProxyEventSink>(), new Uri("https://api.openai.com/v1/responses"), "openai", "test proxy",
                bodyTransform: null, ct, new RecordingExchangeSink());
        }).ToArray();
        try
        {
            await upstream.AllSent.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(relays);
    }

    private sealed class PerCallClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        // The relay sets Timeout on every client, which a shared HttpClient refuses after its first request.
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class HeldStreamUpstream(int expected, Task release) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _allSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sent;
        internal Task AllSent => _allSent.Task;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _sent) == expected) _allSent.TrySetResult();
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HeldStream(release)) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(response);
        }
    }

    // A response that streams until the test releases it, like a model turn in progress.
    private sealed class HeldStream(Task release) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await release.WaitAsync(cancellationToken);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class InterruptedUpload(CancellationTokenSource cancel, bool cancellation) : MemoryStream(new byte[128])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0) return base.ReadAsync(buffer, cancellationToken);
            if (cancellation) cancel.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("synthetic disconnect");
        }
    }

    private sealed class RecordingExchangeSink : ILlmProxyExchangeSink
    {
        internal LlmProxyExchange? Exchange { get; private set; }
        public void Record(LlmProxyExchange exchange) => Exchange = exchange;
    }

    private sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal("llm-proxy", name);
            return client;
        }
    }

    private sealed class UpstreamHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response);
    }

    private sealed class CountingClientStream(RecordingExchangeSink sink, byte[] prefix) : MemoryStream
    {
        internal int BytesWritten { get; private set; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Assert.Null(sink.Exchange);
            if (BytesWritten == 0)
                Assert.True(buffer.Span.StartsWith(prefix));
            BytesWritten += buffer.Length;
            return ValueTask.CompletedTask;
        }
    }

    // Generates a response larger than the cap without retaining a second giant body in the test.
    private sealed class EventThenPaddingStream(byte[] prefix, int paddingBytes) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => prefix.Length + paddingBytes;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var count = (int)Math.Min(buffer.Length, Length - _position);
            var prefixCount = Math.Min(count, Math.Max(prefix.Length - _position, 0));
            if (prefixCount > 0)
                prefix.AsSpan(_position, prefixCount).CopyTo(buffer);
            buffer[prefixCount..count].Fill((byte)'x');
            _position += count;
            return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
