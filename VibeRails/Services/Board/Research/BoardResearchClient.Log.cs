using System.Diagnostics;
using System.Text;
using Serilog.Events;

namespace VibeRails.Services.Board.Research;

/// <summary>
/// Writes a research line to the application log (<c>logs/vb-*.log</c>). Owner decision (VIBE-402,
/// 2026-12-09): log exchanges with viberails.ai, omitting rich source exchange bodies, so a failed
/// attempt can be diagnosed from the file. The API key travels only in a header, which is never logged.
/// </summary>
public delegate void BoardResearchLog(LogEventLevel level, string line);

public sealed partial class BoardResearchClient
{
    /// <summary>The production sink: the static Serilog file logger (MEL providers are cleared in this host).</summary>
    public static readonly BoardResearchLog FileLog = (level, line) => Serilog.Log.Write(level, "{Line:l}", line);

    private readonly BoardResearchLog write = log ?? FileLog;

    /// <summary>Sends one request and logs the caller's diagnostic and the bounded response.</summary>
    /// <returns>The response (the caller disposes it) and its body, or null when the body could not be read.</returns>
    private async Task<(HttpResponseMessage Response, byte[]? Body)> ExchangeAsync(HttpRequestMessage request, string? requestBody,
        int limit, CancellationToken ct, bool omitResponseBody = false)
    {
        var target = $"{request.Method} {request.RequestUri}";
        write(LogEventLevel.Information, $"[BoardResearch] Request {target}"
            + (requestBody is null ? " (no body)" : $" ({requestBody.Length} characters): {requestBody}"));
        var started = Stopwatch.GetTimestamp();
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (Exception ex)
        {
            write(LogEventLevel.Warning, $"[BoardResearch] No response to {target} after {Elapsed(started)}: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
        byte[]? body = null;
        string text;
        try
        {
            if (response.Content.Headers.ContentLength > limit)
                text = $"(not read: {response.Content.Headers.ContentLength} bytes is over the {limit}-byte limit)";
            else
            {
                await response.Content.LoadIntoBufferAsync(limit, ct);
                body = await response.Content.ReadAsByteArrayAsync(ct);
                text = omitResponseBody ? $"[{body.Length} bytes, source response omitted]" : Encoding.UTF8.GetString(body);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            text = $"(not read: {ex.GetType().Name}: {ex.Message})";
            write(LogEventLevel.Warning, Describe(response, target, started, text));
            response.Dispose();
            throw;
        }
        write(response.IsSuccessStatusCode && body is not null ? LogEventLevel.Information : LogEventLevel.Warning,
            Describe(response, target, started, text));
        return (response, body);
    }

    private static string Describe(HttpResponseMessage response, string target, long started, string body) =>
        $"[BoardResearch] Response {(int)response.StatusCode} {response.StatusCode} to {target} after {Elapsed(started)}, "
        + (response.Content.Headers.ContentType?.ToString() ?? "no content type")
        + (response.Headers.Location is { } location ? $", Location {location}" : "")
        + $": {body}";

    private static string Elapsed(long started) => $"{Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms";
}
