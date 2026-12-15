namespace TokenSaver;

/// <summary>Two fixed public switches with independent, single-flight refreshes. Fail closed on stale data.</summary>
public sealed class DesktopFlags(HttpClient client, TimeProvider clock)
{
    internal const string RequestSize = "increased_request_size";
    internal const string Images = "image_compression";
    internal readonly record struct Value(bool Enabled, DateTimeOffset Expires);
    private readonly Slot _size = new(), _images = new();

    private sealed class Slot
    {
        internal Task<Value>? Pending;
    }

    /// <summary>Shared across all relay routes in this process. No session headers or cookies.</summary>
    public static DesktopFlags Shared { get; } = new(new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        MaxResponseHeadersLength = 8,
        PooledConnectionLifetime = TimeSpan.FromMinutes(15)
    }) { MaxResponseContentBufferSize = 128, Timeout = TimeSpan.FromSeconds(3) }, TimeProvider.System);

    internal async Task<(bool Increased, bool Images)> SnapshotAsync(bool active, CancellationToken ct)
    {
        var size = ReadAsync(RequestSize, ct);
        var images = active ? ReadAsync(Images, ct) : null;
        return ((await size).Enabled, images is not null && (await images).Enabled);
    }

    internal Task<Value> ReadAsync(string key, CancellationToken ct)
    {
        var slot = key switch
        {
            RequestSize => _size,
            Images => _images,
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
        lock (slot)
        {
            if (slot.Pending is null || (slot.Pending.IsCompletedSuccessfully && slot.Pending.Result.Expires <= clock.GetUtcNow()))
                slot.Pending = RefreshAsync(key);
            // A disconnect cancels only this caller's wait.
            return slot.Pending.WaitAsync(ct);
        }
    }

    private Value Failed() => new(false, clock.GetUtcNow().AddSeconds(30));

    private async Task<Value> RefreshAsync(string key)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://viberails.ai/api/public/v1/" + key);
            using var response = await client.SendAsync(request);
            var now = clock.GetUtcNow();
            if (response.StatusCode != System.Net.HttpStatusCode.OK ||
                response.Content.Headers.Expires is not { } expires || expires <= now ||
                expires > now.AddMinutes(15)) return Failed();
            var body = await response.Content.ReadAsByteArrayAsync();
            if (body.AsSpan().SequenceEqual("true"u8)) return new(true, expires);
            if (body.AsSpan().SequenceEqual("false"u8)) return new(false, expires);
        }
        catch (Exception)
        {
            // No response content, credentials or session data in diagnostics.
        }
        return Failed();
    }
}
