namespace VibeRails.DTOs;

/// <summary>
/// Small result returned after the repository has streamed an envelope. Large log/input payloads
/// are never materialized as an object graph.
/// </summary>
/// <param name="ProxyCoverage">
/// The proxyCoverage.status actually written into this envelope ("included", "empty" or
/// "unavailable"), or null when it is not known -- notably for a frozen spool rediscovered from a
/// previous process. Retention treats anything other than "included" as no proof that the
/// session's proxy exchanges were backed up, and therefore never prunes them.
/// </param>
/// <param name="ProxyMaxRowId">
/// The largest proxy rowid inside an "included" snapshot, or null. Together with
/// <paramref name="ProxyCoverage"/> it bounds what retention may prune: an exchange written after
/// the snapshot has a larger rowid and was never uploaded, whatever its CreatedUTC says.
/// </param>
public static class SessionEnvelopeSchema
{
    /// <summary>
    /// The session envelope version this build writes. 2 added proxy exchanges; 3 adds the
    /// top-level "start" (where the session started, <see cref="VibeRails.DB.SessionStart"/>).
    /// Frozen spools of earlier versions keep uploading unchanged.
    /// </summary>
    public const int Current = 3;

    /// <summary>Version 2 and later can carry proxy exchanges.</summary>
    public const int FirstWithProxyExchanges = 2;
}

public sealed record SessionDataExportDescriptor(
    int SchemaVersion,
    string Kind,
    Guid SourceId,
    string? ProxyCoverage = null,
    long? ProxyMaxRowId = null);

/// <summary>
/// One session the drain job may attempt, with the number of attempts already recorded against it.
/// The count travels with the selection so a failure can be persisted as a single UPDATE.
/// <paramref name="StartSource"/> (<c>Sessions.StartSource</c>, null when not recorded) and
/// <paramref name="Cli"/> come with the ordinary queue's selection so the drain job can decide
/// whether to upload it; a share's selection leaves them null because a share always uploads.
/// </summary>
public sealed record UnexportedSessionRef(string SessionId, int Attempts, string? StartSource = null, string? Cli = null);
