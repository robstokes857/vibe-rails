using System.Text;
using System.Text.Json;
using VibeRails.Services.Git;

namespace VibeRails.Services.Board.Research;

/// <summary>
/// Read-only tools for a single card. Prior relays receive only the original committed-blob tools.
/// The negotiated source tools can read this card's attachments and eligible local files.
/// </summary>
public sealed partial class BoardResearchTools(IBoardStore store, BoardSearchService search, BoardResearchClaim claim)
{
    internal bool Enhanced { get; set; }
    internal void RecordSource(string source) => sources.Add(source);
    internal static bool AllowedAttachment(string name) => BoardResearchTextFiles.AllowedPart(name);
    internal static string? DecodeText(byte[] bytes) => BoardResearchTextFiles.DecodeText(bytes);

    // Every committed regular file under the project directory: its blob and whether its content may be read.
    private readonly Dictionary<string, (string Oid, bool Readable)> files = new(StringComparer.Ordinal);
    private readonly HashSet<string> sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BoardResearchLink> links = new(StringComparer.Ordinal);
    private bool listed;
    /// <summary>Validated link proposals staged for conditional completion.</summary>
    public IReadOnlyList<BoardResearchLink> Links => links.Values.ToList();
    /// <summary>The cards, attachments and file sections actually read by this attempt.</summary>
    public IReadOnlyList<string> Sources => sources.Order(StringComparer.Ordinal).ToList();

    // Without source negotiation preserve the old extension and size checks as well as the old tools.
    private const int LegacyMaxCharacters = 128_000;
    private static readonly HashSet<string> LegacyExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".cs", ".js", ".mjs", ".ts", ".tsx", ".jsx", ".py", ".md", ".txt", ".html", ".css", ".scss",
          ".sql", ".csproj", ".slnx", ".razor", ".sh", ".ps1", ".go", ".rs", ".java", ".c", ".h", ".cpp" };

    /// <summary>Validates and executes one allowlisted operation, returning bounded source material.</summary>
    public async Task<string> ExecuteAsync(ResearchCall call, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrEmpty(call.Id) || call.Id.Length > 100 || call.Arguments is null || call.Arguments.Length > ResearchBudget.MaxArguments)
                return "Invalid tool request.";
            using var json = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var args = json.RootElement;
            if (args.ValueKind != JsonValueKind.Object) return "Invalid tool arguments.";
            if (Enhanced && call.Name is "cat" or "grep" or "inspect_text")
                return Bound(await InspectTextAsync(call.Name, args, ct), 4000);
            var expected = call.Name switch
            {
                "search_cards" => new[] { "query" }, "read_card" => ["key"], "find_files" => ["query", "content"],
                "read_file" => ["path", "startLine"], "link_card" => ["key", "reason"], _ => []
            };
            if (expected.Length == 0 || args.EnumerateObject().Count() != expected.Length
                || expected.Any(p => !args.TryGetProperty(p, out _))) return "Tool or arguments not allowed.";
            string Text(string name, int max = 256)
            {
                var value = args.GetProperty(name).GetString();
                return value is { Length: > 0 } && value.Length <= max && !value.Contains('\0') ? value
                    : throw new ArgumentException("Invalid argument.");
            }
            var output = call.Name switch
            {
                "search_cards" => await SearchAsync(Text("query"), ct),
                "read_card" => await ReadCardAsync(Text("key", 100), ct),
                "find_files" when Enhanced => await FindLocalAsync(Text("query", 500), args.GetProperty("content").GetBoolean(), ct),
                "find_files" => await FindFilesAsync(Text("query"), args.GetProperty("content").GetBoolean(), ct),
                "read_file" => await ReadFileAsync(Text("path", 500), args.GetProperty("startLine").GetInt32(), ct),
                "link_card" => await LinkAsync(Text("key", 100), Text("reason", 500), ct),
                _ => "Tool not allowed."
            };
            return Bound(output, 4000);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or IOException
            or FormatException or UnauthorizedAccessException or NotSupportedException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        { return "Tool could not read the requested source."; }
    }

    private async Task<string> SearchAsync(string query, CancellationToken ct)
    {
        var hits = await search.SearchAsync(claim.Card.ProjectPath, query, 8, claim.Card.Id, ct,
            projectScope: claim.Card.ProjectPath);
        var text = new StringBuilder();
        foreach (var hit in hits)
        {
            // Re-resolve stale index hits through the scoped live store before sending their text.
            var card = await store.FindCardAsync(claim.Card.ProjectPath, hit.Id, ct);
            if (card is not null) text.AppendLine($"{card.Key}: {card.Title}\n{Bound(card.Description, 400)}");
        }
        return text.Length == 0 ? "No related cards found." : text.ToString();
    }

    private async Task<string> ReadCardAsync(string key, CancellationToken ct)
    {
        var card = await store.FindCardAsync(claim.Card.ProjectPath, key, ct);
        if (card is null || card.Id == claim.Card.Id) return "Related card not found in this project.";
        var discussion = await store.GetResearchDiscussionAsync(claim.Card.ProjectPath, card.Id, ct);
        sources.Add(card.Key);
        return $"{card.Key}: {card.Title}\n{Bound(card.Description, 1800)}\nRecent discussion:\n"
            + string.Join("\n", discussion);
    }

    private async Task<string> LinkAsync(string key, string reason, CancellationToken ct)
    {
        var card = await store.FindCardAsync(claim.Card.ProjectPath, key, ct);
        if (card is null || card.Id == claim.Card.Id || !sources.Contains(card.Key)) return "Read this related card before linking it.";
        if ((await store.GetSharedBoardOriginsAsync(claim.Card.ProjectPath, ct)).ContainsKey(card.BoardId))
            return "A read-only shared card cannot be linked.";
        if (links.Count >= BoardResearchLink.MaxCount && !links.ContainsKey(card.Id))
            return "This research has reached its related card limit.";
        links[card.Id] = new(card.Id, $"{card.Key}: {reason}");
        return $"Link to {card.Key} proposed; it will save with a current research result.";
    }

    internal static bool AllowedPath(string path, bool enhanced = false) => ListablePath(path)
        && path.Split('/').All(BoardResearchTextFiles.AllowedPart) && (enhanced || LegacyExtensions.Contains(Path.GetExtension(path)));

    private static bool ListablePath(string path) => path.Length is > 0 and <= 500 && !Path.IsPathRooted(path)
        && !path.Contains('\\') && !path.Contains(':') && !path.Any(char.IsControl)
        && path.Split('/').All(part => part.Length > 0 && part is not ("." or ".."));

    private async Task ListFilesAsync(CancellationToken ct)
    {
        if (listed) return;
        listed = true;
        // No --full-tree: `git -C <project> ls-tree` lists only the project directory, with paths
        // relative to it, even when the project is a subdirectory of a larger repository.
        var result = await GitCli.RunAsync(claim.Card.ProjectPath, ["ls-tree", "-r", "-z", "HEAD"], ct,
            TimeSpan.FromSeconds(10), maxOutputChars: 4_000_000);
        if (!result.Succeeded || result.StdOut.Length >= 4_000_000) return;
        foreach (var entry in result.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries).Take(50_000))
        {
            var tab = entry.IndexOf('\t');
            if (tab < 0) continue;
            var header = entry[..tab].Split(' ');
            var path = entry[(tab + 1)..];
            if (header.Length == 3 && header[0] is "100644" or "100755" && header[1] == "blob"
                && header[2].Length is 40 or 64 && header[2].All(char.IsAsciiHexDigit) && ListablePath(path))
                files.TryAdd(path, (header[2], AllowedPath(path, Enhanced)));
        }
    }

    private async Task<string?> BlobAsync(string oid, CancellationToken ct)
    {
        var result = await GitCommandRunner.RunBinaryAsync(claim.Card.ProjectPath, ["cat-file", "blob", oid], ct,
            TimeSpan.FromSeconds(5), maximumOutputBytes: Enhanced ? BoardResearchTextFiles.MaxBytes : LegacyMaxCharacters * 4 + 4);
        if (result.ExitCode != 0 || result.TimedOut || result.OutputLimitExceeded) return null;
        var text = DecodeText(result.Bytes);
        return !Enhanced && text?.Length > LegacyMaxCharacters ? null : text;
    }

    private async Task<string> FindFilesAsync(string query, bool content, CancellationToken ct)
    {
        await ListFilesAsync(ct);
        var project = claim.Card.ProjectPath;
        var visible = await BoardResearchFileAccess.VisibleAsync(files.Keys.Select(path => Path.Combine(project, path)), ct);
        var result = new StringBuilder("Committed HEAD files in this project (uncommitted changes are not included):\n");
        var matches = 0;
        int scanned = 0, characters = 0;
        foreach (var file in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (!visible.Contains(Path.Combine(project, file.Key))) continue;
            if (file.Key.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                result.AppendLine("@" + file.Key + (file.Value.Readable ? "" : " (listed only: hidden, secret-looking or not text; cannot be read)"));
                matches++;
            }
            // A content search reads files, so it only ever opens readable ones.
            else if (content && file.Value.Readable && scanned++ < MaxScanFiles && characters < MaxScanCharacters
                && await BlobAsync(file.Value.Oid, ct) is { } text)
            {
                characters += text.Length;
                if (FirstHit(text, query) is { } hit) { result.AppendLine($"@{file.Key}:{hit}"); matches++; }
            }
            if (matches >= 30 || result.Length > 5000) break;
        }
        if (content) result.AppendLine("Content scan is bounded to 200 files and 32M characters. Narrow by path for more results.");
        return result.ToString();
    }

    private async Task<string> ReadFileAsync(string path, int startLine, CancellationToken ct)
    {
        if (!AllowedPath(path, Enhanced) || startLine is < 1 or > 100_000) return "File or line is not allowed.";
        await ListFilesAsync(ct);
        var full = Path.Combine(claim.Card.ProjectPath, path);
        if (!files.TryGetValue(path, out var file) || !file.Readable
            || !(await BoardResearchFileAccess.VisibleAsync([full], ct)).Contains(full)
            || await BlobAsync(file.Oid, ct) is not { } text)
            return "Committed text file unavailable or too large.";
        var oid = file.Oid;
        if (startLine > text.AsSpan().Count('\n') + 1) return "Line is past the end of the file.";
        sources.Add($"@{path}:{startLine} (HEAD blob {oid[..12]})");
        return $"@{path}, committed HEAD blob {oid[..12]}:\n" + new TextRange(startLine, startLine + 99).Read(text, ct);
    }

    internal static string Bound(string value, int limit = 6000) => value.Length <= limit ? value : value[..(limit - 20)] + "\n[truncated]";
}
