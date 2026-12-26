using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace VibeRails.Middleware;

/// <summary>Excludes retired dashboard assets left on disk by in-place upgrades.</summary>
internal sealed class DashboardFileProvider(IFileProvider files) : IFileProvider
{
    private static readonly HashSet<string> RetiredFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "mcp-remote.html",
        "mcp-controller.js",
        "mcp-client-setup.js",
        "terminal-snapshot-renderer.js"
    };

    public IFileInfo GetFileInfo(string subpath)
    {
        var file = files.GetFileInfo(subpath);
        if (!file.Exists) return file;

        // Check the resolved filename so alternate path separators and compressed copies
        // of an old asset are handled the same way as its original URL.
        var name = file.Name;
        if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".br", StringComparison.OrdinalIgnoreCase))
            name = name[..^3];

        return RetiredFiles.Contains(name) ? new NotFoundFileInfo(subpath) : file;
    }

    public IDirectoryContents GetDirectoryContents(string subpath) => files.GetDirectoryContents(subpath);
    public IChangeToken Watch(string filter) => files.Watch(filter);
}
