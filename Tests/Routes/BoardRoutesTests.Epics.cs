using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VibeRails.DTOs;
using VibeRails.Services.Board;
using Xunit;

namespace Tests.Routes;

public sealed partial class BoardRoutesTests
{
    [Fact]
    public async Task EpicListRouteNeedsBothCredentialsAndChangesOnlyThisProjectsCards()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = _app.Services.GetRequiredService<IBoardStore>();
        async Task<BoardCardRecord> Create(string project, string title, string description = "Work.")
        {
            await store.EnsureDefaultColumnsAsync(project, ct);
            return await store.CreateCardAsync(project, new(null, title, description, null, "medium", null, [], false), ct);
        }
        var one = await Create(_project, "One");
        var two = await Create(_project, "Two");
        var epic = await Create(_project, "Epic", $"Goal.\n\n## Cards in this epic\n1. !{one.Key}");
        var foreign = await Create(_project + "-foreign", "Foreign");
        var path = $"/api/v1/board/cards/{epic.Id}/epic";
        var add = new UpdateBoardEpicRequest(Add: [new(two.Key, true)]);

        foreach (var (session, tab) in new[] { ((string?)null, (string?)null), ("test-session", null), (null, "test-tab") })
        {
            using var denied = await SendAsync(HttpMethod.Put, path, session, tab, add);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }
        using var saved = await SendAsync(HttpMethod.Put, path, "test-session", "test-tab", add);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        using var body = JsonDocument.Parse(await saved.Content.ReadAsStringAsync(ct));
        Assert.Equal([one.Id, two.Id], body.RootElement.GetProperty("epic").GetProperty("items").EnumerateArray().Select(item => item.GetProperty("card").GetProperty("id").GetString()));

        var stale = new UpdateBoardEpicRequest(Items: [], Expected: [new(one.Key, true)]);
        using var conflict = await SendAsync(HttpMethod.Put, path, "test-session", "test-tab", stale);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var invalid = await SendAsync(HttpMethod.Put, path, "test-session", "test-tab", new UpdateBoardEpicRequest(Add: [null!]));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var outside = await SendAsync(HttpMethod.Put, $"/api/v1/board/cards/{foreign.Id}/epic", "test-session", "test-tab", add);
        Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);

        // A new epic's cards go through the same checks.
        using var created = await PostJsonAsync("/api/v1/board/cards", new { title = "Another", description = "Goal.", epicCards = new[] { new { key = one.Key, ordered = true } } });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using var another = JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct));
        Assert.Equal($"Goal.\n\n## Cards in this epic\n1. !{one.Key} One", another.RootElement.GetProperty("description").GetString());
        using var nested = await PostJsonAsync("/api/v1/board/cards", new { title = "Nested", epicCards = new[] { new { key = epic.Key, ordered = true } } });
        Assert.Equal(HttpStatusCode.BadRequest, nested.StatusCode);
        Assert.True(await store.DeleteCardAsync(_project, another.RootElement.GetProperty("id").GetString()!, ct));

        // The Board's page request carries the list; a tile's excerpt would cut it off.
        using var page = await SendAsync(HttpMethod.Get, $"/api/v1/board/cards?pageSize=30&excerpt=true&type=bug&boardId={epic.BoardId}", "test-session", "test-tab");
        using var listed = JsonDocument.Parse(await page.Content.ReadAsStringAsync(ct));
        Assert.Equal(epic.Id, listed.RootElement.GetProperty("epics").EnumerateArray().Single().GetProperty("card").GetProperty("id").GetString());
    }
}
