using System.Net;
using Microsoft.Extensions.DependencyInjection;
using VibeRails.Services.Board;
using Xunit;

namespace Tests.Routes;

public sealed partial class BoardRoutesTests
{
    [Fact]
    public async Task ResearchRoutesRequireBothCredentialsAndScopeEveryReadAndWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = _app.Services.GetRequiredService<IBoardStore>();
        await store.EnsureDefaultColumnsAsync(_project, ct);
        await store.EnsureDefaultColumnsAsync(_project + "-foreign", ct);
        var board = (await store.GetBoardsAsync(_project, ct))[0];
        var foreignBoard = (await store.GetBoardsAsync(_project + "-foreign", ct))[0];
        await store.SaveResearchSettingsAsync(_project, board.Id, true, ct);
        var card = await store.CreateCardAsync(_project, new(null, "Research", "", null, "medium", null, [], false), ct);
        var foreign = await store.CreateCardAsync(_project + "-foreign", new(null, "Private", "", null, "medium", null, [], false), ct);
        foreach (var (method, path, other, body) in new[] {
            (HttpMethod.Get, $"boards/{board.Id}/research", $"boards/{foreignBoard.Id}/research", (object?)null),
            (HttpMethod.Put, $"boards/{board.Id}/research", $"boards/{foreignBoard.Id}/research", new BoardResearchSettings(true)),
            (HttpMethod.Get, $"cards/{card.Id}/research", $"cards/{foreign.Id}/research", null) })
        {
            foreach (var credentials in new[] { (Session: (string?)null, Tab: (string?)null), ("test-session", null), (null, "test-tab") })
            {
                using var denied = await SendAsync(method, "/api/v1/board/" + path, credentials.Session, credentials.Tab, body);
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            }
            using var good = await SendAsync(method, "/api/v1/board/" + path, "test-session", "test-tab", body);
            good.EnsureSuccessStatusCode();
            using var outside = await SendAsync(method, "/api/v1/board/" + other, "test-session", "test-tab", body);
            Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
        }
        // Research has no Retry or Cancel (VIBE-402): those routes are gone.
        foreach (var action in new[] { "retry", "cancel" })
        {
            using var removed = await SendAsync(HttpMethod.Post, $"/api/v1/board/cards/{card.Id}/research/{action}", "test-session", "test-tab", null);
            Assert.True(removed.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"{action}: {removed.StatusCode}");
        }
    }
}
