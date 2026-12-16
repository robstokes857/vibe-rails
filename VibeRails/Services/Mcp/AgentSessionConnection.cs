using Microsoft.Extensions.Hosting;
using Serilog;
using VibeRails.DB;
using VibeRails.Services.AgentTools;
using VibeRails.Services.Mcp.Tools;
using VibeRails.Services.Terminal;

namespace VibeRails.Services.Mcp;

/// <summary>
/// An interactive CLI can exit to a still-open shell. After its first stdio connection, the last
/// disconnect removes that agent until it reconnects. Concurrent connections share the marker.
/// </summary>
internal sealed class AgentSessionConnection(AgentCaller caller, IAgentMessageStore? messages = null) : IHostedService, IDisposable
{
    private Mutex? connection;
    private Mutex? inbox;
    internal string? SessionId => connection is null ? null : caller.SessionId;
    internal string? InboxId => inbox is not null && SessionId is { } id && AgentSessionPresence.IsLive(id) ? id : null;

    public Task StartAsync(CancellationToken cancellationToken)
        => StartAsync(Environment.GetEnvironmentVariable(LocalToolApiContext.SessionTokenVariable),
            Environment.GetEnvironmentVariable(LocalToolApiContext.TabTokenVariable));

    internal Task StartAsync(string? session, string? tab)
    {
        // Register before the transport starts, including a connect/disconnect in one scheduler turn.
        if (!Guid.TryParseExact(caller.SessionId, "D", out var id)) return Task.CompletedTask;
        try
        {
            connection = AgentSessionPresence.Connect(id);
            if (SessionId is { } connected && messages is not null)
            {
                inbox = AgentBroadcasts.Connect(connected, session, tab);
                if (inbox is not null) AgentBroadcasts.Refresh(messages, connected);
            }
        }
        catch (Exception) { Log.Warning("[Agents] Could not track local stdio connection"); }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        var ready = Interlocked.Exchange(ref inbox, null);
        ready?.Dispose();
        Interlocked.Exchange(ref connection, null)?.Dispose();
        if (ready is not null && messages is not null) AgentBroadcasts.Refresh(messages, caller.SessionId!);
    }
}
