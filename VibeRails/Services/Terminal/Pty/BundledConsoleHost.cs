using System.Runtime.InteropServices;

namespace VibeRails.Services.Terminal;

/// <summary>
/// Locates the packaged console host for compatibility tests (VIBE-354).
/// Application launches always use the ConPTY built into Windows.
/// </summary>
internal static class BundledConsoleHost
{
    internal const string DirectoryName = "conpty";
    internal const string LibraryName = "conpty.dll";
    internal const string HostName = "OpenConsole.exe";

    /// <summary>
    /// Absolute path of the bundled conpty.dll for this install, whether or not it exists. Always
    /// under the executable's own directory: it is loaded by this path and never searched for.
    /// </summary>
    internal static string LibraryPath => Path.Combine(AppContext.BaseDirectory, DirectoryName, LibraryName);

    /// <summary>The package ships an x64 pair, and VibeRails for Windows is x64 only.</summary>
    internal static bool IsSupportedPlatform =>
        OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    /// <summary>
    /// Whether this install carries both files. A conpty.dll without OpenConsole.exe beside it is
    /// not usable: it would start the built-in host and report success.
    /// </summary>
    internal static bool IsAvailable(out string? unavailableReason) =>
        IsAvailable(LibraryPath, IsSupportedPlatform, out unavailableReason);

    internal static bool IsAvailable(string libraryPath, bool supportedPlatform, out string? unavailableReason)
    {
        if (!supportedPlatform)
        {
            unavailableReason = "The bundled console host is only available on Windows x64.";
            return false;
        }

        var directory = Path.GetDirectoryName(libraryPath) ?? string.Empty;
        if (!File.Exists(libraryPath) || !File.Exists(Path.Combine(directory, HostName)))
        {
            unavailableReason = $"This build does not include {LibraryName} and {HostName}.";
            return false;
        }

        unavailableReason = null;
        return true;
    }
}
