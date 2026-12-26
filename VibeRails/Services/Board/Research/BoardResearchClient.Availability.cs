using System.Text.Json;
using Serilog.Events;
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
        public bool Sources;
        public ResearchBudget? Budget;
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
            if (clock.GetUtcNow() < availability.RefreshAt)
            {
                result = Task.FromResult(availability.Enabled);
                write(LogEventLevel.Information, $"[BoardResearch] Availability from the cached check: {(availability.Enabled ? "enabled" : "not enabled")}; "
                    + $"the next check is after {availability.RefreshAt.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z.");
            }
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

    /// <inheritdoc />
    public bool SupportsSources(string accountFingerprint)
    {
        lock (checkSync)
            return availability is { Enabled: true, Sources: true } cache && clock.GetUtcNow() < cache.RefreshAt
                && accountKeys.SameAccount(cache.Fingerprint, accountFingerprint);
    }

    /// <inheritdoc />
    public ResearchBudget? GetBudget(string accountFingerprint)
    {
        lock (checkSync)
            return availability is { Enabled: true } cache && clock.GetUtcNow() < cache.RefreshAt
                && accountKeys.SameAccount(cache.Fingerprint, accountFingerprint) ? cache.Budget : null;
    }

    // Accept only the negotiated fields. An explicitly null or malformed budget must
    // fail the whole check, while its absence is the normal legacy response.
    private static (bool Enabled, bool Sources, ResearchBudget? Budget) ReadAvailability(byte[] body)
    {
        using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
        if (json.RootElement.ValueKind != JsonValueKind.Object) return default;
        var enabled = false;
        var sources = false;
        ResearchBudget? budget = null;
        foreach (var field in json.RootElement.EnumerateObject())
        {
            switch (field.Name)
            {
                case "enabled" when field.Value.ValueKind == JsonValueKind.True:
                    enabled = true;
                    break;
                case "sources" when field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    sources = field.Value.GetBoolean();
                    break;
                case "budget":
                    budget = field.Value.Deserialize(ResearchJson.Default.ResearchBudget);
                    if (budget is not { IsValid: true }) return default;
                    break;
                default: return default;
            }
        }
        return enabled ? (true, sources, budget) : default;
    }

    private async Task<bool> RefreshAvailabilityAsync(Availability cache, string apiKey)
    {
        (bool Enabled, bool Sources, ResearchBudget? Budget) check = default;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10), clock);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, CheckEndpoint);
            request.Headers.Add("X-Api-Key", apiKey);
            request.Headers.Add("X-Board-Research-Sources", "1");
            request.Headers.Add("X-Board-Research-Budget", "1");
            var (response, body) = await ExchangeAsync(request, null, 4096, deadline.Token);
            using var _ = response;
            if (response.IsSuccessStatusCode && body is not null)
                check = ReadAvailability(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            write(LogEventLevel.Warning, $"[BoardResearch] Availability check failed: {ex.GetType().Name}: {ex.Message}");
        }
        lock (checkSync)
        {
            (cache.Enabled, cache.Sources, cache.Budget) = check;
            cache.RefreshAt = clock.GetUtcNow().AddMinutes(15);
        }
        write(check.Enabled ? LogEventLevel.Information : LogEventLevel.Warning,
            $"[BoardResearch] Availability check result: {(check.Enabled ? "enabled" : "not enabled")}, cached until {cache.RefreshAt.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z.");
        return check.Enabled;
    }
}
