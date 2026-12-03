using VibeRails.DB;
using VibeRails.Launches;
using VibeRails.Services;
using Xunit;

namespace Tests.DB;

/// <summary>
/// Where a session started (VIBE-51): the fixed values, the value a saved-launch run records from
/// its snapshot, and the only values accepted across the root-to-tab process boundary.
/// </summary>
public sealed class SessionStartTests
{
    private static readonly LaunchPreset Preset = new("preset-1", "Agent", "", LLM.Codex, new(), [], "Work", true, 1,
        DateTime.UnixEpoch, DateTime.UnixEpoch);
    private static readonly LaunchAction Action = new("action-1", "Check", "", "check", null, new("working-tree"), true, 1,
        DateTime.UnixEpoch, DateTime.UnixEpoch);

    private static LaunchSnapshot Snapshot(string trigger, string? card = null, bool terminalTab = false, string? intent = null,
        bool action = false) =>
        new(new("C:/project", "C:/project", trigger, "occurrence", CardId: card, TerminalTab: terminalTab, StartIntent: intent),
            action ? null : Preset, action ? Action : null);

    [Theory]
    [InlineData("work")]
    [InlineData("chat")]
    [InlineData("code_review")]
    [InlineData("manager")]
    [InlineData("worker")]
    public void BoardTriggerRecordsTheIntentTheBoardDecided(string intent)
    {
        var start = SessionStart.ForLaunch(Snapshot("board", card: "card", intent: intent));
        Assert.Equal(SessionStart.BoardSource, start.Source);
        Assert.Equal(intent, start.Intent);
        // The board manager has no card.
        Assert.Equal(start, SessionStart.ForLaunch(Snapshot("board", intent: intent)));
    }

    [Fact]
    public void ABoardRunQueuedBeforeIntentsWereRecordedKeepsNoIntent()
    {
        var start = SessionStart.ForLaunch(Snapshot("board", card: "card"));
        Assert.Equal((SessionStart.BoardSource, (string?)null), (start.Source, start.Intent));
        Assert.Null(SessionStart.ForLaunch(Snapshot("board", intent: "deploy")).Intent);
    }

    [Theory]
    // A preset picked by hand in the terminal tab: the one saved-launch start that is not an Automation.
    [InlineData("manual", null, true, false, "terminal_launch")]
    // The Agents page or launch menu (native terminal), a card's Run button, lane Automations,
    // schedules, commit and rule triggers, and Action steps.
    [InlineData("manual", null, false, false, "automation")]
    [InlineData("manual", "card", true, false, "automation")]
    [InlineData("board-lane", "card", false, false, "automation")]
    [InlineData("schedule", null, true, false, "automation")]
    [InlineData("before-commit", null, false, false, "automation")]
    [InlineData("after-commit", null, false, false, "automation")]
    [InlineData("rule-violation", null, false, false, "automation")]
    [InlineData("manual", null, true, true, "automation")]
    public void OtherSavedLaunchesAreTerminalLaunchesOrAutomations(string trigger, string? card, bool terminalTab, bool action, string source)
    {
        var start = SessionStart.ForLaunch(Snapshot(trigger, card, terminalTab, action: action));
        Assert.Equal(source, start.Source);
        Assert.Null(start.Intent);
        // An intent is a Board fact; another trigger never carries one.
        Assert.Null(SessionStart.ForLaunch(Snapshot(trigger, card, terminalTab, "work", action)).Intent);
    }

    [Theory]
    [InlineData("manual", true)]
    [InlineData("board", false)]
    public void ARetryCopiesTheSnapshotAndRecordsTheSameStart(string trigger, bool terminalTab)
    {
        var original = Snapshot(trigger, card: trigger == "board" ? "card" : null, terminalTab: terminalTab,
            intent: trigger == "board" ? "chat" : null);
        // LaunchService.RetryAsync keeps the context and only renames the occurrence.
        var retry = original.WithCurrentTerminalPresentation() with
            { Context = original.Context with { OccurrenceId = "retry:1" } };
        Assert.Equal(SessionStart.ForLaunch(original), SessionStart.ForLaunch(retry));
    }

    [Theory]
    [InlineData("board", "work")]
    [InlineData("board", "chat")]
    [InlineData("board", "code_review")]
    [InlineData("board", "manager")]
    [InlineData("board", "worker")]
    [InlineData("terminal_launch", null)]
    [InlineData("terminal_cli", null)]
    [InlineData("automation", null)]
    [InlineData("command_line", null)]
    public void TheFixedValuesCrossTheProcessBoundary(string source, string? intent)
    {
        var start = SessionStart.Parse(source, intent);
        Assert.NotNull(start);
        Assert.Equal((source, intent), (start.Source, start.Intent));
        Assert.Equal(start, SessionStart.FromStored(source, intent));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("Board", "work")]
    [InlineData("board ", "work")]
    [InlineData("board", null)]
    [InlineData("board", "")]
    [InlineData("board", "Work")]
    [InlineData("board", "deploy")]
    [InlineData("terminal_cli", "work")]
    [InlineData("sandbox", null)]
    [InlineData("automation,board", null)]
    public void AnythingElseIsRefusedAtTheProcessBoundary(string? source, string? intent) =>
        Assert.Null(SessionStart.Parse(source, intent));

    [Fact]
    public void AStoredRowIsReadBackOnlyAsFixedValues()
    {
        Assert.Null(SessionStart.FromStored(null, null));
        Assert.Null(SessionStart.FromStored("Board", "work"));
        Assert.Equal(SessionStart.Automation, SessionStart.FromStored("automation", "work"));
        var board = SessionStart.FromStored("board", "nonsense")!;
        Assert.Equal((SessionStart.BoardSource, (string?)null), (board.Source, board.Intent));
    }
}
