namespace VibeRails.DB;

/// <summary>Only invocation metadata. The session is the terminal ID, never an MCP session token.</summary>
public sealed record McpInvocation(DateTime StartedUtc, double DurationMs, string ToolName, string Outcome,
    string Transport, string? SessionId, string? AgentName, string? Cli);

/// <summary>Calls grouped over a half-open UTC time window.</summary>
public sealed record McpUsageCount(string ToolName, string Outcome, string Transport, string? SessionId,
    string? AgentName, string? Cli, long Calls);

/// <summary>Per-user MCP usage. No dependency on session recording, Board storage or the proxy.</summary>
public interface IMcpUsageStore
{
    /// <summary>Commits a batch atomically on the background writer.</summary>
    void Append(IReadOnlyList<McpInvocation> calls);

    /// <summary>Counts calls from the inclusive start up to the exclusive end, grouped by tool and caller.</summary>
    IReadOnlyList<McpUsageCount> GetCounts(DateTime startUtc, DateTime endUtc);
}
