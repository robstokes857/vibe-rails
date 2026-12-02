using System.Diagnostics;

namespace VibeRails.Services.PythonScripts;

/// <summary>
/// A verified copy of a signed script and the read-only handle that keeps it unchanged until
/// disposed. Dispose it after the interpreter exits (VIBE-319).
/// </summary>
public sealed class VerifiedScriptCopy(string path, FileStream hold) : IDisposable
{
    /// <summary>The copy the interpreter is given.</summary>
    public string Path { get; } = path;

    public void Dispose() => hold.Dispose();
}

/// <summary>
/// A prepared private-terminal run: the interpreter launch, and the verified copy it names, which
/// must stay held until the process exits.
/// </summary>
public sealed record PythonScriptTerminalStart(ProcessStartInfo Start, VerifiedScriptCopy VerifiedCopy);
