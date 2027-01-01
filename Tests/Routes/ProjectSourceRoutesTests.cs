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
using VibeRails.Services;
using VibeRails.Services.GitPreflight;
using VibeRails.Utils;
using Xunit;

namespace Tests.Routes;

[Collection("ProcessEnvIsolation")]
public sealed class ProjectSourceRoutesTests : IDisposable
{
    private static readonly HttpClient Client = new();
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("studio-project-");
    private readonly string _oldRoot = ParserConfigs.GetRootPath();
    private readonly bool _oldGit = ParserConfigs.GetIsInGit();
    private readonly string? _oldBranch = ParserConfigs.GetGitBranch();
    private readonly string? _oldRemote = ParserConfigs.GetGitRemoteUrl();
    private readonly AuthService _auth = new();
    private readonly Mock<IGitService> _git = new();

    public void Dispose()
    {
        ParserConfigs.SetGitState(_oldRoot, _oldGit, _oldBranch, _oldRemote);
        _directory.Delete(recursive: true);
    }

    private WebApplication BuildApp(string? launchDirectory)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _git.Setup(service => service.GetRootPathAsync(It.IsAny<CancellationToken>())).ReturnsAsync("");
        builder.Services.AddSingleton(_git.Object);
        builder.Services.AddSingleton<IAuthService>(_auth);
        builder.Services.AddSingleton(Mock.Of<IHookInstallationService>());
        builder.Services.AddSingleton(Mock.Of<IGitPreflightPipeline>());
        builder.Services.AddSingleton(Mock.Of<IGitWorkingTreeSnapshotProvider>());
        builder.Services.AddSingleton(Mock.Of<ICodeAnalyzerIgnoreStore>());
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default));
        var app = builder.Build();
        app.UseMiddleware<CookieAuthMiddleware>();
        HookRoutes.Map(app, launchDirectory);
        return app;
    }

    private async Task<HttpResponseMessage> ReadAsync(WebApplication app, string? expectedRoot,
        string path = "welcome.txt", string? scope = "project", bool session = true, bool tab = true)
    {
        var url = app.Urls.Single() + "/api/v1/code-analyzer/source?path=" + Uri.EscapeDataString(path);
        if (scope is not null) url += "&scope=" + scope;
        if (expectedRoot is not null) url += "&expectedRoot=" + Uri.EscapeDataString(expectedRoot);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (session) request.Headers.Add("viberails_session", _auth.GetInstanceToken());
        if (tab) request.Headers.Add("viberails_tab", _auth.GetTabToken());
        return await Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProjectSource_RequiresRootDashboardAndAnAllowedProject(bool rootDashboard)
    {
        var token = TestContext.Current.CancellationToken;
        var root = _directory.FullName;
        ParserConfigs.SetGitState(root, isInGit: false);
        await File.WriteAllTextAsync(Path.Combine(root, "welcome.txt"), "Hello Studio", token);
        await using var app = BuildApp(rootDashboard ? root : null);
        await app.StartAsync(token);

        using var source = await ReadAsync(app, root);
        Assert.Equal(rootDashboard ? HttpStatusCode.OK : HttpStatusCode.BadRequest, source.StatusCode);
        if (rootDashboard) Assert.Contains("Hello Studio", await source.Content.ReadAsStringAsync(token));
        foreach (var path in new[] { "../outside", "/absolute", "nested/../../file", @"..\outside", "" })
        {
            using var blocked = await ReadAsync(app, root, path);
            Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        }
        _git.Verify(service => service.GetRootPathAsync(It.IsAny<CancellationToken>()), Times.Never);
        using var ordinary = await ReadAsync(app, root, scope: null);
        Assert.Equal(HttpStatusCode.BadRequest, ordinary.StatusCode);

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        ParserConfigs.SetGitState(profile, isInGit: false);
        using var personal = await ReadAsync(app, profile);
        Assert.Equal(HttpStatusCode.BadRequest, personal.StatusCode);
    }

    [Fact]
    public async Task Source_RefusesDirectGitMetadataRequestsRegardlessOfScope()
    {
        var token = TestContext.Current.CancellationToken;
        var root = _directory.FullName;
        var metadata = _directory.CreateSubdirectory(".git").FullName;
        var nested = _directory.CreateSubdirectory("nested").FullName;
        await File.WriteAllTextAsync(Path.Combine(metadata, "config"), "private config", token);
        await File.WriteAllTextAsync(Path.Combine(nested, ".git"), "private pointer", token);
        await File.WriteAllTextAsync(Path.Combine(root, ".gitignore"), "build/", token);
        ParserConfigs.SetGitState(root, isInGit: true);
        await using var app = BuildApp(root);
        _git.Setup(service => service.GetRootPathAsync(It.IsAny<CancellationToken>())).ReturnsAsync(root);
        await app.StartAsync(token);

        foreach (var scope in new string?[] { "project", null, "unpushed" })
        {
            foreach (var path in new[] { ".git/config", ".Git/CONFIG", @"nested\.Git", "nested/.git", "nested/../.git/config" })
            {
                using var blocked = await ReadAsync(app, root, path, scope);
                Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
                Assert.DoesNotContain("private", await blocked.Content.ReadAsStringAsync(token));
            }
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var alias in new[] { ".git./config", ".git /config", "GIT~1/config", "nested/.git::$DATA" })
            {
                using var blocked = await ReadAsync(app, root, alias, scope: null);
                Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
            }
        }

        using var ignore = await ReadAsync(app, root, ".gitignore");
        Assert.Equal(HttpStatusCode.OK, ignore.StatusCode);
        Assert.Contains("build/", await ignore.Content.ReadAsStringAsync(token));

        ParserConfigs.SetGitState(metadata, isInGit: false);
        using var inside = await ReadAsync(app, metadata, "config");
        Assert.Equal(HttpStatusCode.BadRequest, inside.StatusCode);
    }

    [Fact]
    public async Task ProjectSource_RequiresBothCredentialsBeforeCheckingTheExpectedRoot()
    {
        ParserConfigs.SetGitState(_directory.FullName, isInGit: false);
        await using var app = BuildApp(_directory.FullName);
        await app.StartAsync(TestContext.Current.CancellationToken);
        foreach (var (session, tab) in new[] { (false, false), (true, false), (false, true) })
        {
            using var unauthorized = await ReadAsync(app, "stale", session: session, tab: tab);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        }
        using var missing = await ReadAsync(app, null);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    [Fact]
    public async Task ProjectSource_RejectsAStaleTreeInsteadOfReadingTheSameNameFromTheNewRoot()
    {
        var token = TestContext.Current.CancellationToken;
        var launch = _directory.CreateSubdirectory("nested & local").FullName;
        var discovered = _directory.FullName;
        await File.WriteAllTextAsync(Path.Combine(launch, "welcome.txt"), "Launch copy", token);
        await File.WriteAllTextAsync(Path.Combine(discovered, "welcome.txt"), "Repository copy", token);
        ParserConfigs.SetGitState("", isInGit: false);
        await using var app = BuildApp(launch);
        await app.StartAsync(token);

        using var first = await ReadAsync(app, launch);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Contains("Launch copy", await first.Content.ReadAsStringAsync(token));

        ParserConfigs.SetGitState(discovered, isInGit: true);
        using var stale = await ReadAsync(app, launch);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var error = await stale.Content.ReadAsStringAsync(token);
        Assert.Contains("Refresh", error);
        Assert.DoesNotContain("Repository copy", error);
        Assert.DoesNotContain("Launch copy", error);
        Assert.Equal(discovered, ParserConfigs.GetRootPath());

        using var refreshed = await ReadAsync(app, discovered);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        Assert.Contains("Repository copy", await refreshed.Content.ReadAsStringAsync(token));
        _git.Verify(service => service.GetRootPathAsync(It.IsAny<CancellationToken>()), Times.Never);

        // Ordinary code reports remain rooted in Git, independent of the sidebar context.
        _git.Setup(service => service.GetRootPathAsync(It.IsAny<CancellationToken>())).ReturnsAsync(discovered);
        using var ordinary = await ReadAsync(app, null, scope: null);
        Assert.Equal(HttpStatusCode.OK, ordinary.StatusCode);
        Assert.Contains("Repository copy", await ordinary.Content.ReadAsStringAsync(token));
    }
}
