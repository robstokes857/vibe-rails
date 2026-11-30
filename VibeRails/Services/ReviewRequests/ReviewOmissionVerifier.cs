using System.Globalization;
using System.Text;
using VibeRails.Services.Git;
using VibeRails.Services.GitPreflight;

namespace VibeRails.Services.ReviewRequests;

/// <summary>
/// Checks why text was withheld before a rebuilt review tree may be signed. A matching tree only
/// proves the bytes, not that the requester's binary/size labels describe them honestly.
/// </summary>
internal static class ReviewOmissionVerifier
{
    internal static async Task<ReviewTreeRebuildResult?> VerifyAsync(
        string repositoryPath,
        IReadOnlyList<ReviewBundleFile> files,
        IReadOnlyDictionary<string, ReviewBaseEntry> baseEntries,
        CancellationToken cancellationToken)
    {
        var omitted = files.Where(file => file.Omitted is not null).ToList();
        if (omitted.Count == 0) return null;

        // Ask for sizes first, so even a deleted multi-gigabyte blob is never read into memory.
        // The ids come from the verified local base tree, not from requester-supplied fields.
        var ids = omitted.Where(file => file.Change != "added")
            .Select(file => baseEntries[file.PreviousPath ?? file.Path].ObjectId)
            .Distinct(StringComparer.Ordinal).ToList();
        var sizes = await ReadSizesAsync(repositoryPath, ids, cancellationToken);
        if (sizes is null) return Unverifiable();

        long textBudget = ReviewBundleCapture.MaxBundleContentBytes;
        long wireBudget = ReviewBundleCapture.MaxBundleWireBytes;
        await using var blobs = new GitBlobBatchReader(repositoryPath, ReviewTreeRebuilder.GitTimeout);
        foreach (var file in files.OrderBy(file => file.Path, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Omitted is null)
            {
                textBudget -= (long)ReviewBundleCapture.Utf8Length(file.Before) + ReviewBundleCapture.Utf8Length(file.After);
                wireBudget -= ReviewBundleCapture.WireSize(file.Before) + ReviewBundleCapture.WireSize(file.After);
                continue;
            }

            var before = new Content(0, false, null);
            if (file.Change != "added")
            {
                var id = baseEntries[file.PreviousPath ?? file.Path].ObjectId;
                var size = sizes[id];
                before = new Content(size, false, null);
                if (size <= ReviewBundleCapture.MaxFileContentBytes)
                {
                    var bytes = await blobs.TryReadBlobAsync(id, size, cancellationToken);
                    if (bytes is null || bytes.LongLength != size) return Unverifiable();
                    before = Describe(bytes);
                }
            }

            byte[]? staged = null;
            var after = new Content(0, false, null);
            if (file.Change != "deleted")
            {
                if (!ReviewTreeRebuilder.TryStagedBytes(file, out staged)) return Unverifiable();
                after = Describe(staged);
            }

            var sizeOfText = before.Size + after.Size;
            var expected = before.Binary || after.Binary ? ReviewBundleOmission.Binary
                : sizeOfText > ReviewBundleCapture.MaxFileContentBytes ? ReviewBundleOmission.Oversized
                : sizeOfText > textBudget
                    || ReviewBundleCapture.WireSize(before.Text) + ReviewBundleCapture.WireSize(after.Text) > wireBudget
                    ? ReviewBundleOmission.BundleLimit : null;
            // A size omission is also true for a binary-to-large-text transition. Capture may
            // lack the old binary text, but the verifier has its real size from the base tree.
            var justified = file.Omitted == expected
                || file.Omitted == ReviewBundleOmission.Oversized && sizeOfText > ReviewBundleCapture.MaxFileContentBytes;
            if (!justified)
            {
                return new(false, "invalid_omission",
                    $"{file.Path} is listed without text as {file.Omitted}, but its content "
                    + (expected is null ? "fits the review's text limits" : $"requires the label {expected}")
                    + ". The request misdescribes what was hidden. Ask the requester to capture it again. Nothing was signed.");
            }

            // Only text actually shown consumes the text budget. Carried bytes consume the wire
            // budget in path order, as in capture. Re-encode to exclude padding/whitespace tricks.
            if (staged is not null)
                wireBudget -= ReviewBundleCapture.WireSize(Convert.ToBase64String(staged));
        }
        return null;
    }

    private sealed record Content(long Size, bool Binary, string? Text);

    private static Content Describe(byte[] bytes)
    {
        var text = GitStagedSnapshotProvider.DecodeText(bytes, out var binary);
        return new Content(bytes.LongLength, binary, text);
    }

    private static ReviewTreeRebuildResult Unverifiable() => new(false, "omission_unverified",
        "The omitted text could not be checked against the base commit. Nothing was signed. Fetch the base and try again.");

    private static async Task<Dictionary<string, long>?> ReadSizesAsync(
        string repositoryPath, IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        if (ids.Count == 0) return sizes;
        var result = await GitCli.RunAsync(repositoryPath, ["cat-file", "--batch-check"],
            cancellationToken, ReviewTreeRebuilder.GitTimeout, ids.Count * 128,
            standardInput: Encoding.ASCII.GetBytes(string.Join('\n', ids) + "\n"));
        if (!result.Succeeded) return null;
        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.TrimEnd('\r').Split(' ');
            if (fields.Length != 3 || fields[1] != "blob"
                || !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                || !sizes.TryAdd(fields[0], size)) return null;
        }
        return ids.All(sizes.ContainsKey) ? sizes : null;
    }
}
