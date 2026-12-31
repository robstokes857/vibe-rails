using Serilog;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Services;
using VibeRails.Services.FileSystem;
using VibeRails.Services.Terminal;
using VibeRails.Utils;

namespace VibeRails.Routes;

/// <summary>
/// The Open a project dialog's routes for listing, creating and opening projects.
/// These are dashboard actions: <see cref="ProjectRoutes"/>
/// maps them on the root backend only, never on a terminal tab's backend (VIBE-319).
/// </summary>
public static class OpenProjectRoutes
{
    /// <summary>
    /// Starts a dashboard in a folder. Null once it is up and has asked for its browser tab;
    /// otherwise the sentence to show the user.
    /// </summary>
    public delegate Task<string?> DashboardStarter(string directory, CancellationToken cancellationToken);

    internal const string TerminalRunningMessage =
        "A terminal is running or starting in this dashboard, and opening another project would close it. "
        + "Close the terminal first, then open the project.";

    /// <param name="startDashboard">Replaces the real start in tests; no test starts a dashboard.</param>
    public static void Map(WebApplication app, string launchDirectory, DashboardStarter? startDashboard = null)
    {
        var start = startDashboard ?? StartDashboardAsync;

        app.MapPost("/api/v1/projects/create", (CreateProjectRequest request, CancellationToken cancellationToken) =>
            ProjectCreation.CreateAsync(request, cancellationToken)).WithName("CreateProject");

        // GET /api/v1/projects/recent: read from stored history; lists only folders that open.
        app.MapGet("/api/v1/projects/recent", (IRepository repository, CancellationToken cancellationToken) =>
            ListRecentProjectsAsync(repository, launchDirectory, cancellationToken)).WithName("ListRecentProjects");

        // POST /api/v1/git/open-directory: start a dashboard in the given directory.
        app.MapPost("/api/v1/git/open-directory", (GitOpenDirectoryRequest request, HttpContext http, CancellationToken cancellationToken) =>
            OpenProjectAsync(request, start, http, cancellationToken)).WithName("GitOpenDirectory");
    }

    private static async Task<IResult> ListRecentProjectsAsync(
        IRepository repository, string launchDirectory, CancellationToken cancellationToken) =>
        Results.Ok(new RecentProjectsResponse(await RecentProjects.ListAsync(
            repository,
            [launchDirectory, ParserConfigs.GetRootPath()],
            ProjectRoutes.CanBeProject,
            cancellationToken)));

    private static async Task<IResult> OpenProjectAsync(
        GitOpenDirectoryRequest request, DashboardStarter start, HttpContext http, CancellationToken cancellationToken)
    {
        if (RefuseProjectDirectory(request.Directory, out var directory) is { } refusal)
            return refusal;
        // VibeStudio starts its own isolated window only after this check. Validation never
        // starts a process, claims terminals or closes the requesting dashboard.
        if (request.ValidateOnly)
            return Results.Ok(new GitOpenDirectoryResponse(directory, CloseThisWindow: false));
        if (request.ReplaceThisWindow)
            return await ReplaceThisDashboardAsync(directory, start, http, cancellationToken);

        return await start(directory, cancellationToken) is { } failure
            ? Results.BadRequest(new ErrorResponse(failure))
            : Results.Ok(new GitOpenDirectoryResponse(directory, CloseThisWindow: false));
    }

    /// <summary>
    /// A browser keeps one Vibe Rails sign-in for all of localhost, and the new dashboard's tab
    /// takes it. A browser page is therefore finished once the project opens and can no longer ask
    /// this backend for anything, not even to stop. So it asks up front and this backend stops
    /// itself. Whatever runs terminals here has to admit that first: from its yes until this
    /// process stops, or until the start fails, no session can begin here that the stop would end.
    /// </summary>
    private static async Task<IResult> ReplaceThisDashboardAsync(
        string directory, DashboardStarter start, HttpContext http, CancellationToken cancellationToken)
    {
        var terminals = new TerminalOwners(
            http.RequestServices.GetService<ITerminalTabHostService>(),
            http.RequestServices.GetService<ITerminalSessionService>());
        // Before anything starts: once the new tab holds the browser's sign-in there is no way back.
        if (!await terminals.TryBeginReplacementAsync(cancellationToken))
            return Results.Conflict(new ErrorResponse(TerminalRunningMessage));

        var replaced = false;
        try
        {
            if (await start(directory, cancellationToken) is { } failure)
                return Results.BadRequest(new ErrorResponse(failure));
            replaced = true;
            StopAfterResponse(http);
            return Results.Ok(new GitOpenDirectoryResponse(directory, CloseThisWindow: true));
        }
        finally
        {
            // Nothing took over, so terminals may start here again.
            if (!replaced) terminals.CancelReplacement();
        }
    }

    /// <summary>
    /// Stops this backend once the response is written. The page needs that response to say where
    /// the project opened; it sends nothing after it.
    /// </summary>
    private static void StopAfterResponse(HttpContext http)
    {
        var lifetime = http.RequestServices.GetRequiredService<IHostApplicationLifetime>();
        ShutdownDiagnostics.RecordStopRequest("OpenProjectRoutes.Replaced", $"processId={Environment.ProcessId}");
        Log.Warning("[OpenProject] Another dashboard replaced this one. Stopping process {ProcessId}.", Environment.ProcessId);
        http.Response.OnCompleted(() =>
        {
            lifetime.StopApplication();
            return Task.CompletedTask;
        });
    }

    /// <summary>Null when a dashboard may be started in the folder; otherwise the refusal.</summary>
    private static IResult? RefuseProjectDirectory(string? requested, out string directory)
    {
        directory = string.Empty;
        if (string.IsNullOrWhiteSpace(requested))
            return Results.BadRequest(new ErrorResponse("Directory is required."));

        // The filesystem browser's own check: local, fully qualified, no link or junction.
        // A UNC path would have started a backend on a remote share (and sent the
        // user's Windows credentials to it).
        try
        {
            directory = FileSystemBrowserService.NormalizeLocalDirectory(requested);
        }
        catch (FileSystemBrowseException ex)
        {
            return FileSystemRoutes.ToResult(ex);
        }

        // A dashboard started in a personal or system folder would only ask for a project again.
        return ProjectRoutes.CanBeProject(directory)
            ? null
            : Results.BadRequest(new ErrorResponse(NotAProjectMessage(directory)));
    }

    /// <summary>
    /// The real <see cref="DashboardStarter"/>. The new dashboard opens its own browser tab and
    /// signs it in, exactly as a shortcut launch does: no sign-in link comes back to this page.
    /// </summary>
    private static async Task<string?> StartDashboardAsync(string directory, CancellationToken cancellationToken)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
            return "Unable to determine executable path.";

        try
        {
            await ProjectWindow.StartAsync(
                ProjectWindow.CreateStartInfo(exePath, directory),
                ProjectWindow.StartTimeout,
                cancellationToken);
            return null;
        }
        catch (TimeoutException)
        {
            return "Vibe Rails took too long to start in that folder. Try again.";
        }
        catch (BrowserNotOpenedException)
        {
            Log.Warning("[OpenProject] The new dashboard could not open a browser tab and was stopped");
            return "Vibe Rails started in that folder but could not open a browser tab. "
                + "Check that this computer has a default browser, then try again.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Warning("[OpenProject] A dashboard could not be started ({ExceptionType})", ex.GetType().Name);
            return "Vibe Rails could not be started in that folder. Try again.";
        }
    }

    /// <summary>Why a folder was refused, naming it and saying what to choose.</summary>
    internal static string NotAProjectMessage(string directory)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        return $"{(string.IsNullOrEmpty(name) ? directory : name)} holds personal or system files, so it cannot be opened as a project. "
            + "Choose the folder inside it that holds your code.";
    }

    /// <summary>
    /// Everything in a root backend that runs terminal sessions: its tab hosts, each a process of
    /// its own, and the one session the backend can run itself (<c>POST /api/v1/terminal/start</c>,
    /// which nothing in the app calls on a dashboard but an API client can). Either is null in a
    /// backend that does not have it, which then has nothing to lose there.
    /// </summary>
    internal sealed record TerminalOwners(ITerminalTabHostService? Tabs, ITerminalSessionService? Session)
    {
        /// <summary>
        /// True when neither runs or is starting a session and neither will start one from now
        /// on. A no from either leaves both as they were, and a check that fails admits nothing.
        /// </summary>
        public async Task<bool> TryBeginReplacementAsync(CancellationToken cancellationToken)
        {
            if (Session is not null && !Session.TryBeginReplacement())
                return false;

            var admitted = false;
            try
            {
                admitted = Tabs is null || await Tabs.TryBeginReplacementAsync(cancellationToken);
                return admitted;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The tab host gives up its own claim when its check fails.
                Log.Warning("[OpenProject] Terminal tabs could not be checked ({ExceptionType})", ex.GetType().Name);
                return false;
            }
            finally
            {
                if (!admitted) Session?.CancelReplacement();
            }
        }

        public void CancelReplacement()
        {
            Tabs?.CancelReplacement();
            Session?.CancelReplacement();
        }
    }
}
