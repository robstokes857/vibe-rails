using System.Security.Cryptography;
using System.Text;
using Serilog;
using VibeRails.DB;
using VibeRails.Utils;

namespace VibeRails.Services.Decoys;

/// <summary>Plants decoy credential files for terminal sessions and removes them when no session needs them.</summary>
public interface IDecoyService
{
    /// <summary>
    /// Makes sure the decoy set for <paramref name="workingDirectory"/> is planted and holds it until
    /// the returned lease is disposed. Every session in the same root shares one set. Null when no
    /// set could be planted (every name is taken, or the root does not exist).
    /// </summary>
    Task<IDisposable?> AcquireAsync(string workingDirectory, CancellationToken ct = default);

    /// <summary>Removes every planted set that no running session holds. Returns how many were removed.</summary>
    Task<int> CleanupAsync(CancellationToken ct = default);

    /// <summary>Where a session in <paramref name="workingDirectory"/> gets its decoy set.</summary>
    string ResolveRoot(string workingDirectory);
}

/// <summary>
/// The decoy lifecycle (VIBE-399). A set lives in one root: the session's working directory, or for a
/// sandbox clone the sandbox base beside it, so the bait sits outside the clone (the Siren placement).
///
/// Ownership works like managed worktrees: each session holds a shared lease file under
/// <c>~/.vibe_rails/decoys</c>, and removal takes the lease exclusively, which fails while any session
/// in any VibeRails process holds it. The operating system releases a crashed process's lease, so a
/// root backend's cleanup job removes what a crash left behind. A per-root lock file serialises
/// planting and removal, so two tabs starting together share one set and a removal never races a
/// session that is about to take its lease.
///
/// Only files VibeRails wrote are deleted, and only while they still hold their markers. A decoy
/// directory that became a link is left alone.
/// </summary>
public sealed class DecoyService : IDecoyService
{
    private static int s_plantedVersion;
    private static readonly TimeSpan RootLockWait = TimeSpan.FromSeconds(10);
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly IDecoyStore _store;
    private readonly TimeProvider _clock;
    private readonly string _leaseDirectory;
    private readonly string _sandboxBasePath;

    public DecoyService(IDecoyStore store, TimeProvider? clock = null, string? leaseDirectory = null, string? sandboxBasePath = null)
    {
        _store = store;
        _clock = clock ?? TimeProvider.System;
        _leaseDirectory = leaseDirectory
            ?? Path.Combine(Path.GetDirectoryName(PathConstants.GetStateFilePath()) ?? PathConstants.GetInstallDirPath(), "decoys");
        _sandboxBasePath = sandboxBasePath ?? DefaultSandboxBasePath();
    }

    /// <summary>Changes whenever this process plants a set, so the proxy scanner reloads its markers at once.</summary>
    internal static int PlantedVersion => Volatile.Read(ref s_plantedVersion);

    /// <inheritdoc />
    public string ResolveRoot(string workingDirectory)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory));
        var sandboxes = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_sandboxBasePath));
        // Inside a sandbox clone: plant beside the clone, never in it.
        return path.StartsWith(sandboxes + Path.DirectorySeparatorChar, PathComparison) ? sandboxes : path;
    }

    /// <inheritdoc />
    public async Task<IDisposable?> AcquireAsync(string workingDirectory, CancellationToken ct = default)
    {
        var root = ResolveRoot(workingDirectory);
        if (!Directory.Exists(root)) return null;
        using var rootLock = await AcquireRootLockAsync(root, RootLockWait, ct)
            ?? throw new IOException($"Another VibeRails process is still setting up decoy credentials in {root}.");

        var live = (await _store.ListBaitsAsync(includeRemoved: false, ct)).Where(bait => SamePath(bait.RootPath, root)).ToList();
        foreach (var bait in live.ToList())
        {
            RestoreIgnoreFile(bait);
            if (IsIntact(bait))
                return new Lease(this, bait.Id, OpenLease(bait.Id, exclusive: false));
            // Deleted or changed by someone else: remove what is left of ours and plant afresh.
            using var exclusive = TryOpenLease(bait.Id, exclusive: true);
            if (exclusive is null) continue;
            RemoveFiles(bait);
            await _store.MarkRemovedAsync(bait.Id, _clock.GetUtcNow().UtcDateTime, ct);
            live.Remove(bait);
        }

        // A damaged set another session still holds keeps its directory name: its removal later
        // must not meet a new set's files there.
        var plan = DecoyGenerator.Create(name => Path.Exists(Path.Combine(root, name))
            || live.Any(bait => SamePath(bait.Directory, Path.Combine(root, name))));
        if (plan is null)
        {
            Log.Information("[Decoys] Every decoy directory name is already used in {Root}; nothing planted", root);
            return null;
        }
        var directory = Path.Combine(root, plan.DirectoryName);
        var planted = new DecoyBait(Guid.NewGuid().ToString("N"), root, directory, _clock.GetUtcNow().UtcDateTime, null, plan.Markers);
        // Recorded before anything is written, so a crash part-way leaves a record cleanup can act on.
        await _store.AddBaitAsync(planted, ct);
        try
        {
            Write(directory, plan);
        }
        catch
        {
            RemoveFiles(planted);
            await _store.MarkRemovedAsync(planted.Id, _clock.GetUtcNow().UtcDateTime, CancellationToken.None);
            throw;
        }
        Interlocked.Increment(ref s_plantedVersion);
        Log.Information("[Decoys] Planted decoy credentials in {Directory} ({Files} files)", directory, plan.Files.Count);
        return new Lease(this, planted.Id, OpenLease(planted.Id, exclusive: false));
    }

    /// <inheritdoc />
    public async Task<int> CleanupAsync(CancellationToken ct = default)
    {
        var removed = 0;
        foreach (var bait in await _store.ListBaitsAsync(includeRemoved: false, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (await TryRemoveAsync(bait, TimeSpan.Zero, ct)) removed++;
        }
        return removed;
    }

    private async Task TryRemoveAsync(string baitId)
    {
        try
        {
            var bait = (await _store.ListBaitsAsync(includeRemoved: false)).FirstOrDefault(item => item.Id == baitId);
            // A session that just ended waits its turn: another session may be starting or ending here.
            if (bait is not null) await TryRemoveAsync(bait, RootLockWait, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Decoys] Could not remove decoy credentials {BaitId}; the cleanup job will retry", baitId);
        }
    }

    private async Task<bool> TryRemoveAsync(DecoyBait bait, TimeSpan lockWait, CancellationToken ct)
    {
        try
        {
            // The cleanup job does not wait: a busy root means a session is starting or ending there,
            // and the next pass retries.
            using var rootLock = await AcquireRootLockAsync(bait.RootPath, lockWait, ct);
            if (rootLock is null) return false;
            using var exclusive = TryOpenLease(bait.Id, exclusive: true);
            if (exclusive is null) return false;
            RemoveFiles(bait);
            await _store.MarkRemovedAsync(bait.Id, _clock.GetUtcNow().UtcDateTime, ct);
            Log.Information("[Decoys] Removed decoy credentials from {Directory}", bait.Directory);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Decoys] Could not remove decoy credentials from {Directory}; will retry", bait.Directory);
            return false;
        }
    }

    private static void Write(string directory, DecoyPlan plan)
    {
        Directory.CreateDirectory(directory);
        if (IsLink(directory)) throw new IOException($"The decoy directory is a link: {directory}");
        // The ignore file first, so Git never sees the other files, even for an instant.
        WriteNew(Path.Combine(directory, DecoyGenerator.GitIgnoreFileName), DecoyGenerator.GitIgnoreContent);
        foreach (var file in plan.Files)
            WriteNew(Path.Combine(directory, file.RelativePath), file.Content);
    }

    private static void WriteNew(string path, string content)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content));
    }

    /// <summary>
    /// The directory, its ignore file and every decoy are still there, unlinked, and the decoys still
    /// hold their markers.
    /// </summary>
    internal static bool IsIntact(DecoyBait bait)
    {
        if (!Directory.Exists(bait.Directory) || IsLink(bait.Directory)) return false;
        var ignore = Path.Combine(bait.Directory, DecoyGenerator.GitIgnoreFileName);
        if (!File.Exists(ignore) || IsLink(ignore) || File.ReadAllText(ignore) != DecoyGenerator.GitIgnoreContent) return false;
        foreach (var file in bait.Markers.GroupBy(marker => marker.RelativePath))
        {
            if (!IsPlainName(file.Key)) return false;
            var path = Path.Combine(bait.Directory, file.Key);
            if (!File.Exists(path) || IsLink(path)) return false;
            var content = File.ReadAllText(path);
            if (!file.All(marker => content.Contains(marker.Marker, StringComparison.Ordinal))) return false;
        }
        return true;
    }

    // A person or an agent deleted the ignore file alone: put it back so Git does not start listing
    // the decoys. (git clean -X removes the whole directory; the set is then planted afresh.) An
    // ignore file someone else wrote there is left alone.
    private static void RestoreIgnoreFile(DecoyBait bait)
    {
        try
        {
            if (!Directory.Exists(bait.Directory) || IsLink(bait.Directory)) return;
            var ignore = Path.Combine(bait.Directory, DecoyGenerator.GitIgnoreFileName);
            if (!File.Exists(ignore)) WriteNew(ignore, DecoyGenerator.GitIgnoreContent);
        }
        catch (IOException ex)
        {
            Log.Debug(ex, "[Decoys] Could not restore the ignore file in {Directory}", bait.Directory);
        }
    }

    /// <summary>Deletes the files VibeRails wrote, then the directory if nothing else is in it.</summary>
    internal static void RemoveFiles(DecoyBait bait)
    {
        if (!Directory.Exists(bait.Directory)) return;
        if (IsLink(bait.Directory))
        {
            Log.Warning("[Decoys] {Directory} is now a link; leaving it untouched", bait.Directory);
            return;
        }
        foreach (var file in bait.Markers.GroupBy(marker => marker.RelativePath))
        {
            if (!IsPlainName(file.Key)) continue;
            var path = Path.Combine(bait.Directory, file.Key);
            if (!File.Exists(path) || IsLink(path)) continue;
            // A file that no longer holds any of its markers is no longer ours to delete.
            var content = File.ReadAllText(path);
            if (file.Any(marker => content.Contains(marker.Marker, StringComparison.Ordinal)))
                File.Delete(path);
        }
        var ignore = Path.Combine(bait.Directory, DecoyGenerator.GitIgnoreFileName);
        if (File.Exists(ignore) && !IsLink(ignore) && File.ReadAllText(ignore) == DecoyGenerator.GitIgnoreContent)
            File.Delete(ignore);
        if (!Directory.EnumerateFileSystemEntries(bait.Directory).Any())
            Directory.Delete(bait.Directory);
    }

    private FileStream OpenLease(string baitId, bool exclusive) =>
        TryOpenLease(baitId, exclusive) ?? throw new IOException($"The decoy lease {baitId} is held exclusively.");

    private FileStream? TryOpenLease(string baitId, bool exclusive)
    {
        Directory.CreateDirectory(_leaseDirectory);
        var path = Path.Combine(_leaseDirectory, baitId + ".lease");
        try
        {
            // An exclusive holder removes the set and the record together, so its lease file can go
            // with it; nobody takes a lease on a removed set.
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                exclusive ? FileShare.None : FileShare.ReadWrite, 1,
                exclusive ? FileOptions.DeleteOnClose : FileOptions.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private async Task<FileStream?> AcquireRootLockAsync(string root, TimeSpan wait, CancellationToken ct)
    {
        Directory.CreateDirectory(_leaseDirectory);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root)))[..16];
        var path = Path.Combine(_leaseDirectory, "root-" + key + ".lock");
        var deadline = _clock.GetUtcNow() + wait;
        while (true)
        {
            try
            {
                // Lock files stay in place: unlinking one would let another process lock a new file
                // while the first holder still believes it owns the root.
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (_clock.GetUtcNow() < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    private static bool IsPlainName(string relativePath) =>
        !string.IsNullOrWhiteSpace(relativePath) && Path.GetFileName(relativePath) == relativePath
        && relativePath is not "." and not "..";

    private static bool IsLink(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool SamePath(string first, string second) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), PathComparison);

    private static string DefaultSandboxBasePath()
    {
        var configured = ParserConfigs.GetSandboxPath();
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(PathConstants.GetInstallDirPath(), PathConstants.SANDBOXES_SUBDIR)
            : configured;
    }

    /// <summary>A session's hold on a set. Disposing it tries to remove the set when no other session holds it.</summary>
    private sealed class Lease(DecoyService owner, string baitId, FileStream stream) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            stream.Dispose();
            _ = Task.Run(() => owner.TryRemoveAsync(baitId));
        }
    }
}
