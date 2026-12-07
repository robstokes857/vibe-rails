using Serilog;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Services;
using VibeRails.Services.FileSystem;
using VibeRails.Services.Terminal;
using VibeRails.Utils;

namespace VibeRails.Routes;

/// <summary>
/// The Open a project dialog's two routes (VB-0JWK0-467): the folders this user last worked in,
/// and starting a dashboard in one of them. Both are dashboard actions: <see cref="ProjectRoutes"/>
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
        "A terminal is still running in this dashboard, and opening another project would close it. "
        + "Close the terminal first, then open the project.";

    /// <param name="startDashboard">Replaces the real start in tests; no test starts a dashboard.</param>
    public static void Map(WebApplication app, string launchDirectory, DashboardStarter? startDashboard = null)
    {
        var start = startDashboard ?? StartDashboardAsync;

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

        // A browser keeps one Vibe Rails sign-in for all of localhost, and the new dashboard's tab
        // takes it. A browser page is therefore finished once the project opens, and it can no
        // longer ask this backend for anything: not even to stop. So it asks up front, and this
        // backend stops itself. Refuse before anything starts when that would end a terminal.
        if (request.ReplaceThisWindow && await HasTerminalSessionAsync(http.RequestServices, cancellationToken))
            return Results.Conflict(new ErrorResponse(TerminalRunningMessage));

        if (await start(directory, cancellationToken) is { } failure)
            return Results.BadRequest(new ErrorResponse(failure));

        if (request.ReplaceThisWindow)
            StopAfterResponse(http);
        return Results.Ok(new GitOpenDirectoryResponse(directory, request.ReplaceThisWindow));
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

    /// <summary>True while a tab runs a session, and whenever that cannot be ruled out.</summary>
    internal static async Task<bool> HasTerminalSessionAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (services.GetService<ITerminalTabHostService>() is not { } tabs)
            return false;
        try
        {
            return (await tabs.ListTabsAsync(cancellationToken)).Any(tab => tab.HasActiveSession || !tab.StatusAvailable);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning("[OpenProject] Terminal tabs could not be read ({ExceptionType})", ex.GetType().Name);
            return true;
        }
    }
}
