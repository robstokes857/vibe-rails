using VibeRails.Services.GitPreflight;

namespace VibeRails.Services.VCA;

/// <summary>Bounded text for an already path-checked rule file or working-tree input.</summary>
internal static class ValidationText
{
    public static async Task<string> ReadAsync(string path, CancellationToken ct)
    {
        const int limit = GitStagedSnapshotProvider.MaximumTextFileBytes;
        ct.ThrowIfCancellationRequested();
        await using var stream = File.OpenRead(path);
        long length = stream.Length;
        if (length > limit) throw new InvalidDataException("File exceeds the 5 MiB validation limit.");

        // Read at most one byte beyond the original size. File.ReadAllTextAsync would
        // keep allocating if a writer appended data after the length check.
        var bytes = new byte[(int)length + 1];
        int read = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct);
        if (read == bytes.Length) throw new InvalidDataException("File grew during validation. Retry the check.");
        using var reader = new StreamReader(new MemoryStream(bytes, 0, read));
        return reader.ReadToEnd();
    }

    // Refuse edits that would leave a policy the next read cannot validate. File.WriteAllLinesAsync
    // writes UTF-8 without a BOM and appends a platform newline to every line.
    public static Task WriteLinesAsync(string path, List<string> lines, CancellationToken ct)
    {
        long bytes = 0;
        foreach (var line in lines)
        {
            CheckLine(line);
            bytes += System.Text.Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
        }
        CheckSize(bytes);
        return File.WriteAllLinesAsync(path, lines, ct);
    }

    public static void CheckSize(long bytes)
    {
        if (bytes > GitStagedSnapshotProvider.MaximumTextFileBytes)
            throw new ArgumentException("The rule file would exceed the 5 MiB validation limit.");
    }

    public static void CheckLine(string line)
    {
        if (line.Length > AgentRuleSectionReader.MaxLineLength)
            throw new ArgumentException($"Rule file lines must be at most {AgentRuleSectionReader.MaxLineLength} characters.");
    }

    public static async Task<List<string>> ReadLinesAsync(string path, CancellationToken ct)
    {
        using var reader = new StringReader(await ReadAsync(path, ct));
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }
}
