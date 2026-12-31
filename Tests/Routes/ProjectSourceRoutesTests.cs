using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Routes;
using VibeRails.Services;
using VibeRails.Services.GitPreflight;
using VibeRails.Utils;
using Xunit;

namespace Tests.Routes;

[Collection("ProcessEnvIsolation")]
public sealed class ProjectSourceRoutesTests
{
    private static readonly HttpClient Client = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProjectSource_RequiresRootDashboardAndAnAllowedProject(bool rootDashboard)
    {
        var token = TestContext.Current.CancellationToken;
        var oldRoot = ParserConfigs.GetRootPath();
        var oldGit = ParserConfigs.GetIsInGit();
        var oldBranch = ParserConfigs.GetGitBranch();
        var oldRemote = ParserConfigs.GetGitRemoteUrl();
        var directory = Directory.CreateTempSubdirectory("studio-project-");
        try
        {
            ParserConfigs.SetGitState(directory.FullName, isInGit: false);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "welcome.txt"), "Hello Studio", token);
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var git = new Mock<IGitService>();
            git.Setup(service => service.GetRootPathAsync(It.IsAny<CancellationToken>())).ReturnsAsync("");
            builder.Services.AddSingleton(git.Object);
            builder.Services.AddSingleton(Mock.Of<IHookInstallationService>());
            builder.Services.AddSingleton(Mock.Of<IGitPreflightPipeline>());
            builder.Services.AddSingleton(Mock.Of<IGitWorkingTreeSnapshotProvider>());
            builder.Services.AddSingleton(Mock.Of<ICodeAnalyzerIgnoreStore>());
            builder.Services.ConfigureHttpJsonOptions(options =>
                options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default));
            await using var app = builder.Build();
            HookRoutes.Map(app, rootDashboard ? directory.FullName : null);
            await app.StartAsync(token);
            var route = app.Urls.Single() + "/api/v1/code-analyzer/source?path=";
            const string project = "&scope=project";

            using var source = await Client.GetAsync(route + "welcome.txt" + project, token);
            Assert.Equal(rootDashboard ? HttpStatusCode.OK : HttpStatusCode.BadRequest, source.StatusCode);
            if (rootDashboard) Assert.Contains("Hello Studio", await source.Content.ReadAsStringAsync(token));
            foreach (var path in new[] { "../outside", "/absolute", "nested/../../file", @"..\outside", "" })
            {
                using var blocked = await Client.GetAsync(route + Uri.EscapeDataString(path) + project, token);
                Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
            }
            git.Verify(service => service.GetRootPathAsync(It.IsAny<CancellationToken>()), Times.Never);
            using var ordinary = await Client.GetAsync(route + "welcome.txt", token);
            Assert.Equal(HttpStatusCode.BadRequest, ordinary.StatusCode);

            ParserConfigs.SetGitState(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), isInGit: false);
            using var personal = await Client.GetAsync(route + "welcome.txt" + project, token);
            Assert.Equal(HttpStatusCode.BadRequest, personal.StatusCode);
        }
        finally
        {
            ParserConfigs.SetGitState(oldRoot, oldGit, oldBranch, oldRemote);
            directory.Delete(recursive: true);
        }
    }
}
