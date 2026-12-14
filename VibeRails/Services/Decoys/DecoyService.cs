using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Serilog;
using VibeRails.DB;
using VibeRails.Interfaces;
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
    Task<IDisposable?> AcquireAsync(string workingDirectory, CancellationToken ct = default, string? sessionId = null);

    /// <summary>Watch one private OpenCode launch. The plugin must signal readiness before planting.</summary>
    IDisposable? WatchOpenCode(Dictionary<string, string> environment, string sessionId, string workDir,
        string provider, IAppEventBus events);

    /// <summary>Returns the exact set held by this terminal, if any.</summary>
    DecoyBait? ActiveBait(string sessionId);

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
/// Only files VibeRails wrote are deleted, and only if their bytes still match exactly. A decoy
/// directory that became a link is left alone.
/// </summary>
public sealed class DecoyService : IDecoyService
{
    private readonly ConcurrentDictionary<string, DecoyBait> _active = new();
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
    public async Task<IDisposable?> AcquireAsync(string workingDirectory, CancellationToken ct = default, string? sessionId = null)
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
                return Hold(bait, sessionId);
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
            Write(planted, plan);
        }
        catch
        {
            RemoveFiles(planted);
            await _store.MarkRemovedAsync(planted.Id, _clock.GetUtcNow().UtcDateTime, CancellationToken.None);
            throw;
        }
        Interlocked.Increment(ref s_plantedVersion);
        Log.Information("[Decoys] Planted decoy credentials in {Directory} ({Files} files)", directory, plan.Files.Count);
        return Hold(planted, sessionId);
    }

    /// <inheritdoc />
    public IDisposable? WatchOpenCode(Dictionary<string, string> environment, string sessionId, string workDir,
        string provider, IAppEventBus events) =>
        OpenCodeDecoyMonitor.Start(environment, sessionId, workDir, provider, this, _store, events);

    /// <inheritdoc />
    public DecoyBait? ActiveBait(string sessionId) => _active.GetValueOrDefault(sessionId);

    private Lease Hold(DecoyBait bait, string? sessionId)
    {
        var lease = new Lease(this, bait, OpenLease(bait.Id, exclusive: false), sessionId);
        if (sessionId is not null) _active[sessionId] = bait;
        return lease;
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

    internal async Task<bool> TryRemoveAsync(DecoyBait bait, TimeSpan lockWait, CancellationToken ct)
    {
        try
        {
            // The cleanup job does not wait: a busy root means a session is starting or ending there,
            // and the next pass retries.
            using var rootLock = await AcquireRootLockAsync(bait.RootPath, lockWait, ct);
            if (rootLock is null) return false;
            // The sweep's snapshot may predate a close and replant at the very same path.
            var current = (await _store.ListBaitsAsync(includeRemoved: false, ct)).SingleOrDefault(item =>
                item.Id == bait.Id && SamePath(item.RootPath, bait.RootPath) && SamePath(item.Directory, bait.Directory));
            if (current is null) return false;
            bait = current;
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

    private static void Write(DecoyBait bait, DecoyPlan plan)
    {
        var directory = bait.Directory;
        Directory.CreateDirectory(directory);
        if (IsLink(directory)) throw new IOException($"The decoy directory is a link: {directory}");
        // The ignore file first, so Git never sees the other files, even for an instant.
        WriteNew(Path.Combine(directory, DecoyGenerator.GitIgnoreFileName), DecoyGenerator.GitIgnoreContent(bait.Id));
        foreach (var file in plan.Files)
            WriteNew(Path.Combine(directory, file.RelativePath), file.Content);
    }

    private static void WriteNew(string path, string content)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content));
    }

    internal static bool IsIntact(DecoyBait bait) =>
        OwnedNotice(bait) is { } file && Matches(file.Path, file.Content)
        && Matches(Path.Combine(bait.Directory, DecoyGenerator.GitIgnoreFileName), DecoyGenerator.GitIgnoreContent(bait.Id));

    // Old credential-shaped sets did not store their original bytes. Retire their records without
    // guessing ownership from a remaining marker, including when someone edited only one line.
    private static (string Path, string Content)? OwnedNotice(DecoyBait bait)
    {
        if (bait.Markers is not [{ Kind: DecoyGenerator.NoticeKind } marker]
            || marker.Marker.Length != 32 || !marker.Marker.All(char.IsAsciiHexDigit)
            || !DecoyGenerator.Paths.Contains((bait.DirectoryName, marker.RelativePath))
            || !SamePath(Path.Combine(bait.RootPath, bait.DirectoryName), bait.Directory)
            || !Directory.Exists(bait.Directory) || IsLink(bait.Directory)) return null;
        return (Path.Combine(bait.Directory, marker.RelativePath), DecoyGenerator.Notice(marker.Marker));
    }

    private static bool Matches(string path, string content, bool delete = false)
    {
        if (!File.Exists(path) || IsLink(path)) return false;
        var expected = Encoding.UTF8.GetBytes(content);
        // On Windows, deny writers until the checked file is marked for deletion.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length != expected.Length) return false;
        var actual = new byte[expected.Length];
        stream.ReadExactly(actual);
        if (!actual.AsSpan().SequenceEqual(expected)) return false;
        if (delete) File.Delete(path);
        return true;
    }

    // A person or an agent deleted the ignore file alone: put it back so Git does not start listing
    // the decoys. (git clean -X removes the whole directory; the set is then planted afresh.) An
    // ignore file someone else wrote there is left alone.
    private static void RestoreIgnoreFile(DecoyBait bait)
    {
        try
        {
            if (OwnedNotice(bait) is not { } file || !Matches(file.Path, file.Content)) return;
            var ignore = Path.Combine(bait.Directory, DecoyGenerator.GitIgnoreFileName);
            if (!File.Exists(ignore)) WriteNew(ignore, DecoyGenerator.GitIgnoreContent(bait.Id));
        }
        catch (IOException ex)
        {
            Log.Debug(ex, "[Decoys] Could not restore the ignore file in {Directory}", bait.Directory);
        }
    }

    /// <summary>Deletes the files VibeRails wrote, then the directory if nothing else is in it.</summary>
    internal static void RemoveFiles(DecoyBait bait)
    {
        if (OwnedNotice(bait) is not { } file) return;
        var removedNotice = Matches(file.Path, file.Content, delete: true);
        // Leave edited notices ignored. A replacement directory or extra user files also make
        // ownership of the ignore file uncertain.
        var ignore = Path.Combine(bait.Directory, DecoyGenerator.GitIgnoreFileName);
        if (Directory.EnumerateFileSystemEntries(bait.Directory).Any(entry => !SamePath(entry, ignore))) return;
        var removedIgnore = Matches(ignore, DecoyGenerator.GitIgnoreContent(bait.Id), delete: true);
        if ((removedNotice || removedIgnore) && !Directory.EnumerateFileSystemEntries(bait.Directory).Any())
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
    private sealed class Lease(DecoyService owner, DecoyBait bait, FileStream stream, string? sessionId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (sessionId is not null) owner._active.TryRemove(new KeyValuePair<string, DecoyBait>(sessionId, bait));
            stream.Dispose();
            _ = Task.Run(() => owner.TryRemoveAsync(bait.Id));
        }
    }
}
