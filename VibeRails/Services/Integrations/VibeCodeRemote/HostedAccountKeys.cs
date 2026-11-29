using System.Text.Json;
using System.Text.Json.Serialization;
using VibeRails.Services.Board.Sync;
using VibeRails.Utils;

namespace VibeRails.Services.Integrations.VibeCodeRemote;

/// <summary>The hosted account an API key belongs to: the origin that issued the key and the account id there.</summary>
public sealed record HostedAccount(string Origin, int AccountId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HostedAccount))]
internal partial class HostedAccountJson : JsonSerializerContext;

/// <summary>
/// Which hosted account each API key belongs to, by key fingerprint (VIBE-377). Every "Link account"
/// mints a new key and keys expire, so a ledger pinned to the fingerprint of the key that started its
/// work (a share upload, a sent review request, a synced signing key, a backup spool) would treat the
/// same account linked again as a stranger. A record here is what proves "same account": two
/// fingerprints are the same account when both are recorded with the same origin and account id.
/// <para>
/// Records are written whenever the remote-access status answers for a key (<see cref="RemoteSafetyClient"/>,
/// which every upload and remote connection reads first), when a backup service learns the key's
/// account, and by <see cref="ResolveAsync"/>, which asks once for a key that is not recorded yet.
/// A key never moves between accounts, so a record is never revised for the same origin. One small
/// file per fingerprint (origin and account id only, never a key) under <c>remote-safety/keys/</c>,
/// written atomically with private permissions: several root backends and the Git hook host read
/// and write the same folder without a lock. Nothing in a ledger is rewritten; each one asks
/// <see cref="SameAccount"/> where it used to compare fingerprints.
/// </para>
/// </summary>
public sealed class HostedAccountKeys
{
    /// <summary>Folder name under <c>remote-safety/</c>.</summary>
    public const string FolderName = "keys";
    /// <summary>First wait after a failed lookup; it doubles to <see cref="MaxRetryDelay"/>.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(2);
    private const int MaxRecordBytes = 1024;

    private readonly string? _directory;
    private readonly Func<string, CancellationToken, Task<HostedAccount?>>? _identify;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, HostedAccount> _known = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTimeOffset RetryAfter, TimeSpan Delay)> _failed = new(StringComparer.Ordinal);

    /// <summary>
    /// <paramref name="directory"/> defaults to <c>remote-safety/keys/</c> beside state.db, read when
    /// first used. <paramref name="identify"/> asks the host which account a key belongs to; without it
    /// <see cref="ResolveAsync"/> only reads what is recorded.
    /// </summary>
    public HostedAccountKeys(string? directory = null, Func<string, CancellationToken, Task<HostedAccount?>>? identify = null,
        TimeProvider? clock = null)
    {
        _directory = directory;
        _identify = identify;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The production book: beside state.db, asking viberails.ai's remote-access status for an unrecorded key.</summary>
    public static HostedAccountKeys BesideStateDatabase() => new(null, IdentifyAtViberailsAsync);

    /// <summary>The book folder inside a <c>remote-safety</c> folder.</summary>
    public static string In(string remoteSafetyDirectory) => Path.Combine(remoteSafetyDirectory, FolderName);

    private string Directory => _directory ?? In(Path.Combine(Path.GetDirectoryName(ParserConfigs.GetStatePath())!, "remote-safety"));

    /// <summary>The fingerprint every ledger stores for a key: lowercase hex SHA-256 of the key text.</summary>
    public static string Fingerprint(string key) => SessionSharingService.KeyFingerprint(key);

    /// <summary>Records that <paramref name="key"/> belongs to <paramref name="account"/>. Never throws.</summary>
    public void RecordKey(string key, HostedAccount account) => Record(Fingerprint(key), account);

    /// <summary>Records that the key with this fingerprint belongs to <paramref name="account"/>. Never throws.</summary>
    public void Record(string fingerprint, HostedAccount account)
    {
        if (!IsFingerprint(fingerprint) || Normalize(account) is not { } normalized) return;
        lock (_gate)
        {
            _failed.Remove(fingerprint);
            if (_known.TryGetValue(fingerprint, out var known) && known == normalized) return;
            _known[fingerprint] = normalized;
        }
        try
        {
            var folder = Directory;
            var path = Path.Combine(folder, fingerprint + ".json");
            if (TryRead(path) == normalized) return;
            PrivateFilePermissions.EnsureDirectory(folder);
            var temp = path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(normalized, HostedAccountJson.Default.HostedAccount));
            PrivateFilePermissions.EnsureFile(temp);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The record is an optimisation of "same account"; without it a ledger behaves as before.
            Serilog.Log.Debug("[Account] Could not record a key's hosted account ({ExceptionType})", ex.GetType().Name);
        }
    }

    /// <summary>The recorded account of a fingerprint, or null when none is recorded.</summary>
    public HostedAccount? Find(string? fingerprint)
    {
        if (fingerprint is null || !IsFingerprint(fingerprint)) return null;
        lock (_gate)
            if (_known.TryGetValue(fingerprint, out var known)) return known;
        HostedAccount? read;
        try { read = TryRead(Path.Combine(Directory, fingerprint + ".json")); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return null; }
        if (read is null) return null;
        lock (_gate) _known[fingerprint] = read;
        return read;
    }

    /// <summary>
    /// Whether two key fingerprints are the same hosted account: the same fingerprint, or both recorded
    /// with the same origin and account id. False when either is missing or unrecorded.
    /// </summary>
    public bool SameAccount(string? first, string? second)
    {
        if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(second)) return false;
        if (string.Equals(first, second, StringComparison.Ordinal)) return true;
        return Find(first) is { } a && Find(second) is { } b && a == b;
    }

    /// <summary>
    /// <paramref name="fingerprint"/> first, then every other recorded fingerprint of the same account.
    /// Just the fingerprint itself while its account is not recorded.
    /// </summary>
    public IReadOnlyList<string> SameAccountFingerprints(string fingerprint)
    {
        var result = new List<string> { fingerprint };
        if (Find(fingerprint) is not { } account) return result;
        IEnumerable<string> files;
        try { files = System.IO.Directory.EnumerateFiles(Directory, "*.json").ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return result; }
        foreach (var file in files)
        {
            var other = Path.GetFileNameWithoutExtension(file);
            if (other != fingerprint && IsFingerprint(other) && Find(other) == account) result.Add(other);
        }
        return result;
    }

    /// <summary>
    /// The hosted account of <paramref name="key"/>: the record when there is one, otherwise one bounded
    /// question to the host, recorded on success. A failed or refused question is not repeated for
    /// 15 minutes, doubling to two hours, so a signed-out or offline desktop does not ask every tick.
    /// Null when the key is blank, the host cannot say, or the next question is not due. Never throws
    /// except for <paramref name="ct"/>.
    /// </summary>
    public async Task<HostedAccount?> ResolveAsync(string? key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var fingerprint = Fingerprint(key);
        if (Find(fingerprint) is { } known) return known;
        if (_identify is null) return null;
        var now = _clock.GetUtcNow();
        TimeSpan delay;
        lock (_gate)
        {
            var failed = _failed.TryGetValue(fingerprint, out var previous);
            if (failed && previous.RetryAfter > now) return null;
            delay = failed ? TimeSpan.FromTicks(Math.Min(previous.Delay.Ticks * 2, MaxRetryDelay.Ticks)) : RetryDelay;
        }
        HostedAccount? account = null;
        try { account = await _identify(key, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // Any refusal or outage: "not known yet". Never relay a message that could carry the key.
            Serilog.Log.Debug("[Account] The hosted account of the current key is not known yet ({ExceptionType})", ex.GetType().Name);
        }
        if (account is not null && Normalize(account) is { } normalized)
        {
            Record(fingerprint, normalized);
            return normalized;
        }
        lock (_gate)
        {
            if (_failed.Count >= 64) _failed.Clear();
            _failed[fingerprint] = (_clock.GetUtcNow() + delay, delay);
        }
        return null;
    }

    /// <summary>The remote-access status at viberails.ai, read without touching any local approval hold.</summary>
    private static async Task<HostedAccount?> IdentifyAtViberailsAsync(string key, CancellationToken ct)
    {
        var status = await new RemoteSafetyClient(
            () => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }),
            () => DataExportEndpointConfiguration.ExportUri, () => key, "/api/v1/data-exports/remote-access").IdentifyAsync(ct);
        return new HostedAccount(status.Destination, status.AccountId);
    }

    private static HostedAccount? TryRead(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxRecordBytes) return null;
            var record = JsonSerializer.Deserialize(File.ReadAllBytes(path), HostedAccountJson.Default.HostedAccount);
            return record is null ? null : Normalize(record);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static HostedAccount? Normalize(HostedAccount account) =>
        account.AccountId > 0 && Uri.TryCreate(account.Origin, UriKind.Absolute, out var origin)
        && (origin.Scheme == Uri.UriSchemeHttps || origin.Scheme == Uri.UriSchemeHttp && origin.IsLoopback)
        && origin.UserInfo.Length == 0
            ? new HostedAccount(origin.GetLeftPart(UriPartial.Authority), account.AccountId)
            : null;

    private static bool IsFingerprint(string value) =>
        value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
