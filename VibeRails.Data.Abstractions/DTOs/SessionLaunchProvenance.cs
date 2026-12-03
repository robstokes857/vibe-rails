namespace VibeRails.DTOs;

/// <summary>Recorded launch context for one archived session; no records means unknown origin.</summary>
public sealed record SessionLaunchProvenance(int SchemaVersion, string SessionId,
    IReadOnlyList<SessionLaunchReference> Records);

/// <summary>
/// An explicit run-to-session relationship. Fields come from the run's saved snapshot,
/// not current definitions, prompt matching or assumptions about who initiated a run.
/// TriggerKind retains the source's vocabulary (launch strings or JobTriggerKind names).
/// </summary>
public sealed record SessionLaunchReference(string Source, string RunId, string SessionId,
    string DefinitionType, string DefinitionId, string DefinitionName, string TriggerKind,
    string TriggerKey, string? Purpose)
{
    /// <summary>
    /// How the run records this session, in fixed order: <c>main</c> (the run's session),
    /// <c>terminal</c> (a legacy workflow shell recording) and/or <c>action</c> (a legacy action's recording).
    /// </summary>
    public IReadOnlyList<string> Relationships { get; init; } = [];
    public long? DefinitionRevision { get; init; }
    public string? BindingId { get; init; }
    public string? SessionOrigin { get; init; }
    public string? BoardId { get; init; }
    public string? CardId { get; init; }
    public string? CardKey { get; init; }
    public string? LaneEntryId { get; init; }
    public string? SourceRunId { get; init; }
    public string? SourceSessionId { get; init; }
    public string? BaseCommit { get; init; }
    public string? HeadCommit { get; init; }
    public string? StagedTree { get; init; }
}
