using VibeRails.Services.Setup;
using Screen = TerminalEmulator.Terminal;

namespace VibeRails.Services.Terminal;

/// <summary>
/// The line Claude Code shows for an install it does not update itself (Homebrew, winget),
/// right-aligned beside its prompt (checked against Claude Code 2.1.336):
/// <code>
///                              Update available · run brew upgrade claude-code
/// </code>
/// After a failed automatic update the same line ends with <c> (auto-update failed)</c>. The
/// notice names no versions. Claude Code checks when it starts and every 30 minutes after that;
/// a notice it first shows mid-session is left for the next launch, like any other CLI's.
/// </summary>
internal sealed class ClaudeUpdateNotice : CliUpdateRecognizer
{
    internal static readonly ClaudeUpdateNotice Instance = new();

    private const string Lead = "Update available · run ";
    private const string FailedSuffix = " (auto-update failed)";

    // Columns Claude Code may leave between the notice and the right edge. The same words in
    // a reply or a file listing are part of the conversation, which is not right-aligned.
    private const int MaxRightMargin = 8;

    public override string ToolId => SetupToolCatalog.Claude;

    public override CliUpdateMatch? Find(Screen screen, SetupPlatform platform, ReadOnlySpan<int> changedRows)
    {
        foreach (var row in changedRows)
        {
            var line = screen.GetRowText(row).AsSpan();
            int start = line.LastIndexOf(Lead, StringComparison.Ordinal);
            if (start < 0) continue;
            // The notice ends its row near the right edge. Nothing left of the words is read: a
            // cell Claude Code did not repaint can hold anything (VIBE-391).
            if (screen.Cols - line.Length > MaxRightMargin) continue;

            var command = line[(start + Lead.Length)..];
            if (command.EndsWith(FailedSuffix, StringComparison.Ordinal))
                command = command[..^FailedSuffix.Length];
            if (SetupToolCatalog.MatchUpdateCommand(platform, ToolId, command) is { } route)
                return new CliUpdateMatch(route.Tool, route.Method);
        }
        return null;
    }
}
