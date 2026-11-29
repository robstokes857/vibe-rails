using System.Net;
using VibeRails.Services.Board.Sync;
using Xunit;

namespace Tests.Services.Board;

public sealed class RemoteSafetyClientTests
{
    [Fact]
    public async Task HoldSurvivesRestartKeyRotationAndExpiryUntilExplicitReapproval()
    {
        var folder = Path.Combine(Path.GetTempPath(), "safety-test-" + Guid.NewGuid().ToString("N"));
        var phase = "locked"; var generation = "0"; var account = 1; var blocked = false;
        using var handler = new Handler(() => $$"""{"accountId":{{account}},"generation":"{{generation}}","remoteWork":{"state":"{{phase}}","unlockUtc":null},"uploadsBlocked":{{blocked.ToString().ToLowerInvariant()}}}""", terminalOnly: true);
        RemoteSafetyClient Client(string key) => new(() => new HttpClient(handler, false), () => new Uri("https://server.invalid"), () => key, stateDirectory: folder);
        try
        {
            Assert.Equal("board_remote_sync_paused", (await Assert.ThrowsAsync<BoardSyncClientException>(() => Client("first-key").EnsureAsync(true, false, TestContext.Current.CancellationToken))).Code);
            phase = "recovery_required";
            Assert.True((await Client("rotated-key").StatusAsync(TestContext.Current.CancellationToken)).LocalReviewRequired);
            phase = "enabled"; generation = "1";
            Assert.Equal("account_remote_reapproval_required", (await Assert.ThrowsAsync<BoardSyncClientException>(() => Client("rotated-key").EnsureAsync(true, false, TestContext.Current.CancellationToken))).Code);
            blocked = true;
            var approved = await Client("rotated-key").ApproveAsync("1", 1, "https://server.invalid", TestContext.Current.CancellationToken);
            Assert.False(approved.LocalReviewRequired);
            Assert.True(approved.UploadReviewRequired);
            Assert.Equal("1", await Client("rotated-key").EnsureAsync(true, false, TestContext.Current.CancellationToken));
            Assert.Equal("account_uploads_blocked", (await Assert.ThrowsAsync<BoardSyncClientException>(() => Client("rotated-key").EnsureAsync(false, true, TestContext.Current.CancellationToken))).Code);
            blocked = false;
            Assert.Equal("account_remote_reapproval_required", (await Assert.ThrowsAsync<BoardSyncClientException>(() => Client("rotated-key").EnsureAsync(false, true, TestContext.Current.CancellationToken))).Code);
            await Client("rotated-key").ApproveAsync("1", 1, "https://server.invalid", TestContext.Current.CancellationToken);
            Assert.Equal("1", await Client("rotated-key").EnsureAsync(true, true, TestContext.Current.CancellationToken));
            account = 2; generation = "0";
            Assert.Equal("0", await Client("other-account").EnsureAsync(true, true, TestContext.Current.CancellationToken));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }
    // VIBE-88: an expired or revoked key is not "temporarily unavailable": the caller asks to link again
    // (Board sync stops retrying it, a remote terminal stays local). An unexplained 401 keeps the old answer.
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":"Access denied.","code":"api_key_expired"}""", "api_key_expired")]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":"Access denied.","code":"api_key_revoked"}""", "api_key_revoked")]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":"Access denied.","code":"unauthorized"}""", "account_remote_access_unavailable")]
    [InlineData(HttpStatusCode.Unauthorized, "not json", "account_remote_access_unavailable")]
    [InlineData(HttpStatusCode.InternalServerError, """{"code":"api_key_expired"}""", "account_remote_access_unavailable")]
    public async Task AKeyTheHostRefusesForGoodSaysSo(HttpStatusCode status, string body, string expectedCode)
    {
        using var handler = new Refusing(status, body);
        var client = new RemoteSafetyClient(() => new HttpClient(handler, false), () => new Uri("https://server.invalid"), () => "old-key",
            stateDirectory: Path.Combine(Path.GetTempPath(), "safety-test-" + Guid.NewGuid().ToString("N")));

        var error = await Assert.ThrowsAsync<BoardSyncClientException>(() => client.EnsureAsync(true, false, TestContext.Current.CancellationToken));

        Assert.Equal(expectedCode, error.Code);
    }

    [Fact]
    public async Task EnsureStatusNamesTheKeysAccount()
    {
        var folder = Path.Combine(Path.GetTempPath(), "safety-test-" + Guid.NewGuid().ToString("N"));
        using var handler = new Handler(() => """{"accountId":42,"generation":"0","remoteWork":{"state":"enabled","unlockUtc":null},"uploadsBlocked":false}""");
        try
        {
            var status = await new RemoteSafetyClient(() => new HttpClient(handler, false), () => new Uri("https://server.invalid"), () => "key",
                stateDirectory: folder).EnsureStatusAsync(true, false, TestContext.Current.CancellationToken);
            Assert.Equal((42, "0"), (status.AccountId, status.Generation));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    private sealed class Refusing(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    private sealed class Handler(Func<string> response, bool terminalOnly = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(terminalOnly && request.RequestUri!.AbsolutePath.Contains("/boards/") ? HttpStatusCode.Forbidden : HttpStatusCode.OK) { Content = new StringContent(response()) });
    }
}
