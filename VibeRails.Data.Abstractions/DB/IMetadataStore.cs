using VibeRails.DTOs;

namespace VibeRails.DB;

public interface IMetadataStore
{
    /// <summary>Previously seen local roots from cached project detection, sessions and sandboxes; never scans disk.</summary>
    Task<IReadOnlyList<string>> GetKnownProjectPathsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Local roots with the last time each was used, newest first: every cached project
    /// detection and the working directories of the most recent sessions. Paths are as stored,
    /// so one folder can appear under several spellings; never scans disk. Read-only.
    /// </summary>
    Task<IReadOnlyList<(string Path, DateTime LastUsedUtc)>> GetRecentProjectUsesAsync(CancellationToken cancellationToken = default);

    Task<string> GetProjectDisplayNameAsync(string path, CancellationToken cancellationToken = default);

    Task<bool> UpdateLatestProjectDisplayNameAsync(string path, string projectDisplayName, CancellationToken cancellationToken = default);

    Task<string?> GetAgentCustomNameAsync(string path, CancellationToken cancellationToken = default);

    Task SetAgentCustomNameAsync(string path, string customName, CancellationToken cancellationToken = default);

    Task<string?> GetProjectCacheValueAsync(string projectPath, string key, CancellationToken cancellationToken = default);

    Task SetProjectCacheValueAsync(string projectPath, string key, string value, CancellationToken cancellationToken = default);

    Task<Dictionary<string, string>> GetAllProjectCacheAsync(string projectPath, CancellationToken cancellationToken = default);

    Task RemoveProjectCacheValueAsync(string projectPath, string key, CancellationToken cancellationToken = default);

    Task<string?> GetGlobalCacheValueAsync(string key, CancellationToken cancellationToken = default);

    Task SetGlobalCacheValueAsync(string key, string value, CancellationToken cancellationToken = default);

    Task<Dictionary<string, string>> GetAllGlobalCacheAsync(CancellationToken cancellationToken = default);

    Task RemoveGlobalCacheValueAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically saves or removes the global LLM-picker document and applies
    /// Environment visibility changes in the same storage transaction.
    /// </summary>
    Task SaveLlmPickerStateAsync(
        string cacheKey,
        string? preferenceJson,
        IReadOnlyDictionary<int, bool> environmentHidden,
        CancellationToken cancellationToken = default);
}
