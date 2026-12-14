using System.Buffers;
using System.Text;
using VibeRails.DB;

namespace VibeRails.Services.GitPreflight;

/// <summary>
/// Refuses a commit whose staged content holds a decoy credential VibeRails planted (VIBE-399). The
/// values are fake, so there is no reason to commit one, and a copied decoy key could trip a host's
/// secret scanning. Every marker ever recorded counts, including those of decoys already removed:
/// a value copied into a real file outlives the file it came from.
///
/// With no decoys recorded the step is skipped without a word, so a commit on a machine that never
/// used the feature prints nothing new. A store it cannot read is a warning, never a block. A block
/// is not an exception a signature can cover (<c>VcaHookRunner</c>): there is no rule to sign
/// against, and the fix is always to take the value out.
/// </summary>
public sealed class DecoyPreflightStep(IDecoyStore? store) : IGitPreflightStep
{
    public const string Id = "decoys";

    public string StepId => Id;
    public string DisplayName => "Decoy credentials";
    public bool CanBlock => true;

    public async Task<GitPreflightStepResult> ExecuteAsync(GitPreflightStepContext context, CancellationToken cancellationToken)
    {
        IReadOnlyList<DecoyBait> baits;
        try
        {
            baits = store is null ? [] : await store.ListBaitsAsync(includeRemoved: true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A locked or unreadable state.db must not stop every commit: say so and let it through.
            var message = "Could not read the recorded decoy credentials, so this change was not checked for them: " + ex.Message;
            await context.WriteOutputAsync(message, null, cancellationToken);
            return Result(GitPreflightStepStatus.Warning, "Decoy credentials were not checked.", [message]);
        }
        var markers = baits
            .SelectMany(bait => bait.Markers.Select(marker => (Bait: bait, Marker: marker)))
            .Where(pair => pair.Marker.Marker.Length >= 20)
            .DistinctBy(pair => pair.Marker.Marker)
            .ToList();
        if (markers.Count == 0)
            return Result(GitPreflightStepStatus.Skipped, "No decoy credentials are recorded.", []);

        var search = SearchValues.Create(markers.Select(pair => pair.Marker.Marker).ToArray(), StringComparison.Ordinal);
        var output = new List<string>();
        var incomplete = false;
        var blocked = false;
        await using var blobs = new GitBlobBatchReader(context.Snapshot.RepositoryPath);
        foreach (var file in context.Snapshot.Files)
        {
            if (!file.ExistsInIndex || file.StagedMode == "160000") continue;
            string? content = file.Content;
            if (content is null)
            {
                if (file.OmittedBlobId is { } id)
                    content = await ScanBlobAsync(blobs, id, search, markers.Max(pair => pair.Marker.Marker.Length), cancellationToken);
                if (content is null)
                {
                    incomplete = true;
                    var warning = $"Decoy check incomplete. Could not scan {file.RelativePath}.";
                    output.Add(warning);
                    await context.WriteOutputAsync(warning, null, cancellationToken);
                    continue;
                }
            }
            if (content.AsSpan().IndexOfAny(search) < 0) continue;
            blocked = true;
            foreach (var source in markers
                         .Where(pair => content.Contains(pair.Marker.Marker, StringComparison.Ordinal))
                         .DistinctBy(pair => (pair.Bait.Id, pair.Marker.RelativePath)))
            {
                var line = $"BLOCKED: {file.RelativePath} contains a fake credential VibeRails planted in "
                    + $"{Path.Combine(source.Bait.Directory, source.Marker.RelativePath)}. Take it out of the staged change.";
                output.Add(line);
                await context.WriteOutputAsync(line, null, cancellationToken);
            }
        }
        if (!blocked && incomplete)
            return Result(GitPreflightStepStatus.Warning, "Some files could not be checked for decoys.", output);
        if (!blocked)
            return Result(GitPreflightStepStatus.Passed, "No decoy credentials in this change.", []);

        const string why = "VibeRails plants these decoys to see whether an agent reads credentials it was not asked to use. "
            + "They are not real, and they must not be committed.";
        output.Add(why);
        await context.WriteOutputAsync(why, null, cancellationToken);
        return Result(GitPreflightStepStatus.Blocked, "The change contains a decoy credential.", output);
    }

    // All generated markers are ASCII. Latin-1 maps bytes one-to-one even for binary blobs.
    // Retain just enough overlap for a marker split across two chunks. Drain the blob on a hit
    // so the next batch request starts at its own header.
    private static async Task<string?> ScanBlobAsync(GitBlobBatchReader blobs, string id, SearchValues<string> search,
        int longest, CancellationToken ct)
    {
        var tail = "";
        string? match = null;
        var result = await blobs.TryReadBlobAsync(id, long.MaxValue, ct, chunk =>
        {
            if (match is not null) return;
            var window = tail + Encoding.Latin1.GetString(chunk.Span);
            if (window.AsSpan().IndexOfAny(search) >= 0) match = window;
            else tail = window[Math.Max(0, window.Length - longest + 1)..];
        });
        return match ?? (result is null ? null : "");
    }

    private GitPreflightStepResult Result(GitPreflightStepStatus status, string summary, IReadOnlyList<string> output) =>
        new(Id, DisplayName, status, summary, output, DurationMs: 0, Blocking: CanBlock);
}
