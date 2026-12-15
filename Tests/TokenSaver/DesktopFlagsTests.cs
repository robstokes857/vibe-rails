using System.Net;
using TokenSaver;
using Xunit;

namespace Tests.TokenSaver;

internal sealed class FlagServer(bool size, bool images) : HttpMessageHandler
{
    internal sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.Parse("2026-12-15T00:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }
    internal readonly Clock Time = new();
    internal bool Size = size, Images = images;
    internal int SizeCalls, ImageCalls;
    internal TaskCompletionSource? Gate;
    internal string? Failure;
    internal DesktopFlags Client() => new(new HttpClient(this, false), Time);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Null(request.Content);
        Assert.Empty(request.Headers);
        bool large = request.RequestUri!.AbsoluteUri == "https://viberails.ai/api/public/v1/increased_request_size";
        if (large) Interlocked.Increment(ref SizeCalls);
        else
        {
            Assert.Equal("https://viberails.ai/api/public/v1/image_compression", request.RequestUri.AbsoluteUri);
            Interlocked.Increment(ref ImageCalls);
        }
        if (Gate is not null) await Gate.Task.WaitAsync(ct);
        if (Failure == "timeout") throw new TaskCanceledException();
        var result = new HttpResponseMessage(Failure == "offline" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
        {
            Content = new StringContent(Failure == "invalid" ? "1" : (large ? Size : Images) ? "true" : "false")
        };
        if (Failure != "missing") result.Content.Headers.Expires = Time.Now.AddMinutes(Failure == "expired" ? -1 : 15);
        return result;
    }
}

public class DesktopFlagsTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task IndependentColdReadsShareOneRefreshAndExpireTogether(bool size, bool images)
    {
        using var handler = new FlagServer(size, images) { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var flags = handler.Client();
        var ct = TestContext.Current.CancellationToken;
        var reads = Enumerable.Range(0, 1000).Select(_ => flags.SnapshotAsync(true, ct)).ToArray();
        handler.Gate.SetResult();
        Assert.All(await Task.WhenAll(reads), snapshot => Assert.Equal((size, images), snapshot));
        handler.Size = handler.Images = false;
        handler.Time.Now = handler.Time.Now.AddMinutes(14);
        Assert.Equal((size, images), await flags.SnapshotAsync(true, ct));
        Assert.Equal((1, 1), (handler.SizeCalls, handler.ImageCalls));
        handler.Time.Now = handler.Time.Now.AddMinutes(1);
        Assert.Equal((false, false), await flags.SnapshotAsync(true, ct));
        Assert.Equal((2, 2), (handler.SizeCalls, handler.ImageCalls));
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("offline")]
    [InlineData("invalid")]
    [InlineData("expired")]
    [InlineData("missing")]
    public async Task FailedRefreshFallsBackAndCoolsDown(string failure)
    {
        using var handler = new FlagServer(true, true) { Failure = failure };
        var flags = handler.Client();
        var ct = TestContext.Current.CancellationToken;
        for (int i = 0; i < 1000; i++) Assert.Equal((false, false), await flags.SnapshotAsync(false, ct));
        Assert.Equal((1, 0), (handler.SizeCalls, handler.ImageCalls));
        handler.Time.Now = handler.Time.Now.AddSeconds(30);
        handler.Failure = null;
        Assert.Equal((true, true), await flags.SnapshotAsync(true, ct));
        handler.Time.Now = handler.Time.Now.AddMinutes(15);
        handler.Failure = failure;
        Assert.Equal((false, false), await flags.SnapshotAsync(true, ct));
    }
}
