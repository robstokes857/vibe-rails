using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using VibeRails.DB;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Utils;

namespace VibeRails.Services.Backups;

/// <summary>Upload immutable message increments. No terminal, session export or full archive is opened.</summary>
public sealed class AgentMessagePublisher
{
    private readonly IAgentMessageStore store;
    private readonly BackupTransport transport;
    private readonly HostedAccountKeys? accounts;
    private readonly Func<string> key;
    private readonly string directory;

    /// <summary>Uses the signed-in account and the shared per-user delivery lock.</summary>
    public AgentMessagePublisher(IAgentMessageStore store, BackupTransport transport, HostedAccountKeys accounts)
        : this(store, transport, ParserConfigs.GetApiKey, Path.GetDirectoryName(PathConstants.GetStateFilePath())!, accounts) { }

    internal AgentMessagePublisher(IAgentMessageStore store, BackupTransport transport, Func<string> key,
        string directory, HostedAccountKeys? accounts = null)
    {
        this.store = store;
        this.transport = transport;
        this.key = key;
        this.directory = directory;
        this.accounts = accounts;
    }

    /// <summary>First wait after a failed delivery; it doubles up to <see cref="MaxRetry"/>.</summary>
    internal static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan MaxRetry = TimeSpan.FromHours(2);
    internal const string BackoffFileName = ".agent-message-upload-backoff.json";
    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    internal async Task TickAsync(CancellationToken ct)
    {
        var credential = key();
        if (string.IsNullOrWhiteSpace(credential)) return;
        var path = Path.Combine(directory, "agent_messages.db");
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
        using var lease = CrossProcessFileLock.TryAcquire(Path.Combine(directory, ".agent-message-upload.lock"));
        if (lease is null) return;

        // The job ticks every minute in every open root. After a failure (an endpoint not yet
        // deployed, a 5xx, another account's key) the next attempt waits 15 minutes, doubling to
        // 2 hours, shared by every process through this file. A different key starts afresh: it
        // may be the account the delivery belongs to.
        var backoffPath = Path.Combine(directory, BackoffFileName);
        var fingerprint = HostedAccountKeys.Fingerprint(credential);
        var recorded = ReadBackoff(backoffPath);
        var backoff = recorded?.Key == fingerprint ? recorded : null;
        if (backoff is not null && Clock() < backoff.NextDueUtc) return;
        try
        {
            await DeliverAsync(credential, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            var delay = backoff is null ? FirstRetry : TimeSpan.FromTicks(Math.Min(backoff.DelayTicks * 2, MaxRetry.Ticks));
            WriteBackoff(backoffPath, new AgentUploadBackoff(fingerprint, delay.Ticks, Clock() + delay));
            throw;
        }
        if (recorded is null) return;
        try { File.Delete(backoffPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static AgentUploadBackoff? ReadBackoff(string path)
    {
        try
        {
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            var state = JsonSerializer.Deserialize(AtomicFile.ReadAllText(path), AgentExportJson.Default.AgentUploadBackoff);
            return state is not null && state.DelayTicks >= FirstRetry.Ticks && state.DelayTicks <= MaxRetry.Ticks
                ? state : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void WriteBackoff(string path, AgentUploadBackoff backoff)
    {
        try { AtomicFile.WriteAllText(path, JsonSerializer.Serialize(backoff, AgentExportJson.Default.AgentUploadBackoff)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task DeliverAsync(string credential, CancellationToken ct)
    {
        int? owner = null;
        for (var page = 0; page < 8; page++)
        {
            ct.ThrowIfCancellationRequested();
            var upload = store.PrepareUpload(Encode);
            if (upload is null || key() != credential) return;
            if (owner is null)
            {
                owner = await transport.AccountAsync(credential, ct);
                if (key() != credential) return;
                if (!store.BindBackupOwner(owner.Value))
                    throw new InvalidOperationException("Message delivery belongs to another account. Link the original account to resume.");
                accounts?.RecordKey(credential, new HostedAccount(DataExportEndpointConfiguration.Host, owner.Value));
            }
            if (key() != credential) return;
            await transport.UploadAgentMessagesAsync(credential, owner.Value, upload, ct);
            if (!store.ConfirmUpload(upload.Sha256)) return;
        }
    }

    private static byte[] Encode(AgentMessageDelta delta)
    {
        using var output = new MemoryStream();
        using (var compressor = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
            JsonSerializer.Serialize(compressor, delta, AgentExportJson.Default.AgentMessageDelta);
        return output.ToArray();
    }
}

internal sealed record AgentUploadReceipt(int AccountId, string Sha256, int Bytes, bool ChecksumsVerified);

/// <summary>The failed key's fingerprint (never the key), the current wait and when the next attempt is due.</summary>
internal sealed record AgentUploadBackoff(string Key, long DelayTicks, DateTime NextDueUtc);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AgentMessageDelta))]
[JsonSerializable(typeof(AgentUploadReceipt))]
[JsonSerializable(typeof(AgentUploadBackoff))]
internal partial class AgentExportJson : JsonSerializerContext;
