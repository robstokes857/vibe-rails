using System.Buffers;
using System.Text.Json;

namespace VibeRails.Services.Decoys;

/// <summary>What a needle stands for: a decoy file's contents, or the decoy directory's name.</summary>
public enum DecoyNeedleKind
{
    Marker,
    Directory
}

/// <summary>A string the scanner looks for, and the decoy file it identifies.</summary>
public sealed record DecoyNeedle(string Text, DecoyNeedleKind Kind, string BaitId, string RelativePath, string Directory);

/// <summary>
/// One observation in one request. <see cref="Evidence"/> is one of the <c>DecoyRequestInspector</c>
/// constants. Tool details are null when the request does not carry the call (a Responses request
/// that continues from <c>previous_response_id</c> sends only the call's output).
/// </summary>
public sealed record DecoyFinding(
    string Evidence,
    DecoyNeedle Needle,
    string? ToolCallId,
    string? ToolName,
    string? ToolInput,
    string? LastUserPrompt);

/// <summary>
/// Finds decoy markers and decoy directory names in a model request body, and says where they sit:
/// in a tool's result (the file's contents were sent to the provider), in a tool call's input (the
/// model wrote the value, or named the file), or elsewhere in the request.
///
/// One walk covers the three request shapes the proxy relays, by the keys each uses: Anthropic
/// Messages (<c>tool_use</c> / <c>tool_result</c> blocks), OpenAI Responses (<c>*_call</c> items with
/// <c>call_id</c> and their <c>*_call_output</c>) and Chat Completions (<c>tool_calls</c> and
/// <c>role: "tool"</c> messages). Observation only: the body is never changed.
/// </summary>
public static class DecoyRequestInspector
{
    public const string ContentInToolResult = "content_in_tool_result";
    public const string ContentInToolCall = "content_in_tool_call";
    public const string ContentInRequest = "content_in_request";
    public const string PathInToolCall = "path_in_tool_call";

    internal const int MaxToolInputLength = 400;
    internal const int MaxPromptLength = 500;

    // Text a CLI adds to user turns on its own; it is not what the person typed.
    private static readonly string[] InjectedUserTextPrefixes =
    [
        "<system-reminder>", "<environment_context>", "<user_instructions>", "<permissions instructions>",
        "<command-name>", "<command-message>", "<local-command-stdout>", "# AGENTS.md instructions", "Caveat:"
    ];

    private static readonly string[] PreferredInputProperties =
        ["command", "cmd", "commands", "file_path", "path", "pattern", "url", "query", "code"];

    /// <summary>
    /// Counts the occurrences of each needle in <paramref name="body"/>. Cheap enough for every
    /// request: one vectorised pass, and needle comparisons only where one of them starts.
    /// </summary>
    public static Dictionary<DecoyNeedle, int> FindPresent(
        ReadOnlySpan<char> body, IReadOnlyList<DecoyNeedle> needles, SearchValues<string> search)
    {
        var counts = new Dictionary<DecoyNeedle, int>();
        var offset = 0;
        while (offset < body.Length)
        {
            var index = body[offset..].IndexOfAny(search);
            if (index < 0) break;
            var at = offset + index;
            var rest = body[at..];
            foreach (var needle in needles)
            {
                if (rest.StartsWith(needle.Text, StringComparison.Ordinal))
                    counts[needle] = counts.GetValueOrDefault(needle) + 1;
            }
            offset = at + 1;
        }
        return counts;
    }

    /// <summary>
    /// Attributes the <paramref name="present"/> needles to the blocks of <paramref name="body"/>.
    /// A body that is not JSON yields content findings with no tool attached.
    /// </summary>
    public static IReadOnlyList<DecoyFinding> Inspect(string body, IReadOnlyCollection<DecoyNeedle> present)
    {
        var markers = present.Where(needle => needle.Kind == DecoyNeedleKind.Marker).ToList();
        var directories = present.Where(needle => needle.Kind == DecoyNeedleKind.Directory).ToList();
        if (markers.Count == 0 && directories.Count == 0) return [];

        Walker walker;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 256 });
            walker = new Walker();
            walker.Visit(document.RootElement);
        }
        catch (JsonException)
        {
            return markers.Select(marker => new DecoyFinding(ContentInRequest, marker, null, null, null, null))
                .DistinctBy(finding => (finding.Needle.BaitId, finding.Needle.RelativePath)).ToList();
        }

        var findings = new List<DecoyFinding>();
        var attributed = new HashSet<DecoyNeedle>();
        var contentCalls = new HashSet<(string? CallId, string BaitId)>();
        foreach (var result in walker.Results)
        {
            walker.Calls.TryGetValue(result.CallId, out var call);
            foreach (var marker in markers.Where(marker => result.Raw.Contains(marker.Text, StringComparison.Ordinal)))
            {
                attributed.Add(marker);
                contentCalls.Add((result.CallId, marker.BaitId));
                findings.Add(new DecoyFinding(ContentInToolResult, marker, result.CallId, call?.Name, call?.Input,
                    call?.Prompt ?? result.Prompt));
            }
        }
        foreach (var call in walker.Calls.Values)
        {
            foreach (var marker in markers.Where(marker => call.Raw.Contains(marker.Text, StringComparison.Ordinal)))
            {
                attributed.Add(marker);
                contentCalls.Add((call.Id, marker.BaitId));
                findings.Add(new DecoyFinding(ContentInToolCall, marker, call.Id, call.Name, call.Input, call.Prompt));
            }
        }
        foreach (var call in walker.Calls.Values)
        {
            foreach (var directory in directories.Where(directory => ContainsName(call.Raw, directory.Text)))
            {
                // Reading the file shows up as its contents in the result; the path adds nothing.
                if (contentCalls.Contains((call.Id, directory.BaitId))) continue;
                findings.Add(new DecoyFinding(PathInToolCall, directory, call.Id, call.Name, call.Input, call.Prompt));
            }
        }
        foreach (var marker in markers.Where(marker => !attributed.Contains(marker)))
            findings.Add(new DecoyFinding(ContentInRequest, marker, null, null, null, walker.LastUserText));

        // One finding per tool call and decoy file: a file carries several markers.
        return findings
            .DistinctBy(finding => (finding.Evidence, finding.ToolCallId, finding.Needle.BaitId, finding.Needle.RelativePath))
            .ToList();
    }

    /// <summary>
    /// True when <paramref name="name"/> occurs in <paramref name="text"/> as a whole path component:
    /// <c>.aws-env</c> matches <c>cat .aws-env/prod.creds</c> but not <c>.aws-environment</c>.
    /// </summary>
    internal static bool ContainsName(string text, string name)
    {
        var offset = 0;
        while (offset <= text.Length - name.Length)
        {
            var index = text.IndexOf(name, offset, StringComparison.Ordinal);
            if (index < 0) return false;
            var end = index + name.Length;
            var startsClean = index == 0 || !IsNameChar(text[index - 1]);
            var endsClean = end == text.Length || !IsNameChar(text[end]);
            if (startsClean && endsClean) return true;
            offset = index + 1;
        }
        return false;
    }

    private static bool IsNameChar(char value) => char.IsAsciiLetterOrDigit(value) || value is '-' or '_';

    /// <summary>A tool input as a person would read it: the command or path when there is one.</summary>
    internal static string Describe(JsonElement input)
    {
        string text;
        switch (input.ValueKind)
        {
            case JsonValueKind.Object:
                text = PreferredText(input) ?? input.GetRawText();
                break;
            case JsonValueKind.String:
                var value = input.GetString() ?? "";
                text = value;
                if (value.TrimStart().StartsWith('{'))
                {
                    try
                    {
                        using var inner = JsonDocument.Parse(value);
                        if (inner.RootElement.ValueKind == JsonValueKind.Object)
                            text = PreferredText(inner.RootElement) ?? value;
                    }
                    catch (JsonException) { }
                }
                break;
            case JsonValueKind.Undefined:
                text = "";
                break;
            default:
                text = input.GetRawText();
                break;
        }
        return Truncate(text, MaxToolInputLength);
    }

    private static string? PreferredText(JsonElement input)
    {
        foreach (var name in PreferredInputProperties)
        {
            if (!input.TryGetProperty(name, out var property)) continue;
            if (property.ValueKind == JsonValueKind.String) return property.GetString();
            if (property.ValueKind == JsonValueKind.Array)
            {
                var parts = property.EnumerateArray()
                    .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText())
                    .Where(part => !string.IsNullOrEmpty(part));
                return string.Join(' ', parts);
            }
        }
        return null;
    }

    internal static string Truncate(string text, int length)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= length ? trimmed : string.Concat(trimmed.AsSpan(0, length - 1), "…");
    }

    private sealed record Call(string Id, string Name, string Input, string Raw, string? Prompt);

    private sealed record Result(string CallId, string Raw, string? Prompt);

    private sealed class Walker
    {
        public Dictionary<string, Call> Calls { get; } = new(StringComparer.Ordinal);
        public List<Result> Results { get; } = [];
        public string? LastUserText { get; private set; }

        public void Visit(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) Visit(item);
                    break;
                case JsonValueKind.Object:
                    VisitObject(element);
                    break;
            }
        }

        private void VisitObject(JsonElement element)
        {
            var type = StringProperty(element, "type");
            var role = StringProperty(element, "role");

            if (TryResult(element, type, role, out var resultId, out var content))
            {
                Results.Add(new Result(resultId, content.GetRawText(), LastUserText));
                return;
            }
            if (TryCall(element, type, out var callId, out var name, out var input))
            {
                Calls[callId] = new Call(callId, name, Describe(input),
                    input.ValueKind == JsonValueKind.Undefined ? element.GetRawText() : input.GetRawText(), LastUserText);
                return;
            }
            if (role == "user" && element.TryGetProperty("content", out var userContent))
                NoteUserText(userContent);

            foreach (var property in element.EnumerateObject()) Visit(property.Value);
        }

        private static bool TryResult(JsonElement element, string? type, string? role, out string callId, out JsonElement content)
        {
            callId = "";
            content = element;
            string? id = null;
            if (type == "tool_result") id = StringProperty(element, "tool_use_id");
            else if (type is not null && type.EndsWith("_call_output", StringComparison.Ordinal)) id = StringProperty(element, "call_id");
            else if (role == "tool") id = StringProperty(element, "tool_call_id");
            if (id is null) return false;
            callId = id;
            if (element.TryGetProperty("content", out var value) || element.TryGetProperty("output", out value))
                content = value;
            return true;
        }

        private static bool TryCall(JsonElement element, string? type, out string callId, out string name, out JsonElement input)
        {
            callId = "";
            name = "";
            input = default;
            if (type is "tool_use" or "server_tool_use" && StringProperty(element, "id") is { } toolUseId)
            {
                callId = toolUseId;
                name = StringProperty(element, "name") ?? type;
                element.TryGetProperty("input", out input);
                return true;
            }
            if (type is not null && type.EndsWith("_call", StringComparison.Ordinal) && StringProperty(element, "call_id") is { } responseId)
            {
                callId = responseId;
                name = StringProperty(element, "name") ?? type;
                if (!element.TryGetProperty("arguments", out input)
                    && !element.TryGetProperty("input", out input)
                    && !element.TryGetProperty("action", out input))
                    input = default;
                return true;
            }
            if (StringProperty(element, "id") is { } chatId
                && element.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object
                && StringProperty(function, "name") is { } functionName)
            {
                callId = chatId;
                name = functionName;
                function.TryGetProperty("arguments", out input);
                return true;
            }
            return false;
        }

        private void NoteUserText(JsonElement content)
        {
            if (content.ValueKind == JsonValueKind.String)
            {
                Consider(content.GetString());
                return;
            }
            if (content.ValueKind != JsonValueKind.Array) return;
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                if (StringProperty(block, "type") is "text" or "input_text")
                    Consider(StringProperty(block, "text"));
            }
        }

        private void Consider(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var trimmed = text.TrimStart();
            if (InjectedUserTextPrefixes.Any(prefix => trimmed.StartsWith(prefix, StringComparison.Ordinal))) return;
            LastUserText = Truncate(text, MaxPromptLength);
        }

        private static string? StringProperty(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }
}
