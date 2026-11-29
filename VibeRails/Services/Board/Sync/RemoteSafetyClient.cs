using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Utils;

namespace VibeRails.Services.Board.Sync;

public sealed record RemoteSafetyStatus(int AccountId, string Generation, RemoteSafetyWork RemoteWork, bool UploadsBlocked,
    bool LocalReviewRequired = false, string Destination = "", bool UploadReviewRequired = false);
public sealed record RemoteSafetyWork(string State, DateTime? UnlockUtc);
internal sealed record RemoteSafetyApproval(string Generation, bool Hold, bool UploadHold = false);
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RemoteSafetyStatus))]
[JsonSerializable(typeof(RemoteSafetyApproval))]
internal partial class RemoteSafetyJson : JsonSerializerContext { }

/// <summary>Durable per-account/destination permission hold. It never consumes or acknowledges queue entries.</summary>
public sealed class RemoteSafetyClient(Func<HttpClient> openClient, Func<Uri?> endpoint, Func<string?> credential,
    string statusPath = "/api/v1/boards/remote-access", string? stateDirectory = null)
{
    public static bool IsSafetyCode(string? code) => code is "board_remote_sync_paused" or "account_uploads_blocked"
        or "account_remote_upgrade_required" or "account_remote_reapproval_required" or "account_remote_access_unavailable";
    private string DirectoryPath => stateDirectory ?? Path.Combine(Path.GetDirectoryName(ParserConfigs.GetStatePath())!, "remote-safety");
    private string StatePath(RemoteSafetyStatus status) => Path.Combine(DirectoryPath,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(status.Destination + "\n" + status.AccountId))) + ".json");
    public async Task<RemoteSafetyStatus> StatusAsync(CancellationToken ct)
    {
        var status = await IdentifyAsync(ct);
        Directory.CreateDirectory(DirectoryPath);
        var path = StatePath(status);
        using var held = CrossProcessFileLock.Acquire(path + ".lock", TimeSpan.FromSeconds(3));
        var saved = Read(path);
        var hold = saved?.Hold == true || saved?.Generation != status.Generation && status.Generation != "0" || status.RemoteWork.State != "enabled";
        var uploadHold = hold || saved?.UploadHold == true;
        Save(path, new(status.Generation, hold, uploadHold));
        return status with { LocalReviewRequired = hold, UploadReviewRequired = uploadHold };
    }

    /// <summary>
    /// The status alone: which account the key belongs to and what the host says, without reading or
    /// changing the local approval hold (its hold fields are false). Records the key's account for
    /// <see cref="HostedAccountKeys"/> (VIBE-377), as <see cref="StatusAsync"/> does through it.
    /// </summary>
    public async Task<RemoteSafetyStatus> IdentifyAsync(CancellationToken ct)
    {
        var origin = endpoint() ?? throw Failure("account_remote_access_unavailable");
        var key = credential();
        if (string.IsNullOrWhiteSpace(key)) throw Failure("account_remote_access_unavailable");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var client = openClient();
        using var response = await ReadStatusResponseAsync(client, origin, key, timeout.Token);
        // VIBE-88: an expired or revoked key is not a passing outage. Say so, so the caller asks the
        // user to link again instead of retrying "temporarily unavailable" forever. Only the 401 codes:
        // this check serves terminals and uploads too, and a capability refusal belongs to the call.
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized
            && BoardSyncCredentials.Failure(401, await ReadDenialCodeAsync(response, timeout.Token)) is { } keyRefused)
            throw keyRefused;
        if (!response.IsSuccessStatusCode) throw Failure("account_remote_access_unavailable");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var bytes = new byte[8193]; var count = 0;
        while (count < bytes.Length) { var read = await stream.ReadAsync(bytes.AsMemory(count), timeout.Token); if (read == 0) break; count += read; }
        if (count > 8192) throw Failure("account_remote_access_unavailable");
        var status = JsonSerializer.Deserialize(bytes.AsSpan(0, count), RemoteSafetyJson.Default.RemoteSafetyStatus);
        if (status is null || status.AccountId <= 0 || !long.TryParse(status.Generation, NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
            || generation < 0 || status.Generation != generation.ToString(CultureInfo.InvariantCulture)
            || status.RemoteWork.State is not ("enabled" or "locked" or "recovery_required")) throw Failure("account_remote_access_unavailable");
        status = status with { Destination = origin.GetLeftPart(UriPartial.Authority), LocalReviewRequired = false, UploadReviewRequired = false };
        // A key belongs to one account for good. Remembering which one lets ledgers pinned to an
        // earlier key of the same account carry on after the account is linked again.
        // The record never decides this answer: a state folder that cannot be resolved only skips it.
        try { new HostedAccountKeys(HostedAccountKeys.In(DirectoryPath)).RecordKey(key, new HostedAccount(status.Destination, status.AccountId)); }
        catch (ArgumentException) { }
        return status;
    }
    private async Task<HttpResponseMessage> ReadStatusResponseAsync(HttpClient client, Uri origin, string key, CancellationToken ct)
    {
        // Status contracts stay capability-specific. A terminal-only key can review its
        // account hold without receiving Board permission or needing a replacement key.
        var paths = new[] { statusPath, "/api/v1/terminal/remote-access", "/api/v1/data-exports/remote-access" }.Distinct();
        HttpResponseMessage? response = null;
        foreach (var path in paths)
        {
            response?.Dispose();
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, path));
            request.Headers.Add("X-Api-Key", key);
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != System.Net.HttpStatusCode.Forbidden) return response;
        }
        return response!;
    }
    /// <summary>The bounded <c>code</c> of a denial body, or null. Remote prose is never read.</summary>
    private static async Task<string?> ReadDenialCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        const int limit = 4096;
        if (response.Content.Headers.ContentLength > limit) return null;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var bytes = new byte[limit + 1]; var count = 0;
            while (count < bytes.Length) { var read = await stream.ReadAsync(bytes.AsMemory(count), ct); if (read == 0) break; count += read; }
            if (count > limit) return null;
            using var document = JsonDocument.Parse(bytes.AsMemory(0, count));
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                ? code.GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException) { return null; }
    }
    public async Task<string> EnsureAsync(bool remote, bool upload, CancellationToken ct) =>
        (await EnsureStatusAsync(remote, upload, ct)).Generation;

    /// <summary><see cref="EnsureAsync"/> returning the whole status, including the key's hosted account id.</summary>
    public async Task<RemoteSafetyStatus> EnsureStatusAsync(bool remote, bool upload, CancellationToken ct)
    {
        var status = await StatusAsync(ct);
        if (remote && status.RemoteWork.State != "enabled") throw Failure("board_remote_sync_paused");
        if (upload && status.UploadsBlocked) throw Failure("account_uploads_blocked");
        if (remote && status.LocalReviewRequired || upload && status.UploadReviewRequired) throw Failure("account_remote_reapproval_required");
        return status;
    }
    public async Task<RemoteSafetyStatus> ApproveAsync(string expectedGeneration, int expectedAccountId, string expectedDestination, CancellationToken ct)
    {
        var status = await StatusAsync(ct);
        if (status.Generation != expectedGeneration || status.AccountId != expectedAccountId || status.Destination != expectedDestination || status.RemoteWork.State != "enabled")
            throw Failure("account_remote_reapproval_required");
        var path = StatePath(status);
        using var held = CrossProcessFileLock.Acquire(path + ".lock", TimeSpan.FromSeconds(3));
        // Upload denial never becomes a terminal ban. While uploads are blocked this
        // acknowledges only remote connections, keeping queued uploads unapproved.
        Save(path, new(status.Generation, false, status.UploadsBlocked));
        return status with { LocalReviewRequired = false, UploadReviewRequired = status.UploadsBlocked };
    }
    private static RemoteSafetyApproval? Read(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize(File.ReadAllText(path), RemoteSafetyJson.Default.RemoteSafetyApproval) : null;
    private static void Save(string path, RemoteSafetyApproval value)
    {
        var pending = path + ".tmp";
        File.WriteAllText(pending, JsonSerializer.Serialize(value, RemoteSafetyJson.Default.RemoteSafetyApproval));
        PrivateFilePermissions.EnsureFile(pending); File.Move(pending, path, true);
    }
    public static BoardSyncClientException Failure(string code) => new(code switch {
        "board_remote_sync_paused" => "Remote access is paused for 72 hours. Open Account on viberails.ai for the unlock time and recovery action. Local work is retained.",
        "account_uploads_blocked" => "Uploads are blocked for this account. Contact support. Local work is retained.",
        "account_remote_reapproval_required" => "Review pending changes in Remote boards before approving remote work. Nothing has been sent.",
        "account_remote_upgrade_required" => "Update VibeRails before approving remote work. Local work is retained.",
        _ => "Remote access status is temporarily unavailable. Local work is retained."
    }, code);
}
