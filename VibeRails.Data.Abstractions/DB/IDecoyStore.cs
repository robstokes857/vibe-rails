namespace VibeRails.DB;

/// <summary>
/// One random value planted in a decoy file. <paramref name="Marker"/> is letters and digits only,
/// so it appears verbatim in any JSON request or staged file that carries the file's contents.
/// </summary>
public sealed record DecoyMarker(string RelativePath, string Kind, string Marker);

/// <summary>
/// A decoy credential directory VibeRails planted (VIBE-399). <paramref name="RootPath"/> is the
/// directory it was planted in (a session's working directory, or the sandbox base beside a clone);
/// <paramref name="Directory"/> is the absolute path of the decoy directory itself.
/// <paramref name="RemovedUTC"/> is set once the service retires the set. The markers stay on record after
/// that: a value copied into a real file outlives the file it came from.
/// </summary>
public sealed record DecoyBait(
    string Id,
    string RootPath,
    string Directory,
    DateTime CreatedUTC,
    DateTime? RemovedUTC,
    IReadOnlyList<DecoyMarker> Markers)
{
    /// <summary>The decoy directory's own name, which a tool call names when it opens the decoy.</summary>
    public string DirectoryName => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Directory));
}

/// <summary>
/// What the local tool hook or proxy observed. <paramref name="Evidence"/> is one of <c>content_in_tool_result</c>,
/// <c>content_in_tool_call</c>, <c>content_in_request</c>, <c>path_in_tool_call</c> or <c>local_tool_result</c>.
/// <paramref name="DedupeKey"/> keeps one alert per tool call while the CLI resends its history.
/// </summary>
public sealed record DecoyAlert(
    string Id,
    string DedupeKey,
    string BaitId,
    string RelativePath,
    string Evidence,
    string? SessionId,
    string Provider,
    string? UpstreamHost,
    int StatusCode,
    string? ToolName,
    string? ToolInput,
    string? LastUserPrompt,
    DateTime CreatedUTC);

/// <summary>Decoy credential directories, their markers and the alerts raised for them, in state.db.</summary>
public interface IDecoyStore
{
    /// <summary>Records a planted decoy directory and its markers in one transaction.</summary>
    Task AddBaitAsync(DecoyBait bait, CancellationToken ct = default);

    /// <summary>
    /// Lists recorded decoys, newest first. Without <paramref name="includeRemoved"/> only decoys whose
    /// files are still planted. A database without the decoy tables reads as empty.
    /// </summary>
    Task<IReadOnlyList<DecoyBait>> ListBaitsAsync(bool includeRemoved, CancellationToken ct = default);

    /// <summary>High-water mark of the append-only marker log, or zero before the first marker.</summary>
    Task<long> MarkerVersionAsync(CancellationToken ct = default);

    /// <summary>Records the retirement of a decoy set. Its markers stay on record.</summary>
    Task MarkRemovedAsync(string baitId, DateTime removedUtc, CancellationToken ct = default);

    /// <summary>Saves an alert unless one with the same dedupe key exists. True when it is new.</summary>
    Task<bool> TryAddAlertAsync(DecoyAlert alert, CancellationToken ct = default);

    /// <summary>The most recent alerts, newest first.</summary>
    Task<IReadOnlyList<DecoyAlert>> ListAlertsAsync(int limit, CancellationToken ct = default);
}
