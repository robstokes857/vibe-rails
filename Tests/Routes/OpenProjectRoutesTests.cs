using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using VibeRails;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Routes;
using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Routes;

/// <summary>
/// VB-0JWK0-467, code review of d3ef570e, finding 1. A browser keeps one Vibe Rails sign-in for
/// all of localhost, and the tab of the dashboard this route starts takes it. The page that
/// asked can sign nothing afterwards, so it asks up front to be replaced and the backend stops
/// itself once it has answered. The start itself is replaced here: no test starts a dashboard.
/// </summary>
public sealed class OpenProjectRoutesTests : IDisposable
{
    private const string Route = "/api/v1/git/open-directory";
    private static readonly HttpClient SharedClient = new();
    private static readonly TerminalTabStatusResponse Busy = new("busy", DateTime.UtcNow, HasActiveSession: true);

    private readonly string _project = Path.Combine(Path.GetTempPath(), $"viberails-open-project-{Guid.NewGuid():N}");
    private readonly List<string> _started = [];

    public OpenProjectRoutesTests() => Directory.CreateDirectory(_project);

    public void Dispose()
    {
        try { Directory.Delete(_project, recursive: true); } catch (IOException) { /* best effort */ }
    }

    [Fact]
    public async Task ABrowserTabThatAsksToBeReplacedIsAnsweredAndThenTheBackendStopsItself()
    {
        await using var app = await StartAsync();
        var stopping = Stopping(app);

        var (status, opened, _) = await PostAsync(app, new GitOpenDirectoryRequest(_project, ReplaceThisWindow: true));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(new GitOpenDirectoryResponse(_project, CloseThisWindow: true), opened);
        Assert.Equal(new[] { _project }, _started.ToArray());
        // It stops with no second request: the page could not sign one any more.
        await stopping.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ThePanelThatDoesNotAskIsLeftRunningEvenWithATerminalOpen()
    {
        await using var app = await StartAsync(startFailure: null, Busy);

        var (status, opened, _) = await PostAsync(app, new GitOpenDirectoryRequest(_project));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(new GitOpenDirectoryResponse(_project, CloseThisWindow: false), opened);
        await AssertStillRunningAsync(app);
    }

    [Fact]
    public async Task AReplacementIsRefusedWhileATerminalRunsAndNothingStarts()
    {
        await using var app = await StartAsync(startFailure: null, Busy);

        var (status, _, error) = await PostAsync(app, new GitOpenDirectoryRequest(_project, ReplaceThisWindow: true));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(OpenProjectRoutes.TerminalRunningMessage, error);
        Assert.Empty(_started);
        await AssertStillRunningAsync(app);
    }

    // Finding 2: a dashboard that started but opened no browser tab is a failed start. The one
    // that asked keeps running, so the user can try again from a window that still works.
    [Fact]
    public async Task AStartThatFailedLeavesThisDashboardRunning()
    {
        const string failure = "Vibe Rails started in that folder but could not open a browser tab.";
        await using var app = await StartAsync(failure);

        var (status, _, error) = await PostAsync(app, new GitOpenDirectoryRequest(_project, ReplaceThisWindow: true));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(failure, error);
        await AssertStillRunningAsync(app);
    }

    [Fact]
    public async Task ARequestThatNamesOnlyTheDirectoryDoesNotStopTheBackend()
    {
        await using var app = await StartAsync();

        using var response = await SharedClient.PostAsync(
            new Uri(new Uri(app.Urls.First()), Route),
            JsonContent.Create(new Dictionary<string, string> { ["directory"] = _project }),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertStillRunningAsync(app);
    }

    private static Task Stopping(WebApplication app)
    {
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Lifetime.ApplicationStopping.Register(() => stopping.TrySetResult());
        return stopping.Task;
    }

    /// <summary>The stop is requested as the response completes, so a moment is long enough to see it.</summary>
    private static async Task AssertStillRunningAsync(WebApplication app)
    {
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(app.Lifetime.ApplicationStopping.IsCancellationRequested);
    }

    private static async Task<(HttpStatusCode Status, GitOpenDirectoryResponse? Opened, string? Error)> PostAsync(
        WebApplication app, GitOpenDirectoryRequest request)
    {
        using var response = await SharedClient.PostAsJsonAsync(
            new Uri(new Uri(app.Urls.First()), Route),
            request,
            AppJsonSerializerContext.Default.GitOpenDirectoryRequest,
            TestContext.Current.CancellationToken);
        if (response.IsSuccessStatusCode)
        {
            var opened = await response.Content.ReadFromJsonAsync(
                AppJsonSerializerContext.Default.GitOpenDirectoryResponse, TestContext.Current.CancellationToken);
            return (response.StatusCode, opened, null);
        }

        var error = await response.Content.ReadFromJsonAsync(
            AppJsonSerializerContext.Default.ErrorResponse, TestContext.Current.CancellationToken);
        return (response.StatusCode, null, error?.Error);
    }

    private async Task<WebApplication> StartAsync(string? startFailure = null, params TerminalTabStatusResponse[] tabs)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var host = new Mock<ITerminalTabHostService>();
        host.Setup(x => x.ListTabsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(tabs);
        builder.Services.AddSingleton(host.Object);
        builder.Services.AddSingleton(Mock.Of<IRepository>());
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default));

        var app = builder.Build();
        OpenProjectRoutes.Map(app, Path.GetTempPath(), (directory, _) =>
        {
            _started.Add(directory);
            return Task.FromResult(startFailure);
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }
}
