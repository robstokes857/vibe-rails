namespace VibeRails.DB;

/// <summary>Launch and title metadata only. Open rows still need a local liveness check.</summary>
public sealed record AgentSessionCandidate(string SessionId, string Cli, string AgentName, string Repository,
    string Title, string? Summary);

/// <summary>Attribution for one terminal without reading a title, summary or recording.</summary>
public sealed record AgentIdentity(string AgentName, string Cli);

/// <summary>The local user's terminal agents across projects. No Board link or recording access required.</summary>
public interface IAgentSessionStore
{
    /// <summary>Looks up the immutable launch labels for a known terminal.</summary>
    Task<AgentIdentity?> GetIdentityAsync(string sessionId, CancellationToken ct);

    /// <summary>Read the recorded terminal owner when a root cannot see its local handle.</summary>
    Task<int?> GetOwnerPidAsync(string sessionId, CancellationToken ct);

    /// <summary>Reads open candidates with the summary for the current title generation, if any.</summary>
    Task<IReadOnlyList<AgentSessionCandidate>> GetOpenAsync(CancellationToken ct);
}
