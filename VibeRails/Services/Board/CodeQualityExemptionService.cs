using VibeRails.DB;
using VibeRails.Services.AgentTools;

namespace VibeRails.Services.Board;

/// <summary>Resolves the same explicitly scoped exemptions for lane checks, previews and Git Guard.</summary>
public sealed class CodeQualityExemptionService(IServiceProvider services)
{
    /// <summary>
    /// Explicit checks supply their project/card. Hooks use the inherited session's card only when
    /// the checked repository is that card's project or the session's recorded checkout
    /// (<see cref="BoardSessionCommitLinker.FindLinkForRepositoryAsync"/>; a session attached to cards of
    /// several projects uses its card of this one). No card is inferred from a branch name,
    /// commit-message text or another active terminal.
    /// </summary>
    public async Task<IReadOnlyList<CodeAnalyzerIgnoredFile>> GetRulesAsync(string repositoryPath,
        CancellationToken cancellationToken, string? projectPath = null, string? cardId = null)
    {
        // Lazy: merely constructing a hook must not open board.db or depend on its health.
        var store = services.GetRequiredService<IBoardStore>();
        var repository = BoardPaths.NormalizeProjectPath(repositoryPath);
        if (projectPath is null)
        {
            projectPath = repository;
            var session = Environment.GetEnvironmentVariable(LocalToolApiContext.CurrentSessionIdVariable)?.Trim();
            if (!string.IsNullOrEmpty(session)
                && await BoardSessionCommitLinker.FindLinkForRepositoryAsync(store, session, repository, cancellationToken) is { } link)
            {
                projectPath = link.ProjectPath;
                cardId = link.CardId;
            }
        }
        return (await store.GetCodeQualityExemptionsAsync(projectPath, cardId, cancellationToken))
            .Select(entry => entry.ToIgnoreRule()).ToList();
    }
}
