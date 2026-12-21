using VibeRails.Launches;
using VibeRails.Services.Board;

namespace VibeRails.Services.Launches;

/// <summary>Owner-aware attachment adapter shared by HTTP and MCP; no Board rows are created.</summary>
public sealed class LaunchAttachments(ILaunchStore store)
{
    public Task<LaunchAttachment> AddAsync(string id, LaunchAttachmentRequest request, CancellationToken ct, bool forTool = false)
    {
        // The data URL parser allows up to 255 header characters plus the comma.
        if (forTool && request.DataUrl?.Length > 256 + 4 * ((LaunchToolLimits.FileBytes + 2) / 3))
            throw new LaunchValidationException("Tool attachments must be at most 16 MiB.");
        var bytes = BoardService.DecodeAttachmentDataUrl(request.DataUrl);
        var name = BoardService.NormalizeAttachmentName(request.Name);
        return store.AddAttachmentAsync(id, name, BoardService.DetectAttachmentMimeType(name, bytes), bytes, ct, forTool);
    }
}
