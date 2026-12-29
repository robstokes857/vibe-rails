using System.Net;
using System.Security.Cryptography;
using Tests.TokenSaver;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using TokenSaver;
using TokenSaver.Minify;
using TokenSaver.Pipeline;
using VibeRails.Auth;
using VibeRails.DTOs;
using VibeRails.Interfaces;
using VibeRails.Services;
using VibeRails.Services.LlmProxy;
using VibeRails.Utils;
using Xunit;

namespace Tests.Routes;

public class LlmProxyRoutesTests
{
    private const string SessionToken = "test-session-token";
    private const string TabToken = "test-tab-token";

    // ONE client for every test in this class: a per-test HttpClient leaves its sockets in
    // TIME_WAIT after dispose, and enough of those clogs the machine's ephemeral TCP ports.
    private static readonly HttpClient SharedClient = new();

    [Fact]
    public void BuildOpenAiUri_SubscriptionModeMirrorsChatGptCodexPath()
    {
        var request = CreateRequest(
            "/llm/openai/backend-api/codex/responses",
            "?conversation_mode=default");

        var target = LlmProxyRoutes.BuildOpenAiUri(
            request,
            CodexLlmProxySettings.ModeSubscription);

        Assert.Equal(
            "https://chatgpt.com/backend-api/codex/responses?conversation_mode=default",
            target.AbsoluteUri);
    }

    [Fact]
    public void BuildOpenAiUri_ApiModeMirrorsOpenAiV1Path()
    {
        var request = CreateRequest("/llm/openai/v1/responses", "?stream=true");

        var target = LlmProxyRoutes.BuildOpenAiUri(request, CodexLlmProxySettings.ModeApi);

        Assert.Equal("https://api.openai.com/v1/responses?stream=true", target.AbsoluteUri);
    }

    [Theory]
    [InlineData("/llm/openai/backend-api/codex/responses", "api", "https://chatgpt.com/backend-api/codex/responses")]
    [InlineData("/llm/openai/v1/responses", "subscription", "https://api.openai.com/v1/responses")]
    [InlineData("/llm/openai/models", "api", "https://api.openai.com/models")]
    [InlineData("/llm/openai/models", "subscription", "https://chatgpt.com/models")]
    public void BuildOpenAiUri_TheRequestPathPicksTheHostAfterTheModeChanges(string path, string mode, string expected)
    {
        // A terminal launched in ChatGPT mode keeps posting to backend-api/codex after a gateway
        // credential switches the mode to api (and back): it must keep reaching chatgpt.com.
        var target = LlmProxyRoutes.BuildOpenAiUri(CreateRequest(path, ""), mode);

        Assert.Equal(expected, target.AbsoluteUri);
    }

    [Fact]
    public async Task OpenAiProxy_AuthenticatedEnabledRelay_PublishesSanitizedProxyActivity()
    {
        var result = await SendThroughProxyAsync(
            enabled: true,
            authenticated: true,
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal("relay-ok", result.ResponseBody);
        Assert.Equal(1, result.UpstreamCallCount);
        Assert.Equal(
            "https://api.openai.com/v1/responses?api_key=query-secret",
            result.UpstreamUri?.AbsoluteUri);

        // Exchange logging is a proxy invariant, including when the token saver is off (the
        // helper's default). It has no settings gate.
        var exchange = Assert.Single(result.Exchanges);
        Assert.Equal("openai", exchange.Provider);
        Assert.Equal("/llm/openai/v1/responses", exchange.Path);
        Assert.Equal(200, exchange.StatusCode);
        Assert.Equal("relay-ok", exchange.Response);
        // The body names no model, effort or tier, so none is recorded.
        Assert.Null(exchange.Model);
        Assert.Null(exchange.ReasoningEffort);
        Assert.Null(exchange.ServiceTier);
        Assert.Null(exchange.ServedModel);

        var appEvent = Assert.Single(result.Events);
        Assert.Equal("proxy_activity", appEvent.Type);
        Assert.Equal("Codex proxy", appEvent.Payload.GetProperty("source").GetString());
        Assert.Equal("POST", appEvent.Payload.GetProperty("label").GetString());
        Assert.Equal(
            "https://api.openai.com/v1/responses",
            appEvent.Payload.GetProperty("target").GetString());
        Assert.Equal("200", appEvent.Payload.GetProperty("status").GetString());

        var eventJson = appEvent.Payload.GetRawText();
        Assert.DoesNotContain("query-secret", eventJson);
        Assert.DoesNotContain(SessionToken, eventJson);
        Assert.DoesNotContain(TabToken, eventJson);
        Assert.DoesNotContain("cookie-secret", eventJson);
        Assert.DoesNotContain("upstream-auth-secret", eventJson);
        Assert.DoesNotContain("body-secret", eventJson);
    }

    [Theory]
    [InlineData(true, false, HttpStatusCode.Unauthorized)]
    [InlineData(false, true, HttpStatusCode.NotFound)]
    [InlineData(false, false, HttpStatusCode.Unauthorized)]
    public async Task OpenAiProxy_RejectedOrDisabledRequest_DoesNotPublishActivity(
        bool enabled,
        bool authenticated,
        HttpStatusCode expectedStatus)
    {
        var result = await SendThroughProxyAsync(
            enabled,
            authenticated,
            TestContext.Current.CancellationToken);

        Assert.Equal(expectedStatus, result.StatusCode);
        Assert.Equal(0, result.UpstreamCallCount);
        Assert.Empty(result.Events);
    }

    [Fact]
    public async Task OpenAiProxy_LargeScreenshotHistory_PassesKestrelsDefaultLimitIntact()
    {
        // Exercise the real Kestrel listener. DefaultHttpContext has no 30,000,000-byte cap.
        var body = new byte[30_000_001];
        body.AsSpan().Fill((byte)'A');
        "{\"model\":\"large-request\",\"input\":\"data:image/png;base64,"u8.CopyTo(body);
        "\"}"u8.CopyTo(body.AsSpan(^2));
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var result = await SendThroughProxyAsync(
            enabled: true, authenticated: true, TestContext.Current.CancellationToken,
            tokenSaverEnabled: true, tokenSaverFlags: MinifyFlags.Default, requestContent: content);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.True(body.AsSpan().SequenceEqual(result.UpstreamBody));
        var exchange = Assert.Single(result.Exchanges);
        Assert.Equal("large-request", exchange.Model);
        Assert.Equal(body.Length, exchange.RequestBefore.Length);
        Assert.Equal(exchange.RequestBefore, exchange.RequestAfter);
        Assert.Empty(result.SavingsRecords);
    }

    [Theory]
    [InlineData(true, HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    public async Task OpenAiProxy_OversizedRequest_ChecksAuthThenRejectsBeforeUpload(
        bool authenticated, HttpStatusCode expected)
    {
        // Expect: 100-continue lets the CLI receive the rejection without uploading 100 MiB.
        using var content = new ByteArrayContent([]);
        content.Headers.ContentLength = 100L * 1024 * 1024 + 1;
        var result = await SendThroughProxyAsync(
            enabled: true, authenticated, TestContext.Current.CancellationToken,
            requestContent: content);

        Assert.Equal(expected, result.StatusCode);
        Assert.Equal(0, result.UpstreamCallCount);
        Assert.Empty(result.Events);
        if (!authenticated)
        {
            Assert.Empty(result.Exchanges);
            Assert.DoesNotContain("100 MiB", result.ResponseBody);
            return;
        }

        Assert.Contains("100 MiB", result.ResponseBody);
        Assert.Equal(413, Assert.Single(result.Exchanges).StatusCode);
    }

    [Fact]
    public async Task OpenAiProxy_ChunkedUploadExceedsLimitDuringSend_ReturnsLocal413()
    {
        using var content = new ChunkedUpload();
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var result = await SendThroughProxyAsync(
            enabled: true, authenticated: true, TestContext.Current.CancellationToken,
            tokenSaverEnabled: true, tokenSaverFlags: MinifyFlags.Default, requestContent: content);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, result.StatusCode);
        Assert.Contains("100 MiB", result.ResponseBody);
        Assert.Equal(0, result.UpstreamCallCount); // A rejected chunked upload never reaches the provider.
        Assert.Empty(result.Events);
        Assert.Equal(413, Assert.Single(result.Exchanges).StatusCode);
    }

    [Fact]
    public async Task OpenAiProxy_Provider413_PreservesProvidersMessage()
    {
        var result = await SendThroughProxyAsync(
            enabled: true, authenticated: true, TestContext.Current.CancellationToken,
            upstreamBody: "Provider upload limit", upstreamStatus: HttpStatusCode.RequestEntityTooLarge);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, result.StatusCode);
        Assert.Equal("Provider upload limit", result.ResponseBody);
        Assert.Equal(413, Assert.Single(result.Exchanges).StatusCode);
    }

    [Fact]
    public async Task OpenAiProxy_UpstreamBodyFaultsBeforeFirstByte_Returns502NotFabricated200()
    {
        // The upstream returned 200 headers but its body died before the first relayed byte. The
        // client is still connected, nothing was flushed — the CLI must see a retryable gateway
        // error, never a cleanly-terminated empty "success" (adversarial-review finding,
        // 2026-07-12). No unhandled 500 either. The activity ping precedes the body copy, so it
        // still fires.
        var result = await SendThroughProxyAsync(
            enabled: true,
            authenticated: true,
            TestContext.Current.CancellationToken,
            faultResponseBody: true);

        Assert.Equal(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.Equal(1, result.UpstreamCallCount);
        Assert.Single(result.Events);
    }

    [Fact]
    public async Task OpenAiProxy_UpstreamDiesDuringSend_Returns502AndNoActivityPing()
    {
        // A post-connect transport failure (e.g. NAT/LB reset while uploading the body or awaiting
        // headers) surfaces as HttpRequestException { InnerException: IOException } — the same
        // shape as a client disconnect. With the client still connected, the relay must answer
        // 502, not let Kestrel finalize a default empty 200.
        var result = await SendThroughProxyAsync(
            enabled: true,
            authenticated: true,
            TestContext.Current.CancellationToken,
            failSendWithTransportError: true);

        Assert.Equal(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.Equal(1, result.UpstreamCallCount);
        Assert.Empty(result.Events); // the ping only fires for requests that reached the upstream
    }

    [Fact]
    public async Task OpenAiProxy_TokenSaverRewritesCodexShellOutputBeforeForwarding()
    {
        const string body = """
            {"model":"gpt-5.5-codex","input":[
              {"type":"function_call","name":"shell_command","call_id":"c1","arguments":"{}"},
              {"type":"function_call_output","call_id":"c1","output":"\u001b[31mred\u001b[0m  \r\n"}
            ]}
            """;

        var result = await SendThroughProxyAsync(
            enabled: true,
            authenticated: true,
            TestContext.Current.CancellationToken,
            requestBody: body,
            tokenSaverEnabled: true,
            tokenSaverFlags: MinifyFlags.Default);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        using var upstream = System.Text.Json.JsonDocument.Parse(result.UpstreamBody);
        Assert.Equal(
            "red",
            upstream.RootElement.GetProperty("input")[1].GetProperty("output").GetString());

        var record = Assert.Single(result.SavingsRecords);
        Assert.Equal("openai", record.Provider);
        Assert.True(record.BytesBefore > record.BytesAfter);

        var ping = Assert.Single(result.Events);
        Assert.Equal(record.BytesBefore - record.BytesAfter,
            ping.Payload.GetProperty("bytesSaved").GetInt64());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAiProxy_RecordsRequestedModelEffortTierAndServedModel(bool tokenSaverEnabled)
    {
        // Codex fast mode adds service_tier "priority". Both relay paths record it: the passthrough
        // buffer when the saver is off, and the transform's original body when it is on.
        const string body = """
            {"model":"gpt-6.1-sol","stream":true,"service_tier":"priority","input":[
              {"type":"function_call","name":"shell_command","call_id":"c1","arguments":"{}"},
              {"type":"function_call_output","call_id":"c1","output":"ok"}
            ],"reasoning":{"effort":"xhigh","context":"all_turns"},"store":false}
            """;
        const string responseBody = "event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"model\":\"gpt-6.1-sol-20261013\"}}\n\n";

        var result = await SendThroughProxyAsync(
            enabled: true,
            authenticated: true,
            TestContext.Current.CancellationToken,
            requestBody: body,
            tokenSaverEnabled: tokenSaverEnabled,
            tokenSaverFlags: MinifyFlags.Default,
            upstreamBody: responseBody,
            upstreamMediaType: "text/event-stream");

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(tokenSaverEnabled, result.SavingsRecords.Count == 1);
        var exchange = Assert.Single(result.Exchanges);
        Assert.Equal("gpt-6.1-sol", exchange.Model);
        Assert.Equal("xhigh", exchange.ReasoningEffort);
        Assert.Equal("priority", exchange.ServiceTier);
        Assert.Equal("gpt-6.1-sol-20261013", exchange.ServedModel);
        Assert.Equal(responseBody, exchange.Response);
        Assert.Equal(responseBody, result.ResponseBody);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "gpt-served")]
    [InlineData(HttpStatusCode.BadRequest, null)]
    public async Task OpenAiProxy_JsonResponseRecordsServedModelOnlyOnSuccess(HttpStatusCode status, string? expectedServed)
    {
        var result = await SendThroughProxyAsync(
            enabled: true, authenticated: true, TestContext.Current.CancellationToken,
            requestBody: "{\"model\":\"codex-auto-review\"}",
            upstreamBody: "{\"model\":\"gpt-served\"}", upstreamMediaType: "application/json",
            upstreamStatus: status);

        Assert.Equal(status, result.StatusCode);
        var exchange = Assert.Single(result.Exchanges);
        Assert.Equal("codex-auto-review", exchange.Model);
        Assert.Equal(expectedServed, exchange.ServedModel);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task ImageAndTextMetersAreIndependent(bool saver, bool imageFlag, bool aboveTextLimit)
    {
        using var server = new FlagServer(false, imageFlag);
        const string shell = """
            ,{"type":"function_call","name":"shell_command","call_id":"c1","arguments":"{}"},
            {"type":"function_call_output","call_id":"c1","output":"\u001b[31mred\u001b[0m  \r\n"}
            """;
        var url = "data:image/png;base64," + Convert.ToBase64String(OutboundImagesTests.Fixture(true));
        var body = OutboundImagesTests.Request(url, extra: shell);
        if (aboveTextLimit) body = body.PadRight(10 * 1024 * 1024 + 1);
        var result = await SendThroughProxyAsync(true, true, TestContext.Current.CancellationToken,
            requestBody: body, tokenSaverEnabled: saver, tokenSaverFlags: MinifyFlags.Default, flags: server.Client());
        var exchange = Assert.Single(result.Exchanges);
        Assert.Equal(body, exchange.RequestBefore);
        Assert.Equal(Encoding.UTF8.GetString(result.UpstreamBody), exchange.RequestAfter);
        Assert.Equal(saver ? 1 : 0, server.ImageCalls);
        Assert.Equal(saver && imageFlag ? 1 : 0, exchange.Image.Resized);
        Assert.Equal(exchange.Image.BytesSaved, Assert.Single(result.Events).Payload.GetProperty("imageBytesSaved").GetInt64());
        if (aboveTextLimit || !saver)
        {
            Assert.Empty(result.SavingsRecords);
            Assert.Equal(exchange.Image.BytesSaved, exchange.RequestBytesSaved);
        }
        else
        {
            var record = Assert.Single(result.SavingsRecords);
            Assert.True(record.BytesBefore > record.BytesAfter);
            Assert.Equal(record.BytesBefore - record.BytesAfter + exchange.Image.BytesSaved, exchange.RequestBytesSaved);
        }
    }

    private static HttpRequest CreateRequest(string path, string query)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        return context.Request;
    }

    private static async Task<ProxyResult> SendThroughProxyAsync(
        bool enabled,
        bool authenticated,
        CancellationToken cancellationToken,
        bool faultResponseBody = false,
        bool failSendWithTransportError = false,
        string requestBody = "{\"input\":\"body-secret\"}",
        bool tokenSaverEnabled = false,
        MinifyFlags tokenSaverFlags = default,
        CondenseOptions tokenSaverCondense = default,
        string upstreamBody = "relay-ok",
        string upstreamMediaType = "text/plain",
        HttpStatusCode upstreamStatus = HttpStatusCode.OK,
        HttpContent? requestContent = null, DesktopFlags? flags = null)
    {
        // Port 0 = kernel-assigned: two Kestrel-hosted test classes running in parallel can race a
        // find-then-rebind port picker, so bind ephemeral and read the real address after start.
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        if (flags is not null) builder.Services.AddSingleton(flags);
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var authService = new Mock<IAuthService>(MockBehavior.Strict);
        authService.Setup(service => service.ValidateToken(SessionToken)).Returns(authenticated);
        authService.Setup(service => service.ValidateTabToken(TabToken)).Returns(authenticated);

        var eventBus = new AppEventBus();
        var events = new List<AppEvent>();
        using var subscription = eventBus.Subscribe(events.Add);
        var upstreamHandler = new RecordingUpstreamHandler(
            faultResponseBody, failSendWithTransportError, upstreamBody, upstreamMediaType, upstreamStatus);
        using var clientFactory = new StubHttpClientFactory(upstreamHandler);

        // The proxy resolves the library's seam interfaces; register the REAL host adapters over
        // the mocked auth service and real event bus so the tests also cover the adapter path
        // (including the payload sanitization asserted below).
        builder.Services.AddSingleton<ILlmProxyAuthGate>(new LlmProxyAuthGateAdapter(authService.Object));
        var savingsStore = new StubTokenSavingsStore();
        var exchanges = new RecordingExchangeSink();
        builder.Services.AddSingleton<ILlmProxyEventSink>(
            new LlmProxyEventSinkAdapter(eventBus, savingsStore));
        builder.Services.AddSingleton<ILlmProxyExchangeSink>(exchanges);
        builder.Services.AddSingleton<IHttpClientFactory>(clientFactory);
        builder.Services.AddSingleton<ILlmProxySettingsService>(
            new StubProxySettingsService(new LlmProxySettings(
                CodexLlmProxyEnabled: enabled,
                CodexLlmProxyMode: CodexLlmProxySettings.ModeApi,
                ClaudeLlmProxyEnabled: false,
                CodexTokenSaverEnabled: tokenSaverEnabled,
                TokenSaverPlan: CompressionPlan.FromLegacy(
                    tokenSaverFlags,
                    tokenSaverCondense,
                    codexAllowlist: CodexResponsesRewriter.DefaultToolAllowlist))));

        await using var app = builder.Build();
        LlmProxyRoutes.Map(app);
        await app.StartAsync(cancellationToken);

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                new Uri(new Uri(app.Urls.First()), "/llm/openai/v1/responses?api_key=query-secret"));
            request.Headers.TryAddWithoutValidation(LlmProxyCodexConfig.SessionHeaderName, SessionToken);
            request.Headers.TryAddWithoutValidation(LlmProxyCodexConfig.TabHeaderName, TabToken);
            request.Headers.TryAddWithoutValidation("Cookie", "session=cookie-secret");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "upstream-auth-secret");
            request.Content = requestContent ?? new StringContent(requestBody, Encoding.UTF8, "application/json");
            if (requestContent is not null)
                request.Headers.ExpectContinue = true;

            using var response = await SharedClient.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            return new ProxyResult(
                response.StatusCode,
                responseBody,
                upstreamHandler.CallCount,
                upstreamHandler.RequestUri,
                upstreamHandler.RequestBody,
                [.. savingsStore.Records],
                [.. exchanges.Records],
                exchanges.SpoolBytes,
                [.. events]);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }
    }

    private sealed record ProxyResult(
        HttpStatusCode StatusCode,
        string ResponseBody,
        int UpstreamCallCount,
        Uri? UpstreamUri,
        byte[] UpstreamBody,
        List<(string Provider, int BytesBefore, int BytesAfter)> SavingsRecords,
        List<LlmProxyExchange> Exchanges,
        long? SpoolBytes,
        List<AppEvent> Events);

    private sealed class StubProxySettingsService(LlmProxySettings settings)
        : ILlmProxySettingsService
    {
        public LlmProxySettings GetSettings() => settings;
    }

    private sealed class RecordingExchangeSink : ILlmProxyExchangeSink
    {
        public List<LlmProxyExchange> Records { get; } = [];
        public long? SpoolBytes { get; private set; }

        public void Record(LlmProxyExchange exchange)
        {
            // The last reader releases the delete-on-close file before the test receives the result.
            SpoolBytes = exchange.Spool?.Length;
            Records.Add(exchange);
        }
    }

    // Keeps the sink adapter off the real state.db: these tests assert relay/event behavior, not
    // the tally. The recorded values are exposed for tests that do assert savings reporting.
    private sealed class StubTokenSavingsStore : VibeRails.DB.ITokenSavingsStore
    {
        public readonly List<(string Provider, int BytesBefore, int BytesAfter)> Records = [];

        public void Record(string provider, int bytesBefore, int bytesAfter) =>
            Records.Add((provider, bytesBefore, bytesAfter));

        public VibeRails.DB.TokenSavingsTotals GetTotals()
        {
            long before = 0, after = 0;
            foreach (var (_, b, a) in Records)
            {
                before += b;
                after += a;
            }

            // Every window reports the same savings; these tests only assert the totals reach pings.
            return new VibeRails.DB.TokenSavingsTotals(before, after, before - after, before, after);
        }

        public Task RefreshAsync() => Task.CompletedTask;
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory, IDisposable
    {
        private readonly HttpClient _client;

        public StubHttpClientFactory(HttpMessageHandler handler)
        {
            _client = new HttpClient(handler);
        }

        public HttpClient CreateClient(string name) => _client;

        public void Dispose() => _client.Dispose();
    }

    private sealed class RecordingUpstreamHandler(
        bool faultResponseBody = false,
        bool failSendWithTransportError = false,
        string responseBody = "relay-ok",
        string mediaType = "text/plain",
        HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public Uri? RequestUri { get; private set; }
        public byte[] RequestBody { get; private set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount += 1;
            RequestUri = request.RequestUri;
            if (request.Content?.Headers.ContentLength > SpoolBody.MemoryLimit)
            {
                using var sha = SHA256.Create();
                using var sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
                await request.Content.CopyToAsync(sink, cancellationToken);
                await sink.FlushFinalBlockAsync(cancellationToken);
                RequestBody = sha.Hash!;
            }
            else if (request.Content is StreamContent streamed)
                await streamed.CopyToAsync(Stream.Null, cancellationToken);
            else if (request.Content is not null)
                RequestBody = await request.Content.ReadAsByteArrayAsync(cancellationToken);

            // The shape SocketsHttpHandler throws for a post-connect transport failure (reset
            // while uploading the body / awaiting headers): HttpRequestException wrapping IO.
            if (failSendWithTransportError)
                throw new HttpRequestException(
                    "simulated upstream reset", new IOException("connection reset by peer"));

            return new HttpResponseMessage(status)
            {
                Content = faultResponseBody
                    ? new ThrowingContent()
                    : new StringContent(responseBody, Encoding.UTF8, mediaType)
            };
        }
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(100, true)]
    [InlineData(500, false)]
    [InlineData(500, true)]
    public async Task KestrelChecksExactLimitAndOneByteOver(int mib, bool chunked)
    {
        using var handler = new FlagServer(mib == 500, false);
        var flags = handler.Client();
        int limit = mib * 1024 * 1024;
        using var exact = new SizedUpload(limit, chunked);
        using var over = new SizedUpload(limit + 1, chunked);
        var ct = TestContext.Current.CancellationToken;
        var results = await Task.WhenAll(new[] { exact, over }.Select(content =>
            SendThroughProxyAsync(true, true, ct, tokenSaverEnabled: true, tokenSaverFlags: MinifyFlags.Default,
                requestContent: content, flags: flags)));
        Assert.Equal(HttpStatusCode.OK, results[0].StatusCode);
        Assert.Equal(exact.Hash, results[0].UpstreamBody);
        Assert.Equal((long)limit, results[0].SpoolBytes);
        var spool = Assert.IsType<SpoolBody>(Assert.Single(results[0].Exchanges).Spool);
        Assert.True(spool.Released);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, results[1].StatusCode);
        Assert.Contains($"{mib} MiB", results[1].ResponseBody);
        Assert.Contains("Compact", results[1].ResponseBody);
        Assert.Equal(0, results[1].UpstreamCallCount);
        Assert.Equal(413, Assert.Single(results[1].Exchanges).StatusCode);
        Assert.Null(results[1].SpoolBytes);
        Assert.Equal(1, handler.SizeCalls);
        TestContext.Current.TestOutputHelper!.WriteLine($"Peak process working set {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 / 1048576} MiB");
    }

    [Fact]
    public async Task ProviderFailureReleasesCompletedUpload()
    {
        using var content = new SizedUpload(SpoolBody.MemoryLimit + 1, chunked: false);
        var result = await SendThroughProxyAsync(true, true, TestContext.Current.CancellationToken,
            failSendWithTransportError: true, requestContent: content);
        Assert.Equal(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.True(Assert.Single(result.Exchanges).Spool!.Released);
    }

    private sealed class SizedUpload(int bytes, bool chunked) : HttpContent
    {
        public byte[]? Hash { get; private set; }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var block = new byte[64 * 1024];
            new Random(421).NextBytes(block);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int remaining = bytes; remaining > 0; remaining -= block.Length)
            {
                int count = Math.Min(remaining, block.Length);
                block[0]++;
                hash.AppendData(block, 0, count);
                await stream.WriteAsync(block.AsMemory(0, count));
            }
            Hash = hash.GetHashAndReset();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes;
            return !chunked;
        }
    }

    // Cross the ceiling on a real chunked connection without allocating a 100 MiB fixture.
    private sealed class ChunkedUpload : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var block = new byte[64 * 1024];
            for (int remaining = 100 * 1024 * 1024; remaining > 0; remaining -= block.Length)
                await stream.WriteAsync(block);
            await stream.WriteAsync(block.AsMemory(0, 1));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    // Response body that faults as it is copied — the shape of a mid-stream transport teardown (the
    // CLI closing its SSE connection), where the aborted socket read surfaces as an IOException out
    // of CopyToAsync. Lets the test drive the proxy's disconnect-tolerant streaming path.
    private sealed class ThrowingContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new IOException("simulated mid-stream transport teardown");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
