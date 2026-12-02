using VibeRails.DTOs;
using VibeRails.Utils;

namespace VibeRails.Services.Mcp;

/// <summary>Credential-free, stable stdio configuration for an external MCP client.</summary>
public static class McpClientSetup
{
    /// <summary>Only the fixed install is suitable for a saved external-client configuration.</summary>
    public static McpClientSetupInfo Create(string? installPath, string projectPath)
    {
        if (string.IsNullOrWhiteSpace(installPath) || !Path.IsPathFullyQualified(installPath)
            || !InstalledVibeRails.IsVibeRailsExecutable(installPath))
        {
            return new(null, [], projectPath,
                "Install standalone VibeRails to create a manual connection. The VS Code extension can connect using its bundled server.");
        }

        return new(InstalledVibeRails.ExecutableForCallbacks(installPath, installPath), ["mcp"], projectPath);
    }
}
