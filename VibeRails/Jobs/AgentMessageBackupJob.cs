using VibeRails.DB;
using VibeRails.Services;
using VibeRails.Services.Backups;

namespace VibeRails.Jobs;

/// <summary>Drain just the user's private agent message archive while a root backend is open.</summary>
public sealed class AgentMessageBackupJob(ILogger<AgentMessageBackupJob> logger, ISystemResourceService resources,
    CompleteBackupService backups, IAgentMessageStore messages) : JobBase(logger, resources)
{
    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);
    protected override Task ExecuteJob(CancellationToken cancellationToken) =>
        backups.TickAgentMessagesAsync(messages, cancellationToken);
}
