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
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Guid.TryParseExact(caller.SessionId, "D", out var id)) return;
        try
        {
            using var connection = AgentSessionPresence.Connect(id);
            if (connection is null) return;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await store.MarkConnectedAsync(caller.SessionId, stoppingToken);
                    break;
                }
                catch (Exception) when (!stoppingToken.IsCancellationRequested)
                {
                    // A busy state database should neither block the MCP handshake nor lose the disconnect.
                    await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
                }
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception) { Log.Warning("[Agents] Could not track local stdio connection"); }
    }
}
