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
    /// <summary>How far the server's clock is ahead of this machine's.</summary>
    internal TimeSpan Skew;
    internal TimeSpan? MaxAge;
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
        if (Skew != TimeSpan.Zero) result.Headers.Date = Time.Now + Skew;
        if (MaxAge is not null) result.Headers.CacheControl = new() { MaxAge = MaxAge };
        if (Failure != "missing") result.Content.Headers.Expires = Time.Now + Skew + TimeSpan.FromMinutes(Failure == "expired" ? -1 : 15);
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
        handler.Time.Now = handler.Time.Now.AddMinutes(12);
        Assert.Equal((size, images), await flags.SnapshotAsync(true, ct));
        Assert.Equal((1, 1), (handler.SizeCalls, handler.ImageCalls));
        handler.Time.Now = handler.Time.Now.AddMinutes(3);
        Assert.Equal((false, false), await flags.SnapshotAsync(true, ct));
        await flags.SettledAsync();
        Assert.Equal((2, 2), (handler.SizeCalls, handler.ImageCalls));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrefetchCannotExtendEitherFlagPastAnIndependentSwitchOff(bool disableSize)
    {
        using var handler = new FlagServer(true, true);
        var flags = handler.Client();
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal((true, true), await flags.SnapshotAsync(true, ct));

        // The hosted cache still has the previous pair. A prefetch must not renew it for 15 minutes.
        handler.Time.Now += TimeSpan.FromMinutes(13);
        handler.MaxAge = TimeSpan.FromMinutes(2);
        Assert.Equal((true, true), await flags.SnapshotAsync(true, ct));
        await flags.SettledAsync().WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((true, true), await flags.SnapshotAsync(true, ct));
        // Wait for any refresh that read could start, so a repeat prefetch is always counted.
        await flags.SettledAsync().WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((2, 2), (handler.SizeCalls, handler.ImageCalls));

        handler.Size = !disableSize;
        handler.Images = disableSize;
        handler.Time.Now += TimeSpan.FromMinutes(2);
        handler.MaxAge = TimeSpan.FromMinutes(15);
        // At the original deadline neither expired value can be served while the refresh runs.
        Assert.Equal((false, false), await flags.SnapshotAsync(true, ct));
        await flags.SettledAsync().WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((!disableSize, disableSize), await flags.SnapshotAsync(true, ct));
        Assert.Equal((3, 3), (handler.SizeCalls, handler.ImageCalls));
    }

    /// <summary>
    /// Review of VIBE-421: a failed read was retried every 30 s, each time on a request that then
    /// waited up to the 3 s timeout. A failure now answers "off" at once, and its retry runs behind
    /// the requests after 15 minutes.
    /// </summary>
    [Theory]
    [InlineData("timeout")]
    [InlineData("offline")]
    [InlineData("invalid")]
    [InlineData("expired")]
    [InlineData("missing")]
    public async Task FailedRefreshAnswersOffAndRetriesBehindTheRequests(string failure)
    {
        using var handler = new FlagServer(true, true) { Failure = failure };
        var flags = handler.Client();
        var ct = TestContext.Current.CancellationToken;
        for (int i = 0; i < 1000; i++) Assert.Equal((false, false), await flags.SnapshotAsync(false, ct));
        Assert.Equal((1, 0), (handler.SizeCalls, handler.ImageCalls));
        handler.Time.Now += TimeSpan.FromMinutes(14);
        Assert.Equal((false, false), await flags.SnapshotAsync(false, ct));
        Assert.Equal((1, 0), (handler.SizeCalls, handler.ImageCalls));

        handler.Time.Now += TimeSpan.FromMinutes(1);
        handler.Failure = null;
        handler.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // The retry hangs, and the request is answered anyway.
        Assert.Equal((false, false), await flags.SnapshotAsync(false, ct).WaitAsync(TimeSpan.FromSeconds(10), ct));
        handler.Gate.SetResult();
        await flags.SettledAsync().WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((true, false), await flags.SnapshotAsync(false, ct));
        Assert.Equal((2, 0), (handler.SizeCalls, handler.ImageCalls));
    }

    [Fact]
    public async Task ConsecutiveFailuresDoubleTheWaitUpToTwoHours()
    {
        using var handler = new FlagServer(true, true) { Failure = "offline" };
        var flags = handler.Client();
        var ct = TestContext.Current.CancellationToken;
        await flags.SnapshotAsync(false, ct);
        var calls = 1;
        foreach (var minutes in new[] { 15, 30, 60, 120, 120 })
        {
            handler.Time.Now += TimeSpan.FromMinutes(minutes - 1);
            await flags.SnapshotAsync(false, ct);
            await flags.SettledAsync();
            Assert.Equal(calls, handler.SizeCalls);
            handler.Time.Now += TimeSpan.FromMinutes(1);
            await flags.SnapshotAsync(false, ct);
            await flags.SettledAsync();
            Assert.Equal(++calls, handler.SizeCalls);
        }
    }

    [Fact]
    public async Task ShortRemainingServerLifetimeDoesNotRefreshOnEveryRequest()
    {
        using var handler = new FlagServer(true, false) { MaxAge = TimeSpan.FromMinutes(1) };
        var flags = handler.Client();
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal((true, false), await flags.SnapshotAsync(false, ct));
            await flags.SettledAsync();
        }
        Assert.Equal(1, handler.SizeCalls);
    }

    [Fact]
    public async Task MaxAgeWorksWithoutExpiresAndAnExpiredReadDoesNotWait()
    {
        using var handler = new FlagServer(true, false) { Failure = "missing", MaxAge = TimeSpan.FromMinutes(10) };
        var flags = handler.Client();
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal((true, false), await flags.SnapshotAsync(false, ct));
        handler.Time.Now += TimeSpan.FromMinutes(10);
        handler.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.Equal((false, false), await flags.SnapshotAsync(false, ct).WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
        finally { handler.Gate.SetResult(); }
        await flags.SettledAsync();
        Assert.Equal((true, false), await flags.SnapshotAsync(false, ct));
        Assert.Equal(2, handler.SizeCalls);
    }

    [Fact]
    public async Task TheAnswersLifetimeIsMeasuredOnTheServersClock()
    {
        using var handler = new FlagServer(true, true) { Skew = TimeSpan.FromHours(3) };
        var flags = handler.Client();
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal((true, true), await flags.SnapshotAsync(true, ct));
        handler.Time.Now += TimeSpan.FromMinutes(12);
        Assert.Equal((true, true), await flags.SnapshotAsync(true, ct));
        Assert.Equal((1, 1), (handler.SizeCalls, handler.ImageCalls));
    }

    /// <summary>A success is read again shortly before it expires, so no request waits for it.</summary>
    [Fact]
    public async Task ASuccessIsRefreshedAheadOfItsExpiry()
    {
        using var handler = new FlagServer(true, false);
        var flags = handler.Client();
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal((true, false), await flags.SnapshotAsync(false, ct));
        handler.Time.Now += TimeSpan.FromMinutes(14);
        handler.Size = false;
        handler.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal((true, false), await flags.SnapshotAsync(false, ct).WaitAsync(TimeSpan.FromSeconds(10), ct));
        handler.Gate.SetResult();
        await flags.SettledAsync().WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((false, false), await flags.SnapshotAsync(false, ct));
        Assert.Equal(2, handler.SizeCalls);
    }
}
