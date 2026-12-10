using System.Text;
using System.Text.Json;
using VibeRails.Services.Git;

namespace VibeRails.Services.Board.Research;

/// <summary>
/// Allowlisted, read-only tools for a single card. Files are immutable HEAD blobs inside the card's
/// project directory, never working-tree files or symlink targets. Hidden and secret-looking files are
/// listed but never read (owner decision, VIBE-402). Nothing writes files or changes permissions.
/// </summary>
public sealed class BoardResearchTools(IBoardStore store, BoardSearchService search, BoardResearchClaim claim)
{
    // Every committed regular file under the project directory: its blob and whether its content may be read.
    private readonly Dictionary<string, (string Oid, bool Readable)> files = new(StringComparer.Ordinal);
    private readonly HashSet<string> sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BoardResearchLink> links = new(StringComparer.Ordinal);
    private bool listed;
    /// <summary>Validated link proposals staged for conditional completion.</summary>
    public IReadOnlyList<BoardResearchLink> Links => links.Values.ToList();
    /// <summary>The cards and committed file sections actually read by this attempt.</summary>
    public IReadOnlyList<string> Sources => sources.Order(StringComparer.Ordinal).ToList();
    private const int MaxFile = 128_000;
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".cs", ".js", ".mjs", ".ts", ".tsx", ".jsx", ".py", ".md", ".txt", ".html", ".css", ".scss",
          ".sql", ".csproj", ".slnx", ".razor", ".sh", ".ps1", ".go", ".rs", ".java", ".c", ".h", ".cpp" };

    /// <summary>Validates and executes one allowlisted operation, returning bounded source material.</summary>
    public async Task<string> ExecuteAsync(ResearchCall call, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrEmpty(call.Id) || call.Id.Length > 100 || call.Arguments is null || call.Arguments.Length > 2000)
                return "Invalid tool request.";
            using var json = JsonDocument.Parse(call.Arguments);
            var args = json.RootElement;
            if (args.ValueKind != JsonValueKind.Object) return "Invalid tool arguments.";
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
                "find_files" => await FindFilesAsync(Text("query"), args.GetProperty("content").GetBoolean(), ct),
                "read_file" => await ReadFileAsync(Text("path", 500), args.GetProperty("startLine").GetInt32(), ct),
                "link_card" => await LinkAsync(Text("key", 100), Text("reason", 500), ct),
                _ => "Tool not allowed."
            };
            return Bound(output, 4000);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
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
        links[card.Id] = new(card.Id, $"{card.Key}: {reason}");
        return $"Link to {card.Key} proposed; it will save with a current research result.";
    }

    // Names that usually hold passwords, keys or tokens, matched in any path part. Deliberately broad:
    // a source file such as PasswordHasher.cs is listed but not read too.
    private static readonly string[] SecretNameParts =
        ["secret", "credential", "password", "passwd", "privatekey", "private_key", "private-key", "apikey", "api_key", "api-key"];
    private static readonly HashSet<string> SecretNames = new(StringComparer.OrdinalIgnoreCase)
        { "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519", "htpasswd", "shadow", "netrc", "pgpass", "keystore" };

    /// <summary>
    /// Whether a committed file's content may be read: a relative path with an allowlisted text
    /// extension, no hidden part (a file or directory starting with a dot) and no secret-looking name.
    /// </summary>
    internal static bool AllowedPath(string path) => ListablePath(path)
        && path.Split('/').All(part => !part.StartsWith('.') && !SecretName(part)) && Extensions.Contains(Path.GetExtension(path));

    private static bool SecretName(string part) => SecretNames.Contains(Path.GetFileNameWithoutExtension(part))
        || SecretNameParts.Any(name => part.Contains(name, StringComparison.OrdinalIgnoreCase));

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
                files.TryAdd(path, (header[2], AllowedPath(path)));
        }
    }

    private async Task<string?> BlobAsync(string oid, CancellationToken ct)
    {
        var result = await GitCli.RunAsync(claim.Card.ProjectPath, ["cat-file", "blob", oid], ct,
            TimeSpan.FromSeconds(5), maxOutputChars: MaxFile + 1);
        return result.Succeeded && result.StdOut.Length <= MaxFile && !result.StdOut.Contains('\0') ? result.StdOut : null;
    }

    private async Task<string> FindFilesAsync(string query, bool content, CancellationToken ct)
    {
        await ListFilesAsync(ct);
        var result = new StringBuilder("Committed HEAD files in this project (uncommitted changes are not included):\n");
        var matches = 0;
        var scanned = 0;
        foreach (var file in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (file.Key.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                result.AppendLine("@" + file.Key + (file.Value.Readable ? "" : " (listed only: hidden, secret-looking or not text; cannot be read)"));
                matches++;
            }
            // A content search reads files, so it only ever opens readable ones.
            else if (content && file.Value.Readable && scanned++ < 200 && await BlobAsync(file.Value.Oid, ct) is { } text)
            {
                var lines = text.Split('\n');
                var index = Array.FindIndex(lines, l => l.Contains(query, StringComparison.OrdinalIgnoreCase));
                if (index >= 0) { result.AppendLine($"@{file.Key}:{index + 1}: {Bound(lines[index], 150)}"); matches++; }
            }
            if (matches >= 30 || result.Length > 5000) break;
        }
        if (content) result.AppendLine("Content scan is bounded to 200 files; search paths to narrow your next read.");
        return result.ToString();
    }

    private async Task<string> ReadFileAsync(string path, int startLine, CancellationToken ct)
    {
        if (!AllowedPath(path) || startLine is < 1 or > 100_000) return "File or line is not allowed.";
        await ListFilesAsync(ct);
        if (!files.TryGetValue(path, out var file) || !file.Readable || await BlobAsync(file.Oid, ct) is not { } text)
            return "Committed text file unavailable or too large.";
        var oid = file.Oid;
        var lines = text.Split('\n');
        if (startLine > lines.Length) return "Line is past the end of the file.";
        sources.Add($"@{path}:{startLine} (HEAD blob {oid[..12]})");
        return $"@{path}, committed HEAD blob {oid[..12]}:\n" + string.Join('\n', lines.Skip(startLine - 1).Take(100)
            .Select((line, i) => $"{startLine + i}: {line}"));
    }

    internal static string Bound(string value, int limit = 6000) => value.Length <= limit ? value : value[..(limit - 20)] + "\n[truncated]";
}
