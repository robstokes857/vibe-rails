using VibeRails.DTOs;

namespace VibeRails.DB;

public interface ISessionArchiveReader
{
    /// <summary>Persists an explicit upload request without clearing any prior export evidence.</summary>
    Task<bool> QueueSessionShareUploadAsync(string sessionId, string keyFingerprint, DateTime requestedUtc, CancellationToken cancellationToken);

    /// <summary>Ensures a server-requested upload exists, preserving retry backoff when already pending.</summary>
    Task<bool> EnsureSessionShareUploadAsync(string sessionId, string keyFingerprint, DateTime requestedUtc, CancellationToken cancellationToken);

    /// <summary>
    /// Next completed shared session for this destination, including previously exported sessions.
    /// <paramref name="keyFingerprints"/> is the key in use followed by earlier keys proven to be the same
    /// hosted account (VIBE-377); a request pinned to any of them is this destination's work.
    /// </summary>
    Task<UnexportedSessionRef?> GetNextSharedSessionAsync(IReadOnlyList<string> keyFingerprints, DateTime nowUtc, CancellationToken cancellationToken);

    /// <summary>Checks completion, pending work and the explicit share's destination (that account's keys) before any payload is sent.</summary>
    Task<bool> CanExportSessionToKeyAsync(string sessionId, IReadOnlyList<string> keyFingerprints, CancellationToken cancellationToken);

    /// <summary>Atomically saves archive evidence and completes only share requests of the account that received it.</summary>
    Task<bool> AcknowledgeSessionExportAsync(IReadOnlyList<string> keyFingerprints, string sessionId, DateTime exportedUtc,
        string? proxyCoverage, long? proxyMaxRowId, CancellationToken cancellationToken);

    /// <summary>
    /// Oldest ended session whose independent data-export acknowledgement is absent, that the
    /// automatic upload has not decided to skip, and whose retry backoff (if any) has elapsed,
    /// together with its recorded attempt count and where it started.
    /// </summary>
    Task<UnexportedSessionRef?> GetOldestUnexportedSessionAsync(DateTime endedBeforeUtc, DateTime nowUtc, CancellationToken cancellationToken);

    /// <summary>
    /// Records that the automatic upload will not send this session (VIBE-388), which takes it out
    /// of the ordinary queue and keeps the seven-day window for unbacked proxy exchanges. Never sets
    /// ExportedUTC, and never affects an explicit share. False when the session is not ended, is
    /// already exported, or was already skipped.
    /// </summary>
    Task<bool> MarkSessionExportSkippedAsync(string sessionId, DateTime skippedUtc, CancellationToken cancellationToken);

    /// <summary>
    /// Records one failed attempt and defers the next until <paramref name="nextAttemptUtc"/>.
    /// Never marks the session exported: an undelivered session stays undelivered, it just
    /// stops holding the head of the queue while it backs off.
    /// </summary>
    Task<bool> DeferSessionExportAsync(string sessionId, DateTime nextAttemptUtc, CancellationToken cancellationToken);

    /// <summary>Streams one complete session envelope from a consistent read snapshot.</summary>
    Task<SessionDataExportDescriptor?> WriteSessionExportAsync(string sessionId, Stream destination, CancellationToken cancellationToken);

    /// <summary>True while a spool file for this session is still worth keeping.</summary>
    Task<bool> SessionAwaitsExportAsync(string sessionId, CancellationToken cancellationToken);

    /// <summary>
    /// Sets ExportedUTC once; does not touch the transcript Processed flag. <paramref name="proxyCoverage"/>
    /// is the acknowledged envelope's proxyCoverage.status and <paramref name="proxyMaxRowId"/> the
    /// largest proxy rowid that envelope contained; together they are the ONLY evidence retention
    /// will accept that a given proxy exchange was actually backed up. ExportedUTC alone never was:
    /// a v1 envelope carries no proxy data at all, a v2 envelope whose proxy read failed is still
    /// acknowledged with status "unavailable", and an exchange the proxy's write queue lands after
    /// the snapshot keeps the earlier CreatedUTC it was queued with. Pass null when unknown.
    /// </summary>
    Task<bool> MarkSessionExportedAsync(string sessionId, DateTime exportedUtc, string? proxyCoverage,
        long? proxyMaxRowId, CancellationToken cancellationToken);
}
