using VibeRails.Services;
using VibeRails.Services.Backups;

namespace VibeRails.Jobs;

/// <summary>Deliver new journal entries and read positions while a root backend is open.</summary>
public sealed class AgentMessageBackupJob(ILogger<AgentMessageBackupJob> logger, ISystemResourceService resources,
    AgentMessagePublisher publisher) : JobBase(logger, resources)
{
    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);
    protected override Task ExecuteJob(CancellationToken cancellationToken) =>
        publisher.TickAsync(cancellationToken);
}
