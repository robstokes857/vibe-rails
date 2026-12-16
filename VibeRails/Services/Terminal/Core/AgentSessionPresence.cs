using Serilog;
using VibeRails.DB;
using VibeRails.Security;
using VibeRails.Services.Board;

namespace VibeRails.Services.Terminal;

/// <summary>Only the launch fields that can identify an agent to peers.</summary>
internal sealed record AgentLaunchLabel(LLM Cli, string Project, string? Name = null, string? Title = null);

/// <summary>
/// A named handle exists while its owner is alive. We never acquire the mutex or wait on another
/// thread. Closing the PTY, losing the stdio pipe or killing the process releases its handle without
/// a heartbeat, PID reuse, idle timeout or a write from a terminal exit callback.
/// </summary>
internal sealed class AgentSessionPresence : ITerminalConsumer, IDisposable
{
    private static readonly NamedWaitHandleOptions Options = new() { CurrentUserOnly = true, CurrentSessionOnly = false };
    private readonly Mutex marker;

    private AgentSessionPresence(Guid id, string kind) => marker = new Mutex(false, Name(id, kind), Options);
    private static string Name(Guid id, string kind) => $"VibeRails.Agent.{id:N}.{kind}";

    internal static async Task<AgentSessionPresence?> LaunchAsync(ISessionStore store, string sessionId,
        AgentLaunchLabel launch, CancellationToken ct)
    {
        if (launch.Cli is LLM.NotSet or LLM.Shell || !Guid.TryParseExact(sessionId, "D", out var id)) return null;
        try
        {
            var name = Label(launch.Name, 100, LlmParser.ToWireName(launch.Cli));
            var repository = Label(Path.GetFileName(Path.TrimEndingDirectorySeparator(launch.Project)), 160, "Unknown");
            await store.RecordAgentLaunchAsync(sessionId, name, repository, Label(launch.Title, 160, name), ct);
            return new(id, "terminal");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // A failed discovery registration must never stop a CLI launch.
            Log.Warning("[Agents] Could not register session {SessionId} for local discovery", sessionId);
            return null;
        }
    }

    internal void Attach(Terminal terminal)
    {
        terminal.Subscribe(this);
        if (terminal.HasExited) Dispose();
    }

    internal static string Label(string? value, int limit, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var label = BoardPromptComposer.SanitizeLine(CredentialRedactor.RedactTranscript(value), limit);
        return label.Length == 0 ? fallback : label;
    }

    internal static AgentSessionPresence? Connect(Guid id) =>
        Exists(id, "terminal") ? new(id, "stdio") : null;

    internal static bool IsLive(AgentSessionCandidate session) =>
        Guid.TryParseExact(session.SessionId, "D", out var id) && Exists(id, "terminal")
            && (!session.McpSeen || Exists(id, "stdio"));

    private static bool Exists(Guid id, string kind)
    {
        try
        {
            if (!Mutex.TryOpenExisting(Name(id, kind), Options, out var probe)) return false;
            probe.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
    }

    public void OnOutput(ReadOnlyMemory<byte> data) { }
    public void OnClosed() => Dispose();
    public void Dispose() => marker.Dispose();
}
