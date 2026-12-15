using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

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

internal static class OutboundImages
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

    internal static byte[] Rewrite(byte[] body, ImageReport report, CancellationToken ct)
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
            var parts = SelectImages(doc.RootElement, report);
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

    private static List<Part> SelectImages(JsonElement root, ImageReport report)
    {
        bool responses = root.TryGetProperty("input", out var items);
        if (!responses && !root.TryGetProperty("messages", out items)) return [];
        if (items.ValueKind != JsonValueKind.Array) return [];
        var parts = new List<Part>();
        bool cue = false, sensitive = false;
        foreach (var item in items.EnumerateArray())
        {
            Visit(item, responses, parts, ref cue, ref sensitive);
            if (parts.Count > 8) { report.Skip("image_limit"); return []; }
        }
        if (parts.Count == 0) return parts;
        if (root.TryGetProperty("tools", out var tools))
            sensitive |= JsonMarshal.GetRawUtf8Value(tools).Length > 512 * 1024 || RiskyTool(tools.GetRawText());
        if (!cue || sensitive)
        {
            report.Skip(sensitive ? "precision" : "uncertain");
            return [];
        }
        return parts;
    }

    private static void Visit(JsonElement item, bool responses, List<Part> parts, ref bool cue, ref bool sensitive)
    {
        var type = Field(item, "type");
        var role = Field(item, "role");
        if (type?.StartsWith("computer_", StringComparison.Ordinal) == true ||
            Field(item, "name") is { } name && RiskyTool(name)) sensitive = true;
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
        long pixels = 12_000_000;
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
            if (found.Count > 8) return;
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

    private static bool RiskyTool(string text) =>
        ContainsAny(text, ["computer", "mouse", "click", "coordinate", "move_to", "playwright", "cua_", "remote_control"]);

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
        var text = content.GetString()!;
        cue |= ContainsAny(text, ["screenshot", "preview", "mockup", "dashboard", "overview", "color palette"]);
        risk |= RiskyTool(text) || ContainsAny(text, ["pixel", "compare", "comparison", "exact", "layout", "diff",
            "code", "log", "terminal", "small text", "fine text", "read text", "ocr", "transcribe", "debug", "position",
            "measure", "alignment", "resolution", "cursor", "control", "tap ", "drag", "precise",
            "press ", "hover", "locate", "bounds", "stack trace", "source file", "line number"]);
        for (int i = 1; i < text.Length - 1; i++)
        {
            if (text[i] != ',' || !char.IsAsciiDigit(text[i - 1])) continue;
            var next = text.AsSpan(i + 1).TrimStart();
            if (!next.IsEmpty && char.IsAsciiDigit(next[0])) risk = true;
        }
    }

    private static bool ContainsAny(string text, string[] words) =>
        words.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static byte[]? TryResize(Part part, ref long pixels, ImageReport report)
    {
        if (JsonMarshal.GetRawUtf8Value(part.Token).Length > 8 * 1024 * 1024) { report.Skip("size"); return null; }
        var token = part.Token.GetString()!;
        var prefix = "";
        var mime = part.Mime;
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
            return Encoding.ASCII.GetBytes("\"" + prefix + encoded + "\"");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            report.Skip("invalid");
            return null;
        }
    }
}
