// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Pty.Net;

/// <summary>The required Windows console host could not start. Do not retry using the OS host.</summary>
public sealed class BundledConsoleHostException : InvalidOperationException
{
    /// <summary>Safe to show in a launch error without exposing local installation paths.</summary>
    public const string RepairMessage = "The bundled Windows console host could not start. " +
        "Repair or reinstall VibeRails for Windows x64 to restore conpty.dll and OpenConsole.exe together in the conpty folder.";

    internal BundledConsoleHostException(string? detail) : base($"{RepairMessage} {detail}") { }
}
