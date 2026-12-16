namespace VibeRails.DB;

/// <summary>Launch and title metadata only. Open rows still need a local liveness check.</summary>
public sealed record AgentSessionCandidate(string SessionId, string Cli, string AgentName, string Repository,
    string Title, string? Summary, bool McpSeen);

/// <summary>The local user's terminal agents across projects. No Board link or recording access required.</summary>
public interface IAgentSessionStore
{
    /// <summary>Records a launch label separately from generated names and input previews.</summary>
    Task RecordLaunchAsync(string sessionId, string agentName, string repository, string tabTitle, CancellationToken ct);

    /// <summary>Once connected, require a live stdio connection even if the underlying shell stays open.</summary>
    Task MarkConnectedAsync(string sessionId, CancellationToken ct);

    /// <summary>Reads open candidates with the summary for the current title generation, if any.</summary>
    Task<IReadOnlyList<AgentSessionCandidate>> GetOpenAsync(CancellationToken ct);
}
