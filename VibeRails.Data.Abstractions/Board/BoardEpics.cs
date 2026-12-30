using System.Text;
using System.Text.RegularExpressions;

namespace VibeRails.Services.Board;

/// <summary>One line of an epic's list: the card key as written, whether its place in the order matters, and the text after the key.</summary>
public sealed record BoardEpicItem(string Key, bool Ordered, string Label = "")
{
    /// <summary>The card a person picked for a new row, to check the key against. It is never written into the text.</summary>
    public string? PickedCardId { get; init; }
}

/// <summary>A description split around its list. <see cref="Before"/> and <see cref="After"/> are the card's own text.</summary>
public sealed record BoardEpicList(string Before, IReadOnlyList<BoardEpicItem> Items, string After);

/// <summary>
/// A change to an epic's list that leaves the rest of the description alone (VIBE-443).
/// <see cref="Add"/> puts cards at the end and skips the ones already listed. <see cref="Items"/>
/// replaces the list, and only while it still reads as <see cref="Expected"/>.
/// </summary>
public sealed record BoardEpicEdit(
    IReadOnlyList<BoardEpicItem>? Add = null,
    IReadOnlyList<BoardEpicItem>? Items = null,
    IReadOnlyList<BoardEpicItem>? Expected = null);

/// <summary>
/// Epic cards (VIBE-443): an ordinary card whose description holds a <c>## Cards in this epic</c>
/// list. <c>1. !KEY title</c> is in order, <c>- !KEY title</c> can happen any time. That text is the
/// only storage: there is no epic table, column or card type, and where each card stands is read
/// from its lane. <c>board-epics.js</c> holds the same rules for the browser; both are tested
/// against <c>Tests/Fixtures/board-epic-lists.json</c>.
/// </summary>
public static partial class BoardEpics
{
    /// <summary>The heading above the list, without its number signs.</summary>
    public const string Heading = "Cards in this epic";

    /// <summary>Most cards one epic can list through the app. A longer list written by hand still reads.</summary>
    public const int MaxCards = 200;

    /// <summary>Why a lane's Automations didn't run for an epic, as the card's Automations rail shows it.</summary>
    public const string AutomationSkipSummary = "An epic card doesn't run lane Automations. They run for the cards it lists.";

    /// <summary>Most characters of a card's title written after its key.</summary>
    public const int MaxLabelChars = 160;

    /// <summary>A cheap test for a description worth parsing, for SQL: <c>c.Description LIKE …</c> ignores ASCII case.</summary>
    public const string DescriptionLikePattern = "%cards in this epic%";

    /// <summary>True when the description holds a list with at least one card.</summary>
    public static bool IsEpic(string? description) => Parse(description) is not null;

    /// <summary>The description's first list, or null when it holds none. A list inside a fenced block is an example.</summary>
    public static BoardEpicList? Parse(string? description) => Parse(description, fence: null);

    /// <summary><paramref name="fence"/> is the code block that is already open where this text starts.</summary>
    private static BoardEpicList? Parse(string? description, string? fence)
    {
        if (string.IsNullOrEmpty(description) || !description.Contains(Heading, StringComparison.OrdinalIgnoreCase)) return null;
        var lines = Lines(description);
        for (var start = 0; start < lines.Length; start++)
        {
            if (ReadFence(lines[start], ref fence)) continue;
            if (fence is not null || !HeadingLine().IsMatch(lines[start])) continue;
            var (items, last) = ReadItems(lines, start);
            if (items.Count == 0) continue;
            return new(string.Join('\n', lines[..start]), items, string.Join('\n', lines[(last + 1)..]));
        }
        return null;
    }

    private static string[] Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    /// <summary>True for a line that opens or closes a fenced block, or would; <paramref name="fence"/> becomes the one open after it.</summary>
    private static bool ReadFence(string line, ref string? fence)
    {
        if (FenceLine().Match(line) is not { Success: true } mark) return false;
        var run = mark.Groups[1].Value;
        if (fence is null) fence = run;
        else if (run[0] == fence[0] && run.Length >= fence.Length && mark.Groups[2].Value.Trim().Length == 0) fence = null;
        return true;
    }

    // A block left open would swallow the list written under it, and the card would stop being an epic.
    private static string CloseFence(string text) => OpenFence(text) is { } fence ? text + "\n" + fence : text;

    private static string? OpenFence(string text)
    {
        string? fence = null;
        foreach (var line in Lines(text)) ReadFence(line, ref fence);
        return fence;
    }

    private static (List<BoardEpicItem> Items, int Last) ReadItems(string[] lines, int heading)
    {
        var items = new List<BoardEpicItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var last = heading;
        for (var at = heading + 1; at < lines.Length; at++)
        {
            if (string.IsNullOrWhiteSpace(lines[at])) continue;
            var match = ItemLine().Match(lines[at]);
            if (!match.Success) break;
            last = at;
            var key = match.Groups[2].Value.ToUpperInvariant();
            if (seen.Add(key)) items.Add(new(key, match.Groups[1].Success, match.Groups[3].Value.Trim()));
        }
        return (items, last);
    }

    /// <summary>The description again: the card's own text around the list. No cards leaves an ordinary card.</summary>
    public static string Write(BoardEpicList epic)
    {
        var list = new StringBuilder();
        var number = 0;
        foreach (var item in epic.Items.Where(item => item.Ordered)) AppendItem(list, ++number + ".", item);
        foreach (var item in epic.Items.Where(item => !item.Ordered)) AppendItem(list, "-", item);
        var before = epic.Before.TrimEnd();
        var blocks = new[] { list.Length == 0 ? before : CloseFence(before), list.Length == 0 ? "" : "## " + Heading + list, epic.After.TrimStart('\n').TrimEnd() };
        return string.Join("\n\n", blocks.Where(block => block.Length > 0));
    }

    private static void AppendItem(StringBuilder list, string mark, BoardEpicItem item)
    {
        list.Append('\n').Append(mark).Append(" !").Append(item.Key);
        if (item.Label.Length > 0) list.Append(' ').Append(item.Label);
    }

    /// <summary>The card's own text without the list, as the card dialog edits it.</summary>
    public static string TextOf(BoardEpicList epic) => Write(epic with { Items = [] });

    /// <summary>
    /// Puts new text around the list the description holds now, so a person editing the text never
    /// overwrites a change someone else made to the list. A card that is no longer an epic just takes the text.
    /// </summary>
    public static string WithText(string description, string text)
    {
        if (Parse(description) is not { } epic) return text;
        // A list pasted into the text joins the one that is there instead of hiding it.
        var typed = Parse(text) ?? Around(text, epic);
        return Write(new(typed.Before, Joined(epic.Items, typed.Items), typed.After));
    }

    /// <summary>
    /// A description with more text under it. A description holds one list, so rows in the addition join it;
    /// left in the text they would be a second list that nothing reads. The addition goes on where the text
    /// stops, so inside a code block that is still open it is more of the example.
    /// </summary>
    public static string Append(string description, string addition)
    {
        var added = Parse(addition, OpenFence(description));
        var more = added is null ? addition : TextOf(added);
        var text = description.Length == 0 ? more : more.Length == 0 ? description : description + "\n\n" + more;
        if (added is null) return text;
        var epic = Parse(text) ?? new BoardEpicList(text, [], "");
        return Write(epic with { Items = Joined(epic.Items, added.Items) });
    }

    /// <summary>
    /// Another card's text under a description. They are two documents, so a code block the first leaves open ends
    /// with it: run on, the second's own blocks would read inside out, and an example in one would become a list.
    /// </summary>
    public static string Merge(string description, string heading, string other) =>
        Append(CloseFence(description), heading + "\n" + other);

    private static List<BoardEpicItem> Joined(IReadOnlyList<BoardEpicItem> items, IReadOnlyList<BoardEpicItem> more) =>
        items.Concat(more.Where(item => items.All(known => known.Key != item.Key))).ToList();

    // The dialog shows the text above and below the list as one. The list stays where it was as long as
    // the text on one side of it is unchanged; otherwise it goes to the end.
    private static BoardEpicList Around(string text, BoardEpicList epic)
    {
        var typed = string.Join('\n', Lines(text)).Trim('\n').TrimEnd();
        var before = epic.Before.TrimEnd();
        var after = epic.After.TrimStart('\n').TrimEnd();
        if (after.Length > 0 && (typed == after || typed.EndsWith("\n\n" + after, StringComparison.Ordinal)))
            return new(typed[..^after.Length], [], after);
        if (before.Length > 0 && typed.StartsWith(before + "\n\n", StringComparison.Ordinal)
            && typed[before.Length..].TrimStart('\n') is var rest && !ItemLine().IsMatch(rest.Split('\n')[0]))
            return new(before, [], rest);
        return new(text, [], "");
    }

    /// <summary>A card's title as the text after its key: one line, and never long enough to dominate the description.</summary>
    public static string LabelFor(string title)
    {
        var line = Whitespace().Replace(title, " ").Trim();
        return line.Length <= MaxLabelChars ? line : line[..(char.IsHighSurrogate(line[MaxLabelChars - 1]) ? MaxLabelChars - 1 : MaxLabelChars)].TrimEnd();
    }

    // Backticks after the opening ones make it inline code on one line, not a block.
    [GeneratedRegex(@"^ {0,3}(`{3,}(?!.*`)|~{3,})(.*)$")]
    private static partial Regex FenceLine();
    [GeneratedRegex(@"^ {0,3}#{1,6}[ \t]+cards in this epic[ \t]*#*[ \t]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HeadingLine();
    // The key is the shape board-text.js turns into a card link. The heading already says what the
    // list is, so a key an agent wrote without its "!" still counts.
    [GeneratedRegex(@"^ {0,3}(?:([0-9]{1,9})[.)]|[-+*])[ \t]+!?([A-Za-z][A-Za-z0-9]{0,15}-(?:[A-Za-z0-9]{5,10}-)?[0-9]{1,9})(?![A-Za-z0-9_-])[ \t]*(.*)$")]
    private static partial Regex ItemLine();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

/// <summary>A card as an epic shows it: enough to name it, open it and say where it stands.</summary>
public sealed record BoardEpicCardRecord(
    string Id, string ProjectPath, string Key, string DisplayId, string Title,
    string BoardId, string BoardName, string ColumnId, string LaneName, string LaneColor, bool Blocked, bool Flagged,
    string? Assignee = null, string WorkflowMode = BoardWorkflowModes.Manual);

/// <summary>One listed card. <see cref="Card"/> is null when no live card has that key.</summary>
public sealed record BoardEpicItemRecord(BoardEpicItem Item, BoardEpicCardRecord? Card);

/// <summary>An epic card and what its list resolves to now.</summary>
public sealed record BoardEpicRecord(BoardEpicCardRecord Card, IReadOnlyList<BoardEpicItemRecord> Items);

/// <summary>Where one listed card stands.</summary>
public enum BoardEpicItemState { Open, Done, Dropped, Missing }

/// <summary>A listed card with its number in the order and the card it waits for, if any.</summary>
public sealed record BoardEpicRow(BoardEpicItemRecord Item, int? Number, BoardEpicItemState State, BoardEpicRow? WaitsFor);

/// <summary>Reads an epic's progress from its cards' lanes. The same rules as <c>epicRows</c> in board-epics.js.</summary>
public static class BoardEpicProgress
{
    /// <summary>
    /// One row per listed card. A numbered card waits for the nearest earlier numbered card that is
    /// not finished; a deleted or dropped card never holds the next one up.
    /// </summary>
    public static IReadOnlyList<BoardEpicRow> Rows(IReadOnlyList<BoardEpicItemRecord> items)
    {
        var rows = new List<BoardEpicRow>(items.Count);
        var number = 0;
        BoardEpicRow? unfinished = null;
        foreach (var item in items.Where(item => item.Item.Ordered).Concat(items.Where(item => !item.Item.Ordered)))
        {
            var state = StateOf(item.Card);
            var row = new BoardEpicRow(item, item.Item.Ordered ? ++number : null, state,
                item.Item.Ordered && state == BoardEpicItemState.Open ? unfinished : null);
            if (item.Item.Ordered && state == BoardEpicItemState.Open) unfinished = row;
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>Finished and counted cards. Deleted and dropped cards count toward neither.</summary>
    public static (int Done, int Total) Count(IEnumerable<BoardEpicRow> rows)
    {
        var counted = rows.Where(row => row.State is BoardEpicItemState.Open or BoardEpicItemState.Done).ToList();
        return (counted.Count(row => row.State == BoardEpicItemState.Done), counted.Count);
    }

    private static BoardEpicItemState StateOf(BoardEpicCardRecord? card) =>
        card is null ? BoardEpicItemState.Missing
        : BoardLaneNames.IsNotDoing(card.LaneName) ? BoardEpicItemState.Dropped
        : BoardLaneNames.IsFinished(card.LaneName) ? BoardEpicItemState.Done
        : BoardEpicItemState.Open;
}
