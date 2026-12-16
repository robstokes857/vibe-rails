using Microsoft.Extensions.Hosting;
using Serilog;
using VibeRails.Services.Mcp.Tools;
using VibeRails.Services.Terminal;

namespace VibeRails.Services.Mcp;

/// <summary>
/// An interactive CLI can exit to a still-open shell. After its first stdio connection, the last
/// disconnect removes that agent until it reconnects. Concurrent connections share the marker.
/// </summary>
internal sealed class AgentSessionConnection(AgentCaller caller) : IHostedService, IDisposable
{
    private Mutex? connection;
    internal string? SessionId => connection is null ? null : caller.SessionId;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Register before the transport starts, including a connect/disconnect in one scheduler turn.
        if (!Guid.TryParseExact(caller.SessionId, "D", out var id)) return Task.CompletedTask;
        try { connection = AgentSessionPresence.Connect(id); }
        catch (Exception) { Log.Warning("[Agents] Could not track local stdio connection"); }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose() => Interlocked.Exchange(ref connection, null)?.Dispose();
}
