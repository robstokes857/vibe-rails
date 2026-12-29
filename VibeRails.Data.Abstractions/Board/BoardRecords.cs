using VibeRails.DTOs;

namespace VibeRails.Services.Board;

/// <summary>A user-facing board rule violation (empty title, last column, bad sha). Maps to 400.</summary>
public class BoardValidationException(string message) : Exception(message)
{
    /// <summary>A portable failure code for remote launches. Local diagnostic text stays on the desktop.</summary>
    public string? RemoteLaunchReason { get; init; }
}

/// <summary>A conflicting board operation (deleting the last lane, duplicate link). Maps to 409.</summary>
public sealed class BoardConflictException(string message, string? sessionId = null) : Exception(message)
{
    /// <summary>The card's running agent session when that is the conflict, so a caller can open it.</summary>
    public string? SessionId { get; } = sessionId;
}

/// <summary>
/// One board of a project: a named set of lanes (a sprint, a sub-project, a release). Every
/// project has at least one; card keys (<c>VR-n</c>, see <see cref="BoardKeys"/>) stay unique per
/// project, never per board, so a key names the same card whichever board it sits on.
/// </summary>
public sealed record BoardRecord(
    string Id,
    string ProjectPath,
    string Name,
    int Position,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    string? DisplayPrefix = null,
    bool SyncEnabled = true)
{
    public string EffectiveDisplayPrefix => DisplayPrefix ?? BoardDisplayIds.DefaultPrefix(ProjectPath);
}

public sealed record BoardColumnRecord(
    string Id,
    string ProjectPath,
    string Name,
    int Position,
    string Color,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    string BoardId = "",
    bool IsDefaultForNewCards = false);

public sealed record BoardColumnDeleteResult(string DeletedColumnId, string MovedToColumnId, int MovedCards);

public sealed record BoardDeleteResult(string DeletedBoardId, int DeletedColumns, int DeletedCards);

/// <summary>Everything a lane card shows. Rails (comments, sessions…) live on <see cref="BoardCardDetailRecord"/>.</summary>
public sealed record BoardCardRecord(
    string Id,
    string ProjectPath,
    int Number,
    string ColumnId,
    int Position,
    string Title,
    string Description,
    string? Assignee,
    string Priority,
    int? Points,
    IReadOnlyList<string> Tags,
    bool Blocked,
    int CommentCount,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    BaseLlmOptions? BaseLlmOptions = null,
    string Type = BoardCardTypes.Default,
    string BoardId = "",
    bool Flagged = false,
    string KeyPrefix = BoardKeys.LegacyPrefix,
    string? StoredKey = null,
    string? StoredDisplayId = null,
    bool AgentMade = false,
    string? AgentMadeBy = null,
    string? AgentMadeSessionId = null,
    string? JiraIssueKey = null,
    string WorkflowMode = BoardWorkflowModes.Manual,
    string? ManagerSelection = null,
    BaseLlmOptions? ManagerBaseLlmOptions = null,
    int? AdoWorkItemId = null,
    string? JiraConnectionId = null,
    string? AdoConnectionId = null,
    string? GhostReason = null)
{
    // JiraConnectionId and AdoConnectionId belong to the same link rows as JiraIssueKey and
    // AdoWorkItemId, so a lane tile can build the issue link without a per-card lookup (VIBE-171).
    // GhostReason (VIBE-185) is set once by post-processing and only ever cleared by the user.
    /// <summary>Keep this card's slot during automatic activity promotion.</summary>
    public bool Pinned { get; init; }

    /// <summary>This card was first created locally by an incoming hosted sync entry.</summary>
    public bool RemoteCreated { get; init; }

    /// <summary>The stored <c>PREFIX-RRRRR-n</c> key (cards created since board/14), else the
    /// computed legacy <c>PREFIX-n</c>.</summary>
    public string Key => StoredKey ?? BoardKeys.Format(KeyPrefix, Number);
    /// <summary>Mutable, human-readable label; identity and sync continue to use Key and Id.</summary>
    public string DisplayId => StoredDisplayId ?? Key;
}

public sealed record BoardCardDetailRecord(
    BoardCardRecord Card,
    IReadOnlyList<BoardCommentRecord> Comments,
    IReadOnlyList<BoardSessionRecord> Sessions,
    IReadOnlyList<BoardAttachmentRecord> Attachments,
    IReadOnlyList<BoardCommitRecord> Commits,
    IReadOnlyList<BoardCommentRecord> Notes)
{
    public IReadOnlyList<BoardCodeLink> CodeLinks { get; init; } = [];
    public IReadOnlyList<BoardLinkedCardRecord> LinkedCards { get; init; } = [];
    public BoardHandoff? PreviousWork { get; init; }
    /// <summary>What the card's own list resolves to when it is an epic card (VIBE-443), else null.</summary>
    public BoardEpicRecord? Epic { get; init; }
    /// <summary>The epic cards that list this card, on any local board.</summary>
    public IReadOnlyList<BoardEpicRecord> InEpics { get; init; } = [];
    /// <summary>The newest research version and the number of versions (VIBE-410); the history is read on demand.</summary>
    public BoardResearchHistory Research { get; init; } = BoardResearchHistory.Empty;
}

/// <summary>A lightweight, current description of a related card, including its board and lane.</summary>
public sealed record BoardLinkedCardRecord(
    string Id, int Number, string Title, string BoardId, string BoardName, string ColumnId, string ColumnName,
    string KeyPrefix = BoardKeys.LegacyPrefix, string? StoredKey = null, string? StoredDisplayId = null,
    string? ProjectPath = null)
{
    public string Key => StoredKey ?? BoardKeys.Format(KeyPrefix, Number);
    public string DisplayId => StoredDisplayId ?? Key;
}

/// <summary>
/// Discussion uses comments. Retained legacy note rows are read in that same stream; new
/// checkpoint writes use Comment. The change kinds are History, written transactionally by
/// the store and excluded from ordinary card reads and agent prompts.
/// </summary>
public static class BoardCommentKinds
{
    public const string Comment = "comment";
    public const string Note = "note";
    public const string Created = "created";
    public const string Change = "change";
    public const string Deleted = "deleted";

    /// <summary>The kinds a caller may post.</summary>
    public static bool IsValid(string? value) => value is Comment or Note;
}

/// <summary>
/// What became of a linked terminal session, read from the Sessions / ChatSummary tables when the
/// host has them. Null fields mean "unknown here", never "did not happen".
/// </summary>
public sealed record BoardSessionOutcomeRecord(string SessionId, DateTime? EndedUtc, int? ExitCode, string? Summary);

public sealed record BoardAuthor(string Kind, string Label, string? Cli, string? SessionId, string? Purpose = null)
{
    // Local MCP provenance only. Never exposed as a terminal session or included in sync.
    internal string? DesktopClientId { get; init; }

    public const string UserKind = "user";
    public const string AgentKind = "agent";
    public const string SystemKind = "system";

    public static BoardAuthor User() => new(UserKind, "You", null, null);
    public static BoardAuthor System(string label = "VibeRails") => new(SystemKind, label, null, null);
    public static BoardAuthor Agent(string label, string? cli, string? sessionId) => new(AgentKind, label, cli, sessionId);

    internal static bool IsGenericAgentLabel(string? label) =>
        string.IsNullOrWhiteSpace(label)
        || string.Equals(label, "Agent", StringComparison.OrdinalIgnoreCase)
        || string.Equals(label, "Agent session", StringComparison.OrdinalIgnoreCase);
}

public sealed record BoardCommentRecord(
    string Id,
    string CardId,
    BoardAuthor Author,
    string Body,
    DateTime CreatedUtc,
    string Kind = BoardCommentKinds.Comment,
    string? Changes = null);

public sealed record BoardSessionRecord(
    string SessionId,
    string CardId,
    string? TabId,
    string Selection,
    string Cli,
    string DisplayName,
    string Origin,
    DateTime CreatedUtc)
{
    public const string LaunchOrigin = "launch";
    public const string AutomationOrigin = "automation";
    public const string McpOrigin = "mcp";
    public const string ManualOrigin = "manual";
    public const string ManagerOrigin = "agent_manager";
    public const string WorkerOrigin = "agent_worker";
    public const string PlanningWorkerOrigin = "agent_worker_planning";
    /// <summary>A discussion explicitly continued as user-authorized implementation work.</summary>
    public const string ChatWorkOrigin = "chat_work";
}

/// <summary>A session's default card link and that card's project; other attachments may also exist.</summary>
public sealed record BoardSessionLink(string SessionId, string CardId, string ProjectPath);

/// <summary>A lightweight card label attached to a recorded session. <see cref="DisplayId"/> is the label shown; <see cref="Key"/> stays the identity; <see cref="ProjectPath"/> is the owning board's project, so launch prompts can stay within the current project.</summary>
public sealed record BoardSessionCard(string SessionId, string CardId, string Key, string Title, string? DisplayId = null, string? ProjectPath = null);

/// <summary>
/// One of a session's card links as the session backup records it (VIBE-51): the card's key and
/// display id, how the link was made (launch, chat, code_review, automation, agent_manager, mcp...)
/// and the picker selection it launched with. No titles, descriptions or paths.
/// </summary>
public sealed record BoardSessionCardLink(string CardKey, string DisplayId, string Origin, string Selection);

public sealed record BoardAttachmentRecord(
    string Id,
    string CardId,
    string Name,
    string MimeType,
    long Bytes,
    string DataUrl,
    DateTime CreatedUtc);

/// <summary>Attachment fields safe to inspect without materializing either the BLOB or legacy data URL.</summary>
public sealed record BoardAttachmentMetadata(
    string Id,
    string CardId,
    string Name,
    string MimeType,
    long Bytes,
    DateTime CreatedUtc);

public sealed record BoardCommitRecord(
    string CardId,
    string Sha,
    string Author,
    string Message,
    DateTime CommittedUtc,
    DateTime LinkedUtc)
{
    public string ShortSha => Sha.Length > 7 ? Sha[..7] : Sha;
}

/// <summary>A commit write receipt with the exact cards affected in that transaction.</summary>
public sealed record BoardCommitLinkResult(BoardCommitRecord Commit, IReadOnlyList<string> CardIds);

/// <summary>
/// <see cref="BoardId"/> picks the board whose default new-card lane (otherwise its left-most lane) takes the card when
/// <see cref="ColumnId"/> is omitted; null means the project's default (first) board.
/// </summary>
public sealed record NewBoardCard(
    string? ColumnId,
    string Title,
    string Description,
    string? Assignee,
    string Priority,
    int? Points,
    IReadOnlyList<string> Tags,
    bool Blocked,
    BaseLlmOptions? BaseLlmOptions = null,
    string Type = BoardCardTypes.Default,
    string? BoardId = null,
    bool Flagged = false,
    string? DisplayId = null,
    IReadOnlyList<string>? LinkedCardIds = null,
    bool AgentMade = false,
    string? AgentMadeBy = null,
    string? AgentMadeSessionId = null,
    string WorkflowMode = BoardWorkflowModes.Manual,
    string? ManagerSelection = null,
    BaseLlmOptions? ManagerBaseLlmOptions = null,
    string? DesktopAppName = null)
{
    /// <summary>The cards picked for a new epic (VIBE-443). They are checked and written into the description as the card is created.</summary>
    public IReadOnlyList<BoardEpicItem>? EpicCards { get; init; }
}

/// <summary>Partial update. Null = leave untouched. <see cref="ClearAssignee"/> / <see cref="ClearPoints"/> express "set to null".</summary>
public sealed record BoardCardPatch(
    string? Title = null,
    string? Description = null,
    string? DescriptionAppend = null,
    string? Assignee = null,
    bool ClearAssignee = false,
    string? Priority = null,
    int? Points = null,
    bool ClearPoints = false,
    IReadOnlyList<string>? Tags = null,
    bool? Blocked = null,
    string? ColumnId = null,
    BaseLlmOptions? BaseLlmOptions = null,
    bool ClearBaseLlmOptions = false,
    string? Type = null,
    bool? Flagged = null,
    string? DisplayId = null,
    string? FlagReason = null,
    string? WorkflowMode = null,
    string? ManagerSelection = null,
    bool ClearManagerSelection = false,
    BaseLlmOptions? ManagerBaseLlmOptions = null,
    bool ClearManagerBaseLlmOptions = false,
    bool ClearGhost = false)
{
    /// <summary>New text around an epic card's list, which stays as it is (VIBE-443). Not with Description or DescriptionAppend.</summary>
    public string? EpicText { get; init; }
    /// <summary>A change to an epic card's list, which leaves the rest of its description alone.</summary>
    public BoardEpicEdit? Epic { get; init; }
}

/// <summary>Stable card workflow values; manager settings remain independent of the worker assignment.</summary>
public static class BoardWorkflowModes
{
    public const string Manual = "manual";
    public const string Agent = "agent";
    public const string Default = Manual;

    public static readonly IReadOnlyList<string> All = [Manual, Agent];

    public static bool IsValid(string? value) => value is Manual or Agent;
}

/// <summary>
/// A card key is <c>PREFIX-n</c>: the project's prefix and the card's number within the project.
/// Every project used to display <see cref="LegacyPrefix"/>, which made VB-1 mean a different card
/// in every repository. A project now takes its prefix from its folder name when its first card is
/// numbered (the store owns that assignment) and keeps it for good; projects that had cards before
/// prefixes existed keep VB, so no existing key ever changes.
/// </summary>
public static class BoardKeys
{
    /// <summary>The prefix every card displayed before projects had their own, and what a card
    /// still displays while its project has no prefix row (its first card was numbered by an
    /// older binary). Never derived for a new project, so it keeps that one meaning.</summary>
    public const string LegacyPrefix = "VB";

    public const int MinPrefixLength = 2;
    public const int MaxPrefixLength = 4;

    /// <summary>Default random middle length for newly generated keys.</summary>
    public const int RandomPartLength = 10;
    /// <summary>Local rollback flag: true generates five-character middles for new keys only.</summary>
    public const string LegacyGenerationEnvironmentVariable = "VIBERAILS_USE_LEGACY_CARD_KEYS";
    private const int LegacyGenerationLength = 5;

    // Reader bounds stay independent of generation and its rollback flag.
    public const int LegacyRandomPartLength = 5;
    public const int MaxStoredKeyLength = 32;
    public const int MaxRandomPartLength = 10;

    private const string RandomLetters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string RandomPartAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    public static string Format(string prefix, int number) =>
        prefix + "-" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// A new card's immutable key: <c>PREFIX-RRRRRRRRRR-n</c>, where the middle part is ten
    /// cryptographically random upper-case letters or digits. The number stays the project's
    /// sequence, so <c>PREFIX-n</c> still finds the card; the random part keeps keys minted on
    /// different machines (a synced board, VB-51) from colliding. The local rollback flag
    /// restores five-character generation without changing existing keys or readers.
    /// </summary>
    public static string NewStoredKey(string prefix, int number)
    {
        var useLegacy = bool.TryParse(Environment.GetEnvironmentVariable(LegacyGenerationEnvironmentVariable), out var enabled)
            && enabled;
        var length = useLegacy ? LegacyGenerationLength : RandomPartLength;
        return prefix + "-" + new string(System.Security.Cryptography.RandomNumberGenerator.GetItems<char>(RandomPartAlphabet, length))
            + "-" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// True when <paramref name="value"/> is a stored key, <c>PREFIX-RRRRR-n</c>, in any case.
    /// <paramref name="key"/> comes back upper-cased, the only form keys are stored in.
    /// </summary>
    public static bool TryParseStored(string? value, out string key)
    {
        // Preserve the old reader exactly, including case/whitespace handling, independently
        // of generation and its rollback flag.
        if (TryParseLegacyStored(value, out key)) return true;
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxStoredKeyLength) return false;
        var first = trimmed.IndexOf('-');
        var last = trimmed.LastIndexOf('-');
        var length = last - first - 1;
        if (first < 1 || length is < 6 or > MaxRandomPartLength) return false;
        foreach (var c in trimmed.AsSpan(first + 1, length))
            if (!char.IsAsciiLetterOrDigit(c)) return false;
        var legacy = string.Concat(trimmed.AsSpan(0, first + 6), trimmed.AsSpan(last));
        if (!TryParseLegacyStored(legacy, out _)) return false;
        key = trimmed.ToUpperInvariant();
        return true;
    }

    private static bool TryParseLegacyStored(string? value, out string key)
    {
        key = "";
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;
        var first = trimmed.IndexOf('-');
        var last = trimmed.LastIndexOf('-');
        if (first < 1 || last - first - 1 != LegacyRandomPartLength)
            return false;
        foreach (var c in trimmed.AsSpan(first + 1, LegacyRandomPartLength))
        {
            if (!char.IsAsciiLetterOrDigit(c))
                return false;
        }
        var legacy = string.Concat(trimmed.AsSpan(0, first + 1), trimmed.AsSpan(last + 1));
        if (!TryParse(legacy, out _, out _))
            return false;
        key = trimmed.ToUpperInvariant();
        return true;
    }

    /// <summary>
    /// True when <paramref name="value"/> looks like a card key: letters and digits, a dash, then a
    /// positive number (<c>VB-12</c>, <c>vr-3</c>, case-insensitive). The prefix comes back
    /// upper-cased; whether it names the caller's project is the store's decision, not the parser's.
    /// </summary>
    public static bool TryParse(string? value, out string prefix, out int number)
    {
        prefix = "";
        number = 0;
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;
        var dash = trimmed.IndexOf('-');
        if (dash < 1 || dash > 8 || dash == trimmed.Length - 1)
            return false;
        var head = trimmed.AsSpan(0, dash);
        if (!char.IsAsciiLetter(head[0]))
            return false;
        foreach (var c in head)
        {
            if (!char.IsAsciiLetterOrDigit(c))
                return false;
        }
        if (!int.TryParse(trimmed.AsSpan(dash + 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out number) || number <= 0)
        {
            number = 0;
            return false;
        }
        prefix = head.ToString().ToUpperInvariant();
        return true;
    }

    public static bool TryParse(string? value, out int number) => TryParse(value, out _, out number);

    /// <summary>
    /// The prefixes a project would like, best first, from its folder name: the initials of the
    /// name's words (split on <c>-</c>, <c>_</c>, <c>.</c>, spaces and camelCase), then the name's
    /// first letters. Each is two to four upper-case ASCII letters; <see cref="LegacyPrefix"/> is
    /// never offered. Empty when the name has fewer than two usable letters, so the caller falls
    /// back to <see cref="RandomPrefix"/>. Accented letters count by their base letter.
    /// </summary>
    public static IReadOnlyList<string> DerivePrefixCandidates(string projectPath)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(projectPath.Trim()));
        var words = SplitWords(name);
        var candidates = new List<string>(2);
        AddCandidate(candidates, string.Concat(words.Select(word => word[0])));
        AddCandidate(candidates, string.Concat(words));
        return candidates;
    }

    /// <summary>Four random upper-case letters, for a name no candidate could serve.</summary>
    public static string RandomPrefix() =>
        new(Random.Shared.GetItems<char>(RandomLetters, MaxPrefixLength));

    private static void AddCandidate(List<string> candidates, string letters)
    {
        if (letters.Length < MinPrefixLength)
            return;
        var candidate = letters.Length > MaxPrefixLength ? letters[..MaxPrefixLength] : letters;
        if (candidate != LegacyPrefix && !candidates.Contains(candidate))
            candidates.Add(candidate);
    }

    /// <summary>The name's words as their upper-case ASCII letters; digits separate nothing but are not letters.</summary>
    private static List<string> SplitWords(string name)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        var previous = '\0';
        foreach (var raw in name.Normalize(System.Text.NormalizationForm.FormD))
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(raw) == System.Globalization.UnicodeCategory.NonSpacingMark)
                continue;
            if (!char.IsAsciiLetterOrDigit(raw))
            {
                Flush();
                previous = '\0';
                continue;
            }
            if (char.IsAsciiLetterUpper(raw) && (char.IsAsciiLetterLower(previous) || char.IsAsciiDigit(previous)))
                Flush();
            if (char.IsAsciiLetter(raw))
                current.Append(char.ToUpperInvariant(raw));
            previous = raw;
        }
        Flush();
        return words;

        void Flush()
        {
            if (current.Length > 0)
                words.Add(current.ToString());
            current.Clear();
        }
    }
}

public static class BoardPriorities
{
    public static readonly IReadOnlyList<string> All = ["critical", "high", "medium", "low"];
    public const string Default = "medium";

    public static bool IsValid(string? value) =>
        value is not null && All.Contains(value, StringComparer.Ordinal);
}

/// <summary>Stable wire/storage values for the kind of work a board card represents.</summary>
public static class BoardCardTypes
{
    public const string Task = "task";
    public const string Bug = "bug";
    public const string Feature = "feature";
    public const string ResearchSpike = "research-spike";
    public const string Chore = "chore";
    public const string Default = Task;

    public static readonly IReadOnlyList<string> All = [Task, Bug, Feature, ResearchSpike, Chore];

    public static bool IsValid(string? value) =>
        value is not null && All.Contains(value, StringComparer.Ordinal);

    public static string Label(string? value) => value switch
    {
        Bug => "Bug",
        Feature => "Feature",
        ResearchSpike => "Research spike",
        Chore => "Chore / tech debt",
        _ => "Task"
    };
}

public static class BoardCardLimits
{
    public const int MaxDescriptionLength = 100_000;
}
