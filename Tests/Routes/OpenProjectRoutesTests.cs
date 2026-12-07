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
/// VB-0JWK0-467, code reviews of d3ef570e and 399d6c57. A browser keeps one Vibe Rails sign-in
/// for all of localhost, and the tab of the dashboard this route starts takes it. The page that
/// asked can sign nothing afterwards, so it asks up front to be replaced and the backend stops
/// itself once it has answered. Before anything starts, the terminal tab host must admit the
/// replacement, and it keeps terminals from starting until the outcome is known
/// (<c>TabHostReplacementTests</c>). The start itself is replaced here: no test starts a dashboard.
/// </summary>
public sealed class OpenProjectRoutesTests : IDisposable
{
    private const string Route = "/api/v1/git/open-directory";
    private static readonly HttpClient SharedClient = new();

    private readonly string _project = Path.Combine(Path.GetTempPath(), $"viberails-open-project-{Guid.NewGuid():N}");
    private readonly List<string> _events = [];
    private readonly Mock<ITerminalTabHostService> _tabs = new();
    private string? _startFailure;

    public OpenProjectRoutesTests()
    {
        Directory.CreateDirectory(_project);
        Admit(true);
        _tabs.Setup(x => x.CancelReplacement()).Callback(() => _events.Add("cancel"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_project, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private void Admit(bool admitted) => _tabs.Setup(x => x.TryBeginReplacementAsync(It.IsAny<CancellationToken>()))
        .Callback(() => _events.Add("admit")).ReturnsAsync(admitted);

    [Fact]
    public async Task ABrowserTabIsAdmittedThenAnsweredAndThenTheBackendStopsItself()
    {
        await using var app = await StartAsync();
        var stopping = Stopping(app);

        var (status, opened, _) = await PostAsync(app, new GitOpenDirectoryRequest(_project, ReplaceThisWindow: true));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(new GitOpenDirectoryResponse(_project, CloseThisWindow: true), opened);
        // Terminals are held back before the new dashboard starts, and stay held back: this
        // process is stopping, so nothing may begin in it.
        Assert.Equal(new[] { "admit", "start" }, _events.ToArray());
        // It stops with no second request: the page could not sign one any more.
        await stopping.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ThePanelThatDoesNotAskIsLeftRunningAndTerminalsAreNotHeldBack()
    {
        Admit(false);
        await using var app = await StartAsync();

        var (status, opened, _) = await PostAsync(app, new GitOpenDirectoryRequest(_project));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(new GitOpenDirectoryResponse(_project, CloseThisWindow: false), opened);
        Assert.Equal(new[] { "start" }, _events.ToArray());
        await AssertStillRunningAsync(app);
    }

    [Fact]
    public async Task AReplacementTheTabHostDoesNotAdmitIsRefusedAndNothingStarts()
    {
        Admit(false);
        await using var app = await StartAsync();

        var (status, _, error) = await PostAsync(app, new GitOpenDirectoryRequest(_project, ReplaceThisWindow: true));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(OpenProjectRoutes.TerminalRunningMessage, error);
        // No dashboard was started, so no browser tab took this one's sign-in.
        Assert.Equal(new[] { "admit" }, _events.ToArray());
        await AssertStillRunningAsync(app);
    }

    // A dashboard that started but opened no browser tab is a failed start. The one that asked
    // keeps running, and its terminals may start again.
    [Fact]
    public async Task AStartThatFailedLeavesThisDashboardRunningAndLetsTerminalsStartAgain()
    {
        _startFailure = "Vibe Rails started in that folder but could not open a browser tab.";
        await using var app = await StartAsync();

        var (status, _, error) = await PostAsync(app, new GitOpenDirectoryRequest(_project, ReplaceThisWindow: true));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(_startFailure, error);
        Assert.Equal(new[] { "admit", "start", "cancel" }, _events.ToArray());
        await AssertStillRunningAsync(app);
    }

    [Fact]
    public async Task AStartThatThrowsAlsoLetsTerminalsStartAgain()
    {
        await using var app = await StartAsync(_ => throw new InvalidOperationException("unexpected"));

        using var response = await SharedClient.PostAsJsonAsync(
            new Uri(new Uri(app.Urls.First()), Route),
            new GitOpenDirectoryRequest(_project, ReplaceThisWindow: true),
            AppJsonSerializerContext.Default.GitOpenDirectoryRequest,
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(new[] { "admit", "start", "cancel" }, _events.ToArray());
        await AssertStillRunningAsync(app);
    }

    [Fact]
    public async Task AnAdmissionCheckThatFailsAdmitsNothing()
    {
        _tabs.Setup(x => x.TryBeginReplacementAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("tab host"));

        Assert.False(await OpenProjectRoutes.AdmitReplacementAsync(_tabs.Object, TestContext.Current.CancellationToken));
        // A backend with no terminal tabs at all has nothing to lose.
        Assert.True(await OpenProjectRoutes.AdmitReplacementAsync(null, TestContext.Current.CancellationToken));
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
        Assert.Equal(new[] { "start" }, _events.ToArray());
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

    /// <param name="start">Replaces the stand-in start, which records the call and returns <see cref="_startFailure"/>.</param>
    private async Task<WebApplication> StartAsync(Func<string, string?>? start = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_tabs.Object);
        builder.Services.AddSingleton(Mock.Of<IRepository>());
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default));

        var app = builder.Build();
        OpenProjectRoutes.Map(app, Path.GetTempPath(), (directory, _) =>
        {
            Assert.Equal(_project, directory);
            _events.Add("start");
            return Task.FromResult(start is null ? _startFailure : start(directory));
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }
}
