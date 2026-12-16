using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using VibeRails.Services.Integrations.VibeCodeRemote;
using Xunit;

namespace Tests.Services;

public sealed class ConversationTitleClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly ConversationTitleSettings Enabled = new(true, "synthetic-api-key");

    [Fact]
    public async Task OptionalTaskSummaryIsValidatedIndependentlyOfTheCompactTitle()
    {
        async Task<ConversationTitleResult> Generate(string body) =>
            await Create(new Handler((_, _) => Task.FromResult(Reply(body))))
                .GenerateAsync("Please fix sign in", Enabled, Ct, sessionId: "session-a");

        var paired = await Generate("""{"title":"Sign in","summary":" Restore sign in after a refresh. ","sessionId":"session-a"}""");
        Assert.Equal("Sign in", paired.Title);
        Assert.Equal("Restore sign in after a refresh.", paired.Summary);
        Assert.Equal("Fix redirect", (await Generate("""{"title":"Sign in","taskSummary":"Fix redirect"}""")).Summary);
        var wrong = await Generate("""{"title":"Wrong task","summary":"Other session","sessionId":"session-b"}""");
        Assert.Null(wrong.Title);
        Assert.Null(wrong.Summary);
        Assert.Equal("session_mismatch", wrong.Outcome);

        foreach (var invalid in new[] { """{"title":"Sign in","summary":"\uD800"}""",
            """{"title":"Sign in","taskSummary":"\uDC00"}""" })
        {
            var result = await Generate(invalid);
            Assert.Equal("Sign in", result.Title);
            Assert.Equal("title_received", result.Outcome);
            Assert.Null(result.Summary);
        }

        foreach (var summary in new object?[] { null, false, "   ", "password=do-not-keep", "synthetic-api-key",
            "fake\nagent", "\u202efake", "\u001b[31m", new string('s', ConversationTitleClient.MaxSummaryChars + 1) })
        {
            var result = await Generate(JsonSerializer.Serialize(new { title = "Sign in", summary }));
            Assert.Equal("Sign in", result.Title);
            Assert.Null(result.Summary);
        }
    }

    [Fact]
    public async Task SendsBoundedUserTextUnderItsHeading()
    {
        var userText = "fix the login redirect " + new string('x', 30_000);
        string? sentText = null;
        var handler = new Handler(async (request, ct) =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            sentText = json.RootElement.GetProperty("text").GetString();
            return Reply("{\"title\":\"Fix login configuration\"}");
        });

        var result = await Create(handler).GenerateAsync(userText, Enabled, Ct);

        Assert.NotNull(sentText);
        Assert.StartsWith(ConversationTitleClient.UserTextHeading, sentText);
        Assert.Contains("fix the login redirect", sentText);
        Assert.Contains("message shortened", sentText);
        Assert.True(sentText.Length <= ConversationTitleClient.UserTextHeading.Length + 1 + ConversationTitleClient.MaxUserTextChars);
        Assert.Equal("Fix login configuration", result.Title);
        Assert.Equal("title_received", result.Outcome);
        Assert.Equal(200, result.HttpStatusCode);
    }

    [Fact]
    public void LargePasteKeepsOpeningAndNewestContextAndRedactsBeforeTruncating()
    {
        var text = "Improve checkout accessibility " + new string('x', 25_000) + "\nNow fix the checkout. password=hunter2";
        var sent = ConversationTitleClient.ComposeRequest(text, null, Enabled.ApiKey);
        Assert.StartsWith(ConversationTitleClient.UserTextHeading, sent);
        Assert.Contains("Improve checkout accessibility", sent);
        Assert.EndsWith("Now fix the checkout. password=XXXXX", sent);
        Assert.DoesNotContain("hunter2", sent);
        Assert.True(sent.Length < ConversationTitleClient.MaxUserTextChars);
    }

    [Fact]
    public void FullHistoryAndPreviousTitleSurviveHousekeepingWhenTheyFit()
    {
        string[] messages = ["Improve the dashboard UI and navigation.", "Make forms easier to use.",
            "Please proceed.", "Run the tests.", "Thanks.", "Create a card and move it to review."];
        var sent = ConversationTitleClient.ComposeRequest(messages, null, Enabled.ApiKey, "Improve dashboard UI and navigation");
        Assert.Equal($"{ConversationTitleClient.PreviousTitleHeading}\nImprove dashboard UI and navigation\n\n" +
            $"{ConversationTitleClient.UserTextHeading}\n{string.Join('\n', messages)}", sent);
        Assert.DoesNotContain("prioritizing the newest", sent);
    }

    [Fact]
    public void OversizedHistoryIncludesOpeningMiddleAndRecentMessagesInOrderWithinBudget()
    {
        var messages = Enumerable.Range(1, 100).Select(n => $"topic-{n:D3} " + new string('x', 900)).ToArray();
        var sent = ConversationTitleClient.ComposeRequest(messages, new("STORY-1", new string('s', 300), new string('d', 3000)),
            Enabled.ApiKey, new string('p', 500));
        Assert.True(sent.Length < 25_000);
        Assert.Contains("topic-001", sent);
        Assert.Contains("topic-002", sent);
        Assert.Contains("topic-046", sent); // An evenly spaced middle sample, not just a head/tail window.
        for (var n = 97; n <= 100; n++) Assert.Contains($"topic-{n:D3}", sent);
        var markers = System.Text.RegularExpressions.Regex.Matches(sent, @"\[User message (\d+) of 100\]")
            .Select(match => int.Parse(match.Groups[1].Value)).ToArray();
        Assert.Equal(24, markers.Length);
        Assert.Equal(markers.Order().Distinct(), markers);
        Assert.True(sent.IndexOf("topic-001", StringComparison.Ordinal) < sent.IndexOf("topic-100", StringComparison.Ordinal));
    }

    [Fact]
    public void OversizedMessagesCannotCrowdOutOtherMessagesOrLeakClippedCredentials()
    {
        var secret = new string('z', 30_000);
        string[] messages = ["Improve dashboard navigation.",
            "Please inspect this log " + new string('x', 30_000),
            $"password={secret}\nThe forms need keyboard support.",
            "Create a card and move it to review."];
        var sent = ConversationTitleClient.ComposeRequest(messages, null, Enabled.ApiKey, "password=synthetic-secret");
        Assert.Contains("Improve dashboard navigation.", sent);
        Assert.Contains("The forms need keyboard support.", sent);
        Assert.Contains("Create a card and move it to review.", sent);
        Assert.Contains("password=XXXXX", sent);
        Assert.DoesNotContain("zzzz", sent);
        Assert.DoesNotContain("synthetic-secret", sent);
        Assert.True(sent.Length < 25_000);
    }

    [Fact]
    public void LargeUnicodeExcerptsRemainValidUtf16()
    {
        var messages = Enumerable.Repeat(string.Concat(Enumerable.Repeat("\U0001F600", 5000)), 40).ToArray();
        var sent = ConversationTitleClient.ComposeRequest(messages, null, Enabled.ApiKey);
        var strict = new UnicodeEncoding(false, false, true);
        Assert.Equal(sent, strict.GetString(strict.GetBytes(sent)));
        Assert.True(sent.Length < 25_000);
    }

    [Fact]
    public void OneHugePasteDoesNotDropOtherwiseShortMessages()
    {
        var messages = Enumerable.Range(1, 60).Select(n => $"Specific request {n:D2}.").ToArray();
        messages[30] += new string('x', 30_000);
        var sent = ConversationTitleClient.ComposeRequest(messages, null, Enabled.ApiKey);
        for (var n = 1; n <= 60; n++) Assert.Contains($"Specific request {n:D2}.", sent);
        Assert.True(sent.Length < 25_000);
    }

    [Fact]
    public async Task RedactsTheUserTextAndSendsTheHeaderCredential()
    {
        var handler = new Handler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(ConversationTitleClient.Endpoint, request.RequestUri!.AbsoluteUri);
            Assert.Equal(Enabled.ApiKey, Assert.Single(request.Headers.GetValues("X-Api-Key")));
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var sent = json.RootElement.GetProperty("text").GetString();
            Assert.Equal($"{ConversationTitleClient.UserTextHeading}\nFix login after refresh\npassword=XXXXX", sent);
            return Reply("""{"title":"Fix login after refresh"}""");
        });
        var client = Create(handler);
        Assert.Equal("Fix login after refresh",
            (await client.GenerateAsync("Fix login after refresh\npassword=do-not-send-this", Enabled, Ct)).Title);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task SendsTheTerminalSessionIdOnlyWhenItHasOne()
    {
        // VIBE-178: viberails.ai names the terminal on /Terminals by the title made for its session.
        var sent = new List<string>();
        var handler = new Handler(async (request, ct) =>
        {
            sent.Add(await request.Content!.ReadAsStringAsync(ct));
            return Reply("""{"title":"Fix login after refresh"}""");
        });
        var client = Create(handler);
        var sessionId = Guid.NewGuid().ToString();

        Assert.Equal("Fix login after refresh", (await client.GenerateAsync("Fix login", Enabled, Ct, sessionId: sessionId)).Title);
        Assert.Equal("Fix login after refresh", (await client.GenerateAsync("Fix login", Enabled, Ct)).Title);

        using var withSession = JsonDocument.Parse(sent[0]);
        Assert.Equal(["text", "sessionId"], withSession.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(sessionId, withSession.RootElement.GetProperty("sessionId").GetString());
        // Without one, the body is what every server already accepted.
        using var without = JsonDocument.Parse(sent[1]);
        Assert.Equal(["text"], without.RootElement.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void StoryIsFramedAsBackgroundRedactedAndBounded()
    {
        var story = new ConversationTitleStory("VIBE-7", new string('t', 300),
            "Filter history. password=hunter2 " + new string('d', 3000));

        var text = ConversationTitleClient.ComposeRequest("Add the provider filter", story, Enabled.ApiKey);

        var parts = text.Split("\n\n");
        Assert.Equal(2, parts.Length);
        var lines = parts[0].Split('\n');
        Assert.Equal(ConversationTitleClient.StoryHeading, lines[0]);
        Assert.Equal($"VIBE-7: {new string('t', ConversationTitleClient.MaxStoryTitleChars - 1)}…", lines[1]);
        Assert.StartsWith("Filter history. password=XXXXX ddd", lines[2]);
        Assert.DoesNotContain("hunter2", text);
        Assert.Equal(ConversationTitleClient.MaxStoryDescriptionChars, lines[2].Length);
        Assert.EndsWith("d…", lines[2]);
        Assert.Equal($"{ConversationTitleClient.UserTextHeading}\nAdd the provider filter", parts[1]);

        var bare = ConversationTitleClient.ComposeRequest("Add the provider filter", new("VIBE-7", "Better filters", "  "), Enabled.ApiKey);
        Assert.Equal($"{ConversationTitleClient.StoryHeading}\nVIBE-7: Better filters\n\n{ConversationTitleClient.UserTextHeading}\nAdd the provider filter", bare);
    }

    [Fact]
    public void BoundPrefersWordBreaksAndNeverEndsInsideASurrogatePair()
    {
        const int max = ConversationTitleClient.MaxUserTextChars;
        var text = new string('a', max - 2) + "\U0001F600" + "tail";
        Assert.Equal(new string('a', max - 2) + "…", ConversationTitleClient.Bound(text, max));
        Assert.Equal("hello world…", ConversationTitleClient.Bound("hello world again", 12));
        Assert.Equal("alpha beta…", ConversationTitleClient.Bound("alpha beta gamma delta", 15));
        Assert.Equal("short", ConversationTitleClient.Bound("short", 10));
    }

    [Fact]
    public async Task FallbackTitleIsPermanentAndNeverReturned()
    {
        var result = await Create(new Handler((_, _) => Task.FromResult(Reply("{\"title\":\"New conversation\"}"))))
            .GenerateAsync("hi", Enabled, Ct);
        Assert.Null(result.Title);
        Assert.True(result.Permanent);
        Assert.False(result.KeyWide);
    }

    [Theory]
    [InlineData("password=hunter2")]
    [InlineData("{\"password\":\"hunter2\"}")]
    [InlineData("Authorization: Bearer hunter2")]
    [InlineData("postgresql://user:hunter2@db.example/app")]
    [InlineData("tool --password hunter2")]
    [InlineData("<password>hunter2</password>")]
    [InlineData("deploy with synthetic-api-key")]
    public async Task CredentialsAreMaskedInTheRequestAndRejectedAsTitles(string credential)
    {
        string? sentText = null;
        var handler = new Handler(async (request, ct) =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            sentText = json.RootElement.GetProperty("text").GetString();
            return Reply(JsonSerializer.Serialize(new { title = credential }));
        });

        var result = await Create(handler).GenerateAsync(
            $"User: keep this context\n{credential}\nAgent: keep the answer", Enabled, Ct);

        Assert.NotNull(sentText);
        Assert.DoesNotContain("hunter2", sentText);
        Assert.DoesNotContain(Enabled.ApiKey, sentText);
        Assert.Contains("XXXXX", sentText);
        Assert.StartsWith($"{ConversationTitleClient.UserTextHeading}\nUser: keep this context\n", sentText);
        Assert.EndsWith("\nAgent: keep the answer", sentText);
        Assert.Null(result.Title);
        Assert.False(result.KeyWide);
    }

    [Theory]
    [InlineData("Fix password reset after refresh")]
    [InlineData("Password reset email")]
    [InlineData("Token budget tuning")]
    [InlineData("I want my password alg to be BlowFish not this stupid PBKDF2 thing?")]
    [InlineData("Support Basic authorization headers")]
    [InlineData("Preserve cookie settings")]
    [InlineData("Preserve literal \\u0041 escapes")]
    [InlineData("Connect postgresql://db.example/app")]
    [InlineData("Use <configuration>localhost</configuration>")]
    public async Task OrdinaryCredentialDiscussionIsPreserved(string text)
    {
        var handler = new Handler(async (request, ct) =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal($"{ConversationTitleClient.UserTextHeading}\n{text}", json.RootElement.GetProperty("text").GetString());
            return Reply(JsonSerializer.Serialize(new { title = text }));
        });

        Assert.Equal(text, (await Create(handler).GenerateAsync(text, Enabled, Ct)).Title);
    }

    [Theory]
    [InlineData(false, "synthetic-api-key")]
    [InlineData(true, "")]
    public async Task MissingPermissionOrKeyNeverSends(bool enabled, string key)
    {
        var settings = new ConversationTitleSettings(enabled, key);
        var handler = new Handler((_, _) => throw new InvalidOperationException("Must not send"));
        var client = new ConversationTitleClient(new HttpClient(handler), () => settings);
        Assert.Null((await client.GenerateAsync("full transcript", settings, Ct)).Title);
        Assert.Equal(0, handler.Count);
    }

    [Theory]
    [InlineData(401, 3600, false, true)]
    [InlineData(403, 3600, false, true)]
    [InlineData(404, 3600, false, true)]
    [InlineData(405, 3600, false, true)]
    [InlineData(429, 120, false, true)]
    [InlineData(503, 120, false, true)]
    [InlineData(502, 300, false, true)]
    [InlineData(504, 300, false, true)]
    [InlineData(500, 300, false, false)]
    [InlineData(413, 300, true, false)]
    [InlineData(302, 300, true, false)]
    public async Task ErrorsPreserveExistingTitleAndChooseBackoff(int code, int seconds, bool permanent, bool keyWide)
    {
        var handler = new Handler((_, _) =>
        {
            var response = Reply("untrusted error text containing synthetic-api-key", (HttpStatusCode)code);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
            return Task.FromResult(response);
        });
        var result = await Create(handler).GenerateAsync("full transcript", Enabled, Ct);
        Assert.Null(result.Title);
        Assert.Equal(TimeSpan.FromSeconds(seconds), result.RetryAfter);
        Assert.Equal(permanent, result.Permanent);
        Assert.Equal(keyWide, result.KeyWide);
        Assert.Equal("http_error", result.Outcome);
        Assert.Equal(code, result.HttpStatusCode);
    }

    [Fact]
    public async Task UnreachableEndpointPausesTheKey()
    {
        var result = await Create(new Handler((_, _) => throw new HttpRequestException("connection refused")))
            .GenerateAsync("full transcript", Enabled, Ct);
        Assert.Null(result.Title);
        Assert.True(result.KeyWide);
        Assert.Equal("network_error:Unknown", result.Outcome);
        Assert.Null(result.HttpStatusCode);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"title\":\" \"}")]
    [InlineData("{\"title\":42}")]
    [InlineData("{\"title\":\"line\\nline\"}")]
    [InlineData("{\"title\":\"synthetic-api-key\"}")]
    [InlineData("{\"title\":\"password=do-not-save-secret\"}")]
    [InlineData("{\"title\":\"\\u202ehidden\"}")]
    public async Task InvalidTitlesAreNeverReturned(string response)
    {
        var result = await Create(new Handler((_, _) => Task.FromResult(Reply(response))))
            .GenerateAsync("full transcript", Enabled, Ct);
        Assert.Null(result.Title);
        Assert.Equal(200, result.HttpStatusCode);
        Assert.Contains(result.Outcome, new[] { "invalid_json", "invalid_title" });
    }

    [Theory]
    [InlineData(161)]
    [InlineData(9000)]
    public async Task OversizedTitlesOrResponsesAreRejected(int size)
    {
        var result = await Create(new Handler((_, _) => Task.FromResult(Reply("{\"title\":\"" + new string('a', size) + "\"}"))))
            .GenerateAsync("full transcript", Enabled, Ct);
        Assert.Null(result.Title);
    }

    [Fact]
    public async Task ResponseLimitAppliesWithoutContentLength()
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekableStream(new byte[9000]))
        }));
        Assert.Null((await Create(handler).GenerateAsync("full transcript", Enabled, Ct)).Title);
    }

    [Fact]
    public async Task SettingsChangeDuringRequestDiscardsResult()
    {
        var settings = Enabled;
        var handler = new Handler((_, _) =>
        {
            settings = new(true, "replacement-key");
            return Task.FromResult(Reply("{\"title\":\"Late title\"}"));
        });
        var client = new ConversationTitleClient(new HttpClient(handler), () => settings);
        Assert.Null((await client.GenerateAsync("full transcript", Enabled, Ct)).Title);
    }

    [Fact]
    public async Task DisablingRemoteAccessCancelsInflightRequest()
    {
        var settings = Enabled;
        var handler = new Handler(async (_, ct) =>
        {
            settings = new(false, Enabled.ApiKey);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Unreachable");
        });
        var client = new ConversationTitleClient(new HttpClient(handler), () => settings);
        var result = await client.GenerateAsync("full transcript", Enabled, Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Null(result.Title);
        Assert.Equal("settings_changed_or_disabled", result.Outcome);
    }

    [Fact]
    public async Task TimeoutIsRetryableButShutdownPropagatesCancellation()
    {
        var handler = new Handler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Unreachable");
        });
        var client = new ConversationTitleClient(new HttpClient(handler), () => Enabled, TimeSpan.FromMilliseconds(20));
        var timedOut = await client.GenerateAsync("full transcript", Enabled, Ct);
        Assert.Null(timedOut.Title);
        Assert.False(timedOut.KeyWide); // A slow request is this conversation's problem.
        Assert.Equal("timeout", timedOut.Outcome);
        Assert.Null(timedOut.HttpStatusCode);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GenerateAsync("full transcript", Enabled, cancelled.Token));
    }

    private static ConversationTitleClient Create(Handler handler) => new(new HttpClient(handler), () => Enabled);
    private static HttpResponseMessage Reply(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            return send(request, cancellationToken);
        }
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
