using System.Buffers;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace TokenSaver;

/// <summary>
/// Shared plumbing for the local LLM reverse proxies — <see cref="LlmProxyRoutes"/> (OpenAI/Codex)
/// and <see cref="LlmAnthropicProxyRoutes"/> (Anthropic/Claude). Each route owns the parts that
/// differ per provider (enable flag, upstream URI, activity-source label); this type owns the parts
/// that are identical: the target URI shape, the header allow/deny lists, the forwarded upstream
/// request, the shared auth gate, and the streaming relay — including the SSE-friendly infinite
/// timeout and the client-disconnect handling.
/// </summary>
internal static class LlmProxyRelay
{
    private const string UpstreamScheme = "https";

    // Limit the stages that make large copies. Neither the upstream send, an SSE stream
    // nor a wait for a disk reservation may hold a permit.
    private static readonly SemaphoreSlim Copies = new(4, 4);

    private readonly record struct RequestPolicy(bool Increased, bool Images)
    {
        internal int MaxBytes => (Increased ? 500 : 100) * 1024 * 1024;

        internal void Apply(HttpContext context)
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is not { IsReadOnly: false } limit) return;
            // Kestrel counts HTTP/1.1 chunk framing. A single byte may cost six on the wire.
            // SpoolBody enforces MaxBytes on the decoded payload before writing or forwarding.
            limit.MaxRequestBodySize = context.Request.Headers.TransferEncoding.Count > 0
                ? 6L * MaxBytes + 8192 : MaxBytes;
        }
    }

    private static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection",
        "Keep-Alive",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "TE",
        "Trailer",
        "Transfer-Encoding",
        "Upgrade"
    };

    // Local-only headers stripped before forwarding upstream: per-hop specifics plus the proxy's own
    // auth handshake (cookie + session/tab tokens) and the terminal-session correlation header, so
    // the upstream provider never receives VibeRails' local auth secrets or session identifiers.
    // The session/tab header names are shared across both providers.
    private static readonly HashSet<string> LocalOnlyHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host",
        "Content-Length",
        "Cookie",
        LlmProxyCodexConfig.SessionHeaderName,
        LlmProxyCodexConfig.TabHeaderName,
        LlmProxyCodexConfig.TerminalSessionHeaderName
    };

    // Stripped so the upstream answers in plain text. The relay tees response bytes straight into
    // the exchange log, and a gzip/Brotli body would land there as bytes that merely look like
    // text: UTF-8 decoding turns them into mojibake, and the capture is then useless for exactly
    // the compression analysis it exists to feed. The cost is bandwidth on the upstream hop only —
    // the client-facing leg is localhost, and the CLI never sees the difference.
    private const string AcceptEncodingHeader = "Accept-Encoding";

    /// <summary>
    /// Builds the upstream target: <paramref name="pathPrefix"/> is stripped from the incoming path,
    /// the remainder is forwarded to <paramref name="host"/> over HTTPS, and the query string is
    /// carried through verbatim. Host and scheme are fixed by the caller, so only the path/query are
    /// request-controlled (no host or protocol confusion).
    /// </summary>
    internal static Uri BuildTarget(HttpRequest request, string host, string pathPrefix)
    {
        var path = request.Path.ToUriComponent();
        var rest = path.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase)
            ? path.AsSpan(pathPrefix.Length)
            : ReadOnlySpan<char>.Empty;

        var builder = new UriBuilder
        {
            Scheme = UpstreamScheme,
            Host = host,
            Path = rest.IsEmpty ? "/" : string.Concat("/", rest)
        };

        var query = request.QueryString.Value;
        if (!string.IsNullOrEmpty(query))
            builder.Query = query[0] == '?' ? query[1..] : query;

        return builder.Uri;
    }

    /// <summary>
    /// Replaces <paramref name="providerTarget"/> with the configured enterprise gateway, or writes
    /// the fail-closed 502 and returns null when the saved gateway does not validate. The request
    /// is never sent to the provider default instead: that may be a destination the organization
    /// does not allow, and a silent fallback would hide the misconfiguration.
    /// </summary>
    internal static async Task<Uri?> ApplyEnterpriseGatewayAsync(
        HttpContext context,
        ILlmProxyEventSink events,
        string activitySource,
        Uri providerTarget,
        string? gatewayBaseUrl,
        string providerApiPath,
        bool addMissingApiPath = false)
    {
        if (EnterpriseNetworkProxy.TryBuildTarget(providerTarget, gatewayBaseUrl, providerApiPath, out var target, addMissingApiPath))
            return target;

        events.Diagnostic(activitySource, "saved Enterprise Network Proxy is not a valid API base URL; request refused.");
        context.Response.StatusCode = StatusCodes.Status502BadGateway;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(
            gatewayBaseUrl == LlmProxyUpstream.Unavailable
                ? "VibeRails: the original upstream destination behind the inherited relay is unavailable. Configure the gateway in Settings or restart VibeRails outside the parent terminal. No request was forwarded."
                : "VibeRails: the saved Enterprise Network Proxy for this CLI is not a valid HTTP or HTTPS API base URL. Correct or clear it in Settings.",
            context.RequestAborted);
        return null;
    }

    /// <summary>
    /// Authenticates the proxy request (session + tab tokens) then relays it to <paramref name="target"/>.
    /// The caller has already confirmed the feature is enabled and built the provider-specific target.
    /// <paramref name="provider"/> is the stable exchange-log key; it must not depend on whether a
    /// body transform happens to be enabled for this request.
    /// <paramref name="bodyTransform"/> is the provider-specific token-saver hook. A route passes
    /// null when saving is disabled; a request the transform declines or fails to rewrite is
    /// forwarded untouched. <paramref name="exchanges"/> is required because every authenticated
    /// request that reaches the upstream relay is recorded. <paramref name="rejectionHint"/>, when
    /// given, is logged once the response has been relayed if it matches; it never changes what
    /// the CLI receives and never triggers a retry.
    /// </summary>
    internal static async Task HandleAsync(
        HttpContext context,
        IHttpClientFactory httpClientFactory,
        ILlmProxyAuthGate authGate,
        ILlmProxyEventSink events,
        Uri target,
        string provider,
        string activitySource,
        ILlmProxyBodyTransform? bodyTransform,
        CancellationToken cancellationToken,
        ILlmProxyExchangeSink exchanges,
        string? gatewayBearerToken = null,
        string gatewayAuthMode = "bearer",
        string gatewayApiKeyHeader = "api-key",
        LlmProxyRejectionHint? rejectionHint = null)
    {
        if (!IsAuthenticated(context, authGate))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Unauthorized", cancellationToken);
            return;
        }

        var flags = context.RequestServices?.GetService<DesktopFlags>();
        var (increased, images) = flags is null ? (false, false)
            : await flags.SnapshotAsync(bodyTransform is not null, cancellationToken);
        var policy = new RequestPolicy(increased, images);
        var recorder = new ExchangeRecorder(provider, context.Request, target.Host);

        TransformedRequestBody? transformed = null;
        try
        {
            policy.Apply(context);
            if (context.Request.ContentLength > policy.MaxBytes)
            {
                await RejectOversizedRequestAsync(context, recorder, policy.MaxBytes, cancellationToken);
                return;
            }

            var upstreamBody = await PrepareAsync(context.Request, bodyTransform, policy, events, recorder, cancellationToken);
            transformed = upstreamBody.Transform;

            using var upstreamRequest = CreateUpstreamRequest(context, target, upstreamBody.Content);
            if (!string.IsNullOrWhiteSpace(gatewayBearerToken))
            {
                // Replace provider login credentials only at the saved gateway hop. Neither
                // the real token nor provider account routing headers belong in CLI config.
                try
                {
                    EnterpriseGatewayCredentials.Apply(upstreamRequest, gatewayBearerToken, gatewayAuthMode, gatewayApiKeyHeader);
                }
                catch (ArgumentException)
                {
                    recorder.StatusCode = context.Response.StatusCode = StatusCodes.Status502BadGateway;
                    await context.Response.WriteAsync("VibeRails: invalid saved gateway authentication settings. Correct them in Settings.", cancellationToken);
                    return;
                }
            }
            var http = httpClientFactory.CreateClient("llm-proxy");
            // An SSE turn streams for as long as the model keeps generating, which routinely outlasts
            // HttpClient's 100 s default timeout — that firing would abort the read mid-turn. Leave it
            // unbounded and rely on the client's RequestAborted token to end the relay when the CLI quits.
            http.Timeout = Timeout.InfiniteTimeSpan;

            using var upstreamResponse = await http.SendAsync(
                upstreamRequest,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            recorder.Report(events, activitySource, target, upstreamResponse, transformed?.Savings);

            context.Response.StatusCode = (int)upstreamResponse.StatusCode;
            CopyResponseHeaders(upstreamResponse, context.Response);

            // The model response is SSE — disable response buffering so the TUI renders tokens live,
            // then stream it back chunk-by-chunk, untouched.
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            recorder.StatusCode = (int)upstreamResponse.StatusCode;
            recorder.ResponseMediaType = upstreamResponse.Content.Headers.ContentType?.MediaType;
            await TeeAsync(upstreamResponse, context.Response.Body, recorder, cancellationToken);
            if (rejectionHint is not null && recorder.StatusCode == rejectionHint.StatusCode
                && recorder.ResponseContains(rejectionHint.BodyMarker))
                events.Warning(activitySource, rejectionHint.Message);
        }
        catch (Exception ex) when (!context.Response.HasStarted
            && ex.GetBaseException() is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
        {
            // Either Kestrel or the decoded-byte counter rejected an upload during the read.
            await RejectOversizedRequestAsync(context, recorder, policy.MaxBytes, cancellationToken);
        }
        catch (Exception ex) when (ex is OperationCanceledException
            or IOException
            or HttpRequestException { InnerException: IOException })
        {
            // Transport teardown. Cooperative cancellation surfaces as OperationCanceledException;
            // an aborted socket read/write surfaces as an IOException that HttpContent re-wraps as
            // HttpRequestException — and that shape covers BOTH sides of the relay: the CLI closing
            // its end (turn finished, Ctrl-C'd) AND the upstream dying post-connect (RST while
            // uploading the body, awaiting headers, or mid-SSE — HttpIOException derives from
            // IOException). Which side failed decides the outcome; a swallowed upstream failure
            // must never fabricate an empty HTTP 200 "success" for the CLI.
            events.Diagnostic(
                activitySource,
                "relay ended early (client disconnect or transport teardown).",
                ex);

            if (context.RequestAborted.IsCancellationRequested)
            {
                // Genuine client disconnect: nobody is listening, nothing to send.
            }
            else if (!context.Response.HasStarted)
            {
                // Upstream transport failure before anything was relayed: surface a retryable
                // gateway error instead of letting Kestrel finalize a default 200 empty response.
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
            }
            else
            {
                // Upstream died mid-stream with the CLI still connected: abort the connection so
                // the CLI sees a transport error (retryable), not a cleanly-terminated response
                // that is missing its final SSE events.
                context.Abort();
            }
        }
        finally
        {
            // Readers retain the spool before Record returns. A failed send still leaves
            // a record and cannot leak an upload reservation or pooled transform buffer.
            try
            {
                // A disconnected client still gets a capture.
                await Copies.WaitAsync(CancellationToken.None);
                try { exchanges.Record(recorder.Build()); }
                finally { Copies.Release(); }
            }
            catch (Exception ex)
            {
                events.Diagnostic(activitySource, "exchange log record failed.", ex);
            }
            finally
            {
                // The forwarded HttpContent reads straight out of the transform's pooled buffers,
                // so the lease outlives the upstream send and is only returned here.
                try { transformed?.BufferLease?.Dispose(); }
                finally { recorder.Spool?.Dispose(); }
            }
        }
    }

    private static Task RejectOversizedRequestAsync(
        HttpContext context, ExchangeRecorder recorder, int maxBytes, CancellationToken cancellationToken)
    {
        recorder.StatusCode = context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        context.Response.ContentType = "text/plain; charset=utf-8";
        return context.Response.WriteAsync(
            $"VibeRails: the request exceeds the local LLM proxy limit of {maxBytes / (1024 * 1024)} MiB. Compact the conversation or start a new session.",
            cancellationToken);
    }

    /// <summary>
    /// Streams the upstream response to the client and copies it into <paramref name="recorder"/> on
    /// the way past. The client write happens FIRST on every chunk, so capture can never delay a
    /// token reaching the TUI; a capture that outgrows its cap stops copying and lets the stream
    /// continue untouched.
    /// </summary>
    private static async Task TeeAsync(
        HttpResponseMessage upstreamResponse,
        Stream client,
        ExchangeRecorder recorder,
        CancellationToken cancellationToken)
    {
        await using var upstream = await upstreamResponse.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                var read = await upstream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                    return;

                await client.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                recorder.Response(buffer.AsSpan(0, read));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Accumulates one exchange. Deliberately dumb: it holds bytes and hands them over. Every
    /// decision about retention, redaction and storage belongs to the host's
    /// <see cref="ILlmProxyExchangeSink"/>, not to the relay.
    /// </summary>
    private sealed class ExchangeRecorder(string provider, HttpRequest request, string upstreamHost)
    {
        /// <summary>
        /// Cap on the retained copy of a response. The client always gets the whole thing; this
        /// only bounds how much of it one request can pin in memory on the relay's hot path, which
        /// an uncapped buffer would turn into an OOM vector under concurrency.
        /// </summary>
        internal const int MaxCapturedResponseBytes = 32 * 1024 * 1024;

        private readonly long _startedTicks = Stopwatch.GetTimestamp();
        private readonly string _method = request.Method;
        // Path only, never the query string — same rule the activity ping follows.
        private readonly string _path = request.Path.Value ?? "/";
        // Correlation metadata, not auth: the terminal session this request belongs to, or null when
        // the launching path predates the header. Trimmed so an empty value reads as absent.
        private readonly string? _sessionId = EmptyToNull(
            request.Headers[LlmProxyCodexConfig.TerminalSessionHeaderName].FirstOrDefault());
        private readonly MemoryStream _response = new();
        private byte[]? _requestBefore;
        private byte[]? _requestAfter;
        private bool _responseTruncated;

        internal SpoolBody? Spool { get; set; }
        internal ImageReport Image { get; set; } = new();
        internal int StatusCode { get; set; }
        internal string? ResponseMediaType { get; set; }

        /// <summary>
        /// Holds the original and forwarded bytes through capture. Passthrough shares one array.
        /// </summary>
        internal void Request(byte[] before, byte[] after)
        {
            _requestBefore = before;
            _requestAfter = after;
        }

        internal void Response(ReadOnlySpan<byte> chunk)
        {
            if (_responseTruncated)
                return;

            var room = MaxCapturedResponseBytes - (int)_response.Length;
            if (chunk.Length > room)
            {
                _response.Write(chunk[..Math.Max(room, 0)]);
                _responseTruncated = true;
                return;
            }

            _response.Write(chunk);
        }

        internal bool ResponseContains(string marker) =>
            _response.GetBuffer().AsSpan(0, (int)_response.Length).IndexOf(Encoding.UTF8.GetBytes(marker)) >= 0;

        internal void Report(ILlmProxyEventSink events, string activitySource, Uri target,
            HttpResponseMessage upstreamResponse, Minify.ToolOutputRewriteResult? savings)
        {
            // Only delivered requests are measured — a rejected one (4xx/5xx) never reaches the
            // model, so tallying it would overstate what we saved. Unrewritten-but-measured
            // requests report too (zero savings): the seen-vs-rewritten gap is the canary for an
            // upstream tool rename silently zeroing the feature.
            var measured = savings is not null
                && (int)upstreamResponse.StatusCode is >= 200 and < 300;
            if (measured)
            {
                events.SavingsMeasured(new LlmProxySavingsReport(
                    provider,
                    savings!.BytesBefore,
                    savings.BytesAfter,
                    savings.ToolResultsMinified,
                    savings.ToolResultsSeen,
                    savings.Transforms,
                    savings.Condensed));
            }

            // Display-only activity ping that lights the proxy indicator: never carries the query
            // string, request body, or local auth headers — only the method, upstream path, status,
            // and (when minified) the byte savings.
            var endpoint = target.GetLeftPart(UriPartial.Path);
            var status = ((int)upstreamResponse.StatusCode).ToString();
            long? textSaved = measured && savings!.Rewritten ? savings.BytesSaved : null;
            if (upstreamResponse.IsSuccessStatusCode && Image.BytesSaved > 0)
                events.TransferActivity(activitySource, _method, endpoint, status,
                    Image.BytesSaved + textSaved.GetValueOrDefault(), Image.BytesSaved);
            else
                events.ProxyActivity(activitySource, _method, endpoint, status, textSaved);
        }

        internal LlmProxyExchange Build()
        {
            var responseBytes = _response.GetBuffer();
            var responseLength = (int)_response.Length;
            var elapsedMs = (int)Stopwatch.GetElapsedTime(_startedTicks).TotalMilliseconds;
            // Read here, after the response has been relayed, so scanning a large body never delays
            // the upstream send, and after the clock stops, so the scan is not billed to the
            // exchange. The body as the CLI sent it: that is what the request asked for.
            var requested = Spool is null ? LlmRequestedModel.Read(_requestBefore)
                : LlmRequestedModel.Read(Spool.InspectionEnvelope.Span);
            var servedModel = LlmServedModel.Read(
                responseBytes.AsSpan(0, responseLength), ResponseMediaType, StatusCode);
            // Large passthrough requests share the same byte array. Decode them just once.
            var before = Encoding.UTF8.GetString(_requestBefore ?? []);
            var after = ReferenceEquals(_requestBefore, _requestAfter)
                ? before : Encoding.UTF8.GetString(_requestAfter ?? []);
            return new LlmProxyExchange(
                Guid.NewGuid(),
                provider,
                _method,
                _path,
                StatusCode,
                before,
                after,
                Encoding.UTF8.GetString(
                    responseBytes, 0, CompleteUtf8Length(responseBytes, responseLength)),
                _responseTruncated,
                elapsedMs,
                _sessionId,
                requested.Model,
                requested.ReasoningEffort,
                requested.ServiceTier,
                servedModel,
                upstreamHost)
            {
                Spool = Spool,
                Image = Image,
                CaptureIssue = _requestBefore is null && Spool is null ? "request incomplete; inspection skipped"
                    : Spool?.InspectionEnvelope.IsEmpty == true ? "model and tool attribution skipped; envelope too large" : null
            };
        }

        private static string? EmptyToNull(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        /// <summary>
        /// Drops an incomplete UTF-8 sequence from the end of a truncated capture. The byte cap
        /// falls wherever the chunk boundary puts it, and a body cut mid-codepoint would otherwise
        /// decode with a trailing replacement character that every later analysis has to know to
        /// ignore. Untruncated captures always end on a boundary and are returned unchanged.
        /// </summary>
        private static int CompleteUtf8Length(byte[] bytes, int length)
        {
            // Walk back over continuation bytes (10xxxxxx), at most the three a 4-byte sequence can
            // have, to find the lead byte of whatever the cut landed inside.
            var start = length - 1;
            while (start >= 0 && start > length - 4 && (bytes[start] & 0xC0) == 0x80)
                start--;

            if (start < 0)
                return length;

            var sequence = bytes[start] switch
            {
                < 0x80 => 1,
                >= 0xF0 => 4,
                >= 0xE0 => 3,
                >= 0xC0 => 2,
                // A stray continuation byte is not a lead byte, so this is not a clean cut we can
                // reason about. Leave the buffer alone rather than guess.
                _ => 0
            };

            return sequence == 0 || start + sequence <= length ? length : start;
        }
    }

    private static bool IsAuthenticated(HttpContext context, ILlmProxyAuthGate authGate) =>
        authGate.IsRequestAuthenticated(context);

    private static async Task<(HttpContent? Content, TransformedRequestBody? Transform)> PrepareAsync(
        HttpRequest request, ILlmProxyBodyTransform? transform, RequestPolicy policy, ILlmProxyEventSink events,
        ExchangeRecorder recorder, CancellationToken ct)
    {
        if (!RequestCanHaveBody(request))
        {
            recorder.Request([], []);
            return (null, null);
        }

        var (original, spool) = await SpoolBody.ReadAsync(request, policy.MaxBytes, ct);
        recorder.Spool = spool;
        if (spool is not null)
        {
            if (policy.Images) recorder.Image.Skip("request_limit");
            return (spool.Content(), null);
        }

        var bytes = original!;
        recorder.Request(bytes, bytes);
        if (transform is null || !OutboundImages.CanRewrite(request, transform.Provider))
            return (new ByteArrayContent(bytes), null);

        await Copies.WaitAsync(ct);
        try { return await RewriteAsync(request, transform, policy, events, recorder, bytes, ct); }
        finally { Copies.Release(); }
    }

    private static async Task<(HttpContent? Content, TransformedRequestBody? Transform)> RewriteAsync(
        HttpRequest request, ILlmProxyBodyTransform transform, RequestPolicy policy, ILlmProxyEventSink events,
        ExchangeRecorder recorder, byte[] bytes, CancellationToken ct)
    {
        var candidate = policy.Images
            ? OutboundImages.Rewrite(bytes, recorder.Image, ct, request.Headers[LlmProxyCodexConfig.TerminalSessionHeaderName].FirstOrDefault())
            : bytes;
        recorder.Request(bytes, candidate);
        // Eligibility always follows the CLI's bytes. Shortening a screenshot cannot enable a text edit.
        if (bytes.Length > Minify.CodexBodyTransform.MaxBufferedBodyBytes)
            return (new ByteArrayContent(candidate), null);

        var source = request.Body;
        var length = request.ContentLength;
        using var copy = new MemoryStream(candidate, writable: false);
        try
        {
            request.Body = copy;
            request.ContentLength = candidate.Length;
            var result = await transform.TryTransformAsync(request, events, ct);
            if (result is null) return (new ByteArrayContent(candidate), null);
            try
            {
                if (result.Savings?.Rewritten == true)
                    recorder.Request(bytes, await result.Content.ReadAsByteArrayAsync(ct));
                return (result.Content, result);
            }
            catch
            {
                result.Content.Dispose();
                result.BufferLease?.Dispose();
                throw;
            }
        }
        finally
        {
            request.Body = source;
            request.ContentLength = length;
        }
    }

    private static HttpRequestMessage CreateUpstreamRequest(
        HttpContext context, Uri target, HttpContent? body)
    {
        var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target);

        // Already sized by PrepareAsync, whether the saver rewrote it or not.
        // Content-Length is computed from the actual bytes, and Content-Type still flows in via the
        // header copy below.
        request.Content = body;

        foreach (var header in context.Request.Headers)
        {
            if (ShouldSkipRequestHeader(header.Key))
                continue;

            // Content-specific headers (e.g. Content-Type) are rejected by the request-header
            // collection, so they fall through onto the content headers instead.
            if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
        }

        return request;
    }

    private static void CopyResponseHeaders(HttpResponseMessage upstreamResponse, HttpResponse response)
    {
        CopyHeaders(upstreamResponse.Headers, response.Headers);
        CopyHeaders(upstreamResponse.Content.Headers, response.Headers);
        // Kestrel owns the client-facing framing; a forwarded chunked marker would collide with it.
        response.Headers.Remove("transfer-encoding");
    }

    private static void CopyHeaders(HttpHeaders source, IHeaderDictionary destination)
    {
        foreach (var header in source)
        {
            if (HopByHopHeaders.Contains(header.Key))
                continue;

            destination[header.Key] = header.Value.ToArray();
        }
    }

    // Kestrel knows definitively whether a body exists — including HTTP/2 requests, which can
    // carry one with neither Content-Length nor Transfer-Encoding. The header heuristic is only
    // the fallback for hosts (e.g. bare test contexts) that don't populate the feature.
    private static bool RequestCanHaveBody(HttpRequest request) =>
        request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody
        ?? (request.ContentLength.GetValueOrDefault() > 0
            || request.Headers.ContainsKey("Transfer-Encoding"));

    private static bool ShouldSkipRequestHeader(string headerName) =>
        HopByHopHeaders.Contains(headerName)
        || LocalOnlyHeaders.Contains(headerName)
        || headerName.Equals(AcceptEncodingHeader, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A Warning the relay logs when an upstream answers <paramref name="StatusCode"/> with a body
/// containing <paramref name="BodyMarker"/>: a known misconfiguration whose fix is a setting the
/// message names. Detection only; the response reaches the CLI unchanged.
/// </summary>
internal sealed record LlmProxyRejectionHint(int StatusCode, string BodyMarker, string Message);
