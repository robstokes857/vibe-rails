using System.Text.Json;
using System.Text.Json.Serialization;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Utils;

namespace VibeRails.Services.Board.Research;

/// <summary>Bounded card context sent to the hosted research endpoint.</summary>
public sealed record ResearchCard(string Key, string Title, string Description, string Type);
/// <summary>A requested operation from the fixed local tool allowlist.</summary>
public sealed record ResearchCall(string Id, string Name, string Arguments);
/// <summary>Bounded source material returned for one tool call.</summary>
public sealed record ResearchResult(string Id, string Output);
/// <summary>A completed assistant tool turn and its matching local results.</summary>
public sealed record ResearchTurn(IReadOnlyList<ResearchCall> Calls, IReadOnlyList<ResearchResult> Results);
/// <summary>
/// The card snapshot and previous tool turns for one stateless provider step. The attempt id (the local
/// run id) and the one-based step let viberails.ai group a run's stored steps under its card (VIBE-402).
/// </summary>
public sealed record ResearchRequest(ResearchCard Card, IReadOnlyList<ResearchTurn> Turns, string? AttemptId = null, int? Step = null)
{
    /// <summary>Only present when the linked service advertised support for rich sources.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResearchSources? Sources { get; init; }
}
/// <summary>Bounded desktop context, prepared once for the entire attempt.</summary>
public sealed record ResearchSources(string Project, string Board, string Context,
    IReadOnlyList<ResearchAttachment> Attachments, bool LocalFiles);
/// <summary>Metadata for every file on the current card and, where permitted, inline content.</summary>
public sealed record ResearchAttachment(string Id, string Name, long Size, int? Lines, string? Text, string? Image, string Status);
/// <summary>Either requested tool calls or a final brief, with confirmed usage for this step.</summary>
public sealed record ResearchResponse(IReadOnlyList<ResearchCall> Calls, string? Brief, int InputTokens, int OutputTokens);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ResearchRequest))]
[JsonSerializable(typeof(ResearchResponse))]
internal partial class ResearchJson : JsonSerializerContext;

/// <summary>Hosted research transport with live account-consent checks.</summary>
public interface IBoardResearchClient
{
    /// <summary>Captures the currently consenting account without exposing its key to stored work.</summary>
    string? AccountFingerprint();
    /// <summary>Checks whether the same consenting account is still linked.</summary>
    bool CanContinue(string accountFingerprint);
    /// <summary>Checks cached hosted availability before sending any card or source content.</summary>
    Task<bool> IsEnabledAsync(string accountFingerprint, CancellationToken ct);
    /// <summary>Older relays only understand the original five tools.</summary>
    bool SupportsSources(string accountFingerprint) => false;
    /// <summary>Sends one bounded provider step without automatically retrying uncertain outcomes.</summary>
    Task<ResearchResponse> StepAsync(string accountFingerprint, ResearchRequest request, CancellationToken ct);
}

/// <summary>Fixed-origin provider relay, with live consent checks and no redirects, cookies or retries.</summary>
public sealed partial class BoardResearchClient(HttpClient http, Func<Settings>? settings = null, HostedAccountKeys? accounts = null,
    TimeProvider? timeProvider = null, BoardResearchLog? log = null) : IBoardResearchClient
{
    /// <summary>The named HTTP client registration used by research.</summary>
    public const string ClientName = "board-research";
    private const string Endpoint = "https://viberails.ai/api/v1/board-research/step";
    private readonly Func<Settings> readSettings = settings ?? Config.LoadFresh;
    private readonly HostedAccountKeys accountKeys = accounts ?? HostedAccountKeys.BesideStateDatabase();

    /// <inheritdoc />
    public string? AccountFingerprint()
    {
        var current = readSettings();
        return current.RemoteAccess && !string.IsNullOrWhiteSpace(current.ApiKey) ? HostedAccountKeys.Fingerprint(current.ApiKey) : null;
    }

    /// <inheritdoc />
    public bool CanContinue(string accountFingerprint) => accountKeys.SameAccount(accountFingerprint, AccountFingerprint());

    private static readonly ResearchJson SourceJson = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        // This is a JSON HTTP body only. Leave base64 '+' and non-ASCII text unexpanded.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    /// <inheritdoc />
    public async Task<ResearchResponse> StepAsync(string accountFingerprint, ResearchRequest request, CancellationToken ct)
    {
        var current = readSettings();
        if (!current.RemoteAccess || string.IsNullOrWhiteSpace(current.ApiKey)
            || !accountKeys.SameAccount(accountFingerprint, HostedAccountKeys.Fingerprint(current.ApiKey)))
            throw new InvalidOperationException("Research account is unavailable.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(65));
        var body = JsonSerializer.Serialize(request, (request.Sources is null ? ResearchJson.Default : SourceJson).ResearchRequest);
        if (System.Text.Encoding.UTF8.GetByteCount(body) > 8 * 1024 * 1024)
            throw new InvalidOperationException("Research request was over the size limit.");
        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        message.Headers.Add("X-Api-Key", current.ApiKey);
        var diagnostic = request.Sources is null ? body
            : $"[card {request.Card.Key}, step {request.Step}, {request.Sources.Attachments.Count} attachments, source content omitted]";
        var (response, content) = await ExchangeAsync(message, diagnostic, 128 * 1024, deadline.Token,
            omitResponseBody: request.Sources is not null);
        using var _ = response;
        // The attempt outcome repeats the status only. A response might echo source data.
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Research request failed: HTTP {(int)response.StatusCode}.");
        if (content is null) throw new InvalidOperationException("Research response was over the size limit.");
        if (!CanContinue(accountFingerprint)) throw new InvalidOperationException("Research account changed.");
        var result = JsonSerializer.Deserialize(content, ResearchJson.Default.ResearchResponse);
        if (result is null || result.Calls is null || result.Calls.Count > 4 || result.Brief?.Length > 12_000
            || result.InputTokens < 0 || result.OutputTokens < 0 || result.InputTokens > 1_000_000 || result.OutputTokens > 50_000
            || (result.Calls.Count == 0) == string.IsNullOrWhiteSpace(result.Brief))
            throw new InvalidOperationException("Invalid research response.");
        return result;
    }
}
