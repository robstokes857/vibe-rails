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
using Xunit;

namespace Tests.Routes;

/// <summary>
/// VIBE-319: <c>POST /api/v1/git/open-directory</c> starts another VibeRails backend in the given
/// directory. It is a dashboard action, and it takes only a directory the filesystem browser would
/// open: a UNC path used to start a backend on a remote share. No test here reaches a real start.
/// </summary>
public sealed class ProjectRoutesOpenDirectoryTests
{
    private const string Route = "/api/v1/git/open-directory";
    private static readonly HttpClient SharedClient = new();

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task OnlyTheActiveRootMapsTheRoute(bool isActiveRoot, bool expected)
    {
        await using var app = Build(isActiveRoot);

        var mapped = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Any(endpoint => endpoint.RoutePattern.RawText == Route);

        Assert.Equal(expected, mapped);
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

    private static WebApplication Build(bool isActiveRoot)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(new ProcessRole(IsActiveRootBackend: isActiveRoot, IsTerminalTabChild: !isActiveRoot));
        builder.Services.AddSingleton(Mock.Of<IGitService>());
        builder.Services.AddSingleton(Mock.Of<IFileService>());
        builder.Services.AddSingleton(Mock.Of<IRepository>());
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default));

        var app = builder.Build();
        ProjectRoutes.Map(app, Path.GetTempPath());
        return app;
    }
}
