using VibeRails.Services;
using VibeRails.Services.Decoys;

namespace VibeRails.Jobs;

/// <summary>
/// Removes decoy credential files (VIBE-399) that no running session holds, while a root backend is
/// open. A session's own end removes its set; this covers a tab that crashed or was killed, whose
/// lease the operating system released. Runs whether or not the setting is on, so turning it off
/// clears what is left once the sessions using it end.
/// </summary>
public sealed class DecoyCleanupJob(
    ILogger<DecoyCleanupJob> logger,
    ISystemResourceService resources,
    IDecoyService decoys) : JobBase(logger, resources)
{
    protected override TimeSpan Interval => TimeSpan.FromMinutes(2);
    protected override Task ExecuteJob(CancellationToken cancellationToken) => decoys.CleanupAsync(cancellationToken);
}
