using System.Text.RegularExpressions;
using VibeRails.Services.Setup;
using Screen = TerminalEmulator.Terminal;

namespace VibeRails.Services.Terminal;

/// <summary>
/// The box Codex draws once, when its TUI starts (checked against Codex 0.172.0):
/// <code>
/// ╭────────────────────────────────────────────────╮
/// │ ✨ Update available! 0.172.0 -> 0.173.0        │
/// │ Run npm install -g @openai/codex to update.    │
/// │                                                │
/// │ See full release notes:                        │
/// │ https://github.com/openai/codex/releases/latest │
/// ╰────────────────────────────────────────────────╯
/// </code>
/// The gap after ✨ is a hair space (U+200A), not a space.
/// </summary>
internal sealed partial class CodexUpdateBanner : CliUpdateRecognizer
{
    internal static readonly CodexUpdateBanner Instance = new();

    private const string Announcement = "Update available!";
    private const string ReleaseNotesUrl = "https://github.com/openai/codex/releases/latest";
    private const string CommandPrefix = "Run ";
    private const string CommandSuffix = " to update.";
    private const int BoxHeight = 7;

    public override string ToolId => SetupToolCatalog.Codex;

    public override CliUpdateMatch? Find(Screen screen, SetupPlatform platform, ReadOnlySpan<int> changedRows)
    {
        // A changed row can be any of the box's seven, so each one makes the rows just above it
        // candidates for the top border. Rows are ascending: no top row is read twice.
        int lastTop = screen.Rows - BoxHeight;
        int next = 0;
        foreach (var changed in changedRows)
        {
            for (int top = Math.Max(next, changed - (BoxHeight - 1)); top <= Math.Min(changed, lastTop); top++)
            {
                if (ReadBox(screen, platform, top) is { } match) return match;
            }
            next = Math.Max(next, changed + 1);
        }
        return null;
    }

    private CliUpdateMatch? ReadBox(Screen screen, SetupPlatform platform, int row)
    {
        var first = screen.GetRowText(row);
        var top = first.AsSpan().TrimStart();
        if (!IsBorder(top, '╭', '╮')) return null;
        int indent = first.Length - top.Length;
        var bottom = screen.GetRowText(row + 6);
        if (bottom.Length != first.Length ||
            bottom.AsSpan(0, indent).ContainsAnyExcept(' ') || !IsBorder(bottom.AsSpan(indent), '╰', '╯'))
            return null;

        if (BoxText(screen.GetRowText(row + 3), indent) != "" ||
            BoxText(screen.GetRowText(row + 4), indent) != "See full release notes:" ||
            BoxText(screen.GetRowText(row + 5), indent) != ReleaseNotesUrl)
            return null;

        var instruction = BoxText(screen.GetRowText(row + 2), indent);
        if (instruction is null || instruction.Length <= CommandPrefix.Length + CommandSuffix.Length ||
            !instruction.StartsWith(CommandPrefix, StringComparison.Ordinal) ||
            !instruction.EndsWith(CommandSuffix, StringComparison.Ordinal))
            return null;
        var command = instruction.AsSpan(CommandPrefix.Length, instruction.Length - CommandPrefix.Length - CommandSuffix.Length);
        if (SetupToolCatalog.MatchUpdateCommand(platform, ToolId, command) is not { } route) return null;

        // The row is matched from the words on: Codex puts ✨ and a hair space before them, and a
        // terminal that measures the emoji differently can leave any character in its second column.
        if (BoxText(screen.GetRowText(row + 1), indent) is not { } announcement) return null;
        int at = announcement.IndexOf(Announcement, StringComparison.Ordinal);
        if (at < 0) return null;
        var versions = Versions().Match(announcement[(at + Announcement.Length)..]);
        if (!versions.Success || !Version.TryParse(versions.Groups[1].ValueSpan, out var current) ||
            !Version.TryParse(versions.Groups[2].ValueSpan, out var latest) || latest <= current)
            return null;

        return new CliUpdateMatch(route.Tool, route.Method, current.ToString(), latest.ToString());
    }

    private static bool IsBorder(ReadOnlySpan<char> line, char left, char right) =>
        line.Length >= 3 && line[0] == left && line[^1] == right && !line[1..^1].ContainsAnyExcept('─');

    private static string? BoxText(string line, int indent) =>
        line.Length >= indent + 2 && line[indent] == '│' && line[^1] == '│' &&
        !line.AsSpan(0, indent).ContainsAnyExcept(' ')
            ? line.AsSpan(indent + 1, line.Length - indent - 2).Trim().ToString()
            : null;

    [GeneratedRegex(@"^\s+([0-9]+\.[0-9]+\.[0-9]+)\s*(?:->|→)\s*([0-9]+\.[0-9]+\.[0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex Versions();
}
