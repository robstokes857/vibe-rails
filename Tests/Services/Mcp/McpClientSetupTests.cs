using System.Text.Json;
using VibeRails.DTOs;
using VibeRails.Services.Mcp;
using Xunit;

namespace Tests.Services.Mcp;

public sealed class McpClientSetupTests
{
    [Fact]
    public void MissingInstallNeverProducesAPersistedBundleOrBareCommand()
    {
        foreach (var install in new[] { null, "vb", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "vb") })
        {
            var setup = McpClientSetup.Create(install, Path.GetTempPath());
            Assert.Null(setup.Command);
            Assert.Empty(setup.Args);
            Assert.NotNull(setup.Error);
        }
    }

    [Fact]
    public void StableInstallReturnsArgvAndSerializesWithoutCredentials()
    {
        var folder = Path.Combine(Path.GetTempPath(), "mcp-setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var executable = Path.Combine(folder, OperatingSystem.IsWindows() ? "vb.exe" : "vb");
            File.WriteAllText(executable, "test fixture");
            var project = Path.Combine(folder, "space and “quote”");
            var setup = McpClientSetup.Create(executable, project);
            Assert.Equal(executable, setup.Command);
            Assert.Equal(["mcp"], setup.Args);
            Assert.Equal(project, setup.ProjectPath);
            Assert.Null(setup.Error);
            var json = JsonSerializer.Serialize(new McpStatusResponse(true, "/mcp", ClientSetup: setup),
                AppJsonSerializerContext.Default.McpStatusResponse);
            Assert.Contains("clientSetup", json);
            Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
