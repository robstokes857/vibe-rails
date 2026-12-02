using System.Diagnostics;
using System.Text;
using VibeRails.Utils;

namespace Tests.Services.LlmClis;

/// <summary>
/// Stub CLIs on a private PATH, run by the real pwsh (VIBE-319). A stub <c>.cmd</c> only echoes;
/// a stub <c>.ps1</c> writes the arguments it received, one per line, to <see cref="CapturePath"/>.
/// <see cref="InjectionPrompt"/> breaks out of cmd.exe's quoting and creates
/// <see cref="MarkerPath"/>, so a run that reached cmd.exe with it leaves the marker behind.
/// </summary>
internal sealed class WindowsShellProbe : IDisposable
{
    private readonly string _root;

    public WindowsShellProbe()
    {
        _root = Path.Combine(Path.GetTempPath(), $"viberails-cli-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        MarkerPath = Path.Combine(_root, "injected.txt");
        CapturePath = Path.Combine(_root, "captured.txt");
    }

    public string MarkerPath { get; }

    public string CapturePath { get; }

    public string InjectionPrompt => $"a b\" & echo injected> \"{MarkerPath}\" & \"c";

    /// <summary>A PATH directory holding the named stubs, e.g. <c>("vbcli", ".cmd")</c>.</summary>
    public string AddDirectory(string name, string cli, params string[] extensions)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        foreach (var extension in extensions)
        {
            var content = extension switch
            {
                ".cmd" => "@echo off\r\necho cmd-shim %*\r\n",
                // npm's shim ends with `exit $ret`, which is what sets $LASTEXITCODE for its caller.
                ".ps1" => "[System.IO.File]::WriteAllLines($env:VB_CAPTURE, [string[]]$args)\r\nexit 0\r\n",
                _ => throw new ArgumentOutOfRangeException(nameof(extensions), extension, null)
            };
            File.WriteAllText(Path.Combine(directory, cli + extension), content, new UTF8Encoding(false));
        }
        return directory;
    }

    public string[] Captured() => File.Exists(CapturePath) ? File.ReadAllLines(CapturePath) : [];

    /// <summary>
    /// Runs pwsh with PATH set to <paramref name="pathDirectories"/> and System32 (which holds
    /// cmd.exe) only, so no CLI installed on this machine can answer.
    /// </summary>
    public async Task<(int ExitCode, string Output)> RunAsync(string[] pwshArguments, params string[] pathDirectories)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = PathExecutable.Resolve("pwsh"),
            WorkingDirectory = _root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        foreach (var argument in pwshArguments)
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment["PATH"] = string.Join(';', [.. pathDirectories, Environment.SystemDirectory]);
        startInfo.Environment["VB_CAPTURE"] = CapturePath;

        using var process = Process.Start(startInfo)!;
        var cancellationToken = Xunit.TestContext.Current.CancellationToken;
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, await output + await error);
    }

    public Task<(int ExitCode, string Output)> RunCommandAsync(string command, params string[] pathDirectories) =>
        RunAsync(["-Command", command], pathDirectories);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
