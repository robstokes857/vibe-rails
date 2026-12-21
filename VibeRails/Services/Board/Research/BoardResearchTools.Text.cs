using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VibeRails.Services.Board.Research;

public sealed partial class BoardResearchTools
{
    private const int MaxScanFiles = 200;
    private const int MaxScanCharacters = 32 * 1024 * 1024;
    private const string Unavailable = "Text source unavailable, Git-ignored, protected, binary or over 16 MiB.";

    private async Task<string> InspectTextAsync(string tool, JsonElement args, CancellationToken ct)
    {
        foreach (var field in args.EnumerateObject())
            if (field.Name is not ("path" or "attachment" or "pattern" or "glob" or "startLine" or "endLine"
                or "offset" or "length" or "context" or "ignoreCase" or "regex")) return "Tool arguments not allowed.";
        JsonElement? Get(string key) => args.TryGetProperty(key, out var arg) && arg.ValueKind != JsonValueKind.Null ? arg : null;
        var path = Get("path")?.GetString();
        var attachment = Get("attachment")?.GetString();
        var pattern = Get("pattern")?.GetString();
        var glob = Get("glob")?.GetString();
        var start = Get("startLine")?.GetInt32() ?? 1;
        var end = Get("endLine")?.GetInt32() ?? int.MaxValue;
        var offset = Get("offset")?.GetInt32() ?? 0;
        var length = Get("length")?.GetInt32() ?? 3500;
        var context = Get("context")?.GetInt32() ?? 0;
        var ignoreCase = Get("ignoreCase")?.GetBoolean() ?? false;
        var regex = Get("regex")?.GetBoolean() ?? false;
        if (path is { Length: 0 or > 1024 } || attachment is { Length: 0 or > 200 }
            || pattern is { Length: 0 or > 256 } || glob is { Length: 0 or > 256 }
            || start < 1 || end < start || offset < 0 || length is < 1 or > 3500 || context is < 0 or > 20
            || path != null && attachment != null || (tool == "grep") && pattern is null
            || tool == "cat" && pattern != null || (path != null || attachment != null) && glob != null)
            return "Invalid selectors, range or pattern. Choose a file path or attachment, or use grep with a project glob.";

        var matcher = regex && pattern != null
            ? new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant
                | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None), TimeSpan.FromMilliseconds(100)) : null;
        var range = new TextRange(start, end, offset, length, context, pattern, ignoreCase, matcher);
        if (path is null && attachment is null)
            return tool == "grep" ? await GrepProjectAsync(range, glob, ct) : "Choose a file path or attachment.";
        var result = attachment != null ? await ReadAttachmentAsync(attachment, ct) : await ReadPathAsync(path!, ct);
        if (result is null) return Unavailable;
        var page = range.Read(result.Text, ct);
        sources.Add(result.Label);
        return result.Label + "\n" + (page.Length == 0 ? "No matching text in this range." : page);
    }

    private sealed record TextSource(string Label, string Text);

    private async Task<TextSource?> ReadAttachmentAsync(string selector, CancellationToken ct)
    {
        var card = claim.Card;
        var detail = await store.GetSyncActivityAsync(card.ProjectPath, card.BoardId, card.Id, ct);
        if (detail is null) return null;
        var file = detail.Attachments.FirstOrDefault(a => a.Id == selector);
        if (file is null)
        {
            var matches = detail.Attachments.Where(a => a.Name.Equals(selector, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length != 1) return null;
            file = matches[0];
        }
        if (!AllowedAttachment(file.Name) || file.Bytes > BoardResearchTextFiles.MaxBytes) return null;
        var bytes = await store.GetSyncAttachmentContentAsync(card.ProjectPath, card.Id, file.Id, BoardResearchTextFiles.MaxBytes, ct);
        return bytes != null && DecodeText(bytes) is { } text ? new($"Attachment {file.Name} ({file.Id})", text) : null;
    }

    private async Task<TextSource?> ReadPathAsync(string path, CancellationToken ct)
    {
        bool absolute = Path.IsPathFullyQualified(path);
        if (!absolute && !AllowedPath(path.Replace(Path.DirectorySeparatorChar, '/'), enhanced: true)) return null;
        var fullPath = absolute ? path : Path.Combine(claim.Card.ProjectPath, path);
        var local = await BoardResearchLocalFiles.ReadAsync(fullPath, ct);
        // The model can use an absolute path, but the durable citation never includes the user's home path.
        return local is null ? null : new($"@{(absolute ? Path.GetFileName(path) : path)} (local)", local);
    }

    private async Task<string> GrepProjectAsync(TextRange range, string? glob, CancellationToken ct)
    {
        var project = claim.Card.ProjectPath;
        var output = new StringBuilder();
        int count = 0, characters = 0;
        await foreach (var candidate in BoardResearchLocalFiles.EnumerateAsync([project], ct))
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.GetRelativePath(project, candidate).Replace('\\', '/');
            if (glob != null && !FileSystemName.MatchesSimpleExpression(glob, path, ignoreCase: true)) continue;
            if (++count > MaxScanFiles || characters >= MaxScanCharacters || output.Length > 3200) break;
            if (await ReadPathAsync(path, ct) is not { } source) continue;
            characters += source.Text.Length;
            var page = range.Read(source.Text, ct);
            if (page.Length == 0) continue;
            output.AppendLine(source.Label).AppendLine(Bound(page, 750));
            sources.Add(source.Label);
        }
        return (output.Length == 0 ? "No matches in files scanned." : output.ToString())
            + "\nBounded project search. Narrow by glob or path for more results.";
    }

    private async Task<string> FindLocalAsync(string query, bool content, CancellationToken ct)
    {
        var project = claim.Card.ProjectPath;
        IEnumerable<string> roots = [project];
        string match = query;
        if (Path.IsPathFullyQualified(query))
        {
            roots = [Path.GetDirectoryName(query)!];
            match = Path.GetFileName(query);
        }
        else if (!content)
        {
            // Name searches can locate a partial report filename even if the card's path was cut off.
            // Content searches stay in the current project unless given an explicit directory.
            var boards = await store.GetLocalBoardsAsync(ct);
            roots = roots.Concat(BoardResearchLocalFiles.CommonDirectories()).Concat(boards.Select(b => b.ProjectPath));
        }
        var output = new StringBuilder("Local files (bounded search):\n");
        int matches = 0, scanned = 0, characters = 0;
        var projectPrefix = Path.TrimEndingDirectorySeparator(project) + Path.DirectorySeparatorChar;
        await foreach (var path in BoardResearchLocalFiles.EnumerateAsync(roots, ct))
        {
            var label = path.StartsWith(projectPrefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                ? path[projectPrefix.Length..].Replace('\\', '/') : path;
            if (label.Contains(match, StringComparison.OrdinalIgnoreCase))
            {
                output.AppendLine("@" + label);
                matches++;
            }
            else if (content && ++scanned <= MaxScanFiles && characters < MaxScanCharacters
                && await BoardResearchLocalFiles.ReadAsync(path, ct) is { } text)
            {
                characters += text.Length;
                if (FirstHit(text, match) is { } hit)
                {
                    output.AppendLine($"@{label}:{hit}");
                    matches++;
                }
            }
            if (matches >= 30 || output.Length > 3600) break;
        }
        return output.ToString();
    }

    private static string? FirstHit(string text, string query)
    {
        var pos = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (pos < 0) return null;
        var line = 1 + text.AsSpan(0, pos).Count('\n');
        var start = Math.Max(text.LastIndexOf('\n', pos) + 1, pos - 50);
        var end = text.IndexOf('\n', pos);
        return $"{line}: {text.Substring(start, Math.Min(150, (end < 0 ? text.Length : end) - start))}";
    }
}
