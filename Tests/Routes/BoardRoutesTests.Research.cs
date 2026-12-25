using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VibeRails.Services.Board;
using Xunit;

namespace Tests.Routes;

public sealed partial class BoardRoutesTests
{
    [Fact]
    public async Task ResearchRequestRequiresDashboardCredentialsAndTheCurrentIdleCardInThisProject()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = _app.Services.GetRequiredService<IBoardStore>();
        await store.EnsureDefaultColumnsAsync(_project, ct);
        await store.EnsureDefaultColumnsAsync(_project + "-foreign", ct);
        var card = await store.CreateCardAsync(_project, new(null, "Research", "Enough information to research", null, "medium", null, [], false), ct);
        var foreign = await store.CreateCardAsync(_project + "-foreign", new(null, "Other", "", null, "medium", null, [], false), ct);
        var path = $"/api/v1/board/cards/{card.Id}/research";
        // Exhaust both attempts without sleeping or contacting a provider.
        for (var i = 0; i < 2; i++)
        {
            var pending = (await store.GetResearchStatusAsync(_project, card.Id, ct))!;
            Assert.Null(pending.RequestToken);
            await store.SendResearchNowAsync(_project, card.Id, pending.Progress!.DueUtc!.Value, ct);
            var claim = (await store.ClaimResearchAsync(_project, card.Id, ct))!;
            Assert.True(await store.FinishResearchAsync(claim, "failed", null, [], 1, 2, "unavailable", ct));
        }

        using var read = await SendAsync(HttpMethod.Get, path, "test-session", "test-tab");
        using var json = await ReadJsonAsync(read);
        Assert.Equal("failed", json.RootElement.GetProperty("state").GetString());
        var token = json.RootElement.GetProperty("requestToken").GetString();
        Assert.NotNull(token);
        var request = $"{path}/request?requestToken={Uri.EscapeDataString(token)}";
        foreach (var credentials in new[] { (Session: (string?)null, Tab: (string?)null), ("test-session", null), (null, "test-tab") })
        {
            using var denied = await SendAsync(HttpMethod.Post, request, credentials.Session, credentials.Tab);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }
        using var tool = await SendAsContact(BoundToolContact("agent-tab"), request, "{}");
        Assert.Equal(HttpStatusCode.Unauthorized, tool.StatusCode);
        using var outside = await SendAsync(HttpMethod.Post, request.Replace(card.Id, foreign.Id), "test-session", "test-tab");
        Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
        using var stale = await SendAsync(HttpMethod.Post, request + "stale", "test-session", "test-tab");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Empty(await store.GetResearchCandidatesAsync(_project, ct));

        using var accepted = await SendAsync(HttpMethod.Post, request, "test-session", "test-tab");
        accepted.EnsureSuccessStatusCode();
        using var queued = await ReadJsonAsync(accepted);
        Assert.Equal("queued", queued.RootElement.GetProperty("progress").GetProperty("state").GetString());
        Assert.Equal(2, queued.RootElement.GetProperty("inputTokens").GetInt32());
        Assert.Equal(new BoardResearchProgress("queued"), (await store.GetResearchStatusAsync(_project, card.Id, ct))!.Progress);
        using var duplicate = await SendAsync(HttpMethod.Post, request, "test-session", "test-tab");
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal([card.Id], await store.GetResearchCandidatesAsync(_project, ct));
    }

    [Fact]
    public async Task ResearchSendNowRequiresDashboardCredentialsProjectAndTheDisplayedCountdown()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = _app.Services.GetRequiredService<IBoardStore>();
        await store.EnsureDefaultColumnsAsync(_project, ct);
        await store.EnsureDefaultColumnsAsync(_project + "-foreign", ct);
        var card = await store.CreateCardAsync(_project, new(null, "Card", "New card with enough detail", null, "medium", null, [], false), ct);
        var foreign = await store.CreateCardAsync(_project + "-foreign", new(null, "Other", "Foreign card with enough detail", null, "medium", null, [], false), ct);
        var waiting = await store.CreateCardAsync(_project, new(null, "Waiting", "", null, "medium", null, [], false), ct);
        var path = $"/api/v1/board/cards/{card.Id}/research";
        using var read = await SendAsync(HttpMethod.Get, path, "test-session", "test-tab");
        using var json = await ReadJsonAsync(read);
        var due = json.RootElement.GetProperty("progress").GetProperty("dueUtc").GetString();
        var send = $"{path}/send-now?dueUtc={Uri.EscapeDataString(due!)}";
        foreach (var credentials in new[] { (Session: (string?)null, Tab: (string?)null), ("test-session", null), (null, "test-tab") })
        {
            using var denied = await SendAsync(HttpMethod.Post, send, credentials.Session, credentials.Tab);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }
        using var tool = await SendAsContact(BoundToolContact("agent-tab"), send, "{}");
        Assert.Equal(HttpStatusCode.Unauthorized, tool.StatusCode);
        using var outside = await SendAsync(HttpMethod.Post, send.Replace(card.Id, foreign.Id), "test-session", "test-tab");
        Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
        using var shortCard = await SendAsync(HttpMethod.Post, send.Replace(card.Id, waiting.Id), "test-session", "test-tab");
        Assert.Equal(HttpStatusCode.Conflict, shortCard.StatusCode);
        using var good = await SendAsync(HttpMethod.Post, send, "test-session", "test-tab");
        good.EnsureSuccessStatusCode();
        Assert.Equal(new BoardResearchProgress("queued"), (await store.GetResearchStatusAsync(_project, card.Id, ct))!.Progress);
        using var duplicate = await SendAsync(HttpMethod.Post, send, "test-session", "test-tab");
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var claim = await store.ClaimResearchAsync(_project, card.Id, ct);
        Assert.NotNull(claim);
        Assert.Null(await store.ClaimResearchAsync(_project, card.Id, ct));
        await store.ReportResearchStepAsync(claim, 2, 3, ct);
        using var activity = await PostJsonAsync("/api/v1/board/cards/activity", new { boardId = card.BoardId, cardIds = new[] { card.Id } });
        using var cards = await ReadJsonAsync(activity);
        var progress = cards.RootElement.GetProperty("cards")[0].GetProperty("researchProgress");
        Assert.Equal(2, progress.GetProperty("step").GetInt32());
        Assert.Equal(3, progress.GetProperty("sourceCount").GetInt32());
        Assert.True(progress.GetProperty("startedUtc").GetDateTime() <= DateTime.UtcNow);
        Assert.DoesNotContain(claim.RunId, progress.GetRawText());
    }

    [Fact]
    public async Task ResearchProgressIsScopedAndMatchesTheDialogWithoutSendingCardText()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = _app.Services.GetRequiredService<IBoardStore>();
        await store.EnsureDefaultColumnsAsync(_project, ct);
        var boardId = (await store.GetBoardsAsync(_project, ct))[0].Id;
        var card = await store.CreateCardAsync(_project, new(null, "Test", "A private description with details", null, "medium", null, [], false), ct);
        var other = await store.CreateBoardAsync(_project, "Other board", ct);
        var outside = await store.CreateCardAsync(_project, new(null, "Other", "Excluded from this request", null, "medium", null, [], false, BoardId: other.Id), ct);
        using var response = await PostJsonAsync("/api/v1/board/cards/activity", new { boardId, cardIds = new[] { card.Id, outside.Id } });
        response.EnsureSuccessStatusCode();
        using var activity = await ReadJsonAsync(response);
        var tile = Assert.Single(activity.RootElement.GetProperty("cards").EnumerateArray()).GetProperty("researchProgress");
        Assert.Equal("queued", tile.GetProperty("state").GetString());
        Assert.Equal(card.UpdatedUtc.AddSeconds(15), tile.GetProperty("dueUtc").GetDateTime());
        Assert.DoesNotContain("private description", activity.RootElement.GetRawText());
        Assert.False(tile.TryGetProperty("brief", out _));
        using var detail = await SendAsync(HttpMethod.Get, $"/api/v1/board/cards/{card.Id}/research", "test-session", "test-tab");
        detail.EnsureSuccessStatusCode();
        using var status = await ReadJsonAsync(detail);
        Assert.Equal(tile.GetRawText(), status.RootElement.GetProperty("progress").GetRawText());
    }

    [Fact]
    public async Task ResearchStatusRequiresBothCredentialsAndProjectScope_AndSettingsAreGone()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = _app.Services.GetRequiredService<IBoardStore>();
        await store.EnsureDefaultColumnsAsync(_project, ct);
        await store.EnsureDefaultColumnsAsync(_project + "-foreign", ct);
        var board = (await store.GetBoardsAsync(_project, ct))[0];
        var card = await store.CreateCardAsync(_project, new(null, "Research", "", null, "medium", null, [], false), ct);
        var foreign = await store.CreateCardAsync(_project + "-foreign", new(null, "Private", "", null, "medium", null, [], false), ct);
        var path = $"/api/v1/board/cards/{card.Id}/research";
        foreach (var credentials in new[] { (Session: (string?)null, Tab: (string?)null), ("test-session", null), (null, "test-tab") })
        {
            using var denied = await SendAsync(HttpMethod.Get, path, credentials.Session, credentials.Tab);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }
        using var good = await SendAsync(HttpMethod.Get, path, "test-session", "test-tab");
        good.EnsureSuccessStatusCode();
        using var outside = await SendAsync(HttpMethod.Get, $"/api/v1/board/cards/{foreign.Id}/research", "test-session", "test-tab");
        Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Put })
        {
            var settings = $"/api/v1/board/boards/{board.Id}/research";
            using var removed = method == HttpMethod.Put
                ? await SendJsonAsync(method, settings, new { enabled = false })
                : await SendAsync(method, settings, "test-session", "test-tab");
            Assert.True(removed.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"{method}: {removed.StatusCode}");
        }
        // The old unconditional retry and cancel routes stay retired.
        foreach (var action in new[] { "retry", "cancel" })
        {
            using var removed = await SendAsync(HttpMethod.Post, $"/api/v1/board/cards/{card.Id}/research/{action}", "test-session", "test-tab", null);
            Assert.True(removed.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"{action}: {removed.StatusCode}");
        }
    }

    // VIBE-410: the card dialog reads the research history and the owner removes research through the
    // dashboard routes. A removal is one more version: the history keeps the text that was removed.
    [Fact]
    public async Task ResearchHistoryIsReadAndRemovedThroughScopedRoutesThatDeleteNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = _app.Services.GetRequiredService<IBoardStore>();
        var board = _app.Services.GetRequiredService<IBoardService>();
        await store.EnsureDefaultColumnsAsync(_project, ct);
        await store.EnsureDefaultColumnsAsync(_project + "-foreign", ct);
        var card = await store.CreateCardAsync(_project, new(null, "Research", "", null, "medium", null, [], false), ct);
        var foreign = await store.CreateCardAsync(_project + "-foreign", new(null, "Private", "", null, "medium", null, [], false), ct);
        var agent = BoardAuthor.Agent("Claude", "claude", "session-1");
        await board.SaveResearchAsync(_project, card.Id, agent, new("Start in sync.cs.", null, null, "First findings"), ct);
        await board.SaveResearchAsync(_project, card.Id, agent, new(null, "sync.cs", "board-sync.cs", "The file was renamed"), ct);
        await board.SaveResearchAsync(_project + "-foreign", foreign.Id, agent, new("Private findings.", null, null, "Elsewhere"), ct);

        async Task<JsonElement> HistoryAsync()
        {
            using var response = await SendAsync(HttpMethod.Get, $"/api/v1/board/cards/{card.Id}/research/versions", "test-session", "test-tab");
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return json.RootElement.Clone();
        }
        static string?[] Texts(JsonElement history) => history.GetProperty("versions").EnumerateArray()
            .Select(version => version.GetProperty("text").GetString()).ToArray();

        var history = await HistoryAsync();
        Assert.Equal(2, history.GetProperty("total").GetInt32());
        Assert.Equal(new[] { "Start in sync.cs.", "Start in board-sync.cs." }, Texts(history));
        var latest = history.GetProperty("versions")[1];
        Assert.Equal(("Claude", "agent", "The file was renamed"),
            (latest.GetProperty("author").GetProperty("label").GetString(), latest.GetProperty("author").GetProperty("kind").GetString(), latest.GetProperty("summary").GetString()));

        foreach (var (method, path) in new[] { (HttpMethod.Get, "research/versions"), (HttpMethod.Delete, "research") })
        {
            foreach (var credentials in new[] { (Session: (string?)null, Tab: (string?)null), ("test-session", null), (null, "test-tab") })
            {
                using var denied = await SendAsync(method, $"/api/v1/board/cards/{card.Id}/{path}", credentials.Session, credentials.Tab);
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            }
            using var outside = await SendAsync(method, $"/api/v1/board/cards/{foreign.Id}/{path}", "test-session", "test-tab");
            Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
        }
        Assert.Equal("Private findings.", (await store.GetResearchHistoryAsync(_project + "-foreign", foreign.Id, 1, ct))!.Text);

        var delete = $"/api/v1/board/cards/{card.Id}/research?expectedLatestId=";
        using (var stale = await SendAsync(HttpMethod.Delete, delete + history.GetProperty("versions")[0].GetProperty("id").GetString(), "test-session", "test-tab"))
        {
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal("Start in board-sync.cs.", (await store.GetResearchHistoryAsync(_project, card.Id, 1, ct))!.Text);
        }
        using (var removed = await SendAsync(HttpMethod.Delete, delete + latest.GetProperty("id").GetString(), "test-session", "test-tab"))
        {
            removed.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await removed.Content.ReadAsStringAsync(ct));
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("text").ValueKind);
            Assert.Equal("user", json.RootElement.GetProperty("author").GetProperty("kind").GetString());
        }
        history = await HistoryAsync();
        Assert.Equal(3, history.GetProperty("total").GetInt32());
        Assert.Equal(new[] { "Start in sync.cs.", "Start in board-sync.cs.", null }, Texts(history));
        // The card itself reports the removal, and there is nothing left to remove.
        using (var detail = await SendAsync(HttpMethod.Get, $"/api/v1/board/cards/{card.Id}", "test-session", "test-tab"))
        {
            detail.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await detail.Content.ReadAsStringAsync(ct));
            var research = json.RootElement.GetProperty("research");
            Assert.Equal((3, JsonValueKind.Null), (research.GetProperty("versions").GetInt32(), research.GetProperty("latest").GetProperty("text").ValueKind));
        }
        using var again = await SendAsync(HttpMethod.Delete, $"/api/v1/board/cards/{card.Id}/research", "test-session", "test-tab");
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Contains("no research to remove", await again.Content.ReadAsStringAsync(ct));
    }
}
