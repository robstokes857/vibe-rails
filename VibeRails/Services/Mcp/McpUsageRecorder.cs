using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;
using VibeRails.DB;
using VibeRails.Security;
using VibeRails.Services.Mcp.Tools;
using VibeRails.Services.Terminal;

namespace VibeRails.Services.Mcp;

/// <summary>One bounded, in-process writer per MCP host. No tool waits for SQLite or a free queue slot.</summary>
internal sealed class McpUsageRecorder(IMcpUsageStore store, IAgentSessionStore agents,
    AgentSessionConnection? stdio = null) : BackgroundService
{
    private const int BatchSize = 128;
    private readonly Channel<McpInvocation> queue = Channel.CreateBounded<McpInvocation>(
        new BoundedChannelOptions(4096) { SingleReader = true, AllowSynchronousContinuations = false });
    private long dropped;

    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (request, ct) =>
    {
        // Match the registered primitive, never an arbitrary name submitted by a client.
        if (request.MatchedPrimitive is not McpServerTool tool)
            return await next(request, ct);

        var started = DateTime.UtcNow;
        var timer = Stopwatch.GetTimestamp();
        var outcome = "exception";
        try
        {
            var result = await next(request, ct);
            outcome = result.IsError == true ? "tool_error" : "success";
            return result;
        }
        // The SDK treats a tool's own timeout as an exception while the request is still live.
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            // No request, arguments, result object, error text or credential enters the queue.
            var duration = Stopwatch.GetElapsedTime(timer).TotalMilliseconds;
            try
            {
                request.Services?.GetService<McpUsageRecorder>()?.Record(tool.ProtocolTool.Name,
                    request.Server.ClientInfo, started, duration, outcome);
            }
            catch (Exception) { Log.Warning("[MCP] Usage metadata unavailable for one call"); }
        }
    };

    internal void Record(string tool, Implementation? client, DateTime started, double duration, string outcome)
    {
        // Use the same bounded handshake labels as Board attribution. A desktop handshake
        // never supplies a terminal ID, even if the root inherited a terminal environment.
        // Redact before truncation so cutting a long credential cannot defeat recognition.
        var author = client is { Name.Length: <= 256 } && client.Title is not { Length: > 256 }
            ? BoardTool.ClientAuthor(new Implementation
            {
                Name = CredentialRedactor.RedactTranscript(client.Name),
                Title = client.Title is null ? null : CredentialRedactor.RedactTranscript(client.Title),
                Version = ""
            }, null) : null;
        var call = new McpInvocation(started, duration, tool, outcome, stdio is null ? "http" : "stdio",
            stdio?.SessionId, author?.Label, author?.Cli);
        if (!queue.Writer.TryWrite(call)) Interlocked.Increment(ref dropped);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<McpInvocation>(BatchSize);
        // A stdio process is scoped to one immutable launch. A missing/busy state store
        // must not incur a new read timeout on every single tool call.
        AgentIdentity? terminal = null;
        var lookedUp = false;
        while (await queue.Reader.WaitToReadAsync(stoppingToken))
        {
            batch.Clear();
            while (batch.Count < BatchSize && queue.Reader.TryRead(out var call))
            {
                if (!lookedUp && call.SessionId is { } id)
                {
                    lookedUp = true;
                    terminal = await ReadLaunchAsync(id, stoppingToken);
                }
                batch.Add(terminal is null || call.SessionId is null ? call
                    : call with { AgentName = terminal.AgentName, Cli = terminal.Cli });
            }
            try { store.Append(batch); }
            catch (Exception ex)
            {
                Log.Warning("[MCP] Usage store unavailable, lost {Count} calls ({ErrorType})", batch.Count, ex.GetType().Name);
            }
            var lost = Interlocked.Exchange(ref dropped, 0);
            if (lost != 0) Log.Warning("[MCP] Usage queue full, lost {Count} calls", lost);
        }
    }

    private async Task<AgentIdentity?> ReadLaunchAsync(string id, CancellationToken ct)
    {
        try
        {
            if (await agents.GetIdentityAsync(id, ct) is not { } launch) return null;
            var cli = LlmParser.ParseValue(launch.Cli);
            if (cli is LLM.NotSet or LLM.Shell || !Enum.IsDefined(cli)) return null;
            var wireName = LlmParser.ToWireName(cli);
            return new(AgentSessionPresence.Label(launch.AgentName, 100, wireName), wireName);
        }
        catch (Exception) { return null; } // A stale or busy state database leaves the handshake label in place.
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Complete the reader before BackgroundService cancels it, including short-lived stdio hosts.
        queue.Writer.TryComplete();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            if (ExecuteTask is not null) await ExecuteTask.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            Log.Warning("[MCP] Usage flush timed out during shutdown");
        }
        finally { await base.StopAsync(deadline.Token); }
    }
}
