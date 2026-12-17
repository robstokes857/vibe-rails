namespace TokenSaver;

/// <summary>
/// Two fixed public switches with independent, single-flight refreshes. Fail closed on stale data.
/// A request waits only for the initial read. A success is refreshed in the background shortly before it
/// expires. A failed read answers "off" and is retried in the background after 15 minutes,
/// doubling to 2 hours, so an unreachable viberails.ai neither delays requests nor is called often.
/// </summary>
public sealed class DesktopFlags(HttpClient client, TimeProvider clock)
{
    internal const string RequestSize = "increased_request_size";
    internal const string Images = "image_compression";
    internal static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan MaxRetry = TimeSpan.FromHours(2);
    internal static readonly TimeSpan RefreshAhead = TimeSpan.FromMinutes(2);

    /// <param name="Ok">False for a failed read, which answers "off" until <paramref name="Expires"/>.</param>
    internal readonly record struct Value(bool Enabled, DateTimeOffset Expires, bool Ok = true);
    private readonly Slot _size = new(), _images = new();

    private sealed class Slot
    {
        internal Value? Current;
        internal Task<Value>? Refresh;
        internal int Failures;
        internal bool Prefetch;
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
            var now = clock.GetUtcNow();
            if (slot.Current is { } current)
            {
                if (current.Expires > now)
                {
                    if (slot.Prefetch && current.Expires - now <= RefreshAhead) Start(slot, key);
                    return Task.FromResult(current);
                }
                // An expired success and a failed read both answer off until the next
                // successful refresh. Neither makes a relay wait for the network.
                Start(slot, key);
                return Task.FromResult(current with { Enabled = false });
            }
            // A disconnect cancels only this caller's wait.
            return Start(slot, key).WaitAsync(ct);
        }
    }

    /// <summary>Test hook: completes when no refresh is running.</summary>
    internal async Task SettledAsync()
    {
        foreach (var slot in new[] { _size, _images })
            while (Pending(slot) is { } running) await running;

        static Task? Pending(Slot slot)
        {
            lock (slot) return slot.Refresh;
        }
    }

    // Called with the slot's lock held.
    private Task<Value> Start(Slot slot, string key) => slot.Refresh ??= RunAsync(slot, key);

    private async Task<Value> RunAsync(Slot slot, string key)
    {
        // The caller still holds the lock and stores this task before anything below can run.
        await Task.Yield();
        var value = await RefreshAsync(key);
        lock (slot)
        {
            if (value.Ok) slot.Failures = 0;
            else
            {
                slot.Failures++;
                var wait = TimeSpan.FromTicks(Math.Min(MaxRetry.Ticks, FirstRetry.Ticks << Math.Min(slot.Failures - 1, 8)));
                value = value with { Expires = clock.GetUtcNow() + wait };
            }
            slot.Current = value;
            // The server may return the same deadline while its own cache is still
            // valid. Never prefetch again on every request during that final window.
            slot.Prefetch = value.Ok && value.Expires - clock.GetUtcNow() > RefreshAhead;
            slot.Refresh = null;
        }
        return value;
    }

    private async Task<Value> RefreshAsync(string key)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://viberails.ai/api/public/v1/" + key);
            using var response = await client.SendAsync(request);
            var now = clock.GetUtcNow();
            if (response.StatusCode != System.Net.HttpStatusCode.OK) return Failed();
            // How long the answer lasts is measured on the server's clock (max-age, or Expires
            // against its Date), so a local clock that is off cannot turn every answer into a failure.
            var lifetime = (response.Headers.CacheControl?.MaxAge
                ?? response.Content.Headers.Expires - (response.Headers.Date ?? now)) - (response.Headers.Age ?? TimeSpan.Zero);
            if (lifetime is not { } span || span <= TimeSpan.Zero || span > MaxLifetime) return Failed();
            var body = await response.Content.ReadAsByteArrayAsync();
            if (body.AsSpan().SequenceEqual("true"u8)) return new(true, now + span);
            if (body.AsSpan().SequenceEqual("false"u8)) return new(false, now + span);
        }
        catch (Exception)
        {
            // No response content, credentials or session data in diagnostics.
        }
        return Failed();
    }

    private static Value Failed() => new(false, default, Ok: false);
}
