using System.Text.Json;
using VibeRails.Services.Integrations.VibeCodeRemote;

namespace VibeRails.Services.Board.Research;

public sealed partial class BoardResearchClient
{
    private const string CheckEndpoint = "https://viberails.ai/private/api/v1/board-research/check";
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly object checkSync = new();
    private Availability? availability;

    private sealed class Availability(string fingerprint)
    {
        public string Fingerprint { get; } = fingerprint;
        public DateTimeOffset RefreshAt;
        public bool Enabled;
        public Task<bool>? Refresh;
    }

    /// <inheritdoc />
    public async Task<bool> IsEnabledAsync(string accountFingerprint, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var current = readSettings();
        if (!current.RemoteAccess || string.IsNullOrWhiteSpace(current.ApiKey)
            || !accountKeys.SameAccount(accountFingerprint, HostedAccountKeys.Fingerprint(current.ApiKey))) return false;
        Task<bool> result;
        lock (checkSync)
        {
            if (availability is null || !accountKeys.SameAccount(availability.Fingerprint, accountFingerprint))
                availability = new Availability(accountFingerprint);
            if (clock.GetUtcNow() < availability.RefreshAt) result = Task.FromResult(availability.Enabled);
            else
            {
                if (availability.Refresh is null || availability.Refresh.IsCompleted)
                    availability.Refresh = RefreshAvailabilityAsync(availability, current.ApiKey);
                result = availability.Refresh;
            }
        }
        // Cancelling one research attempt does not cancel the shared, independently bounded check.
        return await result.WaitAsync(ct) && CanContinue(accountFingerprint);
    }

    private async Task<bool> RefreshAvailabilityAsync(Availability cache, string apiKey)
    {
        var enabled = false;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10), clock);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, CheckEndpoint);
            request.Headers.Add("X-Api-Key", apiKey);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentLength is not > 4096)
            {
                await response.Content.LoadIntoBufferAsync(4096, deadline.Token);
                using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token),
                    new JsonDocumentOptions { MaxDepth = 4 });
                var root = json.RootElement;
                enabled = root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 1
                    && root.TryGetProperty("enabled", out var value) && value.ValueKind == JsonValueKind.True;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException) { }
        lock (checkSync)
        {
            cache.Enabled = enabled;
            cache.RefreshAt = clock.GetUtcNow().AddMinutes(15);
        }
        return enabled;
    }
}
