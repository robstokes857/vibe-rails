using System.Text.RegularExpressions;
using VibeRails.Services.BertV2;

namespace VibeRails.Services.Board;

/// <summary>Shared read-only local Board retrieval for the UI and MCP.</summary>
public sealed partial class BoardSearchService(ISearchIndexStore store, Func<IBertV2BgeEmbedder> embedder,
    ILogger<BoardSearchService> logger, Func<ISearchReranker?>? reranker = null)
{
    internal const int MaxCandidatesPerRanking = 500;
    private static readonly SemaphoreSlim QueryModel = new(1, 1);
    private static readonly SemaphoreSlim RerankModel = new(1, 1);
    public BoardSearchService(ISearchIndexStore store, IBertV2BgeEmbedder embedder, ILogger<BoardSearchService> logger)
        : this(store, () => embedder, logger) { }

    public static BoardSearchService Create(IServiceProvider services) => new(
        services.GetRequiredService<ISearchIndexStore>(), () => services.GetRequiredService<IBertV2BgeEmbedder>(),
        services.GetRequiredService<ILogger<BoardSearchService>>(), () => services.GetService<ISearchReranker>());

    /// <summary>Embeds a search query, or returns null (logged) when the model is unavailable.</summary>
    public async Task<float[]?> EmbedQueryAsync(string query, CancellationToken ct = default)
    {
        await QueryModel.WaitAsync(ct);
        try { return embedder().GenerateEmbedding(query); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Board search model unavailable; using keywords");
            return null;
        }
        finally { QueryModel.Release(); }
    }

    /// <summary>Searches indexed local cards, filtering project eligibility before ranking and limits.</summary>
    /// <param name="queryEmbedding">An embedding of this query the caller already computed, so the model runs once.</param>
    /// <param name="rerank">
    /// Rescore the top hybrid matches with the local re-ranking model when it is installed (VIBE-257).
    /// Agent recall opts in; search-as-you-type and link pickers keep the cheaper hybrid order.
    /// </param>
    public async Task<IReadOnlyList<BoardSearchHit>> SearchAsync(string currentProjectPath, string query,
        int count = 50, string? excludeCardId = null, CancellationToken ct = default,
        IReadOnlyCollection<string>? excludedCardIds = null, string? projectScope = null, bool exactOnly = false,
        float[]? queryEmbedding = null, BoardSearchFilters? filters = null, bool rerank = false)
    {
        query = (query ?? "").Trim();
        if (query.Length > 1000) throw new BoardValidationException("Card search must be at most 1000 characters.");
        count = Math.Clamp(count, 1, 50);
        var assignee = BoardService.NormalizeAssignee(filters?.Assignee);
        var type = BoardService.NormalizeCardType(filters?.Type);
        var priority = BoardService.NormalizePriority(filters?.Priority);
        var origin = BoardService.NormalizeCardOrigin(filters?.Origin);
        var excluded = excludedCardIds?.ToHashSet(StringComparer.Ordinal) ?? [];
        if (excludeCardId is not null) excluded.Add(excludeCardId);
        var words = Words().Matches(query).Select(match => match.Value).Where(word => word.Length > 1 && !StopWords.Contains(word))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        float[]? vector = null;
        ct.ThrowIfCancellationRequested();
        if (!exactOnly && query.Length > 0 && !BoardKeys.TryParseStored(query, out _) && !query.StartsWith("card_", StringComparison.Ordinal))
            vector = queryEmbedding ?? await EmbedQueryAsync(query, ct);
        bool Eligible(string? key, string cardType, string cardPriority, string? ghostReason,
            bool agent, bool remote, bool jira, bool ado) =>
            (assignee is null || BoardSelection.TryParse(key, out var assigned)
                && string.Equals(assigned!.Key, assignee, StringComparison.OrdinalIgnoreCase))
            && (type is null || cardType == type)
            && (priority is null || cardPriority == priority)
            && (filters?.Ghost is not bool ghost || (ghostReason is not null) == ghost)
            && origin switch
            {
                null => true,
                "agent" => agent,
                "human" => !agent && !jira && !ado && !remote,
                "remote" => remote,
                "jira" => jira,
                "ado" => ado,
                _ => false
            };

        var candidates = new List<Candidate>();
        // SQL groups by card and applies filters before taking each ranking's bounded shortlist.
        foreach (var match in store.Search("board", query, vector, MaxCandidatesPerRanking, projectScope, excluded,
            identityOnly: exactOnly && query.Length > 0, ct: ct,
            boardFilter: assignee is null && type is null && priority is null && origin is null && filters?.Ghost is null ? null : Eligible))
        {
            ct.ThrowIfCancellationRequested();
            var document = match.Document.Board!;
            var current = SameProject(document.ProjectPath, currentProjectPath);
            var exact = Exact(document, query, current);
            if (exactOnly && (exact == 0 || !current && !BoardKeys.TryParseStored(query, out _))) continue;
            if (query.Length > 0 && exact == 0 && match.Lexical == 0 && match.Semantic == 0) continue;
            var hit = new BoardSearchHit(document.Id, document.Key, document.DisplayId, document.Title,
                document.BoardId, document.BoardName, document.ColumnId, document.ColumnName, document.ProjectPath,
                current, Snippet(match.Text, words), exact > 0 ? "exact" : match.Lexical > 0 && match.Semantic > 0 ? "keyword+semantic"
                    : match.Lexical > 0 ? "keyword" : match.Semantic > 0 ? "semantic" : "recent", 0,
                document.Type, document.Priority, document.Assignee, document.Blocked, document.Flagged)
                { GhostReason = document.GhostReason };
            candidates.Add(new(hit, exact, match.Lexical, match.Semantic, document.UpdatedUtc, document.Title + "\n" + match.Text));
        }

        // Weight semantic evidence by its similarity, then give local matches a bounded
        // preference. A weak local match must not hide a much stronger foreign match.
        // Equal relevance shares a rank, independent of arbitrary immutable card IDs.
        var fused = new Dictionary<string, double>(StringComparer.Ordinal);
        var maximumLexical = Math.Max(1, candidates.Select(candidate => candidate.Lexical).DefaultIfEmpty(0).Max());
        foreach (var semanticRanking in new[] { false, true })
        {
            var rank = 0;
            var position = 0;
            double? previous = null;
            var ranking = candidates.Where(candidate => (semanticRanking ? candidate.Semantic : candidate.Lexical) > 0)
                .OrderByDescending(candidate => semanticRanking ? candidate.Semantic : candidate.Lexical);
            foreach (var candidate in ranking)
            {
                position++;
                var relevance = semanticRanking ? candidate.Semantic : candidate.Lexical;
                if (previous != relevance) rank = position;
                previous = relevance;
                var weight = semanticRanking ? candidate.Semantic : candidate.Lexical / maximumLexical;
                fused[candidate.Hit.Id] = fused.GetValueOrDefault(candidate.Hit.Id) + weight / (60 + rank);
            }
        }
        double Score(Candidate candidate) => fused.GetValueOrDefault(candidate.Hit.Id) * (candidate.Hit.IsCurrentProject ? 1.1 : 1);
        IReadOnlyList<Candidate> ordered = candidates.OrderByDescending(candidate => candidate.Exact)
            .ThenByDescending(candidate => candidate.Exact == 1 && candidate.Hit.IsCurrentProject)
            .ThenByDescending(Score)
            .ThenByDescending(candidate => candidate.Hit.IsCurrentProject)
            .ThenByDescending(candidate => candidate.UpdatedUtc).ThenBy(candidate => candidate.Hit.Id).ToArray();
        if (rerank && query.Length > 0 && reranker is not null)
        {
            // Exact identities keep precedence; the re-ranker reorders only relevance matches and keeps
            // the bounded current-repository preference.
            var exactCount = ordered.TakeWhile(candidate => candidate.Exact > 0).Count();
            ISearchReranker? model = null;
            try { model = reranker(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Search re-ranker unavailable; keeping hybrid order"); }
            if (model is not null)
            {
                await RerankModel.WaitAsync(ct);
                try
                {
                    ordered = ordered.Take(exactCount).Concat(SearchReranking.Apply(model, query, ordered.Skip(exactCount).ToArray(),
                        candidate => candidate.Passage, logger, candidate => candidate.Hit.IsCurrentProject ? 1.1 : 1)).ToArray();
                }
                finally { RerankModel.Release(); }
            }
        }
        return ordered.Take(count).Select(candidate => candidate.Hit with { Score = Score(candidate) + candidate.Exact }).ToArray();
    }

    private static int Exact(BoardSearchDocument document, string query, bool current)
    {
        if (query.Length == 0) return 0;
        if (string.Equals(document.Id, query, StringComparison.OrdinalIgnoreCase)
            || BoardKeys.TryParseStored(document.Key, out _) && string.Equals(document.Key, query, StringComparison.OrdinalIgnoreCase)) return 2;
        if (string.Equals(document.Key, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(document.DisplayId, query, StringComparison.OrdinalIgnoreCase)) return 1;
        return current && (string.Equals(BoardKeys.Format(document.KeyPrefix, document.Number), query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(BoardKeys.Format(BoardKeys.LegacyPrefix, document.Number), query, StringComparison.OrdinalIgnoreCase)) ? 1 : 0;
    }

    private static double TextScore(string text, string query, string[] words) =>
        (text.Contains(query, StringComparison.OrdinalIgnoreCase) ? 3 : 0)
        + words.Count(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static bool SameProject(string left, string right) => string.Equals(
        BoardPaths.NormalizeProjectPath(left), BoardPaths.NormalizeProjectPath(right), BoardPaths.ProjectPathComparison);

    private static string Snippet(string text, string[] words)
    {
        var first = words.Select(word => text.IndexOf(word, StringComparison.OrdinalIgnoreCase)).Where(index => index >= 0).DefaultIfEmpty(-1).Min();
        // A paraphrase may have no literal anchor. Show both ends of the matched chunk,
        // including its tail, rather than always clipping a deep-source match out of view.
        if (first < 0 && text.Length > 260) return text[..100] + " … " + text[^155..];
        first = Math.Max(0, first);
        var start = Math.Max(0, first - 70);
        var length = Math.Min(260, text.Length - start);
        return (start > 0 ? "…" : "") + text.Substring(start, length) + (start + length < text.Length ? "…" : "");
    }

    private sealed record Candidate(BoardSearchHit Hit, int Exact, double Lexical, double Semantic, DateTime UpdatedUtc, string Passage);
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
        { "the", "card", "cards", "where", "what", "that", "this", "about", "with", "did", "was", "for", "how", "have", "from", "and", "are", "can", "to", "of" };
    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Words();
}
