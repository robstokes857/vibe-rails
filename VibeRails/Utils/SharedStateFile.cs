using Serilog;

namespace VibeRails.Utils;

/// <summary>A small record that <see cref="SharedStateFile{T}"/> keeps as one line of text.</summary>
internal interface ISharedRecord<TSelf> where TSelf : class, ISharedRecord<TSelf>
{
    /// <summary>The record before anything was written; also what a missing file holds.</summary>
    static abstract TSelf Fresh { get; }

    /// <summary>Anything unreadable is <see cref="Fresh"/>: only the owning class writes the file.</summary>
    static abstract TSelf Parse(string text);

    string Serialize();
}

/// <summary>
/// One small record shared by every VibeRails process on this machine: read, changed and replaced
/// under a cross-process lock (the file's path plus <c>.lock</c>). While the file cannot be used,
/// this process keeps its own copy for a minute before it tries the file again, so a file that
/// reads but cannot be written does not lose a change. Without a path the record lives in memory.
/// </summary>
internal sealed class SharedStateFile<T> where T : class, ISharedRecord<T>
{
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FileRetryInterval = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly string? _path;
    private readonly Func<DateTime> _clock;
    private T _memory = T.Fresh;
    private DateTime _fileRetryUtc = DateTime.MinValue;

    internal SharedStateFile(string? path, Func<DateTime> clock)
    {
        _path = path;
        _clock = clock;
    }

    /// <summary>
    /// Applies <paramref name="change"/> to the saved record and saves what it returns when that
    /// differs from what was read. Callers in every process are serialized by the file lock.
    /// </summary>
    internal TResult Update<TResult>(Func<T, (T Next, TResult Result)> change)
    {
        lock (_gate)
        {
            if (_path is not null && _clock() >= _fileRetryUtc && TryUpdateFile(_path, change, out var result))
                return result;

            var (next, memoryResult) = change(_memory);
            _memory = next;
            return memoryResult;
        }
    }

    private bool TryUpdateFile<TResult>(string path, Func<T, (T Next, TResult Result)> change, out TResult result)
    {
        try
        {
            using var held = CrossProcessFileLock.Acquire(path + ".lock", LockWait);
            var saved = Read(path);
            (var next, result) = change(saved);
            if (!next.Equals(saved))
                AtomicFile.WriteAllText(path, next.Serialize());
            _memory = next;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            _fileRetryUtc = _clock() + FileRetryInterval;
            Log.Warning("[State] {File} is unavailable; this process keeps its own copy for now ({ExceptionType})",
                Path.GetFileName(path), ex.GetType().Name);
            result = default!;
            return false;
        }
    }

    private static T Read(string path)
    {
        try
        {
            return T.Parse(AtomicFile.ReadAllText(path));
        }
        catch (FileNotFoundException)
        {
            return T.Fresh;
        }
    }
}
