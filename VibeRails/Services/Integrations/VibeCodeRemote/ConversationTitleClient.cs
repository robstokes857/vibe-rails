using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VibeRails.Utils;
using VibeRails.Security;

namespace VibeRails.Services.Integrations.VibeCodeRemote;

/// <summary>The saved permission and credential for one title request.</summary>
public sealed record ConversationTitleSettings(bool Enabled, string ApiKey)
{
    /// <summary>Settings diagnostics must never print the credential.</summary>
    public override string ToString() => $"Conversation titles enabled: {Enabled}";

    internal static ConversationTitleSettings Read()
    {
        var settings = Config.LoadFresh();
        return new(settings.RemoteAccess, settings.ApiKey);
    }

    internal bool CanSend => Enabled && !string.IsNullOrWhiteSpace(ApiKey);
}

/// <summary>
/// A bounded, content-free failure result or a validated title. A <paramref name="KeyWide"/> failure
/// (rejected key, rate limit, unavailable endpoint, network) pauses every request for the API key;
/// any other failure belongs to this conversation and only delays its own retry.
/// </summary>
public sealed record ConversationTitleResult(string? Title, TimeSpan RetryAfter, bool Permanent = false,
    bool KeyWide = false)
{
    /// <summary>Optional task description for agent discovery. Never used as the tab label.</summary>
    public string? Summary { get; init; }

    // Only fixed diagnostic codes and the numeric status leave the transport. Never retain
    // remote error text or exception messages for the feature journal.
    internal string Outcome { get; init; } = "unknown";
    internal int? HttpStatusCode { get; init; }
}

/// <summary>The Vibe Story (Board card) a conversation is attached to, sent as background for its title.</summary>
public sealed record ConversationTitleStory(string Id, string Title, string Description);

/// <summary>Sends the user's redacted messages, with any story as background, to the fixed VibeRails title API.</summary>
public sealed class ConversationTitleClient
{
    internal const string HttpClientName = "conversation-titles";
    internal const string Endpoint = "https://viberails.ai/api/v1/conversation-title";
    internal const int MaxResponseBytes = 8192;
    internal const int MaxSummaryChars = 600;
    /// <summary>
    /// The user's own messages, not the screen transcript: launch prompts such as the story-tracking
    /// nudge are never captured as input, and agent output cannot crowd out what the user asked.
    /// With the story, the request stays under the API's 25,000-character limit.
    /// </summary>
    internal const int MaxUserTextChars = 20_000;
    internal const int MaxStoryTitleChars = 200;
    internal const int MaxStoryDescriptionChars = 1_500;
    internal const string StoryHeading =
        "Story information you might find useful (the Vibe Story this chat is attached to; other chats may share it):";
    internal const string UserTextHeading = "User text to make the title from:";
    internal const string PreviousTitleHeading = "Previous generated title (continuity hint; correct it if inaccurate):";
    /// <summary>The API's answer when nothing meaningful remains; never saved as a name.</summary>
    internal const string FallbackTitle = "New conversation";
    private readonly HttpClient http;
    private readonly Func<ConversationTitleSettings> readSettings;
    private readonly TimeSpan timeout;

    /// <summary>Uses the current saved settings, including changes made by another root.</summary>
    public ConversationTitleClient(HttpClient http) : this(http, ConversationTitleSettings.Read) { }

    internal ConversationTitleClient(HttpClient http, Func<ConversationTitleSettings> readSettings,
        TimeSpan? timeout = null)
    {
        this.http = http;
        this.readSettings = readSettings;
        this.timeout = timeout ?? TimeSpan.FromSeconds(20);
    }

    /// <summary>Reads current permission without loading or sending any conversation text.</summary>
    public ConversationTitleSettings CurrentSettings => readSettings();

    /// <summary>
    /// Requests the conversation's current title. No remote response/error text, credentials or user
    /// text are logged. <paramref name="sessionId"/> is the terminal session the relay knows the
    /// conversation by, so the web's terminal list can show the same title (VIBE-178).
    /// </summary>
    public Task<ConversationTitleResult> GenerateAsync(string userText,
        ConversationTitleSettings settings, CancellationToken ct, ConversationTitleStory? story = null,
        string? previousTitle = null, string? sessionId = null) =>
        GenerateAsync([userText], settings, ct, story, previousTitle, sessionId);

    /// <summary>Requests a title using bounded context from the complete captured user-message history.</summary>
    public async Task<ConversationTitleResult> GenerateAsync(IReadOnlyList<string> userMessages,
        ConversationTitleSettings settings, CancellationToken ct, ConversationTitleStory? story = null,
        string? previousTitle = null, string? sessionId = null)
    {
        int? statusCode = null;
        ConversationTitleResult Result(ConversationTitleResult result, string outcome) =>
            result with { Outcome = outcome, HttpStatusCode = statusCode };

        if (!settings.CanSend || settings != readSettings())
            return Result(new(null, TimeSpan.FromMinutes(1)), "settings_changed_or_disabled");
        if (!userMessages.Any(text => !string.IsNullOrWhiteSpace(text)))
            return Result(new(null, TimeSpan.FromMinutes(1)), "no_user_text");

        using var settingsChanged = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, settingsChanged.Token);
        deadline.CancelAfter(timeout);
        using var monitorStop = new CancellationTokenSource();
        var monitor = WatchSettingsAsync(settings, settingsChanged, monitorStop.Token);
        try
        {
            var text = ComposeRequest(userMessages, story, settings.ApiKey, previousTitle);
            if (settings != readSettings())
                return Result(new(null, TimeSpan.FromMinutes(1)), "settings_changed_or_disabled");
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = JsonContent.Create(new ConversationTitleRequest(text, sessionId),
                    ConversationTitleJsonContext.Default.ConversationTitleRequest)
            };
            request.Headers.Add("X-Api-Key", settings.ApiKey);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            statusCode = (int)response.StatusCode;
            if (settings != readSettings())
                return Result(new(null, TimeSpan.FromMinutes(1)), "settings_changed_or_disabled");
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                    return Result(new(null, TimeSpan.FromHours(1), KeyWide: true), "http_error");
                if ((int)response.StatusCode == 429 || response.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    var delay = response.Headers.RetryAfter?.Delta
                        ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow)
                        ?? TimeSpan.FromMinutes(1);
                    return Result(new(null, TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 30, 86400)), KeyWide: true), "http_error");
                }
                if (response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                    return Result(new(null, TimeSpan.FromMinutes(5), KeyWide: true), "http_error");
                return Result(new(null, TimeSpan.FromMinutes(5), (int)response.StatusCode is >= 300 and < 500), "http_error");
            }
            var answer = await ReadAnswerAsync(response.Content, sessionId, settings, deadline.Token);
            return answer with { HttpStatusCode = statusCode };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return Result(new(null, TimeSpan.FromMinutes(5)), settingsChanged.IsCancellationRequested
                ? "settings_changed_or_disabled" : "timeout");
        }
        catch (HttpRequestException ex)
        {
            // The endpoint is unreachable for every conversation, not just this one.
            return Result(new(null, TimeSpan.FromMinutes(5), KeyWide: true), $"network_error:{ex.HttpRequestError}");
        }
        catch (JsonException)
        {
            return Result(new(null, TimeSpan.FromMinutes(5)), "invalid_json");
        }
        catch (IOException)
        {
            return Result(new(null, TimeSpan.FromMinutes(5)), "response_read_error");
        }
        catch (Exception)
        {
            // Exception messages may contain supplied data: keep them out of every log sink.
            return Result(new(null, TimeSpan.FromMinutes(5)), "unexpected_error");
        }
        finally
        {
            await monitorStop.CancelAsync();
            await monitor;
        }
    }

    private async Task<ConversationTitleResult> ReadAnswerAsync(HttpContent content, string? sessionId,
        ConversationTitleSettings settings, CancellationToken ct)
    {
        static ConversationTitleResult Retry(string outcome) => new(null, TimeSpan.FromMinutes(5)) { Outcome = outcome };
        if (content.Headers.ContentLength > MaxResponseBytes) return Retry("response_too_large");
        await using var stream = await content.ReadAsStreamAsync(ct);
        var bytes = new byte[MaxResponseBytes + 1];
        var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct);
        if (length > MaxResponseBytes) return Retry("response_too_large");
        var result = JsonSerializer.Deserialize(bytes.AsSpan(0, length),
            ConversationTitleJsonContext.Default.ConversationTitleResponse);
        if (result is null) return Retry("invalid_title");
        if (result.SessionId is { } echoed && !string.Equals(echoed, sessionId, StringComparison.Ordinal))
            return Retry("session_mismatch");
        var title = ValidateLabel(result.Title, 160, settings.ApiKey);
        if (title is null) return Retry("invalid_title");
        if (settings != readSettings()) return Retry("settings_changed_or_disabled");
        if (string.Equals(title, FallbackTitle, StringComparison.OrdinalIgnoreCase))
            return new(null, TimeSpan.Zero, Permanent: true) { Outcome = "no_topic" };

        // A missing or malformed optional field must not cost the conversation its short title.
        var field = result.Summary.ValueKind == JsonValueKind.Undefined ? result.TaskSummary : result.Summary;
        return new(title, TimeSpan.Zero) { Summary = ReadSummary(field, settings.ApiKey), Outcome = "title_received" };
    }

    private static string? ReadSummary(JsonElement field, string apiKey)
    {
        if (field.ValueKind != JsonValueKind.String) return null;
        // JsonElement defers decoding escaped surrogate pairs until GetString().
        string? text;
        try { text = field.GetString(); }
        catch (InvalidOperationException) { return null; }
        return ValidateLabel(text, MaxSummaryChars, apiKey);
    }

    private static bool IsUnsafeLabelCharacter(char c) => char.IsControl(c)
        || c is '\u2028' or '\u2029' or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069';

    private static string? ValidateLabel(string? value, int maximum, string apiKey)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) || text.Length > maximum
            || text.Any(IsUnsafeLabelCharacter)
            || CredentialRedactor.RedactTranscript(text, apiKey) != text ? null : text;
    }

    /// <summary>
    /// Frames the story as optional background and the user's messages as what the title names, so
    /// conversations sharing a story do not all receive its title. Each part is redacted whole before
    /// it is bounded, so a secret is never cut short of the context that lets the redactor see it.
    /// </summary>
    internal static string ComposeRequest(string userText, ConversationTitleStory? story, string apiKey,
        string? previousTitle = null) => ComposeRequest([userText], story, apiKey, previousTitle);

    internal static string ComposeRequest(IReadOnlyList<string> userMessages, ConversationTitleStory? story, string apiKey,
        string? previousTitle = null)
    {
        var redacted = userMessages.Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => CredentialRedactor.RedactTranscript(text.Trim(), apiKey)).ToArray();
        var user = ConversationTitleContext.Build(redacted, MaxUserTextChars);
        var builder = new StringBuilder();
        if (story is not null)
        {
            var id = Bound(CredentialRedactor.RedactTranscript(story.Id.Trim(), apiKey), 100);
            var title = Bound(CredentialRedactor.RedactTranscript(story.Title.Trim(), apiKey), MaxStoryTitleChars);
            var description = Bound(CredentialRedactor.RedactTranscript(story.Description.Trim(), apiKey), MaxStoryDescriptionChars);
            builder.Append(StoryHeading).Append('\n').Append(id).Append(": ").Append(title);
            if (description.Length > 0) builder.Append('\n').Append(description);
            builder.Append("\n\n");
        }
        if (!string.IsNullOrWhiteSpace(previousTitle))
        {
            var previous = Bound(CredentialRedactor.RedactTranscript(previousTitle.Trim(), apiKey), 150);
            builder.Append(PreviousTitleHeading).Append('\n').Append(previous).Append("\n\n");
        }
        return builder.Append(UserTextHeading).Append('\n').Append(user).ToString();
    }

    /// <summary>
    /// At most <paramref name="max"/> characters, ending in "…" when cut: at the last word break in the
    /// second half if there is one, and never inside a surrogate pair.
    /// </summary>
    internal static string Bound(string text, int max)
    {
        if (text.Length <= max)
            return text;
        var end = max - 1;
        if (char.IsHighSurrogate(text[end - 1])) end--;
        var space = text.LastIndexOfAny([' ', '\n', '\t'], end - 1, end - max / 2);
        if (space > 0) end = space;
        return text[..end].TrimEnd() + "…";
    }

    private async Task WatchSettingsAsync(ConversationTitleSettings expected,
        CancellationTokenSource request, CancellationToken stop)
    {
        try
        {
            // Once a second is enough to honor a settings toggle without re-parsing the file constantly.
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stop);
                ConversationTitleSettings current;
                try { current = readSettings(); }
                catch (Exception) { continue; } // Another root mid-save; the next read decides.
                if (current == expected) continue;
                await request.CancelAsync();
                return;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
}

// Left out when null, so a request without a session is byte for byte what it was before VIBE-178.
internal sealed record ConversationTitleRequest(string Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId = null);
internal sealed record ConversationTitleResponse(string? Title, JsonElement Summary = default,
    JsonElement TaskSummary = default, string? SessionId = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, MaxDepth = 8)]
[JsonSerializable(typeof(ConversationTitleRequest))]
[JsonSerializable(typeof(ConversationTitleResponse))]
[JsonSerializable(typeof(ConversationTitleChanged))]
internal partial class ConversationTitleJsonContext : JsonSerializerContext;
