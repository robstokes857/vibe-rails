using System.Buffers;
using System.Text;
using System.Text.Json;

namespace VibeRails.Services.Board;

/// <summary>
/// One saved state of a card's research (VIBE-410): who wrote it, when, the text and a one-line
/// summary of the change. <see cref="Text"/> is null when that change removed the research.
/// </summary>
public sealed record BoardResearchVersion(string Id, BoardAuthor Author, DateTime CreatedUtc, string? Text, string? Summary = null);

/// <summary>
/// A card's research versions, oldest first. <see cref="Total"/> counts every version; the list holds
/// the newest ones the reader asked for.
/// </summary>
public sealed record BoardResearchHistory(IReadOnlyList<BoardResearchVersion> Versions, int Total)
{
    public static readonly BoardResearchHistory Empty = new([], 0);

    /// <summary>The newest version, which may be a removal.</summary>
    public BoardResearchVersion? Latest => Versions.Count == 0 ? null : Versions[^1];

    /// <summary>The research as it stands: null when there is none or it was removed.</summary>
    public string? Text => Latest?.Text;
}

/// <summary>A change to research: the whole text in <see cref="Body"/>, or one passage to find and replace.</summary>
public sealed record BoardResearchEdit(string? Body, string? Find, string? Replace, string? Summary);

/// <summary>One passage of the research to correct: <see cref="Find"/> occurs exactly once and becomes <see cref="Replace"/>.</summary>
public sealed record BoardResearchPassage(string Find, string Replace = "");

/// <summary>
/// One version to append. A null <see cref="Text"/> records a removal. A null
/// <see cref="ExpectedLatestId"/> requires that the card still have no versions.
/// </summary>
public sealed record BoardResearchSave(BoardAuthor Author, string? Text, string? Summary, string? ExpectedLatestId = null);

public partial interface IBoardStore
{
    /// <summary>
    /// Reads a project-scoped card's research versions, oldest first: the newest <paramref name="limit"/>
    /// of them and the count of all. Null for a missing or foreign card.
    /// </summary>
    Task<BoardResearchHistory?> GetResearchHistoryAsync(string projectPath, string cardId, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Appends one research version in its own transaction and returns it. Earlier versions are never
    /// edited or deleted. When a user removes the research, its Research comments are also hidden from
    /// discussion, as deleting them was before. Null for a missing or foreign card.
    /// </summary>
    Task<BoardResearchVersion?> SaveResearchVersionAsync(string projectPath, string cardId, BoardResearchSave save, CancellationToken cancellationToken = default);
}

/// <summary>
/// The rules for research text and how a version is written into the Card Log. Every version is an
/// appended entry: the Research comment automatic research writes, or a <c>change</c> entry whose
/// <c>Changes</c> is <c>{"research":{"to":{"text":…,"summary":…}}}</c>. Nothing is edited in place and
/// nothing is deleted (owner requirement), so each change reaches Board sync and the Board backup.
/// </summary>
public static class BoardResearchText
{
    /// <summary>The same limit automatic research has for its findings.</summary>
    public const int MaxLength = 20_000;
    public const int MaxSummaryLength = 200;
    /// <summary>The Card Log change field a version travels under; never a card field.</summary>
    public const string ChangeField = "research";
    /// <summary>The author label of the comment automatic research writes.</summary>
    public const string AutomaticLabel = "Card research";
    private const string Heading = "## Research";

    /// <summary>Whether this author is the automatic research itself.</summary>
    public static bool IsAutomatic(BoardAuthor author) => author.Kind == BoardAuthor.SystemKind && author.Label == AutomaticLabel;

    /// <summary>The findings without a leading "Research" heading: the section that shows them is already labelled.</summary>
    public static string WithoutHeading(string text)
    {
        var body = text.TrimStart();
        if (!body.StartsWith(Heading, StringComparison.Ordinal)) return text.Trim();
        var rest = body[Heading.Length..];
        return rest.Length == 0 || rest[0] is '\n' or '\r' ? rest.Trim() : text.Trim();
    }

    /// <summary>Line endings as the store keeps them, so a passage copied from a tool reply matches.</summary>
    private static string Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>Validates research text; throws with guidance an agent can act on.</summary>
    public static string Normalize(string? text)
    {
        var value = WithoutHeading(Lines(text ?? ""));
        if (value.Length == 0)
            throw new BoardValidationException("The research text would be empty. To remove the research use delete_board_research.");
        if (value.Length > MaxLength)
            throw new BoardValidationException($"Research is too long ({value.Length:N0} characters; the limit is {MaxLength:N0}). Keep the findings the next agent needs and drop the rest.");
        return value;
    }

    /// <summary>One line saying what changed and why. Required from agents.</summary>
    public static string? NormalizeSummary(string? summary, bool required)
    {
        var value = string.Join(' ', (summary ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (value.Length == 0 && required)
            throw new BoardValidationException("A summary is required: one line saying what changed and why.");
        if (value.Length == 0) return null;
        if (value.Length > MaxSummaryLength)
            throw new BoardValidationException($"The summary is limited to {MaxSummaryLength} characters; keep it to one line.");
        return value;
    }

    /// <summary>The text an edit produces from the current research.</summary>
    public static string Apply(string? current, BoardResearchEdit edit)
    {
        // Which kind of change it is follows from what was passed, so a blank body is refused as empty text.
        var whole = edit.Body is not null;
        var passage = edit.Find is not null || edit.Replace is not null;
        if (whole == passage)
            throw new BoardValidationException("Pass body for the whole research text, or find and replace for one passage, not both.");
        return Normalize(whole ? edit.Body : ReplaceOnce(current, Lines(edit.Find ?? ""), Lines(edit.Replace ?? "")));
    }

    private static string ReplaceOnce(string? current, string find, string replace)
    {
        if (current is null)
            throw new BoardValidationException("This card has no research yet. Save it with update_board_research.");
        if (find.Length == 0)
            throw new BoardValidationException("find is empty. Pass the exact passage to replace.");
        // Automatic and older findings can still carry the provider's CRLF line endings.
        current = Lines(current);
        var first = current.IndexOf(find, StringComparison.Ordinal);
        if (first < 0)
            throw new BoardValidationException("find does not match the current research. Read it with get_board_research and copy the passage exactly.");
        if (current.IndexOf(find, first + 1, StringComparison.Ordinal) >= 0)
            throw new BoardValidationException("find matches more than one place. Include more of the surrounding text so it matches once.");
        return string.Concat(current.AsSpan(0, first), replace, current.AsSpan(first + find.Length));
    }

    private const string MergeCut = "\n\n[cut: this card's research is at its limit]";
    /// <summary>With less room than this for the other card's research, a merge leaves the text as it is.</summary>
    private const int MinMergedLength = 200;

    /// <summary>
    /// The research of a card that another card is merged into, by the rule a merge has for
    /// descriptions: its own text, then the other card's under a heading naming that card. The other
    /// card's part is cut to the limit; without room for it the text is returned unchanged.
    /// </summary>
    public static string Merge(string? current, string added, string fromCard)
    {
        // A card without research takes the other card's. Its attachment references were rewritten for
        // this card, so even that text is held to the limit.
        if (current is null) return Fitted(added, MaxLength);
        var heading = "\n\n## Merged from " + fromCard + "\n\n";
        var room = MaxLength - current.Length - heading.Length;
        var noRoom = added.Length > room && room < MinMergedLength + MergeCut.Length;
        return noRoom ? current : current + heading + Fitted(added, room);
    }

    // The text whole when it fits; otherwise its start and a line saying it was cut.
    private static string Fitted(string text, int room)
    {
        if (text.Length <= room) return text;
        var kept = room - MergeCut.Length;
        return text[..(char.IsHighSurrogate(text[kept - 1]) ? kept - 1 : kept)].TrimEnd() + MergeCut;
    }

    /// <summary>The <c>Changes</c> JSON of a version; a null text records a removal.</summary>
    public static string ToChanges(string? text, string? summary)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteStartObject(ChangeField);
            json.WriteStartObject("to");
            WriteText(json, "text", text);
            WriteText(json, "summary", summary);
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteText(Utf8JsonWriter json, string name, string? value)
    {
        if (value is null) json.WriteNull(name);
        else json.WriteString(name, value);
    }
}
