using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using VibeRails.DTOs;
using VibeRails.Services.Board;
using Xunit;

namespace Tests.Routes;

public sealed partial class BoardRoutesTests
{
    [Fact]
    public async Task ProjectTransferRequiresCredentialsAndExplicitBoardWithoutAcceptingAProjectPath()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = _app.Services.GetRequiredService<IBoardStore>();
        var destination = _project + "-other";
        await store.EnsureDefaultColumnsAsync(_project, ct);
        await store.EnsureDefaultColumnsAsync(destination, ct);
        var card = await store.CreateCardAsync(_project, new(null, "Move", "Test", null, "medium", null, [], false), ct);
        var lane = (await store.GetColumnsAsync(destination, ct))[0];
        var catalog = "/api/v1/board/move-destinations";
        var move = $"/api/v1/board/cards/{card.Id}/move";
        var preview = $"{move}-preview?boardId={lane.BoardId}&columnId={lane.Id}";

        foreach (var path in new[] { catalog, preview })
        {
            using var noSession = await SendAsync(HttpMethod.Get, path, null, "test-tab");
            using var noTab = await SendAsync(HttpMethod.Get, path, "test-session");
            Assert.Equal(HttpStatusCode.Unauthorized, noSession.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, noTab.StatusCode);
        }
        using var options = await SendAsync(HttpMethod.Get, catalog, "test-session", "test-tab");
        options.EnsureSuccessStatusCode();
        Assert.True(options.Headers.CacheControl!.NoStore);
        Assert.Contains((await options.Content.ReadFromJsonAsync(AppJsonSerializerContext.Default.BoardMoveLaneArray, ct))!,
            x => x.ColumnId == lane.Id && x.ProjectPath == destination);
        using var plan = await SendAsync(HttpMethod.Get, preview, "test-session", "test-tab");
        plan.EnsureSuccessStatusCode();
        Assert.Equal(lane.BoardId, (await plan.Content.ReadFromJsonAsync(AppJsonSerializerContext.Default.BoardLaneEntryReport, ct))!.Destination!.BoardId);

        using var denied = await PostJsonAsync(move, new { columnId = lane.Id, projectPath = destination });
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.Equal(card.ColumnId, (await store.FindCardAsync(_project, card.Id, ct))!.ColumnId);
        using var moved = await PostJsonAsync(move, new { columnId = lane.Id, boardId = lane.BoardId, refreshResearch = true });
        moved.EnsureSuccessStatusCode();
        Assert.Equal(card.Key, (await moved.Content.ReadFromJsonAsync(AppJsonSerializerContext.Default.BoardCardResponse, ct))!.Key);
        Assert.Equal(lane.Id, (await store.FindCardAsync(destination, card.Id, ct))!.ColumnId);
    }
}
