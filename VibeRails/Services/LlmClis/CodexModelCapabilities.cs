using System.Text.Json;
using VibeRails.Data.Sqlite;
using VibeRails.Utils;

namespace VibeRails.Services.LlmClis;

// A picker refresh updates launch validation immediately. A cold launch or a separate stdio
// process can read the same validated snapshot without making a network call.
internal sealed class CodexSpeedCatalog(Func<string?> readCache, TimeProvider clock)
{
    private readonly object sync = new();
    private IReadOnlyDictionary<string, string[]?>? models;
    private ModelCatalogSnapshot? current;
    private DateTimeOffset nextRead;

    internal void Apply(ModelCatalogSnapshot snapshot)
    {
        lock (sync)
        {
            if (snapshot.Revision < current?.Revision) return;
            models = snapshot.Models.Where(m => m.Cli == "codex")
                .ToDictionary(m => m.Value, m => m.Speeds?.ToArray(), StringComparer.Ordinal);
            current = snapshot;
            nextRead = clock.GetUtcNow().AddSeconds(5);
        }
    }

    // Launch validation can learn about a newer revision from another process while the
    // picker still has its one-minute memory entry. Return the names and rules together.
    internal ModelCatalogSnapshot? Newest(ModelCatalogSnapshot? candidate)
    {
        lock (sync)
            return current?.Revision > (candidate?.Revision ?? 0) ? current : candidate;
    }

    internal IReadOnlyDictionary<string, string[]?>? Current()
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (now < nextRead) return models;
            nextRead = now.AddSeconds(5);
            try
            {
                if (ModelCatalogClient.ReadCached(readCache(), now)?.Snapshot is { } snapshot && snapshot.Revision > (current?.Revision ?? 0))
                    Apply(snapshot);
            }
            catch (Exception) { /* Unavailable cache: keep the last good rules or the embedded fallback. */ }
            return models;
        }
    }

    // Exact IDs win. A saved case variant must not bypass an explicit restriction
    // via the case-insensitive bundled table. Ambiguous aliases get Default only.
    internal string[]? ForModel(string id)
    {
        var entries = Current();
        if (entries is null) return null;
        if (entries.TryGetValue(id, out var exact)) return exact;
        string[]? match = null;
        var found = false;
        foreach (var (model, tiers) in entries)
        {
            if (!model.Equals(id, StringComparison.OrdinalIgnoreCase)) continue;
            if (found) return [];
            found = true; // A model inheriting bundled defaults still counts as a match.
            match = tiers;
        }
        return match;
    }
}

// The browser imports the same JSON that is embedded here for AOT and stdio launches.
internal static class CodexModelCapabilities
{
    private sealed record Capability(string[] Speeds, string[] Efforts);
    private static readonly IReadOnlyDictionary<string, Capability> Catalog = Load();
    internal static readonly CodexSpeedCatalog LaunchSpeeds = new(
        () => SqliteStorage.ReadGlobalCacheValue(PathConstants.GetStateFilePath(), ModelCatalogClient.CacheKey), TimeProvider.System);

    public static IEnumerable<string> Models => LaunchSpeeds.Current()?.Keys ?? Catalog.Keys;

    public static bool SupportsSpeed(string? model, string speed, CodexSpeedCatalog? speeds = null)
    {
        if (speed is not ("fast" or "ultrafast") || string.IsNullOrWhiteSpace(model)) return false;
        var key = model.Trim();
        var tiers = (speeds ?? LaunchSpeeds).ForModel(key) ?? Catalog.GetValueOrDefault(key)?.Speeds;
        return tiers?.Contains(speed) == true;
    }

    public static IEnumerable<string> Efforts(string model) => Catalog.GetValueOrDefault(model)?.Efforts ??
        new[] { "minimal", "low", "medium", "high", "xhigh", "max", "ultra" }.Where(e => NormalizeEffort(model, e) == e);

    public static string NormalizeEffort(string? model, string effort)
    {
        if (Catalog.TryGetValue(model?.Trim() ?? "", out var capability))
        {
            if (effort == "minimal") return capability.Efforts[0];
            if (effort == "ultra" && !capability.Efforts.Contains(effort)) return capability.Efforts[^1];
        }
        return string.Equals(model?.Trim(), "gpt-5.5", StringComparison.OrdinalIgnoreCase) && effort == "max"
            ? "xhigh" : effort;
    }

    private static IReadOnlyDictionary<string, Capability> Load()
    {
        using var stream = typeof(CodexModelCapabilities).Assembly.GetManifestResourceStream("CodexModelCapabilities.json")
            ?? throw new InvalidOperationException("The Codex model capability resource is missing.");
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.EnumerateObject().ToDictionary(entry => entry.Name,
            entry => new Capability(
                entry.Value.GetProperty("speeds").EnumerateArray().Select(value => value.GetString()!).ToArray(),
                entry.Value.GetProperty("efforts").EnumerateArray().Select(value => value.GetString()!).ToArray()),
            StringComparer.OrdinalIgnoreCase);
    }
}
