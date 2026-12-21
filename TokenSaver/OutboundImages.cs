using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;

namespace TokenSaver;

/// <summary>Content-free local counters. Image bytes never imply vision tokens.</summary>
public sealed class ImageReport
{
    public int BytesSaved { get; internal set; }
    public int Resized { get; internal set; }
    public int CacheHits { get; internal set; }
    public long Microseconds { get; internal set; }
    public Dictionary<string, int> Skips { get; } = new(StringComparer.Ordinal);
    internal void Skip(string reason) => Skips[reason] = Skips.GetValueOrDefault(reason) + 1;
}

/// <summary>Shared conservative image pass for proxy requests and desktop research.</summary>
public static class OutboundImages
{
    private readonly record struct Part(JsonElement Token, string? Mime);
    private readonly record struct Edit(int Start, int Length, byte[] Replacement);

    internal static bool CanRewrite(HttpRequest request, string provider)
    {
        if (!HttpMethods.IsPost(request.Method) || !request.HasJsonContentType() ||
            request.GetTypedHeaders().ContentType?.Charset.Value?.Trim('"') is { Length: > 0 } charset &&
                !charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase) ||
            request.Headers.Keys.Any(k => k.ToLowerInvariant() is "content-encoding" or "digest" or
                "content-digest" or "content-md5" or "signature" or "signature-input" or "x-amz-content-sha256") ||
            request.Headers.Authorization.ToString().StartsWith("AWS4-", StringComparison.OrdinalIgnoreCase))
            return false;
        var path = request.Path.Value ?? "";
        return provider switch
        {
            "anthropic" => path.EndsWith("/v1/messages", StringComparison.OrdinalIgnoreCase),
            "openai" => path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase),
            "cli-chat" when path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase) => true,
            _ => path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
        };
    }

    internal static byte[] Rewrite(byte[] body, ImageReport report, CancellationToken ct, string? sessionId = null)
    {
        if (body.Length > 24 * 1024 * 1024) { report.Skip("request_limit"); return body; }
        var start = Stopwatch.GetTimestamp();
        try
        {
            var reader = new Utf8JsonReader(body);
            int tokens = 0;
            while (reader.Read())
                if (++tokens > 100_000 || reader.TokenType == JsonTokenType.PropertyName && reader.ValueSpan.Length > 256)
                { report.Skip("complex"); return body; }
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var parts = SelectImages(doc.RootElement, report, sessionId);
            if (parts.Count == 0) return body;
            return ApplyImages(body, parts, report, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            report.Skip("invalid");
            return body;
        }
        finally { report.Microseconds = (long)Stopwatch.GetElapsedTime(start).TotalMicroseconds; }
    }

    private const int MaxImages = 8;
    private const long MaxPixels = 12_000_000;

    /// <summary>
    /// Optimize a batch of inline OpenAI user images before serializing an outbound request.
    /// Reuse the result across stateless turns. Inputs and original attachments stay unchanged.
    /// </summary>
    public static async Task<IReadOnlyList<string>> OptimizeOpenAiAsync(IReadOnlyList<string> images, string userText,
        LlmProxySettings settings, DesktopFlags flags, ImageReport report, CancellationToken ct)
    {
        if (images.Count == 0 || !settings.CodexTokenSaverEnabled || settings.ResolvedPlan.IsNoOp ||
            !(await flags.ReadAsync(DesktopFlags.Images, ct)).Enabled)
        {
            report.Skip("disabled");
            return images;
        }
        var started = Stopwatch.GetTimestamp();
        try
        {
            bool cue = false, sensitive = Encoding.UTF8.GetByteCount(userText) > 8192;
            if (!sensitive) ReadTextCues(userText, ref cue, ref sensitive);
            if (sensitive || !cue || images.Count > MaxImages)
            {
                report.Skip(sensitive ? "precision" : !cue ? "uncertain" : "image_limit");
                return images;
            }
            var result = images.ToArray();
            long pixels = MaxPixels;
            for (var i = 0; i < result.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var original = images[i];
                var smaller = ResizeToken(original, null, ref pixels, report);
                if (smaller is null || smaller.Length >= original.Length) continue;
                result[i] = smaller;
                report.Resized++;
                report.BytesSaved += original.Length - smaller.Length;
            }
            return result;
        }
        finally { report.Microseconds = (long)Stopwatch.GetElapsedTime(started).TotalMicroseconds; }
    }
    // Store decisions only. An image can recur after context compaction or a change in
    // tools, so the current request alone may no longer contain the original cues.
    private static readonly MemoryCache Decisions = new(new MemoryCacheOptions { SizeLimit = 16_384 });
    private static readonly Lock DecisionLock = new();

    /// <summary>
    /// Judges each image only by the conversation up to and including its own message. Every later
    /// request repeats that prefix unchanged, so an image gets the same bytes in every request.
    /// Judging the whole conversation each time let a later word ("log" in "login"), a long paste
    /// or a ninth screenshot send earlier images at their original size again, and the changed
    /// prefix cost a provider prompt-cache write worth more than the bytes it saved.
    /// </summary>
    private static List<Part> SelectImages(JsonElement root, ImageReport report, string? sessionId)
    {
        bool responses = root.TryGetProperty("input", out var items);
        if (!responses && !root.TryGetProperty("messages", out items)) return [];
        if (items.ValueKind != JsonValueKind.Array) return [];
        var parts = new List<Part>();
        var candidates = new List<(Part Part, string? Reason)>();
        var found = new List<Part>();
        bool cue = false, sensitive = false, computer = false;
        int images = 0;
        string? denied = null;
        foreach (var item in items.EnumerateArray())
        {
            found.Clear();
            Visit(item, responses, found, ref cue, ref sensitive, ref computer);
            foreach (var part in found)
            {
                if (images++ >= MaxImages) { denied ??= "image_limit"; break; }
                candidates.Add((part, sensitive ? "precision" : !cue ? "uncertain" : null));
            }
        }
        if (candidates.Count == 0) return parts;
        computer |= root.TryGetProperty("tools", out var tools)
            && (JsonMarshal.GetRawUtf8Value(tools).Length > 512 * 1024 || RiskyTool(tools.GetRawText()));
        var local = new Dictionary<string, string?>();
        foreach (var (part, initial) in candidates)
        {
            var reason = computer ? "precision" : initial;
            var hash = Convert.ToHexString(SHA256.HashData(JsonMarshal.GetRawUtf8Value(part.Token)));
            if (!local.TryGetValue(hash, out var prior))
            {
                if (sessionId is { Length: > 0 and <= 128 })
                {
                    lock (DecisionLock)
                    {
                        var key = (sessionId, hash);
                        if (Decisions.TryGetValue(key, out string? saved)) reason = saved;
                        else Decisions.Set(key, reason, new MemoryCacheEntryOptions().SetSize(1));
                    }
                }
                local.Add(hash, reason);
            }
            else reason = prior;
            if (reason is null) parts.Add(part);
            else denied ??= reason;
        }
        if (denied is not null) report.Skip(denied);
        return parts;
    }

    private static void Visit(JsonElement item, bool responses, List<Part> parts, ref bool cue, ref bool sensitive,
        ref bool computer)
    {
        var type = Field(item, "type");
        var role = Field(item, "role");
        if (type?.StartsWith("computer_", StringComparison.Ordinal) == true ||
            Field(item, "name") is { } name && RiskyTool(name)) computer = true;
        if (role == "user" && type is null or "message")
        {
            var content = Get(item, "content");
            ReadContext(content, ref cue, ref sensitive);
            Collect(content, responses, parts, nested: false);
        }
        else if (responses && type is "function_call_output" or "custom_tool_call_output")
            Collect(Get(item, "output"), true, parts, nested: true);
        else if (!responses && role == "tool")
            Collect(Get(item, "content"), false, parts, nested: true);
    }

    private static byte[] ApplyImages(byte[] body, List<Part> parts, ImageReport report, CancellationToken ct)
    {
        long pixels = MaxPixels;
        List<Edit> edits = [];
        foreach (var part in parts)
        {
            ct.ThrowIfCancellationRequested();
            // JsonDocument borrows the original byte array. Never reserialize unrelated JSON.
            var raw = JsonMarshal.GetRawUtf8Value(part.Token);
            if (!body.AsSpan().Overlaps(raw, out int offset)) throw new JsonException();
            var replacement = TryResize(part, ref pixels, report);
            if (replacement is not null && replacement.Length < raw.Length)
                edits.Add(new(offset, raw.Length, replacement));
        }
        if (edits.Count == 0) return body;
        int saved = edits.Sum(e => e.Length - e.Replacement.Length);
        var output = new byte[body.Length - saved];
        int src = 0, dest = 0;
        foreach (var edit in edits)
        {
            body.AsSpan(src, edit.Start - src).CopyTo(output.AsSpan(dest));
            dest += edit.Start - src;
            edit.Replacement.CopyTo(output, dest);
            dest += edit.Replacement.Length;
            src = edit.Start + edit.Length;
        }
        body.AsSpan(src).CopyTo(output.AsSpan(dest));
        report.Resized = edits.Count;
        report.BytesSaved = saved;
        return output;
    }

    private static JsonElement Get(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    private static string? Field(JsonElement item, string key)
    {
        var value = Get(item, key);
        return value.ValueKind == JsonValueKind.String && JsonMarshal.GetRawUtf8Value(value).Length <= 128
            ? value.GetString() : null;
    }

    private static void Collect(JsonElement parts, bool responses, List<Part> found, bool nested)
    {
        if (parts.ValueKind != JsonValueKind.Array) return;
        foreach (var part in parts.EnumerateArray())
        {
            var type = Field(part, "type");
            if (!responses && !nested && type == "tool_result")
                Collect(Get(part, "content"), false, found, nested: true);
            else if (responses && type == "input_image" && !part.TryGetProperty("file_id", out _))
                Add(Get(part, "image_url"), null);
            else if (!responses && type == "image_url")
                Add(Get(Get(part, "image_url"), "url"), null);
            else if (!responses && type == "image")
            {
                var source = Get(part, "source");
                if (Field(source, "type") == "base64" && Field(source, "media_type") is "image/png" or "image/jpeg")
                    Add(Get(source, "data"), Field(source, "media_type"));
            }
        }

        void Add(JsonElement value, string? mime)
        {
            if (value.ValueKind == JsonValueKind.String) found.Add(new(value, mime));
        }
    }

    private static readonly string[] RiskyTools = ["computer", "mouse", "click", "coordinate", "move_to", "playwright", "cua_", "remote_control"];
    private static bool RiskyTool(string text) =>
        RiskyTools.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static void ReadContext(JsonElement content, ref bool cue, ref bool risk)
    {
        if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in content.EnumerateArray())
                if (Field(part, "type") is "input_text" or "text")
                    ReadContext(Get(part, "text"), ref cue, ref risk);
            return;
        }
        if (content.ValueKind != JsonValueKind.String) return;
        if (JsonMarshal.GetRawUtf8Value(content).Length > 8192) { risk = true; return; }
        ReadTextCues(content.GetString()!, ref cue, ref risk);
    }

    private static void ReadTextCues(string text, ref bool cue, ref bool risk)
    {
        cue |= ContainsAny(text, ["screenshot", "preview", "mockup", "dashboard", "overview", "color palette"]);
        risk |= ContainsAny(text, RiskyTools) || ContainsAny(text, ["pixel", "compare", "comparison", "exact", "layout", "diff",
            "code", "log", "terminal", "small text", "fine text", "read text", "ocr", "transcribe", "debug", "position",
            "measure", "alignment", "resolution", "cursor", "control", "tap", "drag", "precise", "clicking", "dragging",
            "press", "hover", "locate", "bounds", "stack trace", "source file", "line number"]);
        for (int i = 1; i < text.Length - 1; i++)
        {
            if (text[i] != ',' || !char.IsAsciiDigit(text[i - 1])) continue;
            var next = text.AsSpan(i + 1).TrimStart();
            if (!next.IsEmpty && char.IsAsciiDigit(next[0])) risk = true;
        }
    }

    // Match whole words and regular plurals. "login" is not a log, and "previewer"
    // alone does not establish that a picture is a preview.
    private static bool ContainsAny(string text, string[] words)
    {
        foreach (var word in words)
        {
            for (var start = 0; start < text.Length;)
            {
                var pos = text.IndexOf(word, start, StringComparison.OrdinalIgnoreCase);
                if (pos < 0) break;
                var end = start = pos + word.Length;
                if (pos > 0 && char.IsLetterOrDigit(text[pos - 1])) continue;
                if (end < text.Length && text[end] is 's' or 'S') end++;
                if (end == text.Length || !char.IsLetterOrDigit(text[end])) return true;
            }
        }
        return false;
    }

    private static byte[]? TryResize(Part part, ref long pixels, ImageReport report)
    {
        if (JsonMarshal.GetRawUtf8Value(part.Token).Length > 8 * 1024 * 1024) { report.Skip("size"); return null; }
        var smaller = ResizeToken(part.Token.GetString()!, part.Mime, ref pixels, report);
        return smaller is null ? null : Encoding.ASCII.GetBytes("\"" + smaller + "\"");
    }

    private static string? ResizeToken(string token, string? mime, ref long pixels, ImageReport report)
    {
        if (token.Length > 8 * 1024 * 1024) { report.Skip("size"); return null; }
        var prefix = "";
        if (mime is null)
        {
            if (token.StartsWith("data:image/png;base64,", StringComparison.Ordinal)) mime = "image/png";
            else if (token.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal)) mime = "image/jpeg";
            else { report.Skip("reference"); return null; }
            prefix = "data:" + mime + ";base64,";
        }
        var payload = token[prefix.Length..];
        try
        {
            var file = Convert.FromBase64String(payload);
            if (Convert.ToBase64String(file) != payload) { report.Skip("invalid"); return null; }
            var result = ScreenshotCodec.Resize(file, mime == "image/png", ref pixels, report);
            if (result is null) return null;
            var encoded = Convert.ToBase64String(result);
            if (encoded.Length >= payload.Length) { report.Skip("growth"); return null; }
            return prefix + encoded;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            report.Skip("invalid");
            return null;
        }
    }
}
