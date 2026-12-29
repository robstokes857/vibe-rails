using System.Runtime.CompilerServices;
using System.Text.Json;
using VibeRails.Services.Board;
using Xunit;

namespace Tests.Services.Board;

/// <summary>The epic list format (VIBE-443). The cases are shared with board-epics.test.mjs, so the two readers can't drift apart.</summary>
public sealed class BoardEpicsTests
{
    private static readonly JsonElement Fixture = Load();

    private static JsonElement Load([CallerFilePath] string source = "") => JsonDocument.Parse(File.ReadAllText(
        Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "Fixtures", "board-epic-lists.json"))).RootElement;

    private static IEnumerable<TheoryDataRow<string>> Names(string group) =>
        Fixture.GetProperty(group).EnumerateArray().Select(item => new TheoryDataRow<string>(item.GetProperty("name").GetString()!));
    public static IEnumerable<TheoryDataRow<string>> Lists => Names("lists");
    public static IEnumerable<TheoryDataRow<string>> Progress => Names("progress");
    private static JsonElement Case(string group, string name) =>
        Fixture.GetProperty(group).EnumerateArray().Single(item => item.GetProperty("name").GetString() == name);

    [Theory]
    [MemberData(nameof(Lists))]
    public void ReadsAndWritesEachSharedCase(string name)
    {
        var item = Case("lists", name);
        var epic = BoardEpics.Parse(item.GetProperty("description").GetString());
        if (item.GetProperty("before").ValueKind == JsonValueKind.Null)
        {
            Assert.Null(epic);
            return;
        }
        Assert.NotNull(epic);
        Assert.Equal(item.GetProperty("before").GetString(), epic.Before);
        Assert.Equal(item.GetProperty("after").GetString(), epic.After);
        Assert.Equal(item.GetProperty("items").EnumerateArray().Select(row => new BoardEpicItem(row[0].GetString()!, row[1].GetBoolean(), row[2].GetString()!)), epic.Items);
        var written = BoardEpics.Write(epic);
        Assert.Equal(item.GetProperty("written").GetString(), written);
        Assert.Equal(written, BoardEpics.Write(BoardEpics.Parse(written)!)); // Writing is stable.
    }

    [Fact]
    public void AListIsNeverWrittenInsideAnOpenCodeBlock()
    {
        var one = new BoardEpicItem("VB-AAAAA-1", true, "One");
        foreach (var item in Fixture.GetProperty("fences").EnumerateArray())
        {
            var written = BoardEpics.Write(new(item.GetProperty("before").GetString()!, [one], ""));
            Assert.Equal(item.GetProperty("written").GetString(), written);
            Assert.Equal([one], BoardEpics.Parse(written)!.Items);
        }
        foreach (var end in new[] { "\r", "\r\n" }) // Older text can have any line end.
            Assert.Equal([one], BoardEpics.Parse(BoardEpics.Write(new($"Example:{end}```{end}run();", [one], "")))!.Items);
        Assert.Equal("```js\nrun();", BoardEpics.Write(new("```js\nrun();", [], ""))); // Without a list there is nothing to protect.
    }

    [Fact]
    public void LaneNamesSayWhereACardStands()
    {
        foreach (var lane in Fixture.GetProperty("lanes").EnumerateArray())
            Assert.Equal(lane[1].GetString(), State(BoardEpicProgress.Rows([Row("VB-1", true, lane[0].GetString())])[0].State));
    }

    [Theory]
    [MemberData(nameof(Progress))]
    public void ProgressFollowsTheLanes(string name)
    {
        var item = Case("progress", name);
        var rows = BoardEpicProgress.Rows(item.GetProperty("rows").EnumerateArray()
            .Select((row, index) => Row($"VB-{index + 1}", row[0].GetBoolean(), row[1].GetString())).ToList());
        Assert.Equal(item.GetProperty("expect").EnumerateArray().Select(row => (Number(row[0]), row[1].GetString(), Number(row[2]))),
            rows.Select(row => (row.Number, (string?)State(row.State), row.WaitsFor?.Number)));
        Assert.Equal((item.GetProperty("done").GetInt32(), item.GetProperty("total").GetInt32()), BoardEpicProgress.Count(rows));
    }

    [Fact]
    public void NewTextKeepsTheListAndAPastedListJoinsIt()
    {
        const string description = "Old goal.\n\n## Cards in this epic\n1. !VB-AAAAA-1 One\n\nOld note.";
        Assert.Equal("Old goal.\n\nOld note.", BoardEpics.TextOf(BoardEpics.Parse(description)!));
        Assert.Equal("New goal.\n\n## Cards in this epic\n1. !VB-AAAAA-1 One", BoardEpics.WithText(description, "New goal."));
        // The list keeps its place while the text on either side of it does.
        Assert.Equal(description, BoardEpics.WithText(description, "Old goal.\n\nOld note."));
        Assert.Equal("New goal.\n\n## Cards in this epic\n1. !VB-AAAAA-1 One\n\nOld note.", BoardEpics.WithText(description, "New goal.\n\nOld note."));
        Assert.Equal("Old goal.\n\n## Cards in this epic\n1. !VB-AAAAA-1 One\n\nNew note.", BoardEpics.WithText(description, "Old goal.\n\nNew note."));
        Assert.Equal("Old goal.\n\n- !VB-BBBBB-2 is only mentioned.\n\n## Cards in this epic\n1. !VB-AAAAA-1 One",
            BoardEpics.WithText(description, "Old goal.\n\n- !VB-BBBBB-2 is only mentioned."));
        Assert.Equal("## Cards in this epic\n1. !VB-AAAAA-1 One", BoardEpics.WithText(description, ""));
        Assert.Equal("Goal.\n\n## Cards in this epic\n1. !VB-AAAAA-1 One\n2. !VB-BBBBB-2 Two",
            BoardEpics.WithText(description, "Goal.\n\n## Cards in this epic\n1. !VB-AAAAA-1 Renamed\n2. !VB-BBBBB-2 Two"));
        Assert.Equal("Just text.", BoardEpics.WithText("No list any more.", "Just text."));
    }

    [Fact]
    public void AnAppendedListJoinsTheOneThatIsThere()
    {
        const string epic = "Goal.\n\n## Cards in this epic\n1. !VB-AAAAA-1 One\n\nNote.";
        Assert.Equal("Goal.\n\n## Cards in this epic\n1. !VB-AAAAA-1 One\n- !VB-BBBBB-2 Two\n\nNote.\n\nMore.",
            BoardEpics.Append(epic, "More.\n\n## Cards in this epic\n1. !VB-AAAAA-1 Again\n- !VB-BBBBB-2 Two"));
        Assert.Equal("Goal.\n\n## Cards in this epic\n1. !VB-AAAAA-1 One\n2. !VB-BBBBB-2 Two\n\nNote.", BoardEpics.Append(epic, "## Cards in this epic\n1. !VB-BBBBB-2 Two"));
        Assert.Equal("Plain.\n\n## Cards in this epic\n1. !VB-BBBBB-2 Two", BoardEpics.Append("Plain.", "## Cards in this epic\n1. !VB-BBBBB-2 Two"));
        Assert.Equal(epic + "\n\nMore.", BoardEpics.Append(epic, "More."));
        Assert.Equal("  spaced  \n\nMore. ", BoardEpics.Append("  spaced  ", "More. ")); // Ordinary text is left exactly as it is.
        Assert.Equal("First.", BoardEpics.Append("", "First."));
    }

    [Theory]
    [InlineData("```")]
    [InlineData("~~~~")]
    public void AnAppendedExampleInsideAnOpenCodeBlockStaysAnExample(string fence)
    {
        const string list = "## Cards in this epic\n1. !VB-BBBBB-2 Two";
        var open = $"An example:\n{fence}\nfirst";
        Assert.Equal($"{open}\n\n{list}\n{fence}", BoardEpics.Append(open, $"{list}\n{fence}"));
        Assert.False(BoardEpics.IsEpic(BoardEpics.Append(open, $"{list}\n{fence}")));
        // The same after a real list, and a real list once the addition has closed the block.
        var epic = $"## Cards in this epic\n1. !VB-AAAAA-1 One\n\n{open}";
        Assert.Equal(["VB-AAAAA-1"], BoardEpics.Parse(BoardEpics.Append(epic, $"{list}\n{fence}"))!.Items.Select(item => item.Key));
        Assert.Equal(["VB-AAAAA-1", "VB-BBBBB-2"], BoardEpics.Parse(BoardEpics.Append(epic, $"last\n{fence}\n\n{list}"))!.Items.Select(item => item.Key));
        // A merge joins two documents, so the first one's open block ends before the second one's list.
        Assert.Equal($"{open}\n{fence}\n\nMerged from VIBE-2 · Two\nGoal.\n\n{list}", BoardEpics.Merge(open, "Merged from VIBE-2 · Two", $"Goal.\n\n{list}"));
        Assert.Equal($"{open}\n{fence}\n\nMerged from VIBE-2 · Two\nPlain.", BoardEpics.Merge(open, "Merged from VIBE-2 · Two", "Plain."));
        Assert.Equal("Text.\n\nMerged from VIBE-2 · Two\nPlain.", BoardEpics.Merge("Text.", "Merged from VIBE-2 · Two", "Plain."));
    }

    [Fact]
    public void AMergeKeepsTheListsOfBothAndTurnsNoExampleIntoOne()
    {
        string[] fences = ["```", "````", "~~~", "~~~~~", "```md", "~~~ text"];
        static string List(string key) => $"## Cards in this epic\n1. !{key} Title";
        // Every way a card's text can hold a list, an example of one, and a code block that is never closed.
        List<(string Text, bool Lists)> Texts(string real, string example)
        {
            List<(string, bool)> texts = [("", false), ("Plain.", false), (List(real), true)];
            foreach (var fence in fences)
            {
                var close = new string(fence[0], fence.TakeWhile(c => c == fence[0]).Count());
                texts.Add(($"Text.\n{fence}\nstill open", false));
                texts.Add(($"{fence}\n{List(example)}\n{close}", false));
                texts.Add(($"{fence}\n{List(example)}", false));
                texts.Add(($"{List(real)}\n\n{fence}\n{List(example)}\n{close}", true));
                texts.Add(($"{List(real)}\n\n{fence}\nstill open", true));
                texts.Add(($"{fence}\n{List(example)}\n{close}\n\n{List(real)}", true));
            }
            return texts;
        }
        foreach (var (into, intoLists) in Texts("VB-AAAAA-1", "VB-XXXXX-8"))
            foreach (var (from, fromLists) in Texts("VB-BBBBB-2", "VB-YYYYY-9"))
            {
                string[] expected = [.. intoLists ? ["VB-AAAAA-1"] : Array.Empty<string>(), .. fromLists ? ["VB-BBBBB-2"] : Array.Empty<string>()];
                var merged = BoardEpics.Merge(into, "Merged from VIBE-2 · Two", from);
                Assert.True(expected.SequenceEqual(BoardEpics.Parse(merged)?.Items.Select(item => item.Key) ?? []), $"{into}\n=== and ===\n{from}\n=== gave ===\n{merged}");
            }
    }

    [Fact]
    public void ATitleBecomesOneShortLine()
    {
        Assert.Equal("Two lines and a tab", BoardEpics.LabelFor(" Two\nlines  and\ta tab "));
        Assert.Equal(BoardEpics.MaxLabelChars, BoardEpics.LabelFor(new string('x', 500)).Length);
        Assert.False(char.IsHighSurrogate(BoardEpics.LabelFor(new string('x', BoardEpics.MaxLabelChars - 1) + "😀")[^1]));
    }

    private static int? Number(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetInt32();
    private static string State(BoardEpicItemState state) => state.ToString().ToLowerInvariant();
    private static BoardEpicItemRecord Row(string key, bool ordered, string? lane) => new(new(key, ordered), lane is null ? null
        : new("card_" + key, "C:/project", key, key, "Title " + key, "board", "Board", "lane", lane, "#64748b", false, false));
}
