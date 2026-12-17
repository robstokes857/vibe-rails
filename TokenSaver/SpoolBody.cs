using System.Buffers;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace TokenSaver;

/// <summary>
/// An unchanged, oversized request. The relay, SQLite writer and scanner each own one reference.
/// The last release deletes the file and returns its 500 MiB reservation, including on queue rejection.
/// </summary>
public sealed class SpoolBody : IDisposable
{
    internal const int MemoryLimit = 32 * 1024 * 1024;
    internal const int Capacity = 3;
    private static readonly SemaphoreSlim Slots = new(Capacity, Capacity);
    private static readonly SemaphoreSlim MemoryReads = new(4, 4);
    internal static int Reserved => Capacity - Slots.CurrentCount;
    internal bool Released => Volatile.Read(ref _references) == 0;
    private readonly FileStream _file;
    private int _references = 1;
    private readonly Envelope _envelope = new();
    /// <summary>Bounded structural copy for model and tool attribution. Full bytes remain on disk.</summary>
    public ReadOnlyMemory<byte> InspectionEnvelope => _envelope.Bytes;
    public long Length => _file.Length;

    private SpoolBody()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        _file = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), options);
    }

    /// <summary>Reserve a reader while the calling sink still owns a live reference.</summary>
    public SpoolBody Retain()
    {
        int references;
        do
        {
            references = Volatile.Read(ref _references);
            ObjectDisposedException.ThrowIf(references == 0, this);
        } while (Interlocked.CompareExchange(ref _references, references + 1, references) != references);
        return this;
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _references) != 0) return;
        try { _file.Dispose(); }
        finally { Slots.Release(); }
    }

    private static async Task<SpoolBody> ReserveAsync(CancellationToken ct)
    {
        await Slots.WaitAsync(ct);
        try { return new SpoolBody(); }
        catch { Slots.Release(); throw; }
    }

    internal static async Task<(byte[]? Bytes, SpoolBody? File)> ReadAsync(HttpRequest request, int limit, CancellationToken ct)
    {
        using var prefix = new MemoryStream();
        byte[]? buffer = null;
        SpoolBody? spool = null;
        var buffering = false;
        try
        {
            if (request.ContentLength is null or <= MemoryLimit)
            {
                await MemoryReads.WaitAsync(ct);
                buffering = true;
                if (request.ContentLength is long length)
                {
                    var body = new byte[(int)length];
                    await request.Body.ReadExactlyAsync(body, ct);
                    return (body, null);
                }
            }
            buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            long total = 0;
            while (true)
            {
                var count = await request.Body.ReadAsync(buffer, ct);
                if (count == 0) break;
                total += count;
                if (total > limit)
                    throw new BadHttpRequestException("Local LLM request limit exceeded.", StatusCodes.Status413PayloadTooLarge);
                if (spool is null && total <= MemoryLimit && request.ContentLength is null)
                {
                    prefix.Write(buffer, 0, count);
                    continue;
                }
                if (spool is null)
                {
                    // An unknown-length upload has crossed the in-memory threshold.
                    // Small requests must still get through when every file is in use.
                    if (buffering)
                    {
                        MemoryReads.Release();
                        buffering = false;
                    }
                    spool = await ReserveAsync(ct);
                    if (prefix.Length != 0)
                    {
                        var initial = prefix.GetBuffer().AsMemory(0, (int)prefix.Length);
                        spool._envelope.Append(initial.Span);
                        await spool._file.WriteAsync(initial, ct);
                    }
                }
                spool._envelope.Append(buffer.AsSpan(0, count));
                await spool._file.WriteAsync(buffer.AsMemory(0, count), ct);
            }
            if (request.ContentLength is long declared && total != declared) throw new EndOfStreamException();
            if (spool is null) return (prefix.ToArray(), null);
            await spool._file.FlushAsync(ct);
            return (null, spool);
        }
        catch
        {
            spool?.Dispose();
            throw;
        }
        finally
        {
            if (buffering) MemoryReads.Release();
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    /// <summary>Independent cursors for concurrent readers. Memory is valid until the next iteration.</summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> BlocksAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var block = new byte[64 * 1024];
        var length = Length;
        for (long offset = 0; offset < length;)
        {
            var read = await RandomAccess.ReadAsync(_file.SafeFileHandle, block, offset, ct);
            if (read == 0) throw new EndOfStreamException();
            yield return block.AsMemory(0, read);
            offset += read;
        }
    }

    /// <summary>Decode once per consumer, including scalar values split across block boundaries.</summary>
    public async IAsyncEnumerable<string> TextAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[Encoding.UTF8.GetMaxCharCount(64 * 1024)];
        await foreach (var block in BlocksAsync(ct))
        {
            var count = decoder.GetChars(block.Span, chars, false);
            yield return new string(chars, 0, count);
        }
        var tail = decoder.GetChars([], chars, true);
        if (tail != 0) yield return new string(chars, 0, tail);
    }


    // Drop only the middle of long base64-like runs within JSON strings. Preserve valid JSON,
    // the structural fields following a screenshot, and both ends of long tool outputs.
    private sealed class Envelope
    {
        private const int Limit = 4 * 1024 * 1024;
        private static readonly SearchValues<byte> Base64 = SearchValues.Create(
            "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+/"u8);
        private readonly MemoryStream _output = new();
        private readonly byte[] _tail = new byte[512];
        private int _run;
        private bool _quoted, _escaped;
        private bool _overflow;
        internal ReadOnlyMemory<byte> Bytes => _overflow ? default : _output.GetBuffer().AsMemory(0, (int)_output.Length);

        private void AppendRun(ReadOnlySpan<byte> chunk)
        {
            int keep = Math.Min(chunk.Length, Math.Max(0, 4096 - _run));
            _output.Write(chunk[..keep]);
            _run += chunk.Length;
            int count = Math.Min(chunk.Length - keep, _tail.Length);
            if (count > 0)
            {
                _tail.AsSpan(count).CopyTo(_tail);
                chunk.Slice(chunk.Length - count, count).CopyTo(_tail.AsSpan(_tail.Length - count));
            }
        }

        internal void Append(ReadOnlySpan<byte> input)
        {
            while (!_overflow && !input.IsEmpty)
            {
                if (_output.Length > Limit - 5120) { _overflow = true; break; }
                if (_quoted && !_escaped)
                {
                    int length = input.IndexOfAnyExcept(Base64);
                    if (length < 0) length = input.Length;
                    if (length > 0)
                    {
                        AppendRun(input[..length]);
                        input = input[length..];
                        continue;
                    }
                }
                if (_run > 4096) _output.Write(_tail.AsSpan(^Math.Min(_run - 4096, _tail.Length)..));
                _run = 0;
                byte ch = input[0];
                if (_escaped) _escaped = false;
                else if (ch == 34) _quoted = !_quoted;
                else if (_quoted && ch == 92) _escaped = true;
                _output.WriteByte(ch);
                input = input[1..];
            }
        }
    }

    internal HttpContent Content() => new Upload(this);

    private sealed class Upload(SpoolBody body) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = body.Length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            using var reader = body.Retain();
            await foreach (var block in reader.BlocksAsync(ct)) await stream.WriteAsync(block, ct);
        }
    }
}
