using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using VibeRails;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Routes;
using VibeRails.Services.Git;
using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Routes;

/// <summary>
/// VB-0JWK0-467, code reviews of d3ef570e and 399d6c57. A browser keeps one Vibe Rails sign-in
/// for all of localhost, and the tab of the dashboard this route starts takes it. The page that
/// asked can sign nothing afterwards, so it asks up front to be replaced and the backend stops
/// itself once it has answered. Before anything starts, both owners of terminal work must admit
/// the replacement, the backend's own session and its tab host, and they keep terminals from
/// starting until the outcome is known (<c>TerminalSessionReplacementTests</c>,
/// <c>TabHostReplacementTests</c>). The start itself is replaced here: no test starts a dashboard.
/// </summary>
public sealed class OpenProjectRoutesTests : IDisposable
{
    private const string Route = "/api/v1/git/open-directory";
    private static readonly HttpClient SharedClient = new();

    private readonly string _project = Path.Combine(Path.GetTempPath(), $"viberails-open-project-{Guid.NewGuid():N}");
    private readonly List<string> _events = [];
    private readonly Mock<ITerminalTabHostService> _tabs = new();
    private readonly Mock<ITerminalSessionService> _session = new();
    private string? _startFailure;

    public OpenProjectRoutesTests()
    {
        Directory.CreateDirectory(_project);
        Admit(true);
        AdmitOwnSession(true);
        _tabs.Setup(x => x.CancelReplacement()).Callback(() => _events.Add("cancel"));
        _session.Setup(x => x.CancelReplacement()).Callback(() => _events.Add("session-cancel"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_project, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private void Admit(bool admitted) => _tabs.Setup(x => x.TryBeginReplacementAsync(It.IsAny<CancellationToken>()))
        .Callback(() => _events.Add("admit")).ReturnsAsync(admitted);

    /// <summary>The session the backend can run itself, apart from its tabs.</summary>
    private void AdmitOwnSession(bool admitted) => _session.Setup(x => x.TryBeginReplacement())
        .Callback(() => _events.Add("session-admit")).Returns(admitted);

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
        Assert.Equal(new[] { "session-admit", "admit", "start" }, _events.ToArray());
        // It stops with no second request: the page could not sign one any more.
        await stopping.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ThePanelThatDoesNotAskIsLeftRunningAndTerminalsAreNotHeldBack()
    {
        Admit(false);
        AdmitOwnSession(false);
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
        // No dashboard was started, so no browser tab took this one's sign-in, and the backend's
        // own session is released again.
        Assert.Equal(new[] { "session-admit", "admit", "session-cancel" }, _events.ToArray());
        await AssertStillRunningAsync(app);
    }

    // Third code review: a session started on the backend itself (POST /api/v1/terminal/start)
    // is in no tab, and the stop would end it too.
    [Fact]
    public async Task ASessionTheBackendRunsItselfRefusesTheReplacementAndNothingStarts()
    {
        AdmitOwnSession(false);
        await using var app = await StartAsync();

        var (status, _, error) = await PostAsync(app, new GitOpenDirectoryRequest(_project, ReplaceThisWindow: true));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(OpenProjectRoutes.TerminalRunningMessage, error);
        Assert.Equal(new[] { "session-admit" }, _events.ToArray());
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
        Assert.Equal(new[] { "session-admit", "admit", "start", "cancel", "session-cancel" }, _events.ToArray());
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
        Assert.Equal(new[] { "session-admit", "admit", "start", "cancel", "session-cancel" }, _events.ToArray());
        await AssertStillRunningAsync(app);
    }

    [Fact]
    public async Task AnAdmissionCheckThatFailsAdmitsNothing()
    {
        _tabs.Setup(x => x.TryBeginReplacementAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("tab host"));
        var both = new OpenProjectRoutes.TerminalOwners(_tabs.Object, _session.Object);

        Assert.False(await both.TryBeginReplacementAsync(TestContext.Current.CancellationToken));
        // The backend's own session had said yes and is released again.
        Assert.Equal(new[] { "session-admit", "session-cancel" }, _events.ToArray());
        // A backend with neither has nothing to lose.
        Assert.True(await new OpenProjectRoutes.TerminalOwners(null, null)
            .TryBeginReplacementAsync(TestContext.Current.CancellationToken));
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

    [Fact]
    public async Task StudioValidationAppliesTheGuardsWithoutStartingOrReplacingAnything()
    {
        await using var app = await StartAsync();
        var good = await PostAsync(app, new GitOpenDirectoryRequest(
            Path.Combine(_project, "."), ReplaceThisWindow: true, ValidateOnly: true));
        Assert.Equal(HttpStatusCode.OK, good.Status);
        Assert.Equal(_project, Path.TrimEndingDirectorySeparator(good.Opened!.Directory));
        Assert.False(good.Opened.CloseThisWindow);
        foreach (var path in new[] { "relative", "//server/path", Path.GetPathRoot(_project)! })
        {
            var bad = await PostAsync(app, new GitOpenDirectoryRequest(path, ValidateOnly: true));
            Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        }
        Assert.Empty(_events);
        Assert.False(app.Lifetime.ApplicationStopping.IsCancellationRequested);
    }

    [Fact]
    public async Task CreateProjectCreatesOnlyAFreshChildAndLeavesLaunchingToThePicker()
    {
        var token = TestContext.Current.CancellationToken;
        await using var app = await StartAsync();
        var url = new Uri(new Uri(app.Urls.First()), "/api/v1/projects/create");
        var data = new CreateProjectRequest(_project, "Demo 1");
        var context = AppJsonSerializerContext.Default;
        using var response = await SharedClient.PostAsJsonAsync(url, data, context.CreateProjectRequest, token);
        var result = await response.Content.ReadFromJsonAsync(context.ProjectDirectoryResponse, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var expected = Path.Combine(_project, "Demo 1");
        Assert.Equal(expected, result!.Directory);
        Assert.Empty(Directory.EnumerateFileSystemEntries(expected));
        var keep = Path.Combine(expected, "my.txt");
        await File.WriteAllTextAsync(keep, "original", token);
        using var conflict = await SharedClient.PostAsJsonAsync(url,
            data with { GitHubUrl = "https://github.com/example/project" }, context.CreateProjectRequest, token);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("original", await File.ReadAllTextAsync(keep, token));
        Assert.Empty(_events);
    }

    [Fact]
    public async Task ProjectCreationRejectsEscapesAndArbitraryGitInputsBeforeWriting()
    {
        var token = TestContext.Current.CancellationToken;
        await using var app = await StartAsync();
        var url = new Uri(new Uri(app.Urls.First()), "/api/v1/projects/create");
        var data = new CreateProjectRequest(_project, "demo");
        foreach (var invalid in new[] { data with { Parent = "//server/project" }, data with { Name = "../other" },
            data with { Name = @"C:\outside" }, data with { Name = "aux.txt" }, data with { Name = ".git" },
            data with { GitHubUrl = "--upload-pack=other" }, data with { GitHubUrl = "https://github.com.evil.test/o/r" },
            data with { GitHubUrl = "https://user@github.com/o/r" }, data with { GitHubUrl = "file:///path" },
            data with { GitHubUrl = "https://github.com/o/r?key=secret" }, data with { GitHubUrl = "https://github.com/o/.." } })
        {
            using var response = await SharedClient.PostAsJsonAsync(url, invalid,
                AppJsonSerializerContext.Default.CreateProjectRequest, token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(_project));
        Assert.Equal("https://github.com/example/project.git", ProjectCreation.GitHubRemote("https://github.com/example/project/"));
        Assert.Equal("https://github.com/example/project.git", ProjectCreation.GitHubRemote("https://github.com/example/project.git"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateRejectsAParentInsideACheckoutEvenForDirectRequests(bool worktree)
    {
        var token = TestContext.Current.CancellationToken;
        var marker = Path.Combine(_project, ".git");
        if (worktree) await File.WriteAllTextAsync(marker, "gitdir: ../other", token);
        else Directory.CreateDirectory(marker);
        var child = Directory.CreateDirectory(Path.Combine(_project, "src")).FullName;
        await using var app = await StartAsync();
        var url = new Uri(new Uri(app.Urls.First()), "/api/v1/projects/create");
        using var response = await SharedClient.PostAsJsonAsync(url, new CreateProjectRequest(child, "demo"),
            AppJsonSerializerContext.Default.CreateProjectRequest, token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync(AppJsonSerializerContext.Default.ErrorResponse, token);
        Assert.Contains("outside an existing Git repository", error!.Error);
        Assert.Empty(Directory.EnumerateFileSystemEntries(child));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CloneCleansReadOnlyPacksAndPreservesTheOriginalOutcome(bool cancel, bool lockFile)
    {
        Assert.SkipWhen(lockFile && !OperatingSystem.IsWindows(), "A file without delete sharing blocks Windows cleanup.");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var request = new CreateProjectRequest(_project, "copy", "https://github.com/example/project");
        FileStream? locked = null;
        async Task<GitCommandRunner.Result> Clone(string staging, string remote, CancellationToken token)
        {
            Assert.Equal(cancellation.Token, token);
            Assert.Equal("https://github.com/example/project.git", remote);
            var git = Directory.CreateDirectory(Path.Combine(staging, ".git"));
            if (OperatingSystem.IsWindows()) git.Attributes |= FileAttributes.Hidden;
            var pack = Path.Combine(git.CreateSubdirectory("objects/pack").FullName, "test.pack");
            File.WriteAllText(pack, "pack");
            File.SetAttributes(pack, FileAttributes.ReadOnly);
            if (lockFile) locked = File.Create(Path.Combine(staging, "busy"));
            if (cancel) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new GitCommandRunner.Result(128, "", "git failed", [], false, false);
        }

        try
        {
            var create = ProjectCreation.CreateAsync(request, cancellation.Token, Clone);
            if (cancel)
            {
                await cancellation.CancelAsync();
                var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => create);
                Assert.Equal(cancellation.Token, error.CancellationToken);
            }
            else
            {
                var error = Assert.IsType<BadRequest<ErrorResponse>>(await create);
                Assert.StartsWith("Could not clone the repository", error.Value!.Error);
            }
            Assert.False(Path.Exists(Path.Combine(_project, request.Name)));
            if (lockFile) Assert.True(File.Exists(locked!.Name));
            else Assert.Empty(Directory.EnumerateFileSystemEntries(_project));
        }
        finally
        {
            locked?.Dispose();
        }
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
        builder.Services.AddSingleton(_session.Object);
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
