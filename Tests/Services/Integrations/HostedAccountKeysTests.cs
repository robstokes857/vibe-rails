using System.Net;
using System.Text;
using VibeRails.Services.Board.Sync;
using VibeRails.Services.Integrations.VibeCodeRemote;
using Xunit;

namespace Tests.Services.Integrations;

/// <summary>
/// VIBE-377: which hosted account each API key belongs to, so ledgers pinned to an earlier key of the
/// same account carry on after the account is linked again. Two keys are the same account only when
/// both are recorded with the same origin and account id; nothing else is ever treated as proof.
/// </summary>
public sealed class HostedAccountKeysTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vb-hosted-accounts-" + Guid.NewGuid().ToString("N"));
    private static readonly HostedAccount Seven = new("https://viberails.ai", 7);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void SameAccountNeedsBothKeysRecordedWithTheSameOriginAndAccount()
    {
        var keys = new HostedAccountKeys(_directory);
        var first = HostedAccountKeys.Fingerprint("first-key");
        var relinked = HostedAccountKeys.Fingerprint("relinked-key");
        var other = HostedAccountKeys.Fingerprint("other-account-key");
        var local = HostedAccountKeys.Fingerprint("local-front-key");
        var unknown = HostedAccountKeys.Fingerprint("never-recorded-key");

        keys.Record(first, Seven);
        keys.RecordKey("relinked-key", new("https://viberails.ai/api/v1/data-exports", 7)); // the origin is the authority only
        keys.Record(other, new("https://viberails.ai", 8));
        keys.Record(local, new("http://localhost:5199", 7)); // the same id on another host is another account

        Assert.True(keys.SameAccount(first, relinked));
        Assert.True(keys.SameAccount(relinked, first));
        Assert.False(keys.SameAccount(first, other));
        Assert.False(keys.SameAccount(first, local));
        Assert.False(keys.SameAccount(first, unknown));
        Assert.True(keys.SameAccount(unknown, unknown)); // the same key needs no record
        Assert.False(keys.SameAccount(null, first));
        Assert.False(keys.SameAccount(first, ""));
        Assert.Equal([relinked, first], keys.SameAccountFingerprints(relinked)); // the key in use first
        Assert.Equal([unknown], keys.SameAccountFingerprints(unknown));
        Assert.DoesNotContain(other, keys.SameAccountFingerprints(first));
    }

    [Fact]
    public void RecordsSurviveARestart_HoldOnlyTheAccount_AndRejectWhatCouldEscapeTheFolder()
    {
        new HostedAccountKeys(_directory).RecordKey("first-key", Seven);
        new HostedAccountKeys(_directory).Record("../../outside", Seven);
        new HostedAccountKeys(_directory).Record(HostedAccountKeys.Fingerprint("bad-origin"), new("ftp://viberails.ai", 7));
        new HostedAccountKeys(_directory).Record(HostedAccountKeys.Fingerprint("no-account"), new("https://viberails.ai", 0));

        var restarted = new HostedAccountKeys(_directory);
        Assert.Equal(Seven, restarted.Find(HostedAccountKeys.Fingerprint("first-key")));
        var file = Assert.Single(Directory.GetFiles(_directory));
        Assert.Equal(HostedAccountKeys.Fingerprint("first-key") + ".json", Path.GetFileName(file));
        var text = File.ReadAllText(file);
        Assert.DoesNotContain("first-key", text);
        Assert.Contains("\"accountId\":7", text);
        Assert.Null(restarted.Find("../../outside"));
    }

    [Fact]
    public async Task ResolveAsksOnceForAnUnrecordedKey_AndBacksOffAfterAFailure()
    {
        var clock = new ManualTime();
        var asked = new List<string>();
        HostedAccount? answer = null;
        var keys = new HostedAccountKeys(_directory, (key, _) =>
        {
            asked.Add(key);
            return answer is null ? throw new HttpRequestException("offline") : Task.FromResult<HostedAccount?>(answer);
        }, clock);

        Assert.Null(await keys.ResolveAsync("  ", Ct));
        Assert.Null(await keys.ResolveAsync("relinked-key", Ct));
        Assert.Null(await keys.ResolveAsync("relinked-key", Ct)); // not again before the retry delay
        Assert.Single(asked);
        clock.Advance(HostedAccountKeys.RetryDelay);
        Assert.Null(await keys.ResolveAsync("relinked-key", Ct));
        clock.Advance(HostedAccountKeys.RetryDelay); // the delay doubled
        Assert.Null(await keys.ResolveAsync("relinked-key", Ct));
        Assert.Equal(2, asked.Count);
        clock.Advance(HostedAccountKeys.RetryDelay);
        answer = Seven;
        Assert.Equal(Seven, await keys.ResolveAsync("relinked-key", Ct));
        Assert.Equal(Seven, await keys.ResolveAsync("relinked-key", Ct)); // recorded: never asked again
        Assert.Equal(Seven, await new HostedAccountKeys(_directory).ResolveAsync("relinked-key", Ct));
        Assert.Equal(3, asked.Count);
    }

    /// <summary>Every remote-access status read records the key's account; the identity read leaves the approval hold alone.</summary>
    [Fact]
    public async Task TheRemoteAccessStatusRecordsTheKeysAccount_AndIdentifyingWritesNoHold()
    {
        using var handler = new StatusHandler();
        RemoteSafetyClient Client(string key) => new(() => new HttpClient(handler, false), () => new Uri("https://server.invalid/api"),
            () => key, stateDirectory: _directory);

        var identified = await Client("first-key").IdentifyAsync(Ct);
        Assert.Equal((7, "https://server.invalid", false), (identified.AccountId, identified.Destination, identified.LocalReviewRequired));
        Assert.Empty(Directory.GetFiles(_directory)); // no hold file: only the key record below
        await Client("relinked-key").StatusAsync(Ct);
        Assert.NotEmpty(Directory.GetFiles(_directory)); // the ordinary status read keeps its hold file

        var keys = new HostedAccountKeys(HostedAccountKeys.In(_directory));
        Assert.True(keys.SameAccount(HostedAccountKeys.Fingerprint("first-key"), HostedAccountKeys.Fingerprint("relinked-key")));
        Assert.Equal(new HostedAccount("https://server.invalid", 7), keys.Find(HostedAccountKeys.Fingerprint("first-key")));
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"accountId":7,"generation":"0","remoteWork":{"state":"enabled","unlockUtc":null},"uploadsBlocked":false}""",
                    Encoding.UTF8, "application/json")
            });
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
