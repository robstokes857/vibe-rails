using Serilog;
using VibeRails.DB;
using VibeRails.Interfaces;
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
internal sealed class AgentSessionPresence : ITerminalConsumer, IDisposable, IAsyncDisposable
{
    internal static readonly NamedWaitHandleOptions Options = new() { CurrentUserOnly = true, CurrentSessionOnly = false };
    private readonly Mutex marker;
    private readonly AgentLaunchLifetime lifetime;
    private readonly AgentSender sender;
    private AgentBroadcasts? broadcasts;

    private AgentSessionPresence(Guid id, AgentSender sender)
    {
        this.sender = sender;
        lifetime = new(id);
        try { marker = new Mutex(false, Name(id, "terminal"), Options); }
        catch { lifetime.Dispose(); throw; }
    }

    private static string Name(Guid id, string kind) => $"VibeRails.Agent.{id:N}.{kind}";

    internal static async Task<AgentSessionPresence?> LaunchAsync(ISessionStore store, string sessionId,
        AgentLaunchLabel launch, CancellationToken ct)
    {
        if (launch.Cli is LLM.NotSet or LLM.Shell || !Guid.TryParseExact(sessionId, "D", out var id)) return null;
        try
        {
            var name = Label(launch.Name, 100, LlmParser.ToWireName(launch.Cli));
            var repository = Label(Path.GetFileName(Path.TrimEndingDirectorySeparator(launch.Project)), 160, "Unknown");
            var title = Label(launch.Title, 160, name);
            await store.RecordAgentLaunchAsync(sessionId, name, repository, title, ct);
            return new(id, new(sessionId, name, repository, title));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // A failed discovery registration must never stop a CLI launch.
            Log.Warning("[Agents] Could not register session {SessionId} for local discovery", sessionId);
            return null;
        }
    }

    internal void StartMessaging(IAgentMessageStore messages, IAppEventBus events, IReadOnlyDictionary<string, string> environment)
        => broadcasts ??= AgentBroadcasts.Start(sender, messages, events, environment);

    internal void PrepareShell(IDictionary<string, string> environment) => lifetime.PrepareShell(environment);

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

    internal static Mutex? Connect(Guid id)
    {
        // An interactive shell can keep its terminal marker and inherited session ID after
        // the CLI has exited. A later stdio client in that shell does not belong to the CLI.
        if (!Exists(id, "terminal") || AgentLaunchLifetime.Read(id) == AgentLaunchLifetime.Phase.Exited) return null;
        var connection = new Mutex(false, Name(id, "stdio"), Options);
        try { AgentLaunchLifetime.MarkConnected(id); }
        catch (FileNotFoundException) { } // Older terminal without a launch signal.
        catch (Exception) { connection.Dispose(); throw; }
        return connection;
    }

    internal static bool HasConnection(Guid id) => Exists(id, "stdio");

    internal static bool IsLive(string sessionId) => Link(sessionId) == AgentLink.Running;

    internal static AgentLink Link(string sessionId)
    {
        if (!Guid.TryParseExact(sessionId, "D", out var id) || !Exists(id, "terminal")) return AgentLink.Unknown;
        try
        {
            return AgentLaunchLifetime.Read(id) switch
            {
                AgentLaunchLifetime.Phase.Exited => AgentLink.Stopped,
                AgentLaunchLifetime.Phase.BeforeStdio => AgentLink.Running,
                _ => Probe(id, "stdio") ? AgentLink.Running : AgentLink.Disconnected
            };
        }
        catch (IOException) { return AgentLink.Unknown; }
        catch (UnauthorizedAccessException) { return AgentLink.Unknown; }
    }

    private static bool Exists(Guid id, string kind)
    {
        try { return Probe(id, kind); }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
    }

    private static bool Probe(Guid id, string kind)
    {
        if (!Mutex.TryOpenExisting(Name(id, kind), Options, out var probe)) return false;
        probe.Dispose();
        return true;
    }

    public void OnOutput(ReadOnlyMemory<byte> data) { }
    public void OnClosed() => Dispose();
    public async ValueTask DisposeAsync()
    {
        var completion = broadcasts?.Completion;
        Dispose();
        if (completion is not null) await completion;
    }

    public void Dispose()
    {
        marker.Dispose();
        lifetime.Dispose();
        Interlocked.Exchange(ref broadcasts, null)?.Dispose();
    }
}
