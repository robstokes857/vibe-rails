using Microsoft.Extensions.DependencyInjection;
using Serilog;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Services;
using VibeRails.Services.Environments;
using VibeRails.Services.Jobs;
using VibeRails.Services.Terminal;
using VibeRails.Utils;

namespace VibeRails;

public static class CliLoop
{
    internal static bool TryHandleStandaloneInformation(string[] args)
        => args.Length == 1 && TryPrintInformation(ArgumentParser.Parse(args));

    /// <summary>
    /// Parses argv and handles the only two argv-handled exits — --help and --version.
    /// Every other invocation falls through to web/LMBootstrap mode in Program.cs.
    /// </summary>
    public static Task<(bool exit, ParsedArgs parsedArgs)> RunAsync(string[] args, IServiceProvider services)
    {
        ParsedArgs parsedArgs = ParserConfigs.ParseArgs(args);
        return Task.FromResult((TryPrintInformation(parsedArgs), parsedArgs));
    }

    private static bool TryPrintInformation(ParsedArgs parsedArgs)
    {
        if (parsedArgs.Help)
        {
            ShowHelp();
            return true;
        }

        if (parsedArgs.Version)
        {
            ShowVersion();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Runs an LLM CLI in the foreground while the web server runs in the background.
    /// Invoked from Program.cs after the host has started when --env was passed.
    ///
    /// Returns the CLI's exit code, and also assigns it to <see cref="Environment.ExitCode"/> for
    /// the plain <c>vb --env</c> path, which has no caller to hand it to.
    /// </summary>
    public static async Task<int> RunTerminalWithWebAsync(
        ParsedArgs parsedArgs,
        IServiceProvider services,
        string? jobRunId = null,
        string? boardCardKey = null,
        Action<string>? onSessionCreated = null,
        CancellationToken cancellationToken = default,
        Func<Settings>? launchSettings = null)
    {
        using var scope = services.CreateScope();
        var scopedServices = scope.ServiceProvider;

        var repository = scopedServices.GetRequiredService<IRepository>();
        var sessionService = scopedServices.GetRequiredService<ITerminalSessionService>();
        var runner = scopedServices.GetRequiredService<TerminalRunner>();
        var llmParser = scopedServices.GetRequiredService<ILlmParser>();

        // Resolve working directory first: an --env-id launch may already have swapped this to a
        // workspace clone, so it is not a safe stand-in for the project an environment belongs to.
        var workingDirectory = parsedArgs.WorkDir;
        if (string.IsNullOrEmpty(workingDirectory))
        {
            var gitService = new GitService();
            try
            {
                workingDirectory = await gitService.GetRootPathAsync();
            }
            catch
            {
                workingDirectory = Directory.GetCurrentDirectory();
            }
        }

        // Resolve LLM type (smart resolution: --env-id → exact row, LLM enum name → base CLI,
        // otherwise → DB lookup by name). Use ILlmParser instead of Enum.TryParse so pseudo-CLI
        // strings like "glm-5.2" / "grok" / "glm-5.3" (which can't be a C# enum name due to
        // punctuation) resolve correctly.
        LLM llm;
        string? environmentName = null;
        LLM_Environment? environment = null;

        var parsedLlm = llmParser.Parse(parsedArgs.LMBootstrapCli);
        if (parsedArgs.EnvId is int envId)
        {
            // The spawning process resolved this row and already checked it against the project,
            // so it is taken as-is. This is also the only branch that can launch an environment
            // whose name happens to match a CLI — EnvironmentRoutes rejects such names now, but
            // rows created before that check exist.
            environment = await repository.GetEnvironmentByIdAsync(envId, cancellationToken)
                ?? throw new InvalidOperationException($"Unknown environment id: {envId}");

            llm = environment.LLM;
            environmentName = environment.CustomName;
        }
        else if (parsedLlm != LLM.NotSet)
        {
            llm = parsedLlm;

            // A pre-existing environment named after a CLI is unreachable by name, and silently
            // launching the base CLI instead would hand the user a session with none of the
            // environment's arguments or credentials. Say so rather than let it look like it worked.
            var shadowed = await repository.FindEnvironmentByNameAsync(parsedArgs.LMBootstrapCli ?? "");
            if (shadowed is not null)
            {
                Log.Warning(
                    "[CLI] Environment {EnvironmentId} is named '{Name}', which is also the built-in CLI " +
                    "'{Llm}' — launching the base CLI. Rename the environment to make it launchable by name.",
                    shadowed.Id, shadowed.CustomName, parsedLlm);
            }
        }
        else
        {
            // Hand-typed `vb --env <name>`. FindEnvironmentByNameAsync is global — names are unique
            // across the table but not scoped to a project — so without this check, typing a name
            // learned from anywhere launches that environment's arguments, permission flags, and
            // per-environment credential directory against whatever repository you are standing in.
            // No workspace swap has happened on this path, so the working directory IS the project.
            environment = await repository.FindEnvironmentByNameAsync(parsedArgs.LMBootstrapCli ?? "");
            if (environment == null)
                throw new InvalidOperationException($"Unknown CLI or environment: {parsedArgs.LMBootstrapCli}");

            if (!ProjectPathComparer.IsVisibleIn(environment.ProjectPath, workingDirectory))
                throw new InvalidOperationException(
                    $"Environment '{environment.CustomName}' belongs to another project and cannot be launched from {workingDirectory}.");

            llm = environment.LLM;
            environmentName = environment.CustomName;
        }

        var jobRun = jobRunId is null ? null : await scopedServices.GetRequiredService<IJobStore>().GetRunAsync(jobRunId, cancellationToken);
        if (jobRun?.ReviewLaunch is {} reviewLaunch)
        {
            environment = await scopedServices.GetRequiredService<VibeRails.Services.Board.ReviewRoutingService>().RequireLaunchAsync(reviewLaunch, cancellationToken);
            if (!ProjectPathComparer.Matches(workingDirectory, reviewLaunch.Resolution.Workspace)
                || !VibeRails.Services.Board.BoardSelection.TryParse(reviewLaunch.Resolution.Selected.Selection, out var reviewer) || reviewer!.Llm != llm)
                throw new InvalidOperationException("Review launch does not match the queued provider and checkout.");
        }

        // This process owns the PTY, so this is where the env's Initial Message is resolved —
        // exactly once per launch. Spawning routes deliberately no longer bake the prompt into
        // extraArgs: {{step:<id>}} references run a shell command here, and resolving where the
        // launch happens keeps the recorded seq-1 input identical to what the CLI receives
        // (RunCliWithWebAsync passes the same string to both). Uses the workingDirectory resolved
        // at the top on purpose: {{git_branch}} and step commands must see the workspace-resolved
        // directory.
        string? initialPrompt = null;
        var runPurpose = jobRun?.Purpose ?? "work";
        var workerPrompt = jobRun?.ReviewLaunch is {} frozen ? frozen.WorkerPrompt + "\n" + environment?.CustomPrompt : environment?.CustomPrompt;
        var managedWorkflow = false;
        string? contextBoardId = null;
        var contextProjectPath = jobRun?.ProjectPath ?? workingDirectory;
        var launchProjectPath = jobRun?.ProjectPath;
        var userContext = "";
        var contextIncluded = false;
        Services.Board.BoardPromptComposer.CardResearch? cardResearch = null;
        if (boardCardKey is not null)
        {
            // A review may run in its explicit checkout. Resolve ownership from the originating
            // Job project, not that checkout; all Board persistence stays behind IBoardStore.
            var boardStore = scopedServices.GetRequiredService<Services.Board.IBoardStore>();
            var card = await boardStore.FindCardAsync(contextProjectPath, boardCardKey, cancellationToken);
            managedWorkflow = card?.WorkflowMode == Services.Board.BoardWorkflowModes.Agent;
            contextBoardId = card?.BoardId;
            if (card is not null)
            {
                // A card-triggered Worker is a card agent: it starts with every level, App and Board
                // under this launch's nudge (the same base/saved-environment rule CommandService
                // applies) and Card and Card type always. The child then adds nothing (VIBE-229).
                var nudgeEnabled = ContextLevels.NudgeEnabled((launchSettings ?? Config.LoadFresh)(), !string.IsNullOrEmpty(environmentName));
                userContext = ContextLevels.Format(await ContextLevels.ResolveForCardAsync(boardStore, contextProjectPath, card.BoardId, card.Type,
                    nudgeEnabled, cancellationToken));
                contextIncluded = true;
                // A card Worker starts with the card's research, like every agent that does a card's work (VIBE-410).
                cardResearch = Services.Board.BoardPromptComposer.CardResearch.From(
                    await boardStore.GetResearchHistoryAsync(contextProjectPath, card.Id, 1, cancellationToken));
            }
        }
        var promptTemplate = boardCardKey is null
            ? jobRun is null ? workerPrompt : Services.Board.BoardPromptComposer.ComposeStandaloneAutomationPrompt(workerPrompt)
            : Services.Board.BoardPromptComposer.ComposeAutomationPrompt(new(boardCardKey, workerPrompt, runPurpose, managedWorkflow, userContext, cardResearch));
        if (jobRun?.ReviewLaunch is {} routed) promptTemplate += Services.Board.ReviewRoutingService.Prompt(routed.Resolution);
        if (!string.IsNullOrWhiteSpace(promptTemplate))
        {
            var promptPlaceholders = scopedServices.GetRequiredService<IPromptPlaceholderService>();
            var resolvedPrompt = await promptPlaceholders.ResolveLaunchAsync(
                promptTemplate,
                new PromptPlaceholderContext(
                    workingDirectory,
                    environment?.Id,
                    environment?.CustomName,
                    boardCardKey),
                cancellationToken);
            initialPrompt = resolvedPrompt.Prompt;
            if (!contextIncluded && launchProjectPath is null && !ProjectPathComparer.Matches(resolvedPrompt.WorkingDirectory, workingDirectory))
                launchProjectPath = await ContextLevels.FindLaunchRepositoryAsync(workingDirectory, cancellationToken);
            workingDirectory = resolvedPrompt.WorkingDirectory;
        }

        var exitCode = await runner.RunCliWithWebAsync(
            llm,
            workingDirectory,
            environmentName,
            parsedArgs.ExtraArgs,
            sessionService,
            keepLocal: false,
            cancellationToken,
            initialPrompt: initialPrompt,
            jobRunId: jobRunId,
            onSessionCreated: onSessionCreated,
            authorizeBoardTools: boardCardKey is not null,
            contextBoardId: contextBoardId,
            contextProjectPath: launchProjectPath,
            contextIncluded: contextIncluded,
            // vb --env typed in the user's own terminal, or opened by a sandbox launch. The retired
            // Job runner is the only caller with a Job run (VIBE-51).
            start: jobRunId is null ? VibeRails.DB.SessionStart.CommandLine : VibeRails.DB.SessionStart.Automation);
        Environment.ExitCode = exitCode;
        return exitCode;
    }

    private static void ShowVersion()
    {
        Console.WriteLine($"vb {VersionInfo.Version}");
    }

    private static void ShowHelp()
    {
        Console.WriteLine($"vb {VersionInfo.Version}");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  vb                       Launch the web dashboard (browser opens, server stops on close).");
        Console.WriteLine("  vb --web                 Same as `vb`.");
        Console.WriteLine("  vb --git-guard           Launch the focused staged-change preflight dashboard.");
        Console.WriteLine("  vb --version, -v         Print version and exit.");
        Console.WriteLine("  vb --help,    -h         Print this help and exit.");
        Console.WriteLine();
        Console.WriteLine("Everything else is driven from the dashboard or the VS Code extension.");
    }
}
