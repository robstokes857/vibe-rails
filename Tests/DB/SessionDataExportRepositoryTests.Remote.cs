using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VibeRails.DB;
using VibeRails.Services.Git;
using Xunit;

namespace Tests.DB;

public sealed partial class SessionDataExportRepositoryTests
{
    [Theory]
    [InlineData("git@example.org:Owner/Repo.git")]
    [InlineData("https://example.org/Owner/Repo/")]
    [InlineData("ssh://git@EXAMPLE.org:2222/Owner/Repo.git/")]
    [InlineData("https://user:placeholder@example.org:8443/Owner/Repo?opaque=ignored#unused")]
    public void NetworkRemotesShareAnIdentity(string remote)
    {
        var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("example.org/Owner/Repo")));
        Assert.Equal(expected, SessionRepoIdentity.Digest(remote));
        Assert.NotEqual(expected, SessionRepoIdentity.Digest("https://example.org/owner/repo"));
    }

    [Theory]
    [InlineData(@"D:\private\repo.git")]
    [InlineData("file:///tmp/repository")]
    [InlineData("relative/path")]
    [InlineData("https://example.org/")]
    [InlineData("ext::command")]
    public void LocalAndUnrecognizedRemotesHaveNoNetworkIdentity(string remote) =>
        Assert.Null(SessionRepoIdentity.Digest(remote));

    [Fact]
    public async Task SessionCapturesOriginOnceAndOnlyExportsTheDigest()
    {
        var ct = TestContext.Current.CancellationToken;
        var identity = new SessionRepoIdentity();
        async Task Git(params string[] args) => Assert.True((await GitCli.RunAsync(_root, args, ct)).Succeeded);
        Assert.Null(await identity.CaptureAsync(_root));
        await Git("init");
        Assert.Null(await identity.CaptureAsync(_root));
        await Git("remote", "add", "mirror", "https://example.org/mirror");
        Assert.Equal(SessionRepoIdentity.Digest("https://example.org/mirror"), await identity.CaptureAsync(_root));
        await Git("remote", "add", "second", "https://example.org/second");
        Assert.Null(await identity.CaptureAsync(_root));
        await Git("remote", "add", "origin", "https://example.org/Owner/Repo.git");
        var repo = new Repository(_connectionString, repoIdentity: identity);
        var sessionId = Guid.NewGuid().ToString("D");
        var work = Directory.CreateDirectory(Path.Combine(_root, "sub")).FullName;
        await repo.CreateSessionAsync(sessionId, "codex", null, work, Environment.ProcessId);
        await Git("remote", "set-url", "origin", "https://example.org/changed");
        await repo.CompleteSessionAsync(sessionId, 0);
        await using var output = new MemoryStream();
        await repo.WriteSessionExportAsync(sessionId, output, ct);
        using var document = JsonDocument.Parse(output.ToArray());
        var root = document.RootElement;
        Assert.Equal(3, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(SessionRepoIdentity.Digest("git@example.org:Owner/Repo.git"), root.GetProperty("repoRemoteHash").GetString());
        Assert.False(root.GetProperty("session").TryGetProperty("repoRemoteHash", out _));
        Assert.DoesNotContain("example.org", root.GetRawText());
    }
}
