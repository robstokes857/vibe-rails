using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Security.Cryptography;
using BitMiracle.LibJpeg.Classic;
using Microsoft.Extensions.Caching.Memory;

namespace TokenSaver;

/// <summary>Small, opaque, single-frame subset only. Reject unreviewed metadata before allocating a raster.</summary>
internal static class ScreenshotCodec
{
    private static readonly MemoryCache Cache = new(new MemoryCacheOptions { SizeLimit = 16 * 1024 * 1024 });
    private static readonly Lock CodecLock = new();
    private sealed record Result(byte[]? Bytes, string? Reason);
    private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];

    internal static byte[]? Resize(byte[] file, bool png, ref long remaining, ImageReport report)
    {
        var (w, h) = png ? PngSize(file) : JpegSize(file);
        long area = (long)w * h;
        if (w < 640 || h < 480 || w > 4096 || h > 4096 || area > 8_500_000 || area > remaining)
        {
            report.Skip("dimensions");
            return null;
        }
        remaining -= area;
        var key = Convert.ToHexString(SHA256.HashData(file));
        lock (CodecLock)
        {
            if (!Cache.TryGetValue(key, out Result? result) || result is null)
            {
                var raster = png ? ReadPng(file, w, h) : ReadJpeg(file, w, h);
                result = HasFineDetail(raster, w, h) ? new(null, "detail") : Encode(raster, w, h, png, file.Length);
                Cache.Set(key, result, new MemoryCacheEntryOptions()
                    .SetSize(512 + (result.Bytes?.Length ?? 0)).SetSlidingExpiration(TimeSpan.FromMinutes(15)));
            }
            else report.CacheHits++;
            if (result.Reason is not null) report.Skip(result.Reason);
            return result.Bytes;
        }
    }

    // Count closely spaced contrasting edges on both axes. Small strokes, grids and text
    // survive a low global edge density, so a single busy line can veto a resize.
    private static bool HasFineDetail(byte[] rgb, int w, int h)
    {
        var lastY = new int[w];
        Array.Fill(lastY, -20);
        int fine = 0, edges = 0;
        for (int y = 0; y < h; y++)
        {
            int lastX = -20, row = 0;
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 3;
                if (x > 0 && Edge(rgb, i, i - 3))
                {
                    edges++;
                    if (x - lastX <= 5) row++;
                    lastX = x;
                }
                if (y > 0 && Edge(rgb, i, i - w * 3))
                {
                    edges++;
                    if (y - lastY[x] <= 5) row++;
                    lastY[x] = y;
                }
            }
            fine += row;
            if (row > 7 || fine > 32 || edges > w * h / 28) return true;
        }
        return false;
    }

    private static bool Edge(byte[] rgb, int i, int j) =>
        Math.Abs(rgb[i] - rgb[j]) + Math.Abs(rgb[i + 1] - rgb[j + 1]) + Math.Abs(rgb[i + 2] - rgb[j + 2]) > 110;

    private static Result Encode(byte[] rgb, int w, int h, bool png, int original)
    {
        int width = (w * 95 + 50) / 100, height = (h * 95 + 50) / 100;
        var output = Resample(rgb, w, h, width, height);
        var bytes = png ? WritePng(output, width, height) : WriteJpeg(output, width, height);
        return bytes.Length + 128 < original ? new(bytes, null) : new(null, "growth");
    }

    private static byte[] Resample(byte[] rgb, int w, int h, int width, int height)
    {
        var output = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            double sy = (y + .5) * h / height - .5;
            int iy = (int)sy;
            double fy = sy - iy;
            for (int x = 0; x < width; x++)
            {
                double sx = (x + .5) * w / width - .5;
                int ix = (int)sx;
                double fx = sx - ix;
                for (int c = 0; c < 3; c++)
                {
                    int top = (iy * w + ix) * 3 + c, bottom = top + w * 3;
                    double a = rgb[top] * (1 - fx) + rgb[top + 3] * fx;
                    double b = rgb[bottom] * (1 - fx) + rgb[bottom + 3] * fx;
                    output[(y * width + x) * 3 + c] = (byte)Math.Round(a * (1 - fy) + b * fy);
                }
            }
        }
        return output;
    }

    private static (int, int) PngSize(ReadOnlySpan<byte> data)
    {
        if (!data.StartsWith(Signature) || !data.Slice(12, 4).SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(data[8..]) != 13 || data[24] != 8 || data[25] is not (2 or 6)
            || data[26] != 0 || data[27] != 0 || data[28] != 0) throw new InvalidDataException();
        return (BinaryPrimitives.ReadInt32BigEndian(data[16..]), BinaryPrimitives.ReadInt32BigEndian(data[20..]));
    }

    internal static byte[] ReadPng(ReadOnlySpan<byte> data, int w, int h, bool verifyOutput = false)
    {
        using var compressed = new MemoryStream();
        int bpp = data[25] == 6 ? 4 : 3;
        ReadChunks(data, compressed, verifyOutput);
        compressed.Position = 0;
        using var z = new ZLibStream(compressed, CompressionMode.Decompress);
        byte[] pixels = new byte[w * h * 3], prior = new byte[w * bpp], row = new byte[w * bpp];
        uint sum = 1, weighted = 0;
        for (int y = 0; y < h; y++)
        {
            int filter = z.ReadByte();
            z.ReadExactly(row);
            sum = (sum + (uint)filter) % 65521;
            weighted = (weighted + sum) % 65521;
            for (int i = 0; i < row.Length; i++)
            {
                sum = (sum + row[i]) % 65521;
                weighted = (weighted + sum) % 65521;
                row[i] = Unfilter(row, prior, i, bpp, filter);
                if (i % bpp < 3) pixels[(y * w + i / bpp) * 3 + i % bpp] = row[i];
                else if (row[i] != 255) throw new InvalidDataException();
            }
            (row, prior) = (prior, row);
        }
        // ZLibStream can report EOF for a truncated trailer. Require the Adler-32 of all
        // original filtered scanlines as well as valid PNG chunk CRCs.
        if (z.ReadByte() != -1 || compressed.Length < 6 ||
            BinaryPrimitives.ReadUInt32BigEndian(compressed.GetBuffer().AsSpan((int)compressed.Length - 4))
                != ((weighted << 16) | sum)) throw new InvalidDataException();
        return pixels;
    }

    private static void ReadChunks(ReadOnlySpan<byte> data, MemoryStream compressed, bool verifyOutput)
    {
        int p = 8;
        for (int n = 0; ; n++)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(data[p..]);
            if (n > 4096 || len < 0 || len > data.Length - p - 12) throw new InvalidDataException();
            var chunk = data.Slice(p + 4, len + 4);
            if (Crc32.HashToUInt32(chunk) != BinaryPrimitives.ReadUInt32BigEndian(data[(p + 8 + len)..]))
                throw new InvalidDataException();
            p += len + 12;
            if (n == 0) continue;
            var name = chunk[..4];
            if (name.SequenceEqual("IEND"u8) && len == 0 && p == data.Length) break;
            if (verifyOutput && chunk.SequenceEqual("tEXtSoftware\0TokenSaver"u8)) continue;
            if (name.SequenceEqual("IDAT"u8)) compressed.Write(chunk[4..]);
            else if (compressed.Length != 0 || !(name.SequenceEqual("sRGB"u8) && len == 1 ||
                name.SequenceEqual("pHYs"u8) && len == 9 && chunk.Slice(4,4).SequenceEqual(chunk.Slice(8,4))))
                throw new InvalidDataException();
        }
    }

    private static byte Unfilter(byte[] row, byte[] prior, int i, int bpp, int filter)
    {
        int a = i < bpp ? 0 : row[i - bpp], b = prior[i], c = i < bpp ? 0 : prior[i - bpp];
        int prediction = filter switch
        {
            0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, 4 => Paeth(a, b, c),
            _ => throw new InvalidDataException()
        };
        return unchecked((byte)(row[i] + prediction));
    }

    private static int Paeth(int a, int b, int c)
    {
        int pa = Math.Abs(b - c), pb = Math.Abs(a - c), pc = Math.Abs(a + b - 2 * c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    internal static byte[] WritePng(byte[] rgb, int w, int h, bool mark = true)
    {
        using var dest = new MemoryStream();
        dest.Write(Signature);
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, w);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], h);
        header[8] = 8;
        header[9] = 2;
        Chunk("IHDR"u8, header);
        if (mark) Chunk("tEXt"u8, "Software\0TokenSaver"u8);
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, true))
        {
            var row = new byte[w * 3 + 1];
            row[0] = 1;
            for (int y = 0; y < h; y++)
            {
                int start = y * w * 3;
                for (int i = 0; i < w * 3; i++)
                    row[i + 1] = unchecked((byte)(rgb[start + i] - (i < 3 ? 0 : rgb[start + i - 3])));
                z.Write(row);
            }
        }
        Chunk("IDAT"u8, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
        Chunk("IEND"u8, []);
        return dest.ToArray();

        void Chunk(ReadOnlySpan<byte> type, ReadOnlySpan<byte> bytes)
        {
            Span<byte> value = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(value, bytes.Length);
            dest.Write(value);
            var pos = (int)dest.Position;
            dest.Write(type);
            dest.Write(bytes);
            BinaryPrimitives.WriteUInt32BigEndian(value, Crc32.HashToUInt32(dest.GetBuffer().AsSpan(pos, bytes.Length + 4)));
            dest.Write(value);
        }
    }

    private static (int, int) JpegSize(ReadOnlySpan<byte> data)
    {
        if (data[0] != 255 || data[1] != 216 || data[^2] != 255 || data[^1] != 217) throw new InvalidDataException();
        int width = 0, height = 0, pos = 2;
        for (int n = 0; n < 256; n++)
        {
            if (data[pos++] != 255) throw new InvalidDataException();
            var marker = data[pos++];
            int length = BinaryPrimitives.ReadUInt16BigEndian(data[pos..]);
            if (length < 2) throw new InvalidDataException();
            var segment = data.Slice(pos + 2, length - 2);
            pos += length;
            if (marker == 0xc0 && width == 0 && segment.Length == 15 && segment[0] == 8 && segment[5] == 3)
            {
                width = BinaryPrimitives.ReadUInt16BigEndian(segment[3..]);
                height = BinaryPrimitives.ReadUInt16BigEndian(segment[1..]);
            }
            else if (marker == 0xda && segment[0] == 3)
            {
                for (; pos < data.Length - 2; pos++)
                    if (data[pos] == 255 && data[++pos] != 0) throw new InvalidDataException();
                return (width, height);
            }
            else if (marker is not (0xdb or 0xc4) && !(marker == 0xe0 && segment.StartsWith("JFIF\0"u8)))
                throw new InvalidDataException();
        }
        throw new InvalidDataException();
    }

    internal static byte[] ReadJpeg(byte[] file, int w, int h)
    {
        using var stream = new MemoryStream(file);
        var errors = new jpeg_error_mgr();
        var codec = new jpeg_decompress_struct(errors);
        codec.jpeg_stdio_src(stream);
        codec.jpeg_read_header(true);
        codec.Out_color_space = J_COLOR_SPACE.JCS_RGB;
        if (codec.Image_width != w || codec.Image_height != h || !codec.jpeg_start_decompress()) throw new InvalidDataException();
        var pixels = new byte[w * h * 3];
        byte[][] row = [new byte[w * 3]];
        for (int y = 0; y < h; y++)
        {
            if (codec.jpeg_read_scanlines(row, 1) != 1) throw new InvalidDataException();
            row[0].CopyTo(pixels, y * w * 3);
        }
        if (!codec.jpeg_finish_decompress() || errors.Num_warnings != 0) throw new InvalidDataException();
        return pixels;
    }

    internal static byte[] WriteJpeg(byte[] rgb, int w, int h, bool mark = true)
    {
        using var dest = new MemoryStream();
        var codec = new jpeg_compress_struct
        {
            Image_width = w, Image_height = h, Input_components = 3, In_color_space = J_COLOR_SPACE.JCS_RGB
        };
        codec.jpeg_stdio_dest(dest);
        codec.jpeg_set_defaults();
        codec.jpeg_set_quality(mark ? 94 : 100, true);
        codec.jpeg_start_compress(true);
        if (mark) codec.jpeg_write_marker(0xfe, "TokenSaver"u8.ToArray());
        byte[][] row = [new byte[w * 3]];
        for (int y = 0; y < h; y++)
        {
            Array.Copy(rgb, y * w * 3, row[0], 0, w * 3);
            codec.jpeg_write_scanlines(row, 1);
        }
        codec.jpeg_finish_compress();
        return dest.ToArray();
    }
}
