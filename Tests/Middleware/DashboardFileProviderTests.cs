using Microsoft.Extensions.FileProviders;
using VibeRails.Middleware;
using Xunit;

namespace Tests.Middleware;

public sealed class DashboardFileProviderTests
{
    [Theory]
    [InlineData("mcp-remote.html")]
    [InlineData("MCP-REMOTE.HTML.gz")]
    [InlineData("js/modules/mcp-client-setup.js")]
    [InlineData("js/modules/mcp-controller.js")]
    [InlineData("js/modules/mcp-client-setup.js.br")]
    [InlineData("js/modules/terminal-snapshot-renderer.js")]
    public void InPlaceUpgrade_HidesRetiredFilesAndKeepsCurrentAssets(string retiredPath)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "js", "modules"));
            File.WriteAllText(Path.Combine(root.FullName, retiredPath), "old asset");
            File.WriteAllText(Path.Combine(root.FullName, "app.js"), "current asset");
            using var disk = new PhysicalFileProvider(root.FullName);
            var files = new DashboardFileProvider(disk);

            Assert.True(disk.GetFileInfo(retiredPath).Exists);
            Assert.False(files.GetFileInfo("/" + retiredPath).Exists);
            Assert.True(files.GetFileInfo("/app.js").Exists);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
