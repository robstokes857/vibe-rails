using System.Text;
using Serilog.Events;
using TokenSaver;
using VibeRails.DB;

namespace VibeRails.Services.Board.Research;

/// <summary>Prepare one bounded source inventory per attempt. Always read bytes through the card store.</summary>
internal static class BoardResearchSources
{
    private const int InlineFile = 16 * 1024;
    private const int MaxImageChars = 6 * 1024 * 1024;

    internal static async Task<ResearchSources> PrepareAsync(IBoardStore store, BoardCardRecord card,
        BoardResearchTools tools, ILlmProxySettingsService? proxy, DesktopFlags? flags, IServiceScopeFactory? scopes,
        BoardResearchLog write, CancellationToken ct)
    {
        var path = card.ProjectPath;
        var project = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        if (scopes is not null)
        {
            using var scope = scopes.CreateScope();
            if (scope.ServiceProvider.GetService<IRepository>() is { } repository)
                project = await repository.GetProjectDisplayNameAsync(path, ct);
        }
        var board = await store.GetBoardAsync(path, card.BoardId, ct);
        var projectContext = await store.GetProjectContextSettingsAsync(path, ct);
        var boardContext = await store.GetEveryContextSettingsAsync(path, card.BoardId, ct);
        var context = $"Project\n{BoardResearchTools.Bound(projectContext.Message, 16000)}\n\nBoard\n"
            + BoardResearchTools.Bound(boardContext?.Message ?? "", 16000);
        var activity = await store.GetSyncActivityAsync(path, card.BoardId, card.Id, ct);
        var files = new List<ResearchAttachment>();
        List<int> imageIndexes = [];
        List<string> images = [];
        int textLeft = 2 * InlineFile, scanLeft = 48 * 1024 * 1024, imageLeft = MaxImageChars;
        foreach (var file in activity?.Attachments ?? [])
        {
            ct.ThrowIfCancellationRequested();
            var entry = new ResearchAttachment(file.Id, BoardResearchTools.Bound(file.Name, 512), file.Bytes,
                null, null, null, "unavailable");
            files.Add(entry);
            void Skip(string reason) => files[^1] = entry with { Status = reason };
            if (!BoardResearchTools.AllowedAttachment(file.Name)) { Skip("protected name"); continue; }
            if (file.Bytes > BoardResearchTextFiles.MaxBytes) { Skip("exceeds 16 MiB read limit"); continue; }
            if (file.Bytes > scanLeft) { Skip("inventory budget reached, use cat or grep for text"); continue; }
            var bytes = await store.GetSyncAttachmentContentAsync(path, card.Id, file.Id, BoardResearchTextFiles.MaxBytes, ct);
            if (bytes is null) continue;
            scanLeft -= bytes.Length;
            if (ImageMime(bytes) is { } mime)
            {
                var prefix = $"data:{mime};base64,";
                var size = prefix.Length + (bytes.Length + 2) / 3 * 4;
                if (images.Count == 8 || size > imageLeft) { Skip("image exceeds request budget"); continue; }
                imageLeft -= size;
                images.Add(prefix + Convert.ToBase64String(bytes));
                imageIndexes.Add(files.Count - 1);
            }
            else if (BoardResearchTools.DecodeText(bytes) is { } text)
            {
                var length = Encoding.UTF8.GetByteCount(text);
                var inline = bytes.Length <= InlineFile && length <= Math.Min(InlineFile, textLeft);
                files[^1] = entry with
                {
                    Lines = text.AsSpan().Count('\n') + (text.Length == 0 || text.EndsWith('\n') ? 0 : 1),
                    Text = inline ? text : null,
                    Status = inline ? "included" : "use cat or grep"
                };
                if (inline) textLeft -= length;
            }
            else Skip("unsupported or protected content");
        }

        if (images.Count > 0)
        {
            IReadOnlyList<string> output = images;
            if (proxy is not null && flags is not null)
            {
                var stats = new ImageReport();
                output = await OutboundImages.OptimizeOpenAiAsync(images, card.Title + "\n" + card.Description,
                    proxy.GetSettings(), flags, stats, ct);
                write(LogEventLevel.Information, $"[BoardResearch] Images {images.Count}, resized {stats.Resized}, "
                    + $"saved {stats.BytesSaved} bytes, {stats.CacheHits} cache hits, {stats.Microseconds} µs, "
                    + $"skips {string.Join(", ", stats.Skips.Select(pair => $"{pair.Key}={pair.Value}"))}.");
            }
            for (var i = 0; i < imageIndexes.Count; i++)
            {
                var index = imageIndexes[i];
                files[index] = files[index] with { Image = output[i], Status = "included image" };
            }
        }
        foreach (var item in files.Where(a => a.Text is not null || a.Image is not null))
            tools.RecordSource($"Attachment {item.Name} ({item.Id})");
        return new(BoardResearchTools.Bound(project, 512), BoardResearchTools.Bound(board?.Name ?? "", 512),
            context, files, LocalFiles: true);
    }

    private static string? ImageMime(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12) return null;
        if (data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a])) return "image/png";
        return data.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8, 0xff]) ? "image/jpeg" : null;
    }
}
