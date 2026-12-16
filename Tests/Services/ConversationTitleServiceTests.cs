using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Moq;
using VibeRails.Data.Sqlite;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Interfaces;
using VibeRails.Services;
using VibeRails.Services.Board;
using VibeRails.Services.Diagnostics;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Services.Mcp.Tools;
using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Services;

public sealed class ConversationTitleServiceTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"title-service-{Guid.NewGuid():N}.db");
    private readonly UploadFeatureLogRecorder featureLog = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Connection => new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();

    [Fact]
    public async Task TitleDiagnosticsPersistInTheInternalToolsJournalWithoutConversationContent()
    {
        var repository = await Seed();
        await repository.InsertUserInputAsync("session", 2, "private-user-message password=private-password", null);
        var board = new Mock<IBoardStore>();
        board.Setup(x => x.GetSessionCardsAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BoardSessionCard("session", "card", "VB-1", "private-story-title", "VB-1")]);
        board.Setup(x => x.FindLocalCardAsync("card", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Card("private-story-title", "private-story-description"));
        var options = new FeatureLogOptions { DirectoryPath = path + ".logs" };
        await using (var writer = new FeatureLogService(options))
        {
            await writer.StartAsync(Ct);
            var service = Service(repository, board.Object,
                new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"title":"Private generated title","summary":"Private task summary"}""")
                })), log: writer);
            await service.ProcessOneAsync(Ct);
            await service.ProcessOneAsync(Ct); // Idle ticks do not flood the journal.
            await writer.StopAsync(Ct);
        }

        await using var reader = new FeatureLogService(options);
        var page = await reader.ReadAsync(new FeatureLogQuery(Feature: "conversation-titles"), cancellationToken: Ct);
        Assert.Equal(["title-applied", "request-finished", "request-started"], page.Entries.Select(x => x.EventName));
        Assert.Contains("conversation-titles", page.Features);
        var operationId = page.Entries[0].OperationId;
        Assert.True(Guid.TryParse(operationId, out _));
        Assert.All(page.Entries, entry =>
        {
            Assert.Equal("session", entry.Subject);
            Assert.Equal(operationId, entry.OperationId);
        });
        Assert.Contains("HTTP=200", page.Entries[1].Message);
        Assert.Matches(@"elapsedMs=\d+", page.Entries[1].Message);
        var serialized = JsonSerializer.Serialize(page);
        foreach (var content in new[] { "private-user-message", "private-password", "private-story-title",
                     "private-story-description", "Private generated title", "Private task summary", "synthetic-key" })
            Assert.DoesNotContain(content, serialized);
        Assert.Equal("Private generated title", (await repository.GetSessionDisplayInfoAsync("session")).DisplayName);
        Assert.Equal("Private task summary", Scalar("SELECT LastSummary FROM ConversationTitleRequests WHERE SessionId='session'"));
        Assert.Equal(1L, Scalar("SELECT SummaryGeneration FROM ConversationTitleRequests WHERE SessionId='session'"));
    }

    [Theory]
    [InlineData(401, "retry-scheduled", "all conversations for this API key")]
    [InlineData(429, "retry-scheduled", "all conversations for this API key")]
    [InlineData(500, "retry-scheduled", "this conversation")]
    [InlineData(413, "stopped", "permanent=True")]
    public async Task HttpFailuresLogStatusAndRetryDecisionWithoutTheRemoteBody(int status, string lastEvent, string detail)
    {
        var repository = await Seed();
        await Service(repository, EmptyBoard(), new Handler((_, _) => Task.FromResult(
            new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent("private-remote-error synthetic-key")
            }))).ProcessOneAsync(Ct);

        var entries = featureLog.Entries.ToArray();
        Assert.Equal(3, entries.Length);
        Assert.Equal("request-started", entries[0].Event);
        Assert.Equal("request-finished", entries[1].Event);
        Assert.Equal("failed", entries[1].Status);
        Assert.Equal(LogLevel.Warning, entries[1].Level);
        Assert.Contains($"HTTP={status}", entries[1].Message);
        Assert.Contains("outcome=http_error", entries[1].Message);
        Assert.Equal(lastEvent, entries[2].Event);
        Assert.Contains(detail, entries[2].Message);
        Assert.All(entries, entry =>
        {
            Assert.Equal("conversation-titles", entry.Feature);
            Assert.Equal("session", entry.Subject);
            Assert.Equal(entries[0].OperationId, entry.OperationId);
            Assert.DoesNotContain("private-remote-error", entry.Message);
            Assert.DoesNotContain("synthetic-key", entry.Message);
        });
    }

    [Fact]
    public async Task LocalFailuresLogSafeDiagnosticsAndTheRetry()
    {
        await Seed();
        var inputs = new Mock<IUserInputStore>();
        inputs.Setup(x => x.GetUserInputsForSessionAsync("session", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("private-input synthetic-key"));
        var handler = new Handler((_, _) => throw new InvalidOperationException("Must not send"));

        await Service(inputs.Object, EmptyBoard(), handler).ProcessOneAsync(Ct);

        Assert.Equal(0, handler.Count);
        var entries = featureLog.Entries.ToArray();
        Assert.Equal(["processing-failed", "retry-scheduled"], entries.Select(x => x.Event));
        Assert.Contains("300 seconds", entries[1].Message);
        Assert.DoesNotContain("private-input", JsonSerializer.Serialize(entries));
        Assert.DoesNotContain("synthetic-key", JsonSerializer.Serialize(entries));
    }

    [Fact]
    public async Task EachTitleRequestNamesTheSessionItIsFor()
    {
        // VIBE-178: the same id TerminalStateService registers with the relay, so the web can match them.
        var id = Guid.NewGuid().ToString();
        var repository = await Seed(id);
        using var terminal = await AgentSessionPresence.LaunchAsync(repository, id, new(LLM.Codex, "client"), Ct);
        string? sentSessionId = null;
        var handler = new Handler(async (request, ct) =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            sentSessionId = json.RootElement.GetProperty("sessionId").GetString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { sessionId = sentSessionId,
                    title = "Fix login after refresh", summary = "Preserve the user's login across page refreshes." }))
            };
        });

        await Service(repository, EmptyBoard(), handler).ProcessOneAsync(Ct);

        Assert.Equal(id, sentSessionId);
        Assert.Equal("Fix login after refresh", (await repository.GetSessionDisplayInfoAsync(id)).DisplayName);
        var tool = new AgentDiscoveryTool(new AgentSessionStore(Connection), new(null));
        var list = JsonSerializer.Deserialize(await tool.ListActiveAgents(Ct), AgentDiscoveryJson.Default.AgentList);
        var agent = Assert.Single(list!.Agents);
        Assert.Equal((id, "Fix login after refresh", "Preserve the user's login across page refreshes."),
            (agent.SessionId, agent.Title, agent.Summary));
    }

    [Fact]
    public async Task RefreshesAfterFourMessagesWithFullHistoryAndPreviousTitleSeparateFromResumeSummary()
    {
        var repository = await Seed();
        await repository.SaveChatSummaryAsync(new ChatSummary { SessionId = "session", SummaryText = "Existing resume recap", Date = DateTime.UtcNow }, Ct);
        var sent = new List<string?>();
        var handler = new Handler(async (request, ct) =>
        {
            sent.Add(await SentText(request, ct));
            return Reply($"Title {sent.Count}");
        });
        var events = new Mock<IAppEventBus>();
        var service = Service(repository, EmptyBoard(), handler, events: events.Object);
        await service.ProcessOneAsync(Ct);
        Assert.Equal($"{ConversationTitleClient.UserTextHeading}\n{new string('a', 300)}", sent[0]);
        Assert.Equal("Title 1", (await repository.GetSessionDisplayInfoAsync("session")).DisplayName);

        for (var message = 2; message <= 13; message++)
        {
            await repository.InsertUserInputAsync("session", message, $"Current topic message {message}", null);
            await service.ProcessOneAsync(Ct);
            Assert.Equal(1 + (message - 1) / 4, handler.Count);
        }
        Assert.Equal($"{ConversationTitleClient.PreviousTitleHeading}\nTitle 3\n\n" +
            $"{ConversationTitleClient.UserTextHeading}\n{new string('a', 300)}\n" +
            string.Join('\n', Enumerable.Range(2, 12).Select(n => $"Current topic message {n}")), sent[^1]);
        Scalar("UPDATE Sessions SET EndedUTC='2026-10-12T13:00:00.0000000Z'");
        await service.ProcessOneAsync(Ct);
        Assert.Equal(4, handler.Count);
        Assert.Equal("Title 4", (await repository.GetSessionDisplayInfoAsync("session")).DisplayName);
        Assert.True((await repository.GetChatHistoryItemAsync("session", Ct))!.SessionTitleGenerated);
        Assert.Equal(4, events.Invocations.Count(x => x.Arguments[0] as string == "session_title_updated"));
        Assert.Equal("Existing resume recap", Assert.Single((await repository.GetChatSummariesBySessionAsync("session", Ct))!).SummaryText);
    }

    [Fact]
    public async Task InputsCapturedAfterClaimWaitForTheNextRefresh()
    {
        var repository = await Seed();
        var inputs = new Mock<IUserInputStore>();
        inputs.Setup(x => x.GetUserInputsForSessionAsync("session", It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                for (var message = 2; message <= 5; message++)
                    await repository.InsertUserInputAsync("session", message, $"New topic {message}", null);
                return await repository.GetUserInputsForSessionAsync("session", Ct);
            });
        var sent = new List<string?>();
        var handler = new Handler(async (request, ct) =>
        {
            sent.Add(await SentText(request, ct));
            return Reply("Current title");
        });

        await Service(inputs.Object, EmptyBoard(), handler).ProcessOneAsync(Ct);
        await Service(repository, EmptyBoard(), handler).ProcessOneAsync(Ct);
        await Service(repository, EmptyBoard(), handler).ProcessOneAsync(Ct);

        Assert.Equal(2, handler.Count);
        Assert.DoesNotContain("New topic", sent[0]);
        Assert.Equal($"{ConversationTitleClient.PreviousTitleHeading}\nCurrent title\n\n" +
            $"{ConversationTitleClient.UserTextHeading}\n{new string('a', 300)}\n" +
            string.Join('\n', Enumerable.Range(2, 4).Select(n => $"New topic {n}")), sent[1]);
    }

    [Fact]
    public async Task FailedRefreshKeepsTheExistingTitleAndRetriesWithoutMoreInput()
    {
        var repository = await Seed();
        var handler = new Handler((_, _) => Task.FromResult(Reply("Initial topic")));
        await Service(repository, EmptyBoard(), handler).ProcessOneAsync(Ct);
        for (var message = 2; message <= 5; message++)
            await repository.InsertUserInputAsync("session", message, $"New topic {message}", null);
        var failed = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        await Service(repository, EmptyBoard(), failed).ProcessOneAsync(Ct);
        Assert.Equal("Initial topic", (await repository.GetSessionDisplayInfoAsync("session")).DisplayName);
        Assert.Equal(0L, Scalar("SELECT Cancelled FROM ConversationTitleRequests"));
        Scalar("UPDATE ConversationTitleRequests SET RetryAfterUTC='2000-01-01T00:00:00.0000000Z'");

        await Service(repository, EmptyBoard(), new Handler((_, _) => Task.FromResult(Reply("New topic")))).ProcessOneAsync(Ct);

        Assert.Equal("New topic", (await repository.GetSessionDisplayInfoAsync("session")).DisplayName);
        Assert.Equal(2L, Scalar("SELECT GenerationCount FROM ConversationTitleRequests"));
        Assert.Equal(0L, Scalar("SELECT Attempts FROM ConversationTitleRequests"));
    }

    [Fact]
    public async Task UserTextFollowsInputOrderAndLeavesOutBareCommands()
    {
        var repository = new Repository(Connection);
        await repository.CreateSessionAsync("session", "claude", null, ".", 1);
        await repository.InsertUserInputAsync("session", 1, "/model", null);
        await repository.InsertUserInputAsync("session", 2, "  Fix the login redirect  ", null);
        await repository.InsertUserInputAsync("session", 3, "/clear", null);
        await repository.InsertUserInputAsync("session", 4, "/review the auth module", null);
        string? sent = null;
        var handler = new Handler(async (request, ct) =>
        {
            sent = await SentText(request, ct);
            return Reply("Fix login redirect");
        });

        await Service(repository, EmptyBoard(), handler).ProcessOneAsync(Ct);

        Assert.Equal($"{ConversationTitleClient.UserTextHeading}\nFix the login redirect\n/review the auth module", sent);
    }

    [Fact]
    public void CommandsAreKeptWhenTheyAreAllTheUserWrote()
    {
        UserInputRecord Input(int sequence, string text) => new(sequence, "session", sequence, text, null, DateTime.UtcNow);
        Assert.Equal(["/login", "/model"], ConversationTitleService.UserMessages([Input(2, "/model"), Input(1, "/login")]));
        Assert.Empty(ConversationTitleService.UserMessages([Input(1, "   ")]));
    }

    [Fact]
    public async Task BoardLinkedConversationIsTitledWithItsStoryAsBackground()
    {
        var repository = await Seed();
        var board = new Mock<IBoardStore>();
        board.Setup(x => x.GetSessionCardsAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BoardSessionCard("session", "card", "VB-M66G2-64", "Better filters", "VIBE-7")]);
        board.Setup(x => x.FindLocalCardAsync("card", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Card("Better filters", "Filter chat history by card and provider."));
        string? sent = null;
        var handler = new Handler(async (request, ct) =>
        {
            sent = await SentText(request, ct);
            return Reply("Add provider filter to history");
        });

        await Service(repository, board.Object, handler).ProcessOneAsync(Ct);

        Assert.Equal($"""
            {ConversationTitleClient.StoryHeading}
            VIBE-7: Better filters
            Filter chat history by card and provider.

            {ConversationTitleClient.UserTextHeading}
            {new string('a', 300)}
            """.ReplaceLineEndings("\n"), sent);
        Assert.Equal("Add provider filter to history", (await repository.GetSessionDisplayInfoAsync("session")).DisplayName);
        Assert.True((await repository.GetChatHistoryItemAsync("session", Ct))!.SessionTitleGenerated);
    }

    [Fact]
    public async Task BoardReadFailureStillTitlesWithoutTheStory()
    {
        var repository = await Seed();
        var board = new Mock<IBoardStore>();
        board.Setup(x => x.GetSessionCardsAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SqliteException("board.db is busy", 5));
        string? sent = null;
        var handler = new Handler(async (request, ct) =>
        {
            sent = await SentText(request, ct);
            return Reply("Valid title");
        });

        await Service(repository, board.Object, handler).ProcessOneAsync(Ct);

        Assert.StartsWith(ConversationTitleClient.UserTextHeading, sent);
        Assert.Equal("Valid title", (await repository.GetSessionDisplayInfoAsync("session")).DisplayName);
    }

    [Fact]
    public async Task FallbackTitleSpendsTheOneRequestWithoutNamingTheConversation()
    {
        var repository = await Seed();
        var handler = new Handler((_, _) => Task.FromResult(Reply("New conversation")));

        await Service(repository, EmptyBoard(), handler).ProcessOneAsync(Ct);
        Scalar("UPDATE ConversationTitleRequests SET RetryAfterUTC='2000-01-01T00:00:00.0000000Z'");
        await Service(repository, EmptyBoard(), handler).ProcessOneAsync(Ct);

        Assert.Equal(1, handler.Count);
        Assert.Equal("", (await repository.GetSessionDisplayInfoAsync("session")).DisplayName);
        Assert.Equal(1L, Scalar("SELECT Cancelled FROM ConversationTitleRequests"));
        Assert.Contains(featureLog.Entries, entry => entry.Event == "stopped" && entry.Status == "skipped"
            && entry.Message.Contains("outcome=no_topic"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualRenameDuringRemoteCallWins(bool refresh)
    {
        var repository = await Seed();
        if (refresh)
        {
            await Service(repository, EmptyBoard(), new Handler((_, _) => Task.FromResult(Reply("Initial title")))).ProcessOneAsync(Ct);
            for (var message = 2; message <= 5; message++)
                await repository.InsertUserInputAsync("session", message, "New topic", null);
        }
        var handler = new Handler(async (_, _) =>
        {
            await repository.SetSessionDisplayNameAsync("session", "My chosen name");
            return Reply("Late title");
        });
        await Service(repository, EmptyBoard(), handler).ProcessOneAsync(Ct);
        Assert.Equal("My chosen name", (await repository.GetSessionDisplayInfoAsync("session")).DisplayName);
        Assert.Equal("title-discarded", featureLog.Entries.Last().Event);
        Assert.Equal("skipped", featureLog.Entries.Last().Status);
    }

    [Fact]
    public async Task DisabledSettingsDoNotClaimOrReadInput()
    {
        await Seed();
        var handler = new Handler((_, _) => throw new InvalidOperationException("Must not send"));
        await Service(new Mock<IUserInputStore>(MockBehavior.Strict).Object, EmptyBoard(), handler,
            new(false, "synthetic-key")).ProcessOneAsync(Ct);
        Assert.Equal(0, handler.Count);
        Assert.Empty(featureLog.Entries);
        var work = Assert.IsType<ConversationTitleWork>(await new ConversationTitleStore(Connection).ClaimAsync(DateTime.UtcNow, Ct));
        Assert.Equal(1, work.Attempts);
    }

    [Fact]
    public async Task RejectedTitleNeverPausesOtherConversations()
    {
        var repository = await Seed();
        await repository.CreateSessionAsync("other", "codex", null, ".", 1);
        await repository.InsertUserInputAsync("other", 1, new string('o', 300), null);
        var handler = new Handler((_, _) => Task.FromResult(Reply("password=hunter2")));

        await Service(repository, EmptyBoard(), handler).ProcessOneAsync(Ct);

        Assert.Equal(1, handler.Count);
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM ConversationTitleApiBackoff"));
        var next = await new ConversationTitleStore(Connection).ClaimAsync(DateTime.UtcNow, Ct, Fingerprint);
        Assert.Equal("other", next?.SessionId);
    }

    [Fact]
    public async Task ConversationThatKeepsFailingStopsAsking()
    {
        var repository = await Seed();
        var handler = new Handler((_, _) => Task.FromResult(Reply("password=hunter2")));
        var service = Service(repository, EmptyBoard(), handler);

        for (var attempt = 0; attempt < ConversationTitleService.MaxSessionAttempts + 2; attempt++)
        {
            await service.ProcessOneAsync(Ct);
            Scalar("UPDATE ConversationTitleRequests SET RetryAfterUTC='2000-01-01T00:00:00.0000000Z'");
        }

        Assert.Equal(ConversationTitleService.MaxSessionAttempts, handler.Count);
        Assert.Equal(1L, Scalar("SELECT Cancelled FROM ConversationTitleRequests WHERE SessionId='session'"));
        Assert.Equal("stopped", featureLog.Entries.Last().Event);
        Assert.Contains($"attempt={ConversationTitleService.MaxSessionAttempts}", featureLog.Entries.Last().Message);
    }

    [Fact]
    public async Task KeyWideFailurePausesEveryConversation()
    {
        var repository = await Seed();
        await repository.CreateSessionAsync("other", "codex", null, ".", 1);
        await repository.InsertUserInputAsync("other", 1, new string('o', 300), null);
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)429)));

        await Service(repository, EmptyBoard(), handler).ProcessOneAsync(Ct);

        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM ConversationTitleApiBackoff"));
        Assert.Null(await new ConversationTitleStore(Connection).ClaimAsync(DateTime.UtcNow, Ct, Fingerprint));
    }

    private static string Fingerprint => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-key")));

    private object? Scalar(string sql)
    {
        using var db = new SqliteConnection(Connection);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private async Task<Repository> Seed(string sessionId = "session")
    {
        var repository = new Repository(Connection);
        await repository.CreateSessionAsync(sessionId, "codex", null, ".", 1);
        await repository.InsertUserInputAsync(sessionId, 1, new string('a', 300), null);
        return repository;
    }

    private ConversationTitleService Service(IUserInputStore inputs, IBoardStore board,
        Handler handler, ConversationTitleSettings? settings = null, IAppEventBus? events = null, IFeatureLog? log = null) => new(new ConversationTitleStore(Connection),
            inputs, board, new ConversationTitleClient(new HttpClient(handler), () => settings ?? new(true, "synthetic-key")),
            events ?? Mock.Of<IAppEventBus>(), log ?? featureLog);

    private static IBoardStore EmptyBoard() => Mock.Of<IBoardStore>(x =>
        x.GetSessionCardsAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<BoardSessionCard>>(Array.Empty<BoardSessionCard>()));

    private static BoardCardRecord Card(string title, string description) => new("card", ".", 64, "todo", 0, title, description,
        null, "medium", null, [], false, 0, DateTime.UtcNow, DateTime.UtcNow);

    private static async Task<string?> SentText(HttpRequestMessage request, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        return json.RootElement.GetProperty("text").GetString();
    }

    private static HttpResponseMessage Reply(string title) => new(HttpStatusCode.OK)
    {
        Content = new StringContent("{\"title\":\"" + title + "\"}")
    };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            return send(request, cancellationToken);
        }
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(path + suffix)) File.Delete(path + suffix);
        if (Directory.Exists(path + ".logs")) Directory.Delete(path + ".logs", recursive: true);
    }
}
