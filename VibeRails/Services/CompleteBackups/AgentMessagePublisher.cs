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

    internal async Task TickAsync(CancellationToken ct)
    {
        var credential = key();
        if (string.IsNullOrWhiteSpace(credential)) return;
        var path = Path.Combine(directory, "agent_messages.db");
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
        using var lease = CrossProcessFileLock.TryAcquire(Path.Combine(directory, ".agent-message-upload.lock"));
        if (lease is null) return;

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

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AgentMessageDelta))]
[JsonSerializable(typeof(AgentUploadReceipt))]
internal partial class AgentExportJson : JsonSerializerContext;
