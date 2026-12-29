using System.Collections.Concurrent;
using Serilog;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Services.Terminal;
using VibeRails.Utils;
using VibeRails.Launches;
using VibeRails.Services.Launches;

namespace VibeRails.Services.Board;

/// <summary>Open a card terminal for work, its Agent workflow manager, a delegated worker, review or discussion.</summary>
public interface IBoardLaunchService
{
    /// <param name="agentRequested">
    /// True when an agent's tool call (start_board_agent), not a person, asked for the launch. A code
    /// review started that way runs unattended like a lane review agent (VIBE-386): listed in the
    /// Automation menu, told to end its own session, and closed when idle. Which reviewer runs is
    /// unchanged. Set by the route from the caller's credentials, never from the request body.
    /// </param>
    Task<LaunchBoardCardResponse?> LaunchAsync(string projectPath, string idOrKey, string? selectionOverride, CancellationToken cancellationToken = default, string intent = "work", ReviewLaunchRequest? reviewRequest = null, string? question = null, string? task = null, bool agentRequested = false);

    /// <summary>Starts the board's manager, or returns the one already running. Null when the board is not in the project.</summary>
    Task<LaunchBoardManagerResponse?> LaunchBoardManagerAsync(string projectPath, string boardId, CancellationToken cancellationToken = default);

    /// <summary>The board manager session whose tab is live in this root, if any.</summary>
    Task<BoardManagerActiveSession?> FindLiveBoardManagerAsync(string projectPath, string boardId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The live board manager and the board's live implementation workers, from one read of this
    /// root's tabs, plus those another VibeRails window on the machine is running (VIBE-262).
    /// </summary>
    Task<BoardManagerLiveState> GetBoardManagerLiveStateAsync(string projectPath, string boardId, CancellationToken cancellationToken = default);

    /// <summary>Closes the board manager's terminal in this root. Null when the board is not in the project.</summary>
    Task<StopBoardManagerResponse?> StopBoardManagerAsync(string projectPath, string boardId, CancellationToken cancellationToken = default);
}

/// <summary>
/// What is running for a board manager (VIBE-204): its session with a tab in this root, and the live
/// implementation workers on the cards it manages, which its worker limit counts. <see cref="Elsewhere"/>
/// is the manager another VibeRails window is running when this root has none, and
/// <see cref="WorkersElsewhere"/> how many of <see cref="Workers"/> run there (VIBE-262).
/// </summary>
public sealed record BoardManagerLiveState(BoardManagerActiveSession? Active, IReadOnlyList<BoardManagedWorkerSession> Workers,
    BoardManagerSessionRecord? Elsewhere = null, int WorkersElsewhere = 0);

/// <summary>
/// A composed launch prompt and the inputs that shaped it, so the context estimator (VB-63) can
/// break the same prompt down without composing a second one. <see cref="ContextLevels"/> are the
/// user's context levels the prompt carries, broadest first (VIBE-229).
/// </summary>
public sealed record BoardLaunchPrompt(string Prompt, string? EnvironmentPrompt, IReadOnlyList<ContextLevels.Level> ContextLevels, string? BoardId, string? BoardName,
    BoardCardDetailRecord? Detail = null, string Intent = "work")
{
    /// <summary>The characters the card's research block added to <see cref="Prompt"/> (VIBE-410); 0 without one.</summary>
    public int ResearchChars { get; init; }
}

/// <summary>
/// Root-backend only (it needs the in-process tab host). Copies the create/start/cleanup shape of
/// <c>TerminalTabHostService.CreatePythonScriptTabAsync</c>. The composed prompt is handed to the
/// tab child as <c>StartTerminalRequest.InitialPrompt</c> for base launches, or snapshotted in the
/// saved preset run. The combined template reaches one PromptPlaceholderService pass in the
/// execution owner, preserving once-only resolution.
///
/// After the session is linked and the launch reservation released, the launch records how much
/// context the card put in front of the agent (VB-63). That measurement never fails a launch: a
/// terminal that started is reported as started, and the missing sample is a warning in the log.
///
/// Agent workflow managers and their delegated workers have separate saved assignments and
/// terminal origins. One manager and one worker may run together; the manager owns lane decisions
/// through the ordinary Board tools. Nothing injects input into their live TUIs or launches a daemon.
/// </summary>
public sealed class BoardLaunchService(
    IBoardStore store,
    ITerminalTabHostService tabHost,
    IBoardContextEstimator contextEstimator, ReviewRoutingService? reviewRouting = null,
    Func<Settings>? launchSettings = null, Func<int, DateTime, bool>? sessionOwnerRunning = null,
    ILaunchStore? launchStore = null, LaunchService? launchService = null, LaunchDispatcher? launchDispatcher = null) : IBoardLaunchService
{
    /// <summary>The refusal a second window's board manager launch gets (VIBE-262).</summary>
    public const string ManagerElsewhereMessage = "This board's manager is already running in another VibeRails window on this project. "
        + "It manages this board's Agent cards from there: use that window, or stop it there first.";

    /// <summary>Sessions per state.db read when looking for another window's agents (the store's limit).</summary>
    internal const int ElsewhereBatchSize = 200;

    // Only in-flight launches are retained. TryAdd is an immediate reservation, not a
    // queued semaphore, so removal cannot strand waiters or create two gates for one card.
    private static readonly ConcurrentDictionary<string, byte> LaunchingCards = new(StringComparer.Ordinal);

    public async Task<LaunchBoardCardResponse?> LaunchAsync(string projectPath, string idOrKey, string? selectionOverride, CancellationToken cancellationToken = default, string intent = "work", ReviewLaunchRequest? reviewRequest = null, string? question = null, string? task = null, bool agentRequested = false)
    {
        if (intent is not ("work" or "chat" or "code_review" or "manager" or "worker"))
            throw new BoardValidationException("Launch intent must be work, chat, code_review, manager or worker.");
        if (task?.Length > BoardPromptComposer.MaxWorkerTaskChars)
            throw new BoardValidationException($"A delegated worker task is limited to {BoardPromptComposer.MaxWorkerTaskChars} characters.");
        if (!string.IsNullOrWhiteSpace(task) && intent is not ("worker" or "code_review"))
            throw new BoardValidationException("Task instructions apply only to a delegated worker launch.");
        var card = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (card is null) return null;
        // Card ids are globally unique in the shared database; VB numbers are project-local.
        var reservation = card.Id + (intent == "chat" ? ":chat" : ":work");
        if (!LaunchingCards.TryAdd(reservation, 0))
            throw new BoardConflictException("An agent is already starting on this card. Wait for it to finish starting.");
        Launched? launched;
        // Further reservations the launch takes (the board's worker slot) live until it has linked its session.
        var held = new List<string>();
        try
        {
            // Re-read after the reservation: fields may have changed while resolving the key.
            launched = await LaunchCoreAsync(projectPath, card.Id, selectionOverride, cancellationToken, intent, reviewRequest, question, task, held, agentRequested);
        }
        finally
        {
            LaunchingCards.TryRemove(reservation, out _);
            foreach (var key in held) LaunchingCards.TryRemove(key, out _);
        }
        if (launched is null)
            return null;
        // Measured after the reservation is released, so the measurement never holds the gate: a second
        // Start work is answered by the live agent it would join, not refused while this one is counted.
        if (!launched.Reused)
            await RecordContextSampleAsync(projectPath, launched.Card, launched.Prompt, launched.Intent, launched.Response.SessionId, launched.Cli, launched.Selection);
        return launched.Response;
    }

    /// <summary>A started launch and what its context sample needs.</summary>
    private sealed record Launched(LaunchBoardCardResponse Response, BoardCardRecord Card, BoardLaunchPrompt Prompt, string Cli, string Selection, string Intent, bool Reused = false);

    private async Task<Launched?> LaunchCoreAsync(string projectPath, string idOrKey, string? selectionOverride, CancellationToken cancellationToken, string intent, ReviewLaunchRequest? reviewRequest, string? question, string? task,
        List<string> held, bool agentRequested)
    {
        var card = await store.FindCardAsync(projectPath, idOrKey, cancellationToken);
        if (card is null)
            return null;

        await BoardAccess.RequireWritableAsync(store, projectPath, card.BoardId, cancellationToken);
        // Research never holds a launch (VIBE-402): the linked session ends further research on the card,
        // and an attempt already running still saves its findings.

        if (intent == "work" && card.WorkflowMode == "agent") intent = "manager";
        var isManager = intent == "manager";
        var isWorker = intent == "worker" || (intent == "code_review" && card.WorkflowMode == "agent");
        if ((isManager || isWorker) && card.WorkflowMode != "agent")
            throw new BoardValidationException("Manager and delegated worker launches require the card's Agent workflow.");
        if (!string.IsNullOrWhiteSpace(task) && !isWorker)
            throw new BoardValidationException("Task instructions apply only to a delegated worker launch.");

        // An Agent card without its own manager belongs to the board manager (VIBE-204): Start Agent
        // workflow starts (or focuses) that one and makes sure this card is attached to it. With the
        // AI board manager switch off, such a card (saved while it was on) needs its own manager again.
        if (isManager && string.IsNullOrWhiteSpace(selectionOverride) && string.IsNullOrWhiteSpace(card.ManagerSelection))
        {
            if (!await store.GetBoardManagerEnabledAsync(cancellationToken))
                throw new BoardValidationException("This card uses the board manager, and the AI board manager is off. Turn it on in Settings > AI board manager, or pick a manager agent for this card.") { RemoteLaunchReason = "manager_off" };
            var board = string.IsNullOrEmpty(card.BoardId) ? null : await store.GetBoardAsync(projectPath, card.BoardId, cancellationToken);
            var settings = board is null ? null : (await store.GetBoardManagerAsync(projectPath, board.Id, cancellationToken))?.Settings;
            if (settings?.IsConfigured != true)
                throw new BoardValidationException("Pick a manager agent for this card first, or set up this board's manager in Board settings > Manager.") { RemoteLaunchReason = "no_manager" };
            var manager = await LaunchBoardManagerReservedAsync(projectPath, board!, cancellationToken);
            if (manager.SessionId is not null)
                await LinkManagerToCardAsync(projectPath, card, manager.SessionId, manager.TabId, manager.Selection, manager.Cli ?? "", cancellationToken);
            return new Launched(new LaunchBoardCardResponse(manager.TabId, manager.SessionId, manager.Cli, projectPath, card.Id, card.Key, manager.Selection),
                card, new BoardLaunchPrompt("", null, [], card.BoardId, board!.Name, Intent: intent), manager.Cli ?? "", manager.Selection, intent, Reused: true);
        }

        ReviewLaunchSnapshot? routingSnapshot = null;
        if (reviewRequest is not null)
        {
            if (intent != "code_review" || reviewRouting is null) throw new BoardValidationException("Reviewer routing requires Code review intent.");
            var saved = await store.GetReviewSettingsAsync(projectPath, card.Id, cancellationToken);
            routingSnapshot = await reviewRouting.ResolveAsync(projectPath, card.Key,
                reviewRequest.Routing ?? saved?.Routing ?? ReviewerRouting.SwitchDefault(), reviewRequest.Override, cancellationToken);
            selectionOverride = routingSnapshot.Resolution.Selected.Selection;
        }

        // The manager is a separate saved assignment. A delegated worker override never changes it.
        var savedSelection = isManager ? card.ManagerSelection : card.Assignee;
        var selectionText = string.IsNullOrWhiteSpace(selectionOverride) ? savedSelection : selectionOverride;
        if (string.IsNullOrWhiteSpace(selectionText))
            throw new BoardValidationException(isManager ? "Pick a manager agent for this card first." : "Assign an LLM to this card first, or pick one to start with.") { RemoteLaunchReason = isManager ? "no_manager" : "no_assignee" };
        if (!BoardSelection.TryParse(selectionText, out var parsed) || parsed is null)
            throw new BoardValidationException("That assignee is not a launchable LLM selection.") { RemoteLaunchReason = "bad_assignee" };

        if (parsed.IsEnvironment)
            throw new BoardValidationException("Custom environments are retired. Replace this saved selection with an Agent.") { RemoteLaunchReason = "retired_agent" };
        var preset = await ResolvePresetAsync(parsed, cancellationToken);
        if (isManager && preset?.Purpose == "code_review")
            throw new BoardValidationException("Choose a work Agent as manager; a review Agent is a worker.") { RemoteLaunchReason = "manager_type" };
        if (intent != "chat" && preset?.Purpose == "code_review") intent = "code_review";
        var isReview = intent == "code_review";
        // A reviewer an agent started is nobody's terminal to watch: it is treated like a lane review
        // agent (VIBE-386). A review a person starts from the card stays an ordinary tab.
        var unattendedReview = agentRequested && isReview;
        var assigneeLabel = preset is not null ? $"{preset.Name} ({parsed.Cli})" : parsed.Cli;
        // App and Board context follow the Nudge switch for base and saved preset launches.
        var nudgeEnabled = (launchSettings ?? Config.LoadFresh)().CreateVibeStoryTracking;
        var composed = await ComposePromptAsync(store, projectPath, card, assigneeLabel, preset?.InitialPrompt, intent, cancellationToken, task, isWorker, nudgeEnabled);
        if (intent == "chat") composed = composed with { Prompt = BoardPromptComposer.ComposeDiscussion(card, preset?.InitialPrompt, question, ContextLevels.Format(composed.ContextLevels)) };
        var prompt = composed.Prompt + (routingSnapshot is null ? "" : ReviewRoutingService.Prompt(routingSnapshot.Resolution))
            + (unattendedReview ? "\n\n" + BoardPromptComposer.UnattendedReviewGuidance : "");
        var title = $"{card.DisplayId} · {Truncate(card.Title, 60)}";
        var launchOptions = routingSnapshot is not null ? routingSnapshot.Resolution.Selected.Options
            : !parsed.IsEnvironment && !parsed.IsPreset && string.Equals(parsed.Key, savedSelection, StringComparison.Ordinal) ? isManager ? card.ManagerBaseLlmOptions : card.BaseLlmOptions : null;
        var launchArgs = preset is not null ? LaunchOptionBuilder.Build(preset) : VibeRails.Services.LlmClis.BaseLlmOptionsBuilder.BuildArguments(parsed.Llm, launchOptions);
        if (intent == "chat" && launchArgs.Sum(arg => arg.Length + 1) > 4000)
            throw new BoardValidationException("For card discussion, use at most 4000 characters of launch arguments, or choose a base agent.");
        var isPlanning = card.Type == "research-spike" || launchArgs.Select((arg, index) =>
            arg is "--permission-mode=plan" or "--mode=plan" or "--agent=plan"
            || arg is "--permission-mode" or "--mode" or "--agent" && index + 1 < launchArgs.Length && launchArgs[index + 1] == "plan").Any(value => value);

        // The detail the prompt was composed from, rather than a second read of the same card.
        var detail = composed.Detail;
        var tabs = await tabHost.ListTabsAsync(cancellationToken);
        // Managers and workers have independent live-session gates. Only a working agent blocks
        // another worker launch. A lane Automation (and the CLI it spawned) is
        // linked to the card it came from but is not the card's agent, so a review still running
        // must not turn Start work into "already running" (VB-6Q8ZS-68 follow-up).
        IReadOnlyList<BoardSessionRecord> linkedSessions = detail?.Sessions ?? [];
        var automationIds = await store.GetAutomationSessionIdsAsync(projectPath,
            linkedSessions.Select(session => session.SessionId).ToList(), cancellationToken);
        var workingSessionIds = linkedSessions
            .Where(session => isWorker && session.Origin == "code_review" && !automationIds.Contains(session.SessionId)
                || !BoardService.IsAutomationSession(session.Origin, session.SessionId, automationIds))
            .Where(session => intent == "chat" ? session.Origin == "chat"
                : isManager ? session.Origin == "agent_manager"
                : isWorker ? session.Origin is not ("chat" or "agent_manager")
                : session.Origin is not ("chat" or "code_review"))
            .Where(session => intent != "chat" || session.Selection == parsed.Key)
            .Select(session => session.SessionId)
            .ToHashSet(StringComparer.Ordinal);
        var existingTab = tabs.FirstOrDefault(tab => tab.HasActiveSession && tab.SessionId is not null && workingSessionIds.Contains(tab.SessionId));
        if (intent == "chat" && existingTab is not null)
        {
            var existingSession = linkedSessions.First(s => s.SessionId == existingTab.SessionId);
            if (existingSession.Selection == parsed.Key && string.IsNullOrWhiteSpace(question))
                return new Launched(new LaunchBoardCardResponse(existingTab.TabId, existingTab.SessionId, existingSession.Cli, projectPath, card.Id, card.Key, existingSession.Selection),
                    card, composed, existingSession.Cli, existingSession.Selection, intent, Reused: true);
            // A different question/agent starts fresh; never paste generated input into a live TUI.
        }
        else if ((!isReview || isWorker) && existingTab is not null)
            throw new BoardConflictException(isManager ? "A manager is already running on this card. Open it from Sessions."
                : "A worker is already running on this card. Wait for its session to finish or open it from Sessions.", existingTab.SessionId);
        if (isWorker && !isReview && !isPlanning)
            await RequireManagedWorkerSlotAsync(projectPath, card, held, cancellationToken);
        if (tabs.Count >= tabHost.MaxTabs)
            throw new BoardConflictException($"All {tabHost.MaxTabs} terminal tabs are in use. Close one first.");

        // Where the session started, recorded in its row and backup (VIBE-51). Decided here, after the
        // adjustments above: a review delegated on an Agent-workflow card is a review even though its
        // link origin says agent_worker.
        var start = SessionStart.Board(isReview ? SessionStart.CodeReviewIntent : isManager ? SessionStart.ManagerIntent
            : isWorker ? SessionStart.WorkerIntent : intent == "chat" ? SessionStart.ChatIntent : SessionStart.WorkIntent);
        BoardReviewRecord? review = isReview ? new("review_" + Guid.NewGuid().ToString("N"), card.Id, parsed.Cli, assigneeLabel, DateTime.UtcNow, Routing: routingSnapshot?.Resolution) : null;
        if (review is not null && !await store.SaveReviewAsync(projectPath, review, cancellationToken))
            throw new BoardValidationException("The review card is no longer available.");
        TerminalTabStatusResponse? tab = null;
        try
        {
            if (routingSnapshot is not null) await reviewRouting!.RequireLaunchAsync(routingSnapshot, cancellationToken);
            TerminalStatusResponse session;
            if (preset is not null)
            {
                var origin = isManager ? BoardSessionRecord.ManagerOrigin
                    : isWorker ? isPlanning && !isReview ? BoardSessionRecord.PlanningWorkerOrigin : BoardSessionRecord.WorkerOrigin
                    : isReview ? "code_review" : intent == "chat" ? "chat" : isPlanning ? "planning" : BoardSessionRecord.LaunchOrigin;
                var launchedRun = await LaunchPresetAsync(preset, projectPath, card.BoardId, card.Id, prompt, origin, parsed.Key, title, start, cancellationToken, unattendedReview);
                tab = new TerminalTabStatusResponse(launchedRun.TabId!, launchedRun.QueuedUtc, true, launchedRun.SessionId);
                session = new TerminalStatusResponse(true, launchedRun.SessionId, parsed.Cli, launchedRun.ResolvedWorkingDirectory ?? projectPath);
            }
            else
            {
                // A base CLI has no launch run, so the review itself identifies its host in the menu.
                tab = unattendedReview
                    ? await tabHost.CreateAgentReviewTabAsync(review!.Id, $"Code review · {card.DisplayId}", cancellationToken)
                    : await tabHost.CreateTabAsync(cancellationToken);
                session = await tabHost.StartSessionAsync(
                    tab.TabId,
                    new StartTerminalRequest(
                        WorkingDirectory: projectPath,
                        Cli: parsed.Cli,
                        Title: title,
                        InitialPrompt: prompt,
                        BaseLlmOptions: launchOptions,
                        AuthorizeBoardTools: true, ContextBoardId: card.BoardId, ContextIncluded: true) { PreserveWorkingDirectory = routingSnapshot is not null, Start = start, CloseWhenIdle = unattendedReview },
                    cancellationToken);
            }

            if (preset is not null && !string.IsNullOrWhiteSpace(session.SessionId))
            {
                // LaunchDispatcher already linked this session exactly once, with this card title
                // and origin from the run snapshot (VIBE-296). Re-linking only raised a conflict.
                if ((await store.GetAgentSessionsAsync(projectPath, card.Id, session.SessionId!, cancellationToken)).Count == 0)
                    throw new BoardValidationException("The card was deleted while its agent was starting. The terminal has been closed.") { RemoteLaunchReason = "card_deleted" };
            }
            else if (!string.IsNullOrWhiteSpace(session.SessionId))
            {
                var origin = isManager ? BoardSessionRecord.ManagerOrigin
                    : isWorker ? isPlanning && !isReview ? BoardSessionRecord.PlanningWorkerOrigin : BoardSessionRecord.WorkerOrigin
                    : isReview ? "code_review" : intent == "chat" ? "chat" : isPlanning ? "planning" : BoardSessionRecord.LaunchOrigin;
                try
                {
                    var linked = await store.LinkSessionAsync(projectPath, card.Id, session.SessionId!, tab.TabId, parsed.Key, parsed.Cli,
                        title, origin, cancellationToken);
                    if (linked is null)
                        throw new BoardValidationException("The card was deleted while its agent was starting. The terminal has been closed.") { RemoteLaunchReason = "card_deleted" };
                }
                catch (BoardConflictException ex)
                {
                    if (!await store.ConfirmSessionLaunchOriginAsync(projectPath, card.Id, session.SessionId!, origin, cancellationToken))
                        throw;
                    Log.Warning("[Board] Session {SessionId} was already linked: {Message}", session.SessionId, ex.Message);
                }
            }
            else
            {
                Log.Warning("[Board] Tab {TabId} started for {Card} without a session id; the card will not show it", tab.TabId, card.Key);
            }

            if (review is not null)
            {
                review = review with { SessionId = session.SessionId, TabId = tab.TabId, ProcessStatus = "Running" };
                if (!await store.SaveReviewAsync(projectPath, review, CancellationToken.None))
                    throw new BoardValidationException("Could not link the review attempt to its session.");
            }
            return new Launched(new LaunchBoardCardResponse(tab.TabId, session.SessionId, session.Cli, session.WorkingDirectory, card.Id, card.Key, parsed.Key),
                card, composed, parsed.Cli, parsed.Key, intent);
        }
        catch (Exception failure)
        {
            if (review is not null)
            {
                try { await store.SaveReviewAsync(projectPath, review with { ProcessStatus = "Failed", Error = failure.Message }, CancellationToken.None); }
                catch (Exception recordFailure) { Log.Warning(recordFailure, "[Board] Could not record review launch failure {ReviewId}", review.Id); }
            }
            if (tab is not null)
            {
                try { await tabHost.DeleteTabAsync(tab.TabId, CancellationToken.None); }
                catch (Exception ex)
                {
                    Log.Debug(ex, "[Board] Failed to clean up tab {TabId} after a failed launch", tab.TabId);
                }
            }
            throw;
        }
    }

    public async Task<LaunchBoardManagerResponse?> LaunchBoardManagerAsync(string projectPath, string boardId, CancellationToken cancellationToken = default)
    {
        var board = await store.GetBoardAsync(projectPath, boardId, cancellationToken);
        return board is null ? null : await LaunchBoardManagerReservedAsync(projectPath, board, cancellationToken);
    }

    public async Task<BoardManagerActiveSession?> FindLiveBoardManagerAsync(string projectPath, string boardId, CancellationToken cancellationToken = default) =>
        FindLiveBoardManager(await store.GetBoardManagerSessionsAsync(projectPath, boardId, 10, cancellationToken), await tabHost.ListTabsAsync(cancellationToken));

    private static BoardManagerActiveSession? FindLiveBoardManager(IReadOnlyList<BoardManagerSessionRecord> sessions, IReadOnlyList<TerminalTabStatusResponse> tabs)
    {
        foreach (var session in sessions)
        {
            var tab = tabs.FirstOrDefault(tab => tab.HasActiveSession && tab.SessionId == session.SessionId);
            if (tab is not null)
                return new BoardManagerActiveSession(session.SessionId, tab.TabId, session.Cli, session.Selection, session.StartedUtc);
        }
        return null;
    }

    public async Task<BoardManagerLiveState> GetBoardManagerLiveStateAsync(string projectPath, string boardId, CancellationToken cancellationToken = default)
    {
        var tabs = await tabHost.ListTabsAsync(cancellationToken);
        var sessions = await store.GetBoardManagerSessionsAsync(projectPath, boardId, 10, cancellationToken);
        var active = FindLiveBoardManager(sessions, tabs);
        var elsewhere = active is null ? await FindBoardManagerElsewhereAsync(sessions, tabs, cancellationToken) : null;
        var workers = await LiveImplementationWorkersAsync(projectPath, boardId, tabs, cancellationToken);
        return new BoardManagerLiveState(active, workers.Sessions, elsewhere, workers.ElsewhereIds.Count);
    }

    /// <summary>The newest recorded board manager that another VibeRails window is running, if any.</summary>
    private async Task<BoardManagerSessionRecord?> FindBoardManagerElsewhereAsync(IReadOnlyList<BoardManagerSessionRecord> sessions,
        IReadOnlyList<TerminalTabStatusResponse> tabs, CancellationToken cancellationToken)
    {
        var running = await RunningElsewhereAsync(sessions.Select(session => (session.SessionId, session.StartedUtc)), tabs, cancellationToken);
        return running.Count == 0 ? null : sessions.FirstOrDefault(session => running.Contains(session.SessionId));
    }

    /// <summary>
    /// The sessions another VibeRails window is running (VIBE-262): not a tab in this root, still
    /// open in state.db (which every window on the machine shares), and owned by a live process that
    /// started before the session did. Age is no reason to skip one: a manager or worker can run for
    /// days, so every candidate is checked, newest first, in store-sized batches of primary-key reads,
    /// and only open rows reach the process check. A window that crashed stops counting as soon as its
    /// tab children are gone. This is a read, not a lock: two windows launching in the same instant can
    /// still both start. A state.db that cannot be read leaves the check to this root rather than
    /// failing the launch or the status.
    /// </summary>
    private async Task<IReadOnlySet<string>> RunningElsewhereAsync(IEnumerable<(string SessionId, DateTime StartedUtc)> sessions,
        IReadOnlyList<TerminalTabStatusResponse> tabs, CancellationToken cancellationToken)
    {
        var local = tabs.Where(tab => !string.IsNullOrWhiteSpace(tab.SessionId)).Select(tab => tab.SessionId!).ToHashSet(StringComparer.Ordinal);
        var candidates = sessions.Where(session => !local.Contains(session.SessionId))
            .OrderByDescending(session => session.StartedUtc).Select(session => session.SessionId)
            .Distinct(StringComparer.Ordinal).ToList();
        if (candidates.Count == 0) return NoSessions;
        try
        {
            var running = sessionOwnerRunning ?? SessionOwnerProcess.IsRunning;
            var elsewhere = new HashSet<string>(StringComparer.Ordinal);
            foreach (var batch in candidates.Chunk(ElsewhereBatchSize))
            {
                foreach (var owner in await store.GetOpenSessionOwnersAsync(batch, cancellationToken))
                    if (owner.OwnerPid != Environment.ProcessId && running(owner.OwnerPid, owner.StartedUtc))
                        elsewhere.Add(owner.SessionId);
            }
            return elsewhere;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "[Board] Could not read other windows' board sessions; the board manager checks stay in this window");
            return NoSessions;
        }
    }

    private static readonly IReadOnlySet<string> NoSessions = new HashSet<string>(StringComparer.Ordinal);

    public async Task<StopBoardManagerResponse?> StopBoardManagerAsync(string projectPath, string boardId, CancellationToken cancellationToken = default)
    {
        if (await store.GetBoardAsync(projectPath, boardId, cancellationToken) is null) return null;
        var live = await FindLiveBoardManagerAsync(projectPath, boardId, cancellationToken);
        if (live is null) return new StopBoardManagerResponse(false, null);
        // Closing the tab is what closing it in the terminal does: the recording is kept, workers it
        // started keep running, and a restart recovers from the cards' handoffs.
        await tabHost.DeleteTabAsync(live.TabId, cancellationToken);
        Log.Information("[Board] Stopped board manager {SessionId} for board {Board}", live.SessionId, boardId);
        return new StopBoardManagerResponse(true, live.SessionId);
    }

    /// <summary>Live implementation workers on a board, and which of them another VibeRails window runs.</summary>
    private sealed record LiveWorkers(IReadOnlyList<BoardManagedWorkerSession> Sessions, IReadOnlySet<string> ElsewhereIds);

    /// <summary>
    /// Live implementation workers on the board's board-managed cards: worker sessions with a live tab
    /// in this root or running in another VibeRails window, without reviews, planning workers and lane
    /// Automations, which never edit files on the manager's behalf. One entry per session, however many
    /// cards it is attached to.
    /// </summary>
    private async Task<LiveWorkers> LiveImplementationWorkersAsync(string projectPath, string boardId,
        IReadOnlyList<TerminalTabStatusResponse> tabs, CancellationToken cancellationToken)
    {
        var live = tabs.Where(tab => tab.HasActiveSession && !string.IsNullOrWhiteSpace(tab.SessionId))
            .Select(tab => tab.SessionId!).ToHashSet(StringComparer.Ordinal);
        var all = (await store.GetManagedWorkerSessionsAsync(projectPath, boardId, cancellationToken))
            .Where(session => session.Origin is BoardSessionRecord.WorkerOrigin or BoardSessionRecord.ChatWorkOrigin)
            .GroupBy(session => session.SessionId, StringComparer.Ordinal).Select(group => group.First()).ToList();
        if (all.Count == 0) return new([], NoSessions);
        var elsewhere = await RunningElsewhereAsync(all.Where(session => !live.Contains(session.SessionId))
            .Select(session => (session.SessionId, session.StartedUtc)), tabs, cancellationToken);
        var workers = all.Where(session => live.Contains(session.SessionId) || elsewhere.Contains(session.SessionId)).ToList();
        if (workers.Count == 0) return new([], NoSessions);
        var ids = workers.Select(session => session.SessionId).ToList();
        var reviews = await store.GetReviewSessionIdsAsync(projectPath, ids, cancellationToken);
        var automations = await store.GetAutomationSessionIdsAsync(projectPath, ids, cancellationToken);
        var implementation = workers.Where(session => !reviews.Contains(session.SessionId) && !automations.Contains(session.SessionId)).ToList();
        return new(implementation, implementation.Where(session => elsewhere.Contains(session.SessionId))
            .Select(session => session.SessionId).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// The board manager's worker limit (VIBE-204): implementation workers on the cards it manages
    /// usually share one checkout, so at most <see cref="BoardManagerSettings.MaxWorkers"/> of them
    /// run at once across the board, whoever asks. Cards with their own manager, reviews and
    /// planning workers are outside it, and so is everything while the AI board manager is off.
    /// The board's worker slot is reserved before counting and kept (in <paramref name="held"/>)
    /// until the caller has started and linked its session, so two launches on different cards can
    /// never both see a free slot; tabs are listed again under the reservation for the same reason.
    /// Workers another VibeRails window runs count too (VIBE-262), but the reservation is this
    /// root's: two windows starting a worker in the same instant can both get through.
    /// </summary>
    private async Task RequireManagedWorkerSlotAsync(string projectPath, BoardCardRecord card, List<string> held, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(card.ManagerSelection) || string.IsNullOrEmpty(card.BoardId)) return;
        if (!await store.GetBoardManagerEnabledAsync(cancellationToken)) return;
        if ((await store.GetBoardManagerAsync(projectPath, card.BoardId, cancellationToken))?.Settings is not { IsConfigured: true } manager) return;
        var slot = "workers:" + card.BoardId;
        if (!LaunchingCards.TryAdd(slot, 0))
            throw new BoardConflictException("Another implementation worker is starting on this board. Wait for it with await_board_events, then try again.");
        held.Add(slot);
        var live = await LiveImplementationWorkersAsync(projectPath, card.BoardId, await tabHost.ListTabsAsync(cancellationToken), cancellationToken);
        var running = live.Sessions;
        if (running.Count < manager.MaxWorkers) return;
        var cards = string.Join(", ", running.Select(worker => worker.DisplayId ?? worker.CardKey).Distinct(StringComparer.Ordinal));
        var elsewhere = live.ElsewhereIds.Count;
        var where = elsewhere == 0 ? ""
            : elsewhere == running.Count ? " in another VibeRails window"
            : $", {elsewhere} of them in another VibeRails window";
        throw new BoardConflictException(
            $"The board manager runs at most {manager.MaxWorkers} implementation worker{(manager.MaxWorkers == 1 ? "" : "s")} at a time on this board, "
            + $"and {running.Count} {(running.Count == 1 ? "is" : "are")} running ({cards}){where}. Wait for one to finish with await_board_events, "
            + "or raise Workers at a time in Board settings > Manager.",
            // Only a worker with a tab in this root can be opened from here.
            running.FirstOrDefault(worker => !live.ElsewhereIds.Contains(worker.SessionId))?.SessionId);
    }

    /// <summary>One board manager starts at a time per board, whichever card or button asked for it.</summary>
    private async Task<LaunchBoardManagerResponse> LaunchBoardManagerReservedAsync(string projectPath, BoardRecord board, CancellationToken cancellationToken)
    {
        var reservation = "board:" + board.Id;
        if (!LaunchingCards.TryAdd(reservation, 0))
            throw new BoardConflictException("The board manager is already starting. Wait for it to finish starting.");
        try { return await LaunchBoardManagerCoreAsync(projectPath, board, cancellationToken); }
        finally { LaunchingCards.TryRemove(reservation, out _); }
    }

    /// <summary>
    /// The board manager launch (VIBE-52 follow-up, VIBE-204). It mirrors the card launch: the AI
    /// board manager switch and a writable board first, then resolve the saved selection, refuse a
    /// reviewer as manager, one live manager per board, grant only the Board tools, and record the
    /// session before anyone can poll it. App and Board context follow the launch's nudge switch and
    /// are composed into the prompt, so the tab child does not prepend them again. The new session is
    /// attached to every Agent card it manages with the manager origin, so each card's Go to manager
    /// reaches this tab.
    /// </summary>
    private async Task<LaunchBoardManagerResponse> LaunchBoardManagerCoreAsync(string projectPath, BoardRecord board, CancellationToken cancellationToken)
    {
        if (!await store.GetBoardManagerEnabledAsync(cancellationToken))
            throw new BoardConflictException(BoardManagerService.DisabledMessage);
        await BoardAccess.RequireWritableAsync(store, projectPath, board.Id, cancellationToken);
        var settings = (await store.GetBoardManagerAsync(projectPath, board.Id, cancellationToken))?.Settings;
        if (settings?.IsConfigured != true)
            throw new BoardValidationException("Set up this board's manager in Board settings > Manager first.") { RemoteLaunchReason = "no_manager" };
        if (!BoardSelection.TryParse(settings.Selection, out var parsed) || parsed is null)
            throw new BoardValidationException("The board manager is not a launchable LLM selection.") { RemoteLaunchReason = "bad_manager" };
        if (parsed.IsEnvironment)
            throw new BoardValidationException("Custom environments are retired. Replace the board manager with an Agent.") { RemoteLaunchReason = "retired_agent" };
        var preset = await ResolvePresetAsync(parsed, cancellationToken);
        if (preset?.Purpose == "code_review") throw new BoardValidationException("Choose a work Agent as board manager.") { RemoteLaunchReason = "manager_type" };

        var tabs = await tabHost.ListTabsAsync(cancellationToken);
        var managerSessions = await store.GetBoardManagerSessionsAsync(projectPath, board.Id, 10, cancellationToken);
        var live = FindLiveBoardManager(managerSessions, tabs);
        if (live is not null)
            return new LaunchBoardManagerResponse(live.TabId, live.SessionId, live.Cli, board.Id, live.Selection, Reused: true);
        // One manager per board across windows (VIBE-262). This root cannot focus another window's tab.
        if (await FindBoardManagerElsewhereAsync(managerSessions, tabs, cancellationToken) is not null)
            throw new BoardConflictException(ManagerElsewhereMessage);
        if (tabs.Count >= tabHost.MaxTabs)
            throw new BoardConflictException($"All {tabHost.MaxTabs} terminal tabs are in use. Close one first.");

        var label = preset is not null ? $"{preset.Name} ({parsed.Cli})" : parsed.Cli;
        var nudgeEnabled = (launchSettings ?? Config.LoadFresh)().CreateVibeStoryTracking;
        var liveWorkerCards = (await LiveImplementationWorkersAsync(projectPath, board.Id, tabs, cancellationToken)).Sessions
            .Select(worker => worker.CardId).ToHashSet(StringComparer.Ordinal);
        var composed = await ComposeBoardManagerPromptAsync(store, projectPath, board, settings, label, preset?.InitialPrompt, nudgeEnabled, liveWorkerCards, cancellationToken);
        var title = $"{Truncate(board.Name, 40)} · Manager";
        TerminalTabStatusResponse? tab = null;
        try
        {
            TerminalStatusResponse session;
            if (preset is not null)
            {
                var launchedRun = await LaunchPresetAsync(preset, projectPath, board.Id, null, composed.Prompt,
                    BoardSessionRecord.ManagerOrigin, parsed.Key, title, ManagerStart, cancellationToken);
                tab = new TerminalTabStatusResponse(launchedRun.TabId!, launchedRun.QueuedUtc, true, launchedRun.SessionId);
                session = new TerminalStatusResponse(true, launchedRun.SessionId, parsed.Cli, launchedRun.ResolvedWorkingDirectory ?? projectPath);
            }
            else
            {
                tab = await tabHost.CreateTabAsync(cancellationToken);
                session = await tabHost.StartSessionAsync(tab.TabId, new StartTerminalRequest(
                    WorkingDirectory: projectPath,
                    Cli: parsed.Cli,
                    Title: title,
                    InitialPrompt: composed.Prompt,
                    BaseLlmOptions: settings.BaseLlmOptions,
                    AuthorizeBoardTools: true, ContextBoardId: board.Id, ContextIncluded: true) { Start = ManagerStart }, cancellationToken);
            }
            if (string.IsNullOrWhiteSpace(session.SessionId))
            {
                Log.Warning("[Board] Tab {TabId} started the manager for board {Board} without a session id; the board will not show it", tab.TabId, board.Id);
                return new LaunchBoardManagerResponse(tab.TabId, null, session.Cli, board.Id, parsed.Key, Reused: false);
            }
            if (await store.RecordBoardManagerSessionAsync(projectPath, board.Id, session.SessionId, tab.TabId, parsed.Key, parsed.Cli, cancellationToken) is null)
                throw new BoardValidationException("The board was deleted while its manager was starting. The terminal has been closed.");
            foreach (var managed in composed.Cards.Where(card => !card.OwnManager))
                await LinkManagerToCardAsync(projectPath, managed.Card, session.SessionId, tab.TabId, parsed.Key, parsed.Cli, cancellationToken);
            Log.Information("[Board] Started board manager {SessionId} ({Cli}) for board {Board} with {Cards} managed card(s)",
                session.SessionId, parsed.Cli, board.Id, composed.Cards.Count(card => !card.OwnManager));
            return new LaunchBoardManagerResponse(tab.TabId, session.SessionId, session.Cli, board.Id, parsed.Key, Reused: false);
        }
        catch (Exception)
        {
            if (tab is not null)
            {
                try { await tabHost.DeleteTabAsync(tab.TabId, CancellationToken.None); }
                catch (Exception ex) { Log.Debug(ex, "[Board] Failed to clean up tab {TabId} after a failed board manager launch", tab.TabId); }
            }
            throw;
        }
    }

    /// <summary>Attaches the board manager to a card it manages; an existing attachment is kept as it is.</summary>
    private async Task LinkManagerToCardAsync(string projectPath, BoardCardRecord card, string sessionId, string? tabId, string selection, string cli, CancellationToken cancellationToken)
    {
        try
        {
            await store.LinkSessionAsync(projectPath, card.Id, sessionId, tabId, selection, cli,
                $"{card.DisplayId ?? card.Key} · Manager", BoardSessionRecord.ManagerOrigin, cancellationToken);
        }
        catch (BoardConflictException)
        {
            // Already attached to this card: the manager was running when the card became an Agent card.
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Board] Could not attach the board manager {SessionId} to {Card}", sessionId, card.Key);
        }
    }

    /// <summary>A composed board manager prompt, the cards it lists and the user's context levels it carries.</summary>
    internal sealed record BoardManagerPrompt(string Prompt, IReadOnlyList<BoardManagedCardRecord> Cards, IReadOnlyList<ContextLevels.Level> ContextLevels);

    /// <summary>
    /// The board manager prompt: lanes and their Automations, the managed cards (those with a live
    /// worker marked), the manager's standing orders and worker limit, and App and Board context when
    /// <paramref name="nudgeEnabled"/>. Card and Card type context reach workers through their cards.
    /// </summary>
    internal static async Task<BoardManagerPrompt> ComposeBoardManagerPromptAsync(IBoardStore store, string projectPath, BoardRecord board,
        BoardManagerSettings settings, string? managerLabel, string? environmentPrompt, bool nudgeEnabled, IReadOnlySet<string>? liveWorkerCards,
        CancellationToken cancellationToken)
    {
        var columns = (await store.GetColumnsAsync(projectPath, cancellationToken, board.Id)).OrderBy(column => column.Position).ToList();
        var cards = await store.GetManagedCardsAsync(projectPath, board.Id, cancellationToken);
        var levels = await ContextLevels.ResolveForLaunchAsync(store, projectPath, board.Id, nudgeEnabled, cancellationToken, useFirstBoard: false);
        var laneAutomations = await BoardService.DescribeLaneAutomationsByLaneAsync(store, projectPath, columns.Select(column => column.Id).ToList(), cancellationToken);
        var context = new BoardPromptComposer.BoardManagerContext(board, columns, cards,
            columns.Select(column => (IReadOnlyList<string>)laneAutomations[column.Id].Select(automation => automation.Name).ToList()).ToList(),
            columns.SelectMany(column => laneAutomations[column.Id].Select(automation => $"{column.Name} / {automation.Name}: {automation.Summary}. Output and next action: {automation.Output}")).ToList(),
            settings, levels, liveWorkerCards);
        return new BoardManagerPrompt(BoardPromptComposer.ComposeBoardManager(context, managerLabel, environmentPrompt), cards, levels);
    }

    /// <summary>
    /// The prompt a launch composes for a card. Shared with <see cref="BoardContextEstimator"/> so
    /// the measurement the card editor shows is the prompt a launch would send, not an imitation.
    /// Lanes, linked commits and attachment names ride along so the agent does not spend its first
    /// minutes discovering which lane names exist or which change "the big refactor" was; lane
    /// Automations ride along too, so the agent can sequence its moves (VB-34). The user's context
    /// levels ride in one block: App and Board only when <paramref name="nudgeEnabled"/>, Card and
    /// Card type always (VIBE-229).
    /// </summary>
    internal static async Task<BoardLaunchPrompt> ComposePromptAsync(IBoardStore store, string projectPath, BoardCardRecord card,
        string? assigneeLabel, string? environmentPrompt, string intent, CancellationToken cancellationToken, string? task = null, bool delegatedWorker = false,
        bool nudgeEnabled = false)
    {
        var boardId = string.IsNullOrEmpty(card.BoardId) ? null : card.BoardId;
        var columns = await store.GetColumnsAsync(projectPath, cancellationToken, boardId);
        var column = columns.FirstOrDefault(c => c.Id == card.ColumnId);
        var boardName = boardId is null ? null : (await store.GetBoardAsync(projectPath, boardId, cancellationToken))?.Name;
        var boardContext = boardId is null ? null : await store.GetContextSettingsAsync(projectPath, boardId, cancellationToken);
        var launchContext = await ContextLevels.ResolveForLaunchAsync(store, projectPath, boardId, nudgeEnabled, cancellationToken, useFirstBoard: false);
        var detail = await store.GetCardDetailAsync(projectPath, card.Id, cancellationToken);
        var orderedColumns = columns.OrderBy(c => c.Position).ToList();
        // An epic card runs no lane Automations (VIBE-443), so its agent is not told to plan around any.
        var laneAutomations = detail?.Epic is not null
            ? orderedColumns.ToDictionary(c => c.Id, _ => (IReadOnlyList<BoardLaneAutomationInfo>)[], StringComparer.Ordinal)
            : await BoardService.DescribeLaneAutomationsByLaneAsync(store, projectPath, orderedColumns.Select(c => c.Id).ToList(), cancellationToken, card.Type);
        var context = new BoardPromptComposer.LaunchContext(
            orderedColumns.Select(c => c.Name).ToList(),
            detail?.Commits ?? [],
            detail?.Attachments ?? [],
            boardName,
            boardContext?.Context,
            orderedColumns.Select(c => (IReadOnlyList<string>)laneAutomations[c.Id].Select(a => a.Name).ToList()).ToList(),
            // Research comments are the card's research, which travels in its own block, not discussion to go and read.
            detail is null ? null : new BoardPromptComposer.CardActivity(
                detail.Comments.Count(comment => !BoardResearchText.IsAutomatic(comment.Author)), detail.Notes.Count, detail.Sessions.Count),
            orderedColumns.SelectMany(c => laneAutomations[c.Id].Select(a => $"{c.Name} / {a.Name}: {a.Summary}. Output and next action: {a.Output}")).ToList(),
            launchContext,
            BoardPromptComposer.CardResearch.From(detail?.Research)) { Epic = detail?.Epic };
        string Composed(BoardPromptComposer.LaunchContext launch) =>
            BoardPromptComposer.Compose(card, column?.Name ?? "(no lane)", assigneeLabel, environmentPrompt, launch, intent, workerTask: task, delegatedWorker: delegatedWorker);
        var prompt = Composed(context);
        // What the research block added, for the context estimate: the same prompt composed without it.
        var researchChars = context.Research is null ? 0 : prompt.Length - Composed(context with { Research = null }).Length;
        return new BoardLaunchPrompt(prompt, environmentPrompt, context.LevelsFor(card.Type), boardId, boardName, detail, intent) { ResearchChars = researchChars };
    }

    /// <summary>
    /// Runs after the terminal is up and linked. Nothing from here may reach the launch's cleanup
    /// path: the sample takes no request token (a cancelled HTTP request must not tear down a
    /// terminal that already started) and every failure, cancellation included, is only logged.
    /// </summary>
    private async Task RecordContextSampleAsync(string projectPath, BoardCardRecord card, BoardLaunchPrompt composed, string intent,
        string? sessionId, string cli, string selection)
    {
        try
        {
            await contextEstimator.RecordLaunchAsync(projectPath, card, composed, intent, sessionId, cli, selection, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Board] Could not record the launch context sample for {Card}", card.Key);
        }
    }

    private async Task<LaunchPreset?> ResolvePresetAsync(BoardSelection selection, CancellationToken ct)
    {
        if (!selection.IsPreset) return null;
        var preset = launchStore is null ? null : await launchStore.GetPresetAsync(selection.PresetId!, ct);
        if (preset is null || !preset.Enabled || preset.RetiredUtc is not null || preset.Cli != selection.Llm)
            throw new BoardValidationException("This saved Agent is unavailable. Replace the selection.") { RemoteLaunchReason = "missing_agent" };
        if (preset.Kind != "agent") throw new BoardValidationException("A Quick Launch cannot run as a Board Agent. Add an initial prompt first.") { RemoteLaunchReason = "quick_launch" };
        return LaunchOptionBuilder.Normalize(preset);
    }

    /// <summary>The board manager is a Board start with the manager intent (VIBE-51).</summary>
    private static readonly SessionStart ManagerStart = SessionStart.Board(SessionStart.ManagerIntent);

    private async Task<LaunchRun> LaunchPresetAsync(LaunchPreset preset, string project, string? boardId, string? cardId,
        string prompt, string origin, string selection, string title, SessionStart start, CancellationToken ct, bool unattended = false)
    {
        if (launchService is null || launchDispatcher is null) throw new BoardValidationException("The launch service is unavailable.") { RemoteLaunchReason = "service_offline" };
        // The intent rides in the run snapshot, so the session (and any retry) records it.
        var run = await launchService.EnqueueAsync("preset", preset.Id,
            new(project, project, "board", "board:" + Guid.NewGuid().ToString("N"), BoardId: boardId, CardId: cardId,
                AuthorizeBoardTools: true, ContextIncluded: true, ComposedPrompt: prompt, SessionOrigin: origin, Selection: selection,
                SessionTitle: title, StartIntent: start.Intent, Unattended: unattended), ct, preset.Revision);
        run = await launchDispatcher.DispatchAsync(run.Id, ct);
        if (run.Status == "queued")
        {
            await launchStore!.CancelAsync(run.Id, run.ProjectPath, CancellationToken.None);
            throw new BoardConflictException("Execution capacity is in use. This launch was cancelled; try again when a slot is free. Run: " + run.Id);
        }
        if (run.SessionId is null || run.TabId is null) throw new BoardConflictException("The launch did not confirm a session. Check run " + run.Id + " before retrying.");
        return run;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max].TrimEnd() + "…";
}
