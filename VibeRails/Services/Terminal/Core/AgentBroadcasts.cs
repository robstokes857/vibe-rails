using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Serilog;
using VibeRails.Auth;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Interfaces;
using VibeRails.Services.AgentTools;

namespace VibeRails.Services.Terminal;

/// <summary>Only structured status signals enter the journal. Never block PTY output or exit on SQLite.</summary>
internal sealed class AgentBroadcasts : IDisposable
{
    private readonly Channel<string> changes = Channel.CreateUnbounded<string>(new() { SingleReader = true });
    private readonly IDisposable subscription;
    private readonly Mutex? grant;
    private readonly string sessionId;
    internal Task Completion { get; }

    private AgentBroadcasts(AgentSender sender, IAgentMessageStore messages, IAppEventBus events, string? proof)
    {
        sessionId = sender.SessionId;
        messages.Start(sender);
        if (proof is not null) grant = new Mutex(false, proof, AgentSessionPresence.Options);
        subscription = events.Subscribe(OnStatus);
        Completion = Task.Run(async () =>
        {
            await foreach (var activity in changes.Reader.ReadAllAsync())
                Refresh(messages, sessionId, activity);
            // The terminal owner knows it closed. Other roots may only have lost visibility.
            Refresh(messages, sessionId, presence: _ => AgentLink.Stopped);
        });
    }

    internal static AgentBroadcasts? Start(AgentSender sender, IAgentMessageStore messages, IAppEventBus events,
        IReadOnlyDictionary<string, string> environment)
    {
        try
        {
            return new(sender, messages, events, Proof(sender.SessionId,
                environment.GetValueOrDefault(LocalToolApiContext.SessionTokenVariable),
                environment.GetValueOrDefault(LocalToolApiContext.TabTokenVariable)));
        }
        catch (Exception)
        {
            Log.Warning("[Agents] Messaging unavailable for this launch");
            return null;
        }
    }

    // A public session ID and a live discovery marker alone confer no inbox access. Both
    // launch credentials must match. Neither the credentials nor the proof enter a database.
    private static string? Proof(string id, string? session, string? tab)
    {
        if (!AgentCredentialService.IsAgentToken(session) || !AgentCredentialService.IsAgentToken(tab)) return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{id}\0{session}\0{tab}"));
        return $"VibeRails.Inbox.{Convert.ToHexString(hash)}";
    }

    internal static Mutex? Connect(string id, string? session, string? tab)
    {
        var proof = Proof(id, session, tab);
        if (proof is null || !Mutex.TryOpenExisting(proof, AgentSessionPresence.Options, out var marker)) return null;
        using (marker)
            return AgentSessionPresence.IsLive(id) ? new Mutex(false, Inbox(id), AgentSessionPresence.Options) : null;
    }

    private static string Inbox(string id) => $"VibeRails.Inbox.Ready.{id}";

    internal static bool Available(string id)
    {
        if (!AgentSessionPresence.IsLive(id) || !Mutex.TryOpenExisting(Inbox(id), AgentSessionPresence.Options, out var ready))
            return false;
        ready.Dispose();
        return true;
    }

    private void OnStatus(AppEvent signal)
    {
        var activity = signal.Type switch
        {
            "session_busy" or "session_input" => "Busy",
            "session_idle" => "Idle",
            "session_waiting_for_user" => "Waiting",
            _ => null
        };
        if (activity is not null && signal.Payload.ValueKind == JsonValueKind.Object
            && signal.Payload.TryGetProperty("sessionId", out var id) && id.ValueKind == JsonValueKind.String
            && id.GetString() == sessionId)
            changes.Writer.TryWrite(activity);
    }

    internal static void Refresh(IAgentMessageStore messages, string id, string? activity = null,
        Func<string, AgentLink>? presence = null)
    {
        try { messages.Update(id, presence ?? AgentSessionPresence.Link, activity); }
        catch (Exception) { Log.Warning("[Agents] Could not publish local agent status"); }
    }

    public void Dispose()
    {
        grant?.Dispose();
        subscription.Dispose();
        changes.Writer.TryComplete();
    }
}

/// <summary>Reconcile hard exits and interactive shells that survive their CLI. Multiple roots are safe.</summary>
internal sealed class AgentPresenceMonitor(IAgentMessageStore messages, IAgentSessionStore sessions) : BackgroundService
{
    internal async Task CheckAsync(CancellationToken ct)
    {
        foreach (var (id, status) in messages.Current())
        {
            var link = AgentSessionPresence.Link(id);
            if (link == AgentLink.Unknown)
            {
                // A sandbox may not share the terminal's handle namespace. Require independent
                // evidence of death and recheck under the writer lock before recording a stop.
                if (await sessions.GetOwnerPidAsync(id, ct) is int pid && HasExited(pid))
                    AgentBroadcasts.Refresh(messages, id, presence: session =>
                        AgentSessionPresence.Link(session) == AgentLink.Unknown ? AgentLink.Stopped : AgentLink.Unknown);
                continue;
            }
            if (link == AgentLink.Stopped || (link == AgentLink.Disconnected) != (status == "Disconnected"))
                AgentBroadcasts.Refresh(messages, id);
        }
    }

    private static bool HasExited(int pid)
    {
        try
        {
            using var owner = System.Diagnostics.Process.GetProcessById(pid);
            return owner.HasExited;
        }
        catch (ArgumentException) { return true; } // PID no longer exists.
        catch (System.ComponentModel.Win32Exception) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        do
        {
            try { await CheckAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception) { Log.Warning("[Agents] Could not reconcile local agent presence"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
