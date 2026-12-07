using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using VibeRails;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Interfaces;
using VibeRails.Routes;
using VibeRails.Services;
using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Routes;

/// <summary>
/// VIBE-319: <c>POST /api/v1/git/open-directory</c> starts another VibeRails backend in the given
/// directory. It is a dashboard action, and it takes only a directory the filesystem browser would
/// open: a UNC path used to start a backend on a remote share. No test here reaches a real start.
/// VB-0JWK0-467: it also refuses a personal or system folder, the dashboard reports whether its
/// own launch folder can be a project, and the Open a project dialog reads its list from here.
/// </summary>
public sealed class ProjectRoutesOpenDirectoryTests
{
    private const string Route = "/api/v1/git/open-directory";
    private const string RecentRoute = "/api/v1/projects/recent";
    private static readonly HttpClient SharedClient = new();

    /// <summary>A filesystem root: never a project, never a link, present on every machine.</summary>
    private static readonly string NotAProject = Path.GetPathRoot(Path.GetTempPath())!;

    [Theory]
    [InlineData(Route, true, true)]
    [InlineData(Route, false, false)]
    [InlineData(RecentRoute, true, true)]
    [InlineData(RecentRoute, false, false)]
    public async Task OnlyTheActiveRootMapsTheRoute(string route, bool isActiveRoot, bool expected)
    {
        await using var app = Build(isActiveRoot);

        var mapped = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Any(endpoint => endpoint.RoutePattern.RawText == route);

        Assert.Equal(expected, mapped);
    }

    [Fact]
    public async Task APersonalOrSystemFolderIsRefusedBeforeAnythingStarts()
    {
        var (status, error) = await PostAsync(NotAProject);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("cannot be opened as a project", error?.Error);
    }

    [Fact]
    public void TheRefusalNamesTheFolderAndSaysWhatToChoose()
    {
        var desktop = Path.Combine(Path.GetTempPath(), "Desktop") + Path.DirectorySeparatorChar;

        Assert.Equal(
            "Desktop holds personal or system files, so it cannot be opened as a project. Choose the folder inside it that holds your code.",
            OpenProjectRoutes.NotAProjectMessage(desktop));
        Assert.StartsWith(NotAProject + " holds", OpenProjectRoutes.NotAProjectMessage(NotAProject));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheContextSaysWhetherTheLaunchFolderCanBeAProject(bool canBeProject)
    {
        var launchDirectory = canBeProject
            ? Path.Combine(Path.GetTempPath(), $"viberails-context-{Guid.NewGuid():N}")
            : NotAProject;
        await using var app = Build(isActiveRoot: true, launchDirectory);
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var context = await SharedClient.GetFromJsonAsync(
                new Uri(new Uri(app.Urls.First()), "/api/v1/context"),
                AppJsonSerializerContext.Default.ContextResponse,
                TestContext.Current.CancellationToken);

            Assert.Equal(canBeProject, context!.CanBeProject);
            Assert.Equal(launchDirectory, context.LaunchDirectory);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ADashboardWithARunningTerminalIsNeverToldToClose()
    {
        var idle = new TerminalTabStatusResponse("idle", DateTime.UtcNow, HasActiveSession: false);
        var busy = new TerminalTabStatusResponse("busy", DateTime.UtcNow, HasActiveSession: true);
        var silent = new TerminalTabStatusResponse("silent", DateTime.UtcNow, HasActiveSession: false, StatusAvailable: false);

        Assert.False(await HasSessionAsync());
        Assert.False(await HasSessionAsync(idle));
        Assert.True(await HasSessionAsync(idle, busy));
        // A tab that cannot say what it is doing may be working, and so may a list that cannot be read.
        Assert.True(await HasSessionAsync(silent));
        var broken = new Mock<ITerminalTabHostService>();
        broken.Setup(x => x.ListTabsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("tab host"));
        Assert.True(await HasSessionAsync(broken.Object));
        // A backend with no terminal tabs at all has nothing to lose.
        await using var none = new ServiceCollection().BuildServiceProvider();
        Assert.False(await OpenProjectRoutes.HasTerminalSessionAsync(none, TestContext.Current.CancellationToken));
    }

    private static Task<bool> HasSessionAsync(params TerminalTabStatusResponse[] tabs)
    {
        var host = new Mock<ITerminalTabHostService>();
        host.Setup(x => x.ListTabsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(tabs);
        return HasSessionAsync(host.Object);
    }

    private static async Task<bool> HasSessionAsync(ITerminalTabHostService host)
    {
        await using var services = new ServiceCollection().AddSingleton(host).BuildServiceProvider();
        return await OpenProjectRoutes.HasTerminalSessionAsync(services, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RecentProjectsAreReadFromStoredHistory()
    {
        var project = Path.Combine(Path.GetTempPath(), $"viberails-recent-route-{Guid.NewGuid():N}");
        Directory.CreateDirectory(project);
        var used = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var repository = new Mock<IRepository>();
        repository.Setup(x => x.GetRecentProjectUsesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new (string, DateTime)[] { (project, used), (NotAProject, used) });
        repository.Setup(x => x.GetProjectDisplayNameAsync(project, It.IsAny<CancellationToken>())).ReturnsAsync("Demo");
        await using var app = Build(isActiveRoot: true, NotAProject, repository.Object);
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var recent = await SharedClient.GetFromJsonAsync(
                new Uri(new Uri(app.Urls.First()), RecentRoute),
                AppJsonSerializerContext.Default.RecentProjectsResponse,
                TestContext.Current.CancellationToken);

            // The launch folder itself, a filesystem root, is in the history and is not offered.
            var listed = Assert.Single(recent!.Projects);
            Assert.Equal(new RecentProjectResponse("Demo", project, used), listed);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            Directory.Delete(project);
        }
    }

    [Theory]
    [InlineData("relative/project")]
    [InlineData("UNC")]
    public async Task NonLocalOrRelativeDirectoriesAreRefused(string directory)
    {
        if (directory == "UNC")
            directory = OperatingSystem.IsWindows() ? @"\\localhost\c$\Windows" : "//localhost/share/project";

        var (status, error) = await PostAsync(directory);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.NotNull(error);
    }

    [Fact]
    public async Task AMissingDirectoryIsNotFound()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"viberails-open-directory-{Guid.NewGuid():N}");

        var (status, _) = await PostAsync(missing);

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    private static async Task<(HttpStatusCode Status, ErrorResponse? Error)> PostAsync(string directory)
    {
        await using var app = Build(isActiveRoot: true);
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            using var response = await SharedClient.PostAsJsonAsync(
                new Uri(new Uri(app.Urls.First()), Route),
                new GitOpenDirectoryRequest(directory),
                AppJsonSerializerContext.Default.GitOpenDirectoryRequest,
                TestContext.Current.CancellationToken);
            var error = await response.Content.ReadFromJsonAsync(
                AppJsonSerializerContext.Default.ErrorResponse,
                TestContext.Current.CancellationToken);
            return (response.StatusCode, error);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }
    }

    private static WebApplication Build(bool isActiveRoot, string? launchDirectory = null, IRepository? repository = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(new ProcessRole(IsActiveRootBackend: isActiveRoot, IsTerminalTabChild: !isActiveRoot));
        builder.Services.AddSingleton(Mock.Of<IGitService>());
        builder.Services.AddSingleton(Mock.Of<IFileService>());
        builder.Services.AddSingleton(repository ?? Mock.Of<IRepository>());
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default));

        var app = builder.Build();
        ProjectRoutes.Map(app, launchDirectory ?? Path.GetTempPath());
        return app;
    }
}
