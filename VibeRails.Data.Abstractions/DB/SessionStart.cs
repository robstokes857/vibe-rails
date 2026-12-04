using VibeRails.Launches;

namespace VibeRails.DB;

/// <summary>
/// Where a session started, written once when its <c>Sessions</c> row is created
/// (<c>StartSource</c>, <c>StartIntent</c>) and carried in the session backup from envelope
/// schema 3 as the top-level <c>"start"</c> object. Only the fixed values below are ever stored.
/// Every start gets a source, not only the ones a consumer cares about today, because an uploaded
/// backup can never be changed; viberails.ai's summary worker holds the rule for which it sends.
/// A session created without one (older rows, routes with no caller in the app) has none.
/// </summary>
public sealed record SessionStart
{
    /// <summary>A card started from the Board: Start work, Ask a question, a manager or a worker,
    /// whether a person, an agent (start_board_agent) or viberails.ai started it.</summary>
    public const string BoardSource = "board";
    /// <summary>A Quick Launch or saved Agent picked in the terminal tab.</summary>
    public const string TerminalLaunchSource = "terminal_launch";
    /// <summary>A built-in CLI or shell started in a terminal tab, including resume, Send to and Multi Run.</summary>
    public const string TerminalCliSource = "terminal_cli";
    /// <summary>Anything run by an Automation path: the Agents page or launch menu, a card's Run
    /// button, lane Automations, schedules, commit and rule triggers, and Action steps. The desktop's
    /// automatic upload skips these unless a Board card lists the session, and always skips them when
    /// Cli is Shell (SessionUploadPolicy, VIBE-388).</summary>
    public const string AutomationSource = "automation";
    /// <summary><c>vb --env &lt;cli&gt;</c> typed in the user's own terminal, or a sandbox launch.</summary>
    public const string CommandLineSource = "command_line";

    public const string WorkIntent = "work";
    public const string ChatIntent = "chat";
    public const string CodeReviewIntent = "code_review";
    public const string ManagerIntent = "manager";
    public const string WorkerIntent = "worker";

    private static readonly string[] Sources = [BoardSource, TerminalLaunchSource, TerminalCliSource, AutomationSource, CommandLineSource];
    private static readonly string[] Intents = [WorkIntent, ChatIntent, CodeReviewIntent, ManagerIntent, WorkerIntent];

    public static readonly SessionStart TerminalLaunch = new(TerminalLaunchSource, null);
    public static readonly SessionStart TerminalCli = new(TerminalCliSource, null);
    public static readonly SessionStart Automation = new(AutomationSource, null);
    public static readonly SessionStart CommandLine = new(CommandLineSource, null);

    private SessionStart(string source, string? intent)
    {
        Source = source;
        Intent = intent;
    }

    /// <summary>One of the fixed sources.</summary>
    public string Source { get; }

    /// <summary>For a Board start, one of the fixed intents; otherwise null. A Board start whose
    /// intent is unknown (a retried run queued before intents were recorded) has none.</summary>
    public string? Intent { get; }

    /// <summary>A Board start. An unknown intent is recorded as none rather than guessed.</summary>
    public static SessionStart Board(string? intent) =>
        new(BoardSource, Intents.FirstOrDefault(value => value == intent));

    /// <summary>
    /// The start of a saved-launch run, from its immutable snapshot, so a retry keeps the original
    /// value: trigger "board" is a Board start with the intent the Board recorded; a preset opened
    /// by hand from the terminal tab's picker is a terminal launch; anything else is an Automation.
    /// </summary>
    public static SessionStart ForLaunch(LaunchSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Context.TriggerKind == "board") return Board(snapshot.Context.StartIntent);
        return snapshot.IsInteractiveTerminal ? TerminalLaunch : Automation;
    }

    /// <summary>
    /// Accepts only the fixed values: a known source, and for a Board start a known intent. Used
    /// where the value crosses a process boundary (the private headers from the root process to
    /// a terminal tab's process); anything else is refused, never stored.
    /// </summary>
    public static SessionStart? Parse(string? source, string? intent)
    {
        var knownSource = Sources.FirstOrDefault(value => value == source);
        if (knownSource is null) return null;
        if (knownSource != BoardSource) return string.IsNullOrEmpty(intent) ? new(knownSource, null) : null;
        var knownIntent = Intents.FirstOrDefault(value => value == intent);
        return knownIntent is null ? null : new(BoardSource, knownIntent);
    }

    /// <summary>Re-reads a stored pair, keeping only fixed values (a database row is not trusted to be).</summary>
    public static SessionStart? FromStored(string? source, string? intent)
    {
        var knownSource = Sources.FirstOrDefault(value => value == source);
        if (knownSource is null) return null;
        return knownSource == BoardSource ? Board(intent) : new(knownSource, null);
    }
}
