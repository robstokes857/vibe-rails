using Microsoft.Extensions.Hosting;
using Serilog;
using VibeRails.DB;
using VibeRails.Services.Mcp.Tools;
using VibeRails.Services.Terminal;

namespace VibeRails.Services.Mcp;

/// <summary>
/// An interactive CLI can exit to a still-open shell. After its first stdio connection, the last
/// disconnect removes that agent until it reconnects. Concurrent connections share the marker.
/// </summary>
internal sealed class AgentSessionConnection(IAgentSessionStore store, AgentCaller caller) : BackgroundService
{
    private Mutex? connection;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // Register before the transport starts, including a connect/disconnect in one scheduler turn.
        if (!Guid.TryParseExact(caller.SessionId, "D", out var id)) return Task.CompletedTask;
        try { connection = AgentSessionPresence.Connect(id); }
        catch (Exception) { Log.Warning("[Agents] Could not track local stdio connection"); }
        return connection is null ? Task.CompletedTask : base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Older readers use the durable hint. Current readers also have the synchronous launch
        // signal, so SQLite contention cannot delay the handshake or lose the last disconnect.
        try { await store.MarkConnectedAsync(caller.SessionId!, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception) { Log.Warning("[Agents] Could not record stdio connection in session metadata"); }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        connection?.Dispose();
        return base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        connection?.Dispose();
        base.Dispose();
    }
}
