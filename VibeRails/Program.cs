using System.Diagnostics;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.FileProviders;
using Serilog;
using VibeRails;
using VibeRails.Auth;
using VibeRails.DTOs;
using VibeRails.Middleware;
using VibeRails.Routes;
using VibeRails.Services;
using VibeRails.Services.Mcp;
using VibeRails.Services.Terminal;
using VibeRails.Services.VCA.Hooks;
using VibeRails.Services.Jobs;
using VibeRails.Services.PythonScripts;

using VibeRails.Utils;

// A tab host cannot initialize services or launch descendants until its parent-owned job
// contains it. The temporary duplicate closes before acknowledgment; the root owns lifetime.
try { await Pty.Net.Windows.WindowsJobBootstrap.EnrollAsync(); }
catch (Exception ex)
{
    Console.Error.WriteLine($"Terminal containment bootstrap failed: {ex.Message}");
    Environment.ExitCode = 1;
    return;
}

// Informational invocations must not initialize or migrate the user's databases.
if (CliLoop.TryHandleStandaloneInformation(args))
    return;

// Capture launch directory FIRST (where the user ran the command from)
string launchDirectory = Directory.GetCurrentDirectory();

// Get the executable's directory (where wwwroot lives)
string exeDirectory = AppContext.BaseDirectory;
string webRootPath = Path.Combine(exeDirectory, "wwwroot");

// Configure Serilog — file sink to ~/.vibe_rails/logs/
var installDir = PathConstants.GetInstallDirPath();
PrivateFilePermissions.EnsureDirectory(installDir);
var logDir = Path.Combine(installDir, "logs");
PrivateFilePermissions.EnsureDirectory(logDir);
// Information, not Warning: these files are the only durable record of what the scheduler did,
// and "[Jobs] Scheduler cycle complete" is how an Automation that did not fire gets diagnosed.
// A Warning-only file sink made a healthy run and a dead scheduler look identical on disk.
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.File(
        Path.Combine(logDir, "vb-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 7,
        buffered: false,
        flushToDiskInterval: TimeSpan.FromMilliseconds(250),
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

Log.Information(
    "[Startup] Booting processId={ProcessId} launchDirectory={LaunchDirectory} exeDirectory={ExeDirectory} dataDirectory={DataDirectory} argCount={ArgCount}",
    Environment.ProcessId,
    launchDirectory,
    exeDirectory,
    installDir,
    args.Length);

AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
{
    var typeName = eventArgs.ExceptionObject?.GetType().FullName ?? "unknown";
    ShutdownDiagnostics.RecordStopRequest(
        "AppDomain.UnhandledException",
        $"type={typeName}; terminating={eventArgs.IsTerminating}; processId={Environment.ProcessId}");

    if (eventArgs.ExceptionObject is Exception exception)
    {
        Log.Fatal(exception, "[Shutdown] Unhandled exception. terminating={IsTerminating} processId={ProcessId}", eventArgs.IsTerminating, Environment.ProcessId);
        Log.CloseAndFlush();
        return;
    }

    Log.Fatal(
        "[Shutdown] Unhandled non-Exception object. type={Type} terminating={IsTerminating} processId={ProcessId}",
        typeName,
        eventArgs.IsTerminating,
        Environment.ProcessId);
    Log.CloseAndFlush();
};

// First-chance exception handler: fires for *every* managed exception, even caught/swallowed ones.
// StackOverflowException and AccessViolationException typically can't be caught — those will still
// kill the process silently, and we rely on the parent's process.Exited handler to log the exit code.
// This filters out benign noise (cancellation) to keep the log readable.
var fceLogged = 0L;
AppDomain.CurrentDomain.FirstChanceException += (_, args) =>
{
    try
    {
        var ex = args.Exception;
        if (ex is OperationCanceledException or System.Threading.Tasks.TaskCanceledException)
            return;
        // .NET tree discovery intentionally catches inaccessible unrelated processes. Keep real
        // launch/termination access failures and native crash diagnostics at their normal level.
        if (FirstChanceExceptionPolicy.IsExpectedProcessInspection(ex)) return;

        var typeName = ex.GetType().FullName ?? "unknown";
        // Always log native-boundary signals at high visibility.
        var isNative = typeName.Contains("AccessViolation", StringComparison.OrdinalIgnoreCase)
                       || typeName.Contains("SEHException", StringComparison.OrdinalIgnoreCase)
                       || typeName.Contains("OnnxRuntime", StringComparison.OrdinalIgnoreCase)
                       || typeName.StartsWith("Pty.Net", StringComparison.OrdinalIgnoreCase)
                       // Process.StartTime on a PID this user may not inspect (on macOS, a recycled
                       // PID now owned by root) throws this Win32Exception; the session and run
                       // owner checks catch it and treat the owner as gone. Routine, not a crash.
                       || (typeName.StartsWith("System.ComponentModel.Win32Exception", StringComparison.OrdinalIgnoreCase)
                           && !ex.Message.StartsWith("Unable to retrieve the specified information about the process", StringComparison.Ordinal));

        if (isNative)
        {
            Log.Warning(ex, "[FirstChance:NATIVE] {Type} pid={Pid}", typeName, Environment.ProcessId);
            return;
        }

        // Rate-limit managed FCE to ~every 100th to avoid drowning the log.
        var n = System.Threading.Interlocked.Increment(ref fceLogged);
        if (n % 100 == 1)
        {
            Log.Information("[FirstChance] {Type} (n={N}) pid={Pid} msg={Msg}",
                typeName, n, Environment.ProcessId,
                ex.Message.Length > 160 ? ex.Message[..160] : ex.Message);
        }
    }
    catch
    {
        // Never let FCE handler throw.
    }
};

AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    var snapshot = ShutdownDiagnostics.GetSnapshot();
    Log.Information(
        "[Shutdown] ProcessExit observed. processId={ProcessId} diagnostics={Diagnostics}",
        Environment.ProcessId,
        ShutdownDiagnostics.FormatSnapshot(snapshot));
    Log.CloseAndFlush();
};

// MCP stdio server mode: `vb mcp`. Speaks MCP over stdin/stdout for CLIs that spawn it
// (claude/codex `mcp add`). No web server, no port, no auth — stdio is inherently scoped to the
// spawning process. Branch out BEFORE any Console/Kestrel setup so stdout stays clean for the
// JSON-RPC stream. The static Serilog file logger configured above still applies.
if (McpStdioHost.IsRequested(args))
{
    await McpStdioHost.RunAsync(args);
    return;
}

// Git hook mode: runs without Kestrel/auth/browser startup. The host owns its
// small DI container so this launch path stays isolated from web/server startup.
if (VcaHookProcessHost.IsRequested(args))
{
    Environment.ExitCode = await VcaHookProcessHost.RunAsync(args);
    return;
}

// Lightweight post-commit enqueue mode used by the managed Git hook. This process never
// starts the dashboard and never changes the already-completed commit's result.
if (JobTriggerProcessHost.IsRequested(args))
{
    Environment.ExitCode = await JobTriggerProcessHost.RunAsync(args);
    return;
}

// Approved Python script launched inside an existing Web UI terminal PTY. This helper owns no
// web server; its Python child inherits the PTY so stdin/stdout remain fully interactive.
if (PythonScriptRunProcessHost.IsRequested(args))
{
    Environment.ExitCode = await PythonScriptRunProcessHost.RunAsync(args);
    return;
}

// Code-sign helper: `vb --sign-script <name>.py`. Approves a Python script with the
// user's signing PIN. File-based state only — no Kestrel, no browser, no auth.
if (PythonScriptSignProcessHost.IsRequested(args))
{
    Environment.ExitCode = await PythonScriptSignProcessHost.RunAsync(args);
    return;
}

// Compatibility tombstone for the removed OS Jobs scheduler. A legacy scheduled task may still
// invoke this argument; exit before building the web host so it can never launch work or strand a
// hidden VibeRails instance.
if (JobTickProcessHost.IsRequested(args))
{
    Environment.ExitCode = await JobTickProcessHost.RunAsync();
    return;
}

// `vb --env <base-cli> --workdir <dir>` stays live for native-terminal base CLI launches; only
// custom environment names, --env-id and --job-run are retired.
if (RetiredLaunchArguments.IsRetired(args))
{
    Console.Error.WriteLine(RetiredLaunchArguments.Message);
    Environment.ExitCode = 2;
    return;
}

// Configuration comes from the install directory, never from the launch directory: the slim
// builder would otherwise read appsettings*.json from the project the user opened (VIBE-310).
var builder = BackendHost.CreateBuilder(args, exeDirectory);

// Remove default host logging providers so Microsoft.Extensions.Logging does not
// write into interactive native terminal sessions. File logging still goes
// through the static Serilog logger configured above.
builder.Logging.ClearProviders();

// Configure JSON serialization for AOT
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default);
});

// Suppress HTTP request logs for clean CLI interaction
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.None);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);

// Configure Kestrel with auto-selected port
using var loopback = PortFinder.Reserve();
int port = loopback.Port;
builder.Services.Configure<SocketTransportOptions>(loopback.Configure);
builder.WebHost.ConfigureKestrel(options => BackendHost.ListenOnLoopbackOnly(options, port));

// Register DI services
MapRegisterServices.Register(builder.Services, args, $"http://127.0.0.1:{port}");

// Add CORS support for localhost and VSCode webview
builder.Services.AddCors(options =>
{
    options.AddPolicy("VSCodeWebview", policy =>
    {
        var localhostOrigin = $"http://localhost:{port}";
        var loopbackOrigin = $"http://127.0.0.1:{port}";
        var ipv6LoopbackOrigin = $"http://[::1]:{port}";
        policy.WithOrigins(localhostOrigin, loopbackOrigin, ipv6LoopbackOrigin)
            .SetIsOriginAllowed(origin => LocalCorsOriginPolicy.IsAllowed(origin, port))
            .AllowAnyMethod()
            .AllowAnyHeader()
            .AllowCredentials();
    });
});

var app = builder.Build();

// Best-effort cleanup for active PTY sessions on graceful host shutdown.
// This reduces the chance of orphaned child terminal processes.
app.Lifetime.ApplicationStopping.Register(() =>
{
    try
    {
        var snapshot = ShutdownDiagnostics.GetSnapshot();
        Log.Information(
            "[Shutdown] ApplicationStopping. processId={ProcessId} diagnostics={Diagnostics}",
            Environment.ProcessId,
            ShutdownDiagnostics.FormatSnapshot(snapshot));

        var tabHost = app.Services.GetService<ITerminalTabHostService>();
        tabHost?.StopAllAsync(CancellationToken.None).GetAwaiter().GetResult();

        using var scope = app.Services.CreateScope();
        var terminalService = scope.ServiceProvider.GetRequiredService<ITerminalSessionService>();

        if (!terminalService.HasActiveSession)
        {
            return;
        }

        if (terminalService.IsExternallyOwned)
        {
            terminalService.UnregisterTerminalAsync().GetAwaiter().GetResult();
            return;
        }

        terminalService.StopSessionAsync().GetAwaiter().GetResult();
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "[Shutdown] Failed to cleanup active terminal session");
    }
});

// Run startup checks (synchronous: DB, settings, global save)
Init.StartUpChecks(app.Services);

// Git detection runs in the background — the server starts immediately.
// The /api/v1/context endpoint reads ParserConfigs which updates when detection completes.
var gitDetectionTask = Init.StartGitDetectionAsync(app.Services, launchDirectory);

// Check for updates (async, non-blocking)
_ = Task.Run(async () =>
{
    try
    {
        using var scope = app.Services.CreateScope();
        var updateService = scope.ServiceProvider.GetService<UpdateService>();
        if (updateService != null)
        {
            var updateInfo = await updateService.CheckForUpdateAsync();
            if (updateInfo?.UpdateAvailable == true)
            {
                Log.Information(
                    "[VibeRails] Update available: v{CurrentVersion} -> v{LatestVersion}. Windows install: irm https://github.com/robstokes857/vibe-rails/releases/latest/download/install.ps1 | iex. Linux install: wget -qO- https://github.com/robstokes857/vibe-rails/releases/latest/download/install.sh | bash",
                    updateInfo.CurrentVersion,
                    updateInfo.LatestVersion);
            }
        }
    }
    catch
    {
        // Silently ignore update check failures
    }
});

// Configure middleware and routes BEFORE CliLoop so the app is ready to serve in all modes

// Request logging — first in the pipeline so every request is traced on entry and exit.
// Invaluable when the process dies silently: the last "[HTTP →]" with no matching "[HTTP ←]"
// tells you exactly which endpoint was running at the time of death.
app.Use(async (context, next) =>
{
    var sw = Stopwatch.StartNew();
    var method = context.Request.Method;
    // Logged before authentication, so anyone who can reach the port chooses this text. The path
    // arrives percent-decoded: escape controls (a %0A would start a forged record) and bound both.
    var path = RequestLogText.Path(context.Request.Path.Value);
    var query = RequestLogText.Query(RedactAuthTokens(context.Request.QueryString.Value ?? string.Empty));
    var isWs = context.WebSockets.IsWebSocketRequest;
    var tag = isWs ? "WS" : "HTTP";
    Log.Information("[{Tag} →] {Method} {Path}{Query}", tag, method, path, query);

    // No client should ever put auth tokens in a query string (they belong in headers, cookies,
    // or WS subprotocols — and the middleware no longer accepts query tokens), but a log file must
    // never become the place we find out one did.
    static string RedactAuthTokens(string query) =>
        query.Contains("viberails_", StringComparison.OrdinalIgnoreCase)
            ? System.Text.RegularExpressions.Regex.Replace(
                query,
                "(viberails_[a-z]*=)[^&]*",
                "$1[redacted]",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            : query;
    try
    {
        await next();
    }
    catch (Exception ex)
    {
        sw.Stop();
        Log.Error(ex, "[{Tag} ✘] {Method} {Path} after {ElapsedMs}ms", tag, method, path, sw.ElapsedMilliseconds);
        throw;
    }
    sw.Stop();
    Log.Information("[{Tag} ←] {Method} {Path} → {Status} ({ElapsedMs}ms)", tag, method, path, context.Response.StatusCode, sw.ElapsedMilliseconds);
});

app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseCors("VSCodeWebview");
app.UseWebSockets();
app.UseMiddleware<CookieAuthMiddleware>();  // Auth checks happen FIRST

// Static files middleware runs AFTER auth - if auth passes, files are served
if (Directory.Exists(webRootPath))
{
    var fileProvider = new PhysicalFileProvider(webRootPath);
    app.UseDefaultFiles(new DefaultFilesOptions
    {
        FileProvider = fileProvider,
        DefaultFileNames = new List<string> { "index.html" }
    });
    var dashboardHtml = new NonceHtmlResult(Path.Combine(webRootPath, "index.html"));
    app.Use(async (context, next) =>
    {
        if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            && context.Request.Path.Equals("/index.html", StringComparison.OrdinalIgnoreCase))
        {
            await dashboardHtml.ExecuteAsync(context);
            return;
        }
        await next(context);
    });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = new DashboardFileProvider(fileProvider) });

    // A dedicated entry path keeps Git Guard launchable without creating a second
    // frontend runtime. The authenticated SPA detects this path and renders its
    // focused, navigation-free preflight surface.
    app.MapGet("/git-guard", () => dashboardHtml);
}

app.MapApiEndpoints(launchDirectory);

// In-process MCP server over HTTP. Root backend only (terminal-tab children skip both
// the DI registration and this endpoint — see MapRegisterServices). Sits behind
// CookieAuthMiddleware, which requires both session and tab credentials for /mcp.
if (!MapRegisterServices.IsTerminalTabChildProcess(args))
{
    app.MapMcp("/mcp");
}

// Handle all CLI modes (env, agent, rules, validate, hooks, launch, etc.)
// --env falls through with exit=false so the web server starts alongside the CLI terminal
var (exit, parsedArgs) = await CliLoop.RunAsync(args, app.Services);
if (exit)
{
    return;
}

Log.Information(
    "[Startup] Parsed mode. processId={ProcessId} isVsCodeMode={IsVsCodeMode} isLMBootstrap={IsLMBootstrap} isGitGuardMode={IsGitGuardMode} env={Env}",
    Environment.ProcessId,
    parsedArgs.IsVsCodeMode,
    parsedArgs.IsLMBootstrap,
    parsedArgs.IsGitGuardMode,
    parsedArgs.LMBootstrapCli ?? "n/a");

// Validate the desktop owner before starting Kestrel or any Automation workers. Unlike
// --parent-pid, this flag leaves the host in the full root process role.
using var desktopOwner = parsedArgs.OwnerPid is int pid && app.Services.GetRequiredService<ProcessRole>().IsActiveRootBackend
    ? DesktopOwner.TryOpen(pid) : null;
if (parsedArgs.OwnerPid is not null && desktopOwner is null)
{
    Console.Error.WriteLine("--owner-pid requires a live desktop process and a root backend.");
    Environment.ExitCode = 2;
    return;
}

// Start server in background (non-blocking)
await app.StartAsync();
var ownerWatch = desktopOwner is null ? Task.CompletedTask : DesktopOwner.WatchAsync(desktopOwner, app.Lifetime);
if (desktopOwner is not null && Console.IsInputRedirected)
{
    // Console.In can block synchronously until the parent closes its pipe. Never wait for
    // that read on startup or shutdown: Studio itself is waiting for this process to exit.
    var close = app.Services.GetRequiredService<DesktopClose>();
    var scopes = app.Services.GetRequiredService<IServiceScopeFactory>();
    _ = Task.Run(() => close.WatchAsync(Console.In, Console.Out, scopes, app.Lifetime.ApplicationStopping));
}

// Heartbeat — every 10s, emit uptime + resource stats. If the log has fresh heartbeats
// right before a silent death, that proves the process was healthy until the crash
// point, and gives a rough handle-count trend for leak detection.
var heartbeatStart = DateTimeOffset.UtcNow;
_ = Task.Run(async () =>
{
    try
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(app.Lifetime.ApplicationStopping))
        {
            try
            {
                using var proc = Process.GetCurrentProcess();
                var up = DateTimeOffset.UtcNow - heartbeatStart;
                var handles = proc.HandleCount;
                var threads = proc.Threads.Count;
                var wsMb = proc.WorkingSet64 / 1024 / 1024;
                var gcMb = GC.GetTotalMemory(false) / 1024 / 1024;
                ThreadPool.GetAvailableThreads(out var workerAvail, out var ioAvail);
                Log.Information(
                    "[Heartbeat] up={Uptime} handles={Handles} threads={Threads} workingSetMB={Ws} gcMB={Gc} tpAvail={WorkerAvail}/{IoAvail}",
                    up.ToString(@"hh\:mm\:ss"),
                    handles,
                    threads,
                    wsMb,
                    gcMb,
                    workerAvail,
                    ioAvail);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Heartbeat] sample failed");
            }
        }
    }
    catch (OperationCanceledException)
    {
        // Normal shutdown.
    }
});


string serverUrl = $"http://localhost:{port}";

if (parsedArgs.LaunchRunId is not null)
{
    Environment.ExitCode = await VibeRails.Services.Launches.NativeLaunchRunner.RunAsync(
        parsedArgs.LaunchRunId, app.Services, app.Lifetime.ApplicationStopping);
    await app.StopAsync();
    return;
}

if (parsedArgs.JobRunId is not null)
{
    // An Automation may be script-only (no --env) or may contain one interactive Worker. The
    // ordered action runner chooses whether and when to enter the ordinary CLI path.
    Environment.ExitCode = await JobRunner.RunAsync(parsedArgs, app.Services);
    await app.StopAsync();
    return;
}

if (parsedArgs.IsLMBootstrap)
{
    // CLI + Web concurrent mode: terminal runs in foreground, web server in background
    Console.WriteLine($"[VibeRails] Web viewer: {serverUrl}");
    await CliLoop.RunTerminalWithWebAsync(parsedArgs, app.Services);
    await app.StopAsync();
    return;
}

// Standard web-only mode
// Studio renders the project picker and Git actions from the first context response.
// Finish discovery before issuing its short-lived sign-in code. The extension still
// receives its bootstrap immediately, independent of Git availability.
if (desktopOwner is not null) await gitDetectionTask;

// Generate one-time bootstrap code for authentication
IAuthBootstrapService authBootstrapService = app.Services.GetRequiredService<IAuthBootstrapService>();
string bootstrapCode = authBootstrapService.GenerateBootstrapCode();
string bootstrapUrl = $"{serverUrl}/auth/bootstrap?code={bootstrapCode}";

// Encode user-supplied args (strip internal flags) for pass-through to new instances.
// PID arguments may be passed as two tokens; strip both the flag and its value so
// internal PIDs do not leak into redirectArgs.
var redirectArgs = GetRedirectArgs(args);

if (redirectArgs.Length > 0)
{
    var encodedArgs = Uri.EscapeDataString(string.Join(" ", redirectArgs));
    bootstrapUrl = $"{bootstrapUrl}&redirectArgs={encodedArgs}";
}

if (parsedArgs.IsGitGuardMode)
{
    bootstrapUrl = $"{bootstrapUrl}&redirect={Uri.EscapeDataString("/git-guard")}";
}

// VS Code mode: emit bootstrap URL immediately, then flush so the extension picks it up.
// Don't wait for git detection — the frontend handles the "not in git" state dynamically.
if (parsedArgs.IsVsCodeMode)
{
    Log.Information(
        "[Startup] Running in VS Code mode. processId={ProcessId} serverUrl={ServerUrl}",
        Environment.ProcessId,
        serverUrl);
    Console.WriteLine($"vs-code-v1={bootstrapUrl}");
    Console.Out.Flush();
}
else
{
    // Terminal/browser mode: wait for git detection so rootPath/isInGit are populated
    // before we print the URL. Git is optional — we no longer block (or force-open the
    // browser) when the directory isn't a git repo.
    await gitDetectionTask;

    if (parsedArgs.OpenBrowser && !LaunchBrowser.Launch(bootstrapUrl))
    {
        // No tab opened. A dashboard that started this one reads this line, which names no URL,
        // and keeps its own window open instead of handing over to nothing (ProjectWindow).
        Console.WriteLine(VibeRails.Services.ProjectWindow.BrowserNotOpenedLine);
    }
}

// A dashboard that started this one waits for this line (ProjectWindow); keep it after the browser launch.
Console.WriteLine($"{VibeRails.Services.ProjectWindow.ReadyLinePrefix}{serverUrl}");
Console.WriteLine($"Launch directory: {launchDirectory}");
Console.WriteLine();
Console.WriteLine($"Open this URL to access the dashboard:");
Console.WriteLine($"  {bootstrapUrl}");
Console.WriteLine();
Console.WriteLine("(Link expires in 2 minutes, can only be used once, and the server stops if unused)");
Console.WriteLine("Press Ctrl+C to stop the server.");
Console.WriteLine();


// Wait for shutdown signal (Ctrl+C / SIGTERM / idle-owner watchdog)
await app.WaitForShutdownAsync(app.Lifetime.ApplicationStopping);
await ownerWatch;
Log.Information(
    "[Shutdown] WaitForShutdownAsync completed. processId={ProcessId} diagnostics={Diagnostics}",
    Environment.ProcessId,
    ShutdownDiagnostics.FormatSnapshot(ShutdownDiagnostics.GetSnapshot()));

static string[] GetRedirectArgs(string[] args)
{
    // Strip internal/web-only flags so they don't leak into a redirected vb invocation.
    // Surviving redirectable shape: `--env <x> --workdir <y> [-- ...]`.
    var redirectArgs = new List<string>(args.Length);

    for (var i = 0; i < args.Length; i++)
    {
        var arg = args[i];

        if (arg.Equals("--parent-pid", StringComparison.OrdinalIgnoreCase)
            || arg.Equals("--owner-pid", StringComparison.OrdinalIgnoreCase))
        {
            if (i + 1 < args.Length)
            {
                i++;
            }
            continue;
        }

        if (arg.StartsWith("--parent-pid=", StringComparison.OrdinalIgnoreCase)
            || arg.StartsWith("--owner-pid=", StringComparison.OrdinalIgnoreCase)
            || arg.Equals("--vs-code-v1", StringComparison.OrdinalIgnoreCase)
            || arg.Equals("--web", StringComparison.OrdinalIgnoreCase)
            || arg.Equals("--git-guard", StringComparison.OrdinalIgnoreCase))
        {
            continue;
        }

        redirectArgs.Add(arg);
    }

    return redirectArgs.ToArray();
}
