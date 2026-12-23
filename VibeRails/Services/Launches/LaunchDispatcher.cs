using System.Diagnostics;
using System.Text;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Launches;
using VibeRails.Services.Board;
using VibeRails.Services.Cli;
using VibeRails.Services.Jobs;
using VibeRails.Services.Terminal;

namespace VibeRails.Services.Launches;

/// <summary>Claims capacity once and executes one preset or one typed Action, without constructing a Job.</summary>
public sealed class LaunchDispatcher(ILaunchStore store, LaunchService service, ITerminalTabHostService tabs,
    IServiceScopeFactory scopes, IBoardStore board, IJobProcessLauncher? nativeLauncher = null)
{
    public const int Capacity = 3;

    /// <summary>A new token for this HTTP admission; repeated requests must never resume another request's claim.</summary>
    public static LaunchRequestOwner CreateRequestOwner()
    {
        using var process = Process.GetCurrentProcess();
        return new(Guid.NewGuid().ToString("N"), Environment.ProcessId, process.StartTime.ToUniversalTime());
    }

    /// <summary>
    /// Opens a terminal-picker tab in this backend, in the request that asked for it. The page that
    /// asked is attached to this backend, and it waits for the tab in this backend's tab strip.
    /// Left queued, the run went to whichever root open on the project ticked first; in another
    /// window's root the tab opened where nobody was looking and the page reported that nothing
    /// had opened. Any other run is returned as it is: the scheduler places it.
    /// </summary>
    /// <param name="run">The run the request just queued or found.</param>
    /// <param name="ct">The host's stopping token, not the request's: a page that navigates away must not abandon a tab that is half open.</param>
    /// <param name="requestOwner">The private token used to atomically claim this request's newly enqueued picker run.</param>
    public Task<LaunchRun> DispatchRequestedTabAsync(LaunchRun run, CancellationToken ct = default, LaunchRequestOwner? requestOwner = null)
    {
        if (!run.Snapshot.IsInteractiveTerminal) return Task.FromResult(run);
        if (run.Status == "claimed" && requestOwner is not null && run.ClaimToken == requestOwner.Token
            && run.OwnerPid == requestOwner.Pid && run.OwnerStartedUtc == requestOwner.StartedUtc)
            return DispatchClaimedAsync(run, new(run.Id, requestOwner.Token), ct);
        return run.Status == "queued" ? DispatchAsync(run.Id, ct) : Task.FromResult(run);
    }

    public async Task<LaunchRun> DispatchAsync(string id, CancellationToken ct = default)
    {
        var run = await store.GetRunAsync(id, ct) ?? throw new LaunchValidationException("Run not found.");
        if (run.Snapshot.Context.LaneEntryId is { } entryId)
        {
            var entry = (await board.GetLaunchEventsAsync(run.ProjectPath, run.Snapshot.Context.CardId, ct)).SingleOrDefault(e => e.Id == entryId);
            if (entry is { Current: true, SkipRequested: false } && entry.RunId != run.Id)
            {
                if (run.SourceRunId is not null && entry.RunId == run.SourceRunId)
                    await board.RetryLaunchEventAsync(entryId, run.SourceRunId, run.Id, ct);
                return run; // Wait for the separate Board acknowledgment, including crash recovery.
            }
        }
        using var process = Process.GetCurrentProcess();
        var claim = await store.TryClaimAsync(id, Capacity, Environment.ProcessId, process.StartTime.ToUniversalTime(), ct);
        if (claim is null) return (await store.GetRunAsync(id, ct))!;
        return await DispatchClaimedAsync(run, claim, ct);
    }

    private async Task<LaunchRun> DispatchClaimedAsync(LaunchRun run, LaunchClaim claim, CancellationToken ct)
    {
        var id = run.Id;
        try
        {
            await service.ValidateSnapshotAsync(run.Snapshot, ct);
            await LaunchBoardValidation.ValidateAsync(board, run, ct);
        }
        catch (Exception ex) when (ex is LaunchValidationException or AutomationScriptValidationException or BoardValidationException)
        {
            await store.CompleteAsync(claim, "failed", error: ex.Message, ct: CancellationToken.None);
            return (await store.GetRunAsync(id, CancellationToken.None))!;
        }
        catch (Exception ex)
        {
            // Nothing has been handed to a terminal or Action yet. A cancelled request
            // or failed validation must not strand its durable capacity reservation.
            await store.CompleteAsync(claim, ex is OperationCanceledException ? "cancelled" : "failed",
                error: ex is OperationCanceledException ? null : "Launch validation could not complete.",
                ct: CancellationToken.None);
            throw;
        }
        if (run.Snapshot.Context.NativeTerminal)
        {
            try
            {
                var result = nativeLauncher?.Launch(run.Snapshot.Context.WorkingDirectory,
                    ["--launch-run", run.Id, "--workdir", run.Snapshot.Context.WorkingDirectory]);
                if (result?.Success != true)
                    await store.CompleteUnstartedAsync(claim, "failed", result?.Message ?? "Native terminals are unavailable in this host.",
                        CancellationToken.None);
            }
            catch (Exception ex)
            {
                await store.CompleteUnstartedAsync(claim, "failed", "Could not open the native terminal.", CancellationToken.None);
                Serilog.Log.Warning(ex, "[Launches] Native terminal handoff failed for {RunId}", id);
            }
            return (await store.GetRunAsync(id, CancellationToken.None))!;
        }
        if (run.Snapshot.Action is not null)
        {
            // The new scope lives for the whole action. The host tracks this task and cancels/joins
            // it on shutdown; the request scope is never retained by fire-and-forget execution.
            LaunchActionTasks.Start(id, token => ExecuteActionAsync(scopes, run, claim, token));
            return (await store.GetRunAsync(id, ct))!;
        }
        TerminalTabStatusResponse? tab = null;
        try
        {
            // An automatic launch, and a Board launch nobody watches (VIBE-386), belong to the
            // Automation menu. Their host is created with that identity: adding it after creation
            // left a moment in which a tab list showed the host as an ordinary tab.
            tab = run.Snapshot.Context.TriggerKind is not ("manual" or "board") || run.Snapshot.Context.Unattended
                ? await tabs.CreateLaunchTabAsync(run.Id, run.Snapshot.Preset!.Name, ct)
                : await tabs.CreateTabAsync(ct);
            if (!await store.SetTabAsync(claim, tab.TabId, ct))
            {
                await tabs.DeleteTabAsync(tab.TabId, CancellationToken.None);
                await store.CompleteAsync(claim, "cancelled");
                return (await store.GetRunAsync(id, ct))!;
            }
            var preset = run.Snapshot.Preset!;
            var context = run.Snapshot.Context;
            // A Board launch supplies the card's `{DisplayId} · {Title}`; the tab and the card's one
            // session link both use it. The child reads the same title from the snapshot (VIBE-296).
            var title = context.SessionTitle ?? preset.Name;
            var session = await tabs.StartSessionAsync(tab.TabId, new StartTerminalRequest(
                WorkingDirectory: context.WorkingDirectory, Cli: LlmParser.ToWireName(preset.Cli), Title: title,
                ContextIncluded: context.ContextIncluded) { LaunchClaim = claim, PreserveWorkingDirectory = true }, ct);
            if (context.CardId is not null && session.SessionId is not null)
            {
                var origin = context.SessionOrigin ?? BoardSessionRecord.LaunchOrigin;
                try
                {
                    await board.LinkSessionAsync(context.Root, context.CardId, session.SessionId, tab.TabId,
                        context.Selection ?? $"preset:{preset.Id}:{LlmParser.ToWireName(preset.Cli).ToLowerInvariant()}",
                        LlmParser.ToWireName(preset.Cli), title, origin, ct);
                }
                catch (BoardConflictException) when (ConfirmsLaunchOrigin(origin))
                {
                    // The CLI's own MCP connection can attach its session first (origin "mcp"). This
                    // launch then refines that one attachment's origin rather than linking it twice.
                    if (!await board.ConfirmSessionLaunchOriginAsync(context.Root, context.CardId, session.SessionId, origin, ct))
                        throw;
                }
            }
        }
        catch (Exception ex)
        {
            // A timed-out HTTP handshake may already have spawned the CLI. Never requeue it.
            // StartAsync is forbidden after this transition; a session already started wins.
            await store.CompleteAsync(claim, tab is null ? "failed" : "uncertain",
                error: tab is null ? "The terminal could not be created." : "The terminal launch acknowledgement is uncertain. Reconciliation is required.");
            Serilog.Log.Warning(ex, "[Launches] Launch acknowledgement failed for {RunId}", id);
        }
        var dispatched = (await store.GetRunAsync(id, CancellationToken.None))!;
        // Synchronous Board starts consume the returned IDs as a live session link. A failed
        // spawn reserved both IDs but never linked a session. The missing link is not a deleted card.
        if (run.Snapshot.Context.TriggerKind == "board" && dispatched is { Status: "failed" or "cancelled", ExitCode: -1, Error: { } reason })
            throw new BoardValidationException(reason);
        return dispatched;
    }

    /// <summary>The explicit launch origins <see cref="IBoardStore.ConfirmSessionLaunchOriginAsync"/> may apply to an early attachment.</summary>
    private static bool ConfirmsLaunchOrigin(string origin) => origin is BoardSessionRecord.LaunchOrigin
        or BoardSessionRecord.ManagerOrigin or BoardSessionRecord.WorkerOrigin or BoardSessionRecord.PlanningWorkerOrigin
        or "chat" or "planning" or "code_review" or BoardSessionRecord.AutomationOrigin or "lane_review";

    internal static async Task ExecuteActionAsync(IServiceScopeFactory scopes, LaunchRun run, LaunchClaim claim,
        CancellationToken stopping, bool nativeTerminal = false)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<ILaunchStore>();
        var validator = services.GetRequiredService<LaunchService>();
        var repository = services.GetRequiredService<IRepository>();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var action = run.Snapshot.Action!;
        string? sessionId = null;
        SessionOutputWriter? writer = null;
        Task? watcher = null;
        var exitCode = 1;
        try
        {
            await validator.ValidateSnapshotAsync(run.Snapshot, cancel.Token);
            await LaunchBoardValidation.ValidateAsync(services.GetRequiredService<IBoardStore>(), run, cancel.Token);
            using var process = Process.GetCurrentProcess();
            var proposedSessionId = Guid.NewGuid().ToString();
            var deadline = action.Script?.TimeoutSeconds is { } secondsLimit ? DateTime.UtcNow.AddSeconds(secondsLimit) : (DateTime?)null;
            if (!await store.StartAsync(claim, proposedSessionId, null, run.Snapshot.Context.WorkingDirectory,
                Environment.ProcessId, process.StartTime.ToUniversalTime(), deadline, cancel.Token))
            {
                // Cancellation can arrive after the claim but before the durable start.
                // No Action has executed: acknowledge it using this claim's ownership token.
                var current = await store.GetRunAsync(run.Id, CancellationToken.None);
                if (current is { Status: "claimed", CancelRequested: true })
                    await store.CompleteUnstartedAsync(claim, "cancelled", ct: CancellationToken.None);
                return;
            }
            sessionId = proposedSessionId;
            // An Action step (script or check) is always an Automation start (VIBE-51).
            await repository.CreateSessionAsync(sessionId, "Shell", null, run.Snapshot.Context.WorkingDirectory, Environment.ProcessId,
                start: VibeRails.DB.SessionStart.Automation);
            await repository.SetSessionDisplayNameAsync(sessionId, "Action: " + action.Name);
            writer = new SessionOutputWriter(repository);
            writer.Initialize(sessionId);
            watcher = WatchCancellationAsync(store, run.Id, cancel);
            string status;
            string? evidence = null;
            string? verdict = null;
            string? error = null;
            if (action.Script is { } script)
            {
                // Adapter only for the established script validator. No Job/run-action is persisted or executed.
                var scriptInput = new JobRunActionRecord(action.Id, run.Id, null, 0, JobActionKind.Script,
                    JobRunActionStatus.Pending, null, null, LLM.NotSet, script.Path, script.Runtime,
                    script.Arguments, script.WorkingDirectory, script.TimeoutSeconds, run.Snapshot.ApprovedScriptHash,
                    null, null, null, null, null, "", "");
                var prepared = await services.GetRequiredService<IAutomationScriptService>().PrepareAsync(
                    run.Snapshot.Context.WorkingDirectory, run.Snapshot.Context.Root, scriptInput, cancel.Token);
                var contextPath = await RuleLaunchDelivery.WriteContextAsync(run, cancel.Token);
                var environment = RuleLaunchDelivery.EnvironmentFor(run, contextPath, prepared.EnvironmentVariables);
                var result = await services.GetRequiredService<ICliWrapper>().RunAsync(new CliRequest(prepared.Executable,
                    prepared.Arguments, prepared.WorkingDirectory, environment,
                    script.TimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : Timeout.InfiniteTimeSpan,
                    OnStarted: async pid =>
                    {
                        DateTime started;
                        try
                        {
                            using var child = Process.GetProcessById(pid);
                            started = child.StartTime.ToUniversalTime();
                        }
                        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                        { return; } // Already exited; the wrapper will record its outcome.
                        if (!await store.RecordProcessAsync(claim, pid, started, cancel.Token))
                            throw new LaunchConflictException("The script no longer owns this run.");
                    }), line =>
                    {
                        if (nativeTerminal)
                            (line.IsError ? Console.Error : Console.Out).WriteLine(line.Text);
                        writer.EnqueueLine(Encoding.UTF8.GetBytes(line.Text + "\r\n"), line.IsError, DateTime.UtcNow);
                        return ValueTask.CompletedTask;
                    }, cancel.Token);
                exitCode = result.ExitCode;
                status = result.Cancelled ? "cancelled" : result.TimedOut ? "timed-out" : result.IsSuccess ? "succeeded" : "failed";
                if (status == "failed") error = "Script failed. Open the linked session recording for output.";
            }
            else
            {
                var check = await services.GetRequiredService<BoardCheckService>().ExecuteAsync(run.Snapshot.Context.Root,
                    run.Snapshot.Context.WorkingDirectory, run.Snapshot.Context.CardId, run.Id, action.Id,
                    action.Kind == "vca" ? JobActionKind.Vca : JobActionKind.CodeQuality,
                    LaunchService.CheckArguments(action.Check!), cancel.Token);
                evidence = check.Id;
                verdict = check.FailsAction ? "failed" : "passed";
                exitCode = check.FailsAction ? 1 : 0;
                status = cancel.IsCancellationRequested ? "cancelled" : check.FailsAction ? "failed" : "succeeded";
                // The lane step's report: what failed and what to do, not just "Action completed: failed".
                if (check.FailsAction) error = check.FailureReason;
                await store.SaveCheckEvidenceAsync(run.Id, check, CancellationToken.None);
                writer.EnqueueLine(Encoding.UTF8.GetBytes(check.Summary + "\r\n"), check.FailsAction, DateTime.UtcNow);
                if (nativeTerminal) Console.WriteLine(check.Summary);
            }
            await writer.DisposeAsync();
            writer = null;
            await repository.CompleteSessionAsync(sessionId, exitCode);
            sessionId = null;
            await store.CompleteAsync(claim, status, exitCode, error, evidence, verdict);
        }
        catch (Exception ex)
        {
            if (writer is not null) writer.EnqueueLine(Encoding.UTF8.GetBytes("Action stopped before completion.\r\n"), true, DateTime.UtcNow);
            var status = cancel.IsCancellationRequested ? "cancelled" : "failed";
            var error = ex is LaunchValidationException or AutomationScriptValidationException ? ex.Message : "Action could not complete.";
            if (watcher is not null || sessionId is not null)
                await store.CompleteAsync(claim, status, 1, error);
            else
                await store.CompleteUnstartedAsync(claim, status, error);
            Serilog.Log.Warning(ex, "[Launches] Action failed for {RunId}", run.Id);
            if (nativeTerminal) Console.Error.WriteLine(ex.Message);
        }
        finally
        {
            cancel.Cancel();
            if (watcher is not null) await watcher;
            if (writer is not null) await writer.DisposeAsync();
            if (sessionId is not null) await repository.CompleteSessionAsync(sessionId, exitCode);
        }
    }

    private static async Task WatchCancellationAsync(ILaunchStore store, string id, CancellationTokenSource cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, cancel.Token);
                if ((await store.GetRunAsync(id, cancel.Token))?.CancelRequested == true) cancel.Cancel();
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
            catch (Exception ex) { Serilog.Log.Warning(ex, "[Launches] Retrying Action cancellation monitor {RunId}", id); }
        }
    }
}

/// <summary>Tracks root-owned Action tasks so application shutdown never abandons live scripts.</summary>
internal static class LaunchActionTasks
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Task Task, CancellationTokenSource Cancel)> Active = new();
    internal static void Start(string id, Func<CancellationToken, Task> execute)
    {
        var cancel = new CancellationTokenSource();
        var task = execute(cancel.Token);
        Active[id] = (task, cancel);
        _ = ObserveAsync(id, task, cancel);
    }
    private static async Task ObserveAsync(string id, Task task, CancellationTokenSource cancel)
    {
        try { await task; }
        catch (Exception ex) { Serilog.Log.Error(ex, "[Launches] Action finalization failed for {RunId}", id); }
        finally { Active.TryRemove(id, out _); cancel.Dispose(); }
    }
    internal static async Task StopAsync()
    {
        var active = Active.Values.ToArray();
        foreach (var entry in active) { try { entry.Cancel.Cancel(); } catch (ObjectDisposedException) { } }
        try { await Task.WhenAll(active.Select(entry => entry.Task)); } catch { /* Observed per task. */ }
    }
}
