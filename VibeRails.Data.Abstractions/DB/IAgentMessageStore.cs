namespace VibeRails.DB;

/// <summary>Public discovery labels, never the terminal recording or a launch credential.</summary>
public sealed record AgentSender(string SessionId, string AgentName, string Repository, string Title);

/// <summary>A direct message with a server-derived sender and current task title.</summary>
public sealed record AgentDirectMessage(string SenderId, string Title, string Destination, string Text, long? ReplyTo);

/// <summary>An immutable inbox entry. Only the system can write a broadcast (null destination).</summary>
public sealed record AgentMessage(long Id, string Kind, AgentSender Origin, string Status, DateTime TimestampUtc,
    string? Destination, string? Text, long? ReplyTo);

/// <summary>Transport liveness, independent of recent keyboard activity.</summary>
public enum AgentLink { Running, Disconnected, Stopped, Unknown }

/// <summary>One ordered increment from a single installation. Cursors are absolute per recipient.</summary>
public sealed record AgentMessageDelta(int SchemaVersion, string StreamId, long Sequence, long After,
    List<AgentMessage> Entries, Dictionary<string, long> ReadThrough);

/// <summary>Immutable compressed bytes retained until the server has confirmed their digest.</summary>
public sealed record AgentMessageUpload(string Sha256, byte[] Payload);

/// <summary>Local, per-user inboxes. Delivery and acknowledgements share no writer with terminal logging.</summary>
public interface IAgentMessageStore
{
    /// <summary>Registers a new session and publishes its start atomically.</summary>
    void Start(AgentSender sender);

    /// <summary>Rechecks presence under the writer lock and publishes only actual transitions.</summary>
    void Update(string sessionId, Func<string, AgentLink> presence, string? activity = null);

    /// <summary>Current non-terminal statuses keyed by stable session ID.</summary>
    IReadOnlyDictionary<string, string> Current();

    /// <summary>Queues a direct message if both ends remain available and any reply matches the original pair.</summary>
    long? Send(AgentDirectMessage message, Func<string, bool> available);

    /// <summary>Reads unacknowledged entries, in order, for exactly one recipient.</summary>
    List<AgentMessage> Receive(string sessionId, int limit);

    /// <summary>Advances the caller's cursor only through a visible entry. Safe to repeat.</summary>
    bool Acknowledge(string sessionId, long through);

    /// <summary>Prepare a bounded journal increment or return the exact pending retry, without contacting the network.</summary>
    AgentMessageUpload? PrepareUpload(Func<AgentMessageDelta, byte[]> encode);

    /// <summary>Advance only the positions captured by this confirmed upload.</summary>
    bool ConfirmUpload(string sha256);

    /// <summary>Pins the private stream to its first verified hosted owner.</summary>
    bool BindBackupOwner(int accountId);
}
