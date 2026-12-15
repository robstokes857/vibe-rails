using System.Text;
using System.Text.Json;

namespace VibeRails.Services.Jira;

/// <summary>
/// Flattens an Atlassian Document Format document to plain text, once, when an issue is imported.
/// The card never reads the issue again, so text inside containers (panels, expands, layouts,
/// task and decision lists, table cells) is kept: teams put acceptance criteria there. Formatting
/// is lossy and unknown nodes are skipped. Media becomes a placeholder, a link card its URL.
/// </summary>
public static class AdfReader
{
    public static string ToText(JsonElement document)
    {
        // Agile/software endpoints can return a plain (or Jira-wiki) string instead of ADF.
        if (document.ValueKind == JsonValueKind.String)
            return document.GetString()?.Trim() ?? string.Empty;
        if (document.ValueKind != JsonValueKind.Object)
            return string.Empty;
        var builder = new StringBuilder();
        AppendNode(builder, document, new Context(ListKind.None, 0));
        return builder.ToString().Trim();
    }

    public static string ToText(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return string.Empty;
        try
        {
            using var document = JsonDocument.Parse(json);
            return ToText(document.RootElement);
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private enum ListKind { None, Bullet, Ordered }

    private readonly record struct Context(ListKind List, int Index);

    private static void AppendNode(StringBuilder builder, JsonElement node, Context context)
    {
        var type = Text(node, "type");
        switch (type)
        {
            case "doc":
                AppendChildren(builder, node, context, "\n\n");
                break;
            case "paragraph":
                AppendInline(builder, node);
                break;
            case "heading":
                var level = Math.Clamp(Int(node, "attrs", "level") ?? 1, 1, 6);
                builder.Append(new string('#', level)).Append(' ');
                AppendInline(builder, node);
                break;
            case "bulletList":
                AppendList(builder, node, ListKind.Bullet);
                break;
            case "orderedList":
                AppendList(builder, node, ListKind.Ordered);
                break;
            case "listItem":
                builder.Append(context.List == ListKind.Ordered ? $"{context.Index}. " : "- ");
                AppendChildren(builder, node, new Context(ListKind.None, 0), "\n");
                break;
            case "codeBlock":
                builder.Append("```");
                var language = Text(node, "attrs", "language");
                if (!string.IsNullOrEmpty(language))
                    builder.Append(language);
                builder.Append('\n');
                AppendInline(builder, node);
                if (builder.Length == 0 || builder[^1] != '\n')
                    builder.Append('\n');
                builder.Append("```");
                break;
            case "blockquote":
                AppendQuoted(builder, node);
                break;
            case "rule":
                builder.Append("---");
                break;
            case "text":
                AppendText(builder, node);
                break;
            case "hardBreak":
                builder.Append('\n');
                break;
            case "media" or "mediaSingle" or "mediaGroup":
                builder.Append("[image]");
                break;
            case "mediaInline":
                builder.Append("[attachment]");
                break;
            case "mention":
                var mention = Text(node, "attrs", "text");
                builder.Append(string.IsNullOrEmpty(mention) ? "@mention" : mention);
                break;
            case "table":
                AppendTable(builder, node);
                break;
            // Block containers: their children are ordinary paragraphs, lists and headings.
            case "panel" or "layoutSection" or "layoutColumn" or "bodiedExtension":
                AppendChildren(builder, node, context, "\n\n");
                break;
            case "expand" or "nestedExpand":
                var title = Text(node, "attrs", "title");
                if (!string.IsNullOrWhiteSpace(title))
                    builder.Append("**").Append(title.Trim()).Append("**\n\n");
                AppendChildren(builder, node, context, "\n\n");
                break;
            case "taskList" or "decisionList":
                AppendList(builder, node, ListKind.Bullet);
                break;
            case "taskItem":
                builder.Append(Text(node, "attrs", "state") == "DONE" ? "- [x] " : "- [ ] ");
                AppendInline(builder, node);
                break;
            case "decisionItem":
                builder.Append("- ");
                AppendInline(builder, node);
                break;
            case "status":
                var status = Text(node, "attrs", "text");
                if (!string.IsNullOrWhiteSpace(status))
                    builder.Append('[').Append(status.Trim()).Append(']');
                break;
            case "date":
                if (long.TryParse(Text(node, "attrs", "timestamp"), out var milliseconds)
                    && milliseconds is >= -62135596800000 and <= 253402300799999)
                    builder.Append(DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
                break;
            case "inlineCard" or "blockCard" or "embedCard":
                var url = Text(node, "attrs", "url");
                builder.Append(string.IsNullOrWhiteSpace(url) ? "[link card]" : url.Trim());
                break;
            case "emoji":
                var emoji = Text(node, "attrs", "shortName") ?? Text(node, "attrs", "text");
                if (!string.IsNullOrEmpty(emoji))
                    builder.Append(emoji);
                break;
            default:
                break;
        }
    }

    private static void AppendList(StringBuilder builder, JsonElement node, ListKind kind)
    {
        if (!TryContent(node, out var content))
            return;
        var index = kind == ListKind.Ordered ? Int(node, "attrs", "order") ?? 1 : 1;
        var first = true;
        foreach (var child in content.EnumerateArray())
        {
            if (!first)
                builder.Append('\n');
            first = false;
            AppendNode(builder, child, new Context(kind, index));
            index++;
        }
    }

    private static void AppendChildren(StringBuilder builder, JsonElement node, Context context, string separator)
    {
        if (!TryContent(node, out var content))
            return;
        var first = true;
        foreach (var child in content.EnumerateArray())
        {
            if (!first && builder.Length > 0 && !EndsWith(builder, separator))
                builder.Append(separator);
            first = false;
            var start = builder.Length;
            AppendNode(builder, child, context);
            if (builder.Length == start)
                first = builder.Length == 0;
        }
    }

    /// <summary>
    /// One line per row, cells between pipes, with a Markdown separator after a header row. A
    /// cell's own line breaks become spaces so each row stays on one line.
    /// </summary>
    private static void AppendTable(StringBuilder builder, JsonElement node)
    {
        var start = builder.Length;
        if (TryContent(node, out var rows))
        {
            foreach (var row in rows.EnumerateArray())
            {
                if (!TryContent(row, out var cells))
                    continue;
                var texts = new List<string>();
                var header = true;
                foreach (var cell in cells.EnumerateArray())
                {
                    if (cell.ValueKind != JsonValueKind.Object)
                        continue;
                    var inner = new StringBuilder();
                    AppendChildren(inner, cell, new Context(ListKind.None, 0), "\n");
                    texts.Add(inner.ToString().Trim().ReplaceLineEndings(" ").Replace("|", "\\|"));
                    header &= Text(cell, "type") == "tableHeader";
                }
                if (texts.Count == 0)
                    continue;
                var firstRow = builder.Length == start;
                if (!firstRow)
                    builder.Append('\n');
                builder.Append("| ").Append(string.Join(" | ", texts)).Append(" |");
                if (firstRow && header)
                    builder.Append('\n').Append('|').Append(string.Concat(Enumerable.Repeat(" --- |", texts.Count)));
            }
        }
        if (builder.Length == start)
            builder.Append("[table]");
    }

    private static void AppendInline(StringBuilder builder, JsonElement node)
    {
        if (!TryContent(node, out var content))
            return;
        foreach (var child in content.EnumerateArray())
            AppendNode(builder, child, new Context(ListKind.None, 0));
    }

    private static void AppendQuoted(StringBuilder builder, JsonElement node)
    {
        var inner = new StringBuilder();
        AppendChildren(inner, node, new Context(ListKind.None, 0), "\n");
        var lines = inner.ToString().Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
                builder.Append('\n');
            builder.Append("> ").Append(lines[i]);
        }
    }

    private static void AppendText(StringBuilder builder, JsonElement node)
    {
        var text = Text(node, "text") ?? string.Empty;
        var link = LinkHref(node);
        var code = HasMark(node, "code");
        var strong = HasMark(node, "strong");
        var em = HasMark(node, "em");
        if (code)
            builder.Append('`').Append(text).Append('`');
        else if (link is not null)
            builder.Append('[').Append(text).Append("](").Append(link).Append(')');
        else if (strong)
            builder.Append("**").Append(text).Append("**");
        else if (em)
            builder.Append('*').Append(text).Append('*');
        else
            builder.Append(text);
    }

    // A node's child array, or false. Malformed documents (a null row, cell or child) are skipped:
    // TryGetProperty throws on anything but an object, and one issue must never stop a pull.
    private static bool TryContent(JsonElement node, out JsonElement content)
    {
        content = default;
        return node.ValueKind == JsonValueKind.Object
            && node.TryGetProperty("content", out content)
            && content.ValueKind == JsonValueKind.Array;
    }

    private static bool HasMark(JsonElement node, string markType)
    {
        if (!node.TryGetProperty("marks", out var marks) || marks.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var mark in marks.EnumerateArray())
        {
            if (string.Equals(Text(mark, "type"), markType, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string? LinkHref(JsonElement node)
    {
        if (!node.TryGetProperty("marks", out var marks) || marks.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var mark in marks.EnumerateArray())
        {
            if (!string.Equals(Text(mark, "type"), "link", StringComparison.Ordinal))
                continue;
            var href = Text(mark, "attrs", "href");
            if (!string.IsNullOrEmpty(href))
                return href;
        }
        return null;
    }

    private static string? Text(JsonElement node, string property) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? Text(JsonElement node, string property, string nested)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Object)
            return null;
        return Text(value, nested);
    }

    private static int? Int(JsonElement node, string property, string nested)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Object)
            return null;
        // TryGetInt32 throws for a non-number, and one malformed issue must not stop the whole pull.
        return value.TryGetProperty(nested, out var number) && number.ValueKind == JsonValueKind.Number
            && number.TryGetInt32(out var parsed) ? parsed : null;
    }

    private static bool EndsWith(StringBuilder builder, string suffix)
    {
        if (builder.Length < suffix.Length)
            return false;
        for (var i = 0; i < suffix.Length; i++)
        {
            if (builder[builder.Length - suffix.Length + i] != suffix[i])
                return false;
        }
        return true;
    }
}
