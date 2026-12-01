using VibeRails.Services.Mcp;
using VibeRails.Services.VCA.Hooks;
using VibeRails.Utils;
using Xunit;

namespace Tests.DB;

/// <summary>
/// Test runs applied migrations to the real ~/.vibe_rails databases through the default-path
/// fallbacks (SchemaMigrations.AppliedBy named the Tests assembly). Every fallback now resolves
/// <see cref="PathConstants.GetStateFilePath"/>, which <see cref="RealDataDirectoryIsolation"/>
/// points at a temp folder for the whole test process.
/// </summary>
public sealed class RealDataDirectoryIsolationTests
{
    [Fact]
    public void DefaultStatePathFallbacksStayOutOfTheRealDataDirectory()
    {
        var real = Path.GetFullPath(PathConstants.GetInstallDirPath()) + Path.DirectorySeparatorChar;

        Assert.All(new[]
        {
            PathConstants.GetStateFilePath(),
            McpStdioHost.ResolveStatePath(),
            VcaHookProcessHost.StatePath(),
        }, path => Assert.False(
            Path.GetFullPath(path).StartsWith(real, StringComparison.OrdinalIgnoreCase),
            $"{path} is inside the real data directory {real}"));
    }
}
