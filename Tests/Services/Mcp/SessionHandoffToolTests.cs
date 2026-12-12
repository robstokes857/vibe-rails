using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using VibeRails.Auth;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Middleware;
using VibeRails.Routes;
using VibeRails.Services.AgentTools;
using VibeRails.Services.Mcp;
using VibeRails.Services.Mcp.Tools;
using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Services.Mcp;

public sealed class SessionHandoffToolTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ToolReadsOnlyItsBoundSessionAndReassemblesOriginalUnicodeTextAcrossPages()
    {
        var id = Guid.NewGuid().ToString();
        var other = Guid.NewGuid().ToString();
        var text = new string('a', 11_999) + "😀\r\nHello\n" + new string('界', 7_900) + "  ";
        var sessions = new Mock<ISessionStore>(MockBehavior.Strict);
        sessions.Setup(s => s.GetSessionHandoffAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(text);
        sessions.Setup(s => s.GetSessionHandoffAsync(other, It.IsAny<CancellationToken>())).ReturnsAsync((string?)null);
        var auth = new AuthService();
        var credentials = new AgentCredentialService();
        var contact = credentials.ForTools("tab-a");
        credentials.BindSession("tab-a", id);
        var second = credentials.ForTools("tab-b");
        credentials.BindSession("tab-b", other);
        var host = new Mock<ITerminalTabHostService>();
        host.Setup(h => h.ListTabsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([
            new TerminalTabStatusResponse("tab-a", DateTime.UtcNow, true, id),
            new TerminalTabStatusResponse("tab-b", DateTime.UtcNow, true, other)]);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IAuthService>(auth);
        builder.Services.AddSingleton(credentials);
        builder.Services.AddSingleton(host.Object);
        builder.Services.AddSingleton(sessions.Object);
        builder.Services.AddSessionHandoffMcp();
        await using var app = builder.Build();
        app.UseMiddleware<CookieAuthMiddleware>();
        SessionHandoffRoutes.Map(app);
        await app.StartAsync(Ct);
        try
        {
            var origin = app.Urls.Single();
            using var http = new HttpClient { BaseAddress = new Uri(origin) };
            async Task<HttpStatusCode> Get(string? session, string? tab, string query = "")
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/session-handoff" + query);
                if (session is not null) request.Headers.Add("viberails_session", session);
                if (tab is not null) request.Headers.Add("viberails_tab", tab);
                using var response = await http.SendAsync(request, Ct);
                if (response.IsSuccessStatusCode) Assert.True(response.Headers.CacheControl?.NoStore);
                return response.StatusCode;
            }

            Assert.Equal(HttpStatusCode.Unauthorized, await Get(null, null));
            Assert.Equal(HttpStatusCode.Unauthorized, await Get(contact.Session, null));
            Assert.Equal(HttpStatusCode.Unauthorized, await Get(null, contact.Tab));
            Assert.Equal(HttpStatusCode.Unauthorized, await Get(contact.Session, second.Tab));
            Assert.Equal(HttpStatusCode.Unauthorized, await Get(credentials.ProxyContact.Session, credentials.ProxyContact.Tab));
            Assert.Equal(HttpStatusCode.Forbidden, await Get(auth.GetInstanceToken(), auth.GetTabToken()));
            sessions.VerifyNoOtherCalls();
            Assert.Equal(HttpStatusCode.NoContent, await Get(second.Session, second.Tab, $"?sessionId={id}"));
            Assert.Equal(HttpStatusCode.OK, await Get(contact.Session, contact.Tab, $"?sessionId={other}"));
            Assert.Equal(HttpStatusCode.BadRequest, await Get(contact.Session, contact.Tab, "?offset=-1"));
            Assert.Equal(HttpStatusCode.BadRequest, await Get(contact.Session, contact.Tab, "?offset=12000"));
            Assert.Equal(HttpStatusCode.BadRequest, await Get(contact.Session, contact.Tab, "?offset=2147483647"));

            var tool = new SessionHandoffTool(app.Services.GetRequiredService<IHttpClientFactory>(), key => key switch
            {
                LocalToolApiContext.ApiBaseUrlVariable => origin,
                LocalToolApiContext.CurrentSessionIdVariable => id,
                LocalToolApiContext.SessionTokenVariable => contact.Session,
                LocalToolApiContext.TabTokenVariable => contact.Tab,
                _ => null
            });
            var first = (await tool.GetSessionHandoff(cancellationToken: Ct)).Split('\n', 2);
            Assert.Contains("offset=11999", first[0]);
            var last = (await tool.GetSessionHandoff(11_999, Ct)).Split('\n', 2);
            Assert.DoesNotContain("offset=", last[0]);
            Assert.Equal(text, first[1] + last[1]);
            credentials.Revoke("tab-a");
            Assert.Contains("HTTP 401", await tool.GetSessionHandoff(cancellationToken: Ct));
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData("https://example.com", 0)]
    [InlineData("file:///local", 0)]
    [InlineData("http://localhost:3000", -1)]
    public async Task InvalidOriginsAndOffsetsNeverSend(string origin, int offset)
    {
        var clients = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        var tool = new SessionHandoffTool(clients.Object, key => key == LocalToolApiContext.ApiBaseUrlVariable
            ? origin : Guid.NewGuid().ToString());
        Assert.StartsWith("FAIL:", await tool.GetSessionHandoff(offset, Ct));
        clients.VerifyNoOtherCalls();
    }
}
