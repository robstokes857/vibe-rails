using System.Net;
using System.Net.Http.Json;
using System.Text;
using Serilog.Events;
using VibeRails.Services.Board.Research;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services.Board;

public sealed partial class BoardResearchClientTests
{
    // Owner decision (VIBE-402): research requests and responses are logged with their bodies; the key never is.
    [Fact]
    public async Task StepLogsTheRequestAndResponseBodiesButNeverTheKey()
    {
        var lines = new List<(LogEventLevel Level, string Line)>();
        using var handler = new Handler(_ => new(HttpStatusCode.GatewayTimeout)
        { Content = new StringContent("<html>via_upstream (503 -)</html>", Encoding.UTF8, "text/html") });
        using var http = new HttpClient(handler);
        var client = new BoardResearchClient(http, () => new Settings { RemoteAccess = true, ApiKey = "test-only-secret-key" },
            new HostedAccountKeys(directory), log: (level, line) => lines.Add((level, line)));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.StepAsync(client.AccountFingerprint()!, Request, Ct));

        Assert.Contains("HTTP 504", error.Message);
        var request = Assert.Single(lines, l => l.Line.StartsWith("[BoardResearch] Request POST https://viberails.ai/api/v1/board-research/step", StringComparison.Ordinal));
        Assert.Contains("\"key\":\"VB-ABCDE-1\"", request.Line);
        Assert.Contains("\"description\":\"Details\"", request.Line);
        var response = Assert.Single(lines, l => l.Line.StartsWith("[BoardResearch] Response 504 GatewayTimeout", StringComparison.Ordinal));
        Assert.Equal(LogEventLevel.Warning, response.Level);
        Assert.Contains("text/html", response.Line);
        Assert.Contains("<html>via_upstream (503 -)</html>", response.Line);
        Assert.DoesNotContain(lines, l => l.Line.Contains("test-only-secret-key", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SuccessfulStepLogsTheResponseBodyAtInformation()
    {
        var lines = new List<(LogEventLevel Level, string Line)>();
        using var handler = new Handler(_ => new(HttpStatusCode.OK) { Content = JsonContent.Create(new ResearchResponse([], "Logged brief", 10, 2)) });
        using var http = new HttpClient(handler);
        var client = new BoardResearchClient(http, () => new Settings { RemoteAccess = true, ApiKey = "test-only-key" },
            new HostedAccountKeys(directory), log: (level, line) => lines.Add((level, line)));

        Assert.Equal("Logged brief", (await client.StepAsync(client.AccountFingerprint()!, Request, Ct)).Brief);

        var response = Assert.Single(lines, l => l.Line.StartsWith("[BoardResearch] Response 200 OK", StringComparison.Ordinal));
        Assert.Equal(LogEventLevel.Information, response.Level);
        Assert.Contains("\"brief\":\"Logged brief\"", response.Line);
    }

    [Fact]
    public async Task AvailabilityLogsTheCheckTheResultAndLaterCacheHits()
    {
        var lines = new List<(LogEventLevel Level, string Line)>();
        using var handler = new Handler(_ => new(HttpStatusCode.Unauthorized)
        { Content = new StringContent("{\"code\":\"invalid_key\"}", Encoding.UTF8, "application/json") });
        using var http = new HttpClient(handler);
        var client = new BoardResearchClient(http, () => new Settings { RemoteAccess = true, ApiKey = "test-only-secret-key" },
            new HostedAccountKeys(directory), log: (level, line) => lines.Add((level, line)));
        var account = client.AccountFingerprint()!;

        Assert.False(await client.IsEnabledAsync(account, Ct));
        Assert.False(await client.IsEnabledAsync(account, Ct));

        Assert.Equal(1, handler.Calls);
        Assert.Contains(lines, l => l.Line == "[BoardResearch] Request GET https://viberails.ai/private/api/v1/board-research/check (no body)");
        var response = Assert.Single(lines, l => l.Line.StartsWith("[BoardResearch] Response 401 Unauthorized", StringComparison.Ordinal));
        Assert.Contains("{\"code\":\"invalid_key\"}", response.Line);
        Assert.Contains(lines, l => l.Level == LogEventLevel.Warning && l.Line.StartsWith("[BoardResearch] Availability check result: not enabled", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Line.StartsWith("[BoardResearch] Availability from the cached check: not enabled", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Line.Contains("test-only-secret-key", StringComparison.Ordinal));
    }
}
