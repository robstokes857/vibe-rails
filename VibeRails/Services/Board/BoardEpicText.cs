using System.Text;
using VibeRails.DTOs;

namespace VibeRails.Services.Board;

/// <summary>
/// An epic card's list as an agent reads it, with where each card stands now (VIBE-443). The launch
/// prompt and <c>get_board_card</c> share it, so the two never describe one list differently.
/// </summary>
internal static class BoardEpicText
{
    /// <summary>Most characters of the list a launch prompt carries; get_board_card shows all of it.</summary>
    public const int MaxPromptChars = 4_000;

    /// <summary>What a launch adds for an agent that does an epic's work itself.</summary>
    public const string WorkGuidance =
        "This is an epic card: one big piece of work made of the cards it lists. Do the numbered cards in order and the others whenever they fit. "
        + "For each one, read it with get_board_card, attach_board_session to it, do its work, link its commits to it and move it through the lanes as you would any card. "
        + "Progress is read from those lanes, so don't record it on this card. Move this epic card only when every card it lists is finished. "
        + "To change the list, edit the lines under \"## Cards in this epic\" in its description: \"1. !KEY\" is in order, \"- !KEY\" is any time.\n\n";

    /// <summary>What a launch adds for a manager, which delegates instead.</summary>
    public const string ManagerGuidance =
        "This is an epic card: one big piece of work made of the cards it lists. Delegate the listed cards, the numbered ones in order, and move each through the lanes as it is done. "
        + "Progress is read from those lanes. Move this epic card only when every card it lists is finished.\n\n";

    /// <summary>The list for a launch prompt, cut at a whole line. Card text, so it goes inside the prompt's data fence.</summary>
    public static string ForPrompt(BoardEpicRecord? epic)
    {
        if (epic is null) return "";
        var rows = BoardEpicProgress.Rows(epic.Items);
        var text = new StringBuilder(Heading(rows)).Append('\n');
        var shown = 0;
        foreach (var row in rows)
        {
            var line = Line(row, epic.Card.BoardId);
            if (text.Length + line.Length > MaxPromptChars) break;
            text.Append(line).Append('\n');
            shown++;
        }
        if (shown < rows.Count) text.Append('+').Append(rows.Count - shown).Append(" more: get_board_card lists them.\n");
        return text.ToString();
    }

    /// <summary>What get_board_card says about an epic's list, outside the data it is about.</summary>
    public const string ListGuidance = "Lanes give the progress. To change the list, edit the lines under \"## " + BoardEpics.Heading + "\" in the description.\n";

    /// <summary>The whole list, and the epics this card is in, for get_board_card. Card text, so it goes inside a data block. Empty for a card that has neither.</summary>
    public static string ForCard(BoardCardResponse card)
    {
        var text = new StringBuilder();
        if (card.Epic is { } epic)
        {
            var rows = BoardEpicProgress.Rows(epic.Items.Select(item => new BoardEpicItemRecord(new(item.Key, item.Ordered, item.Label), ToRecord(item.Card))).ToList());
            text.Append("Epic card. ").Append(Heading(rows)).Append('\n');
            foreach (var row in rows) text.Append(Line(row, card.BoardId)).Append('\n');
        }
        foreach (var member in card.InEpics) text.Append(Membership(member)).Append('\n');
        return text.ToString();
    }

    private static string Membership(BoardEpicMembershipDto member)
    {
        var text = new StringBuilder("Part of epic ").Append(member.Epic.Key).Append(": ").Append(OneLine(member.Epic.Title)).Append(" (")
            .Append(member.Number is int number ? $"card {number} of {member.OrderedCount} in order" : "any time");
        if (member.WaitsFor is { } waits) text.Append("; waits for ").Append(waits.Key).Append(", ").Append(OneLine(waits.LaneName));
        if (member.Next is { } next) text.Append("; ").Append(next.Key).Append(" waits for this card");
        return text.Append(").").ToString();
    }

    private static string Heading(IReadOnlyList<BoardEpicRow> rows)
    {
        var (done, total) = BoardEpicProgress.Count(rows);
        return $"{BoardEpics.Heading}, with their lanes now ({done} of {total} done):";
    }

    private static string Line(BoardEpicRow row, string boardId)
    {
        var line = new StringBuilder(row.Number is int number ? number + ". " : "- ").Append(row.Item.Card?.Key ?? row.Item.Item.Key);
        var title = OneLine(row.Item.Card?.Title ?? row.Item.Item.Label);
        if (title.Length > 0) line.Append(' ').Append(title);
        line.Append(" — ");
        if (row.Item.Card is not { } card) return line.Append("not found").ToString();
        if (card.BoardId != boardId) line.Append(OneLine(card.BoardName)).Append(" · ");
        line.Append(OneLine(card.LaneName));
        if (card.Blocked) line.Append(", blocked");
        if (row.WaitsFor is { } waits) line.Append(", waits for ").Append(waits.Number);
        return line.ToString();
    }

    private static string OneLine(string value) => BoardPromptComposer.SanitizeLine(value, 120);

    private static BoardEpicCardRecord? ToRecord(BoardEpicCardDto? card) => card is null ? null
        : new(card.Id, "", card.Key, card.DisplayId, card.Title, card.BoardId, card.BoardName, card.ColumnId, card.LaneName, card.LaneColor, card.Blocked, card.Flagged);
}
