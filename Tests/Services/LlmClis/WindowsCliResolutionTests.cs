using VibeRails.Services.LlmClis;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services.LlmClis;

/// <summary>
/// VIBE-319. PowerShell hands a .cmd/.bat file's arguments to cmd.exe, which parses them again, so
/// prompt text reaching a CLI installed only as a batch shim ran as commands. A bare <c>--</c> was
/// also consumed by PowerShell before a .ps1 shim saw it. These run the real pwsh against stubs.
/// </summary>
public sealed class WindowsCliResolutionTests : IDisposable
{
    private readonly WindowsShellProbe _probe = new();

    public void Dispose() => _probe.Dispose();

    [Fact]
    public async Task ABareInvocationOfABatchShimRunsInjectedText()
    {
        // The control for every test below: without the resolution, the stub really is exploitable.
        if (!OperatingSystem.IsWindows()) return;
        var bin = _probe.AddDirectory("bin", "vbcli", ".cmd");

        await _probe.RunCommandAsync($"vbcli -- {ShellArgSanitizer.EscapeArg(_probe.InjectionPrompt)}", bin);

        Assert.True(File.Exists(_probe.MarkerPath), "the stub no longer reproduces the cmd.exe re-parse");
    }

    [Fact]
    public async Task InteractiveLaunchRefusesABatchOnlyCli()
    {
        if (!OperatingSystem.IsWindows()) return;
        var bin = _probe.AddDirectory("bin", "vbcli", ".cmd");
        var line = WindowsCliResolution.BuildInteractiveLaunch(
            "vbcli", $"{ShellArgSanitizer.EscapeArg("--")} {ShellArgSanitizer.EscapeArg(_probe.InjectionPrompt)}");

        var (_, output) = await _probe.RunCommandAsync(line, bin);

        Assert.False(File.Exists(_probe.MarkerPath));
        Assert.DoesNotContain("cmd-shim", output);
        Assert.Contains(WindowsCliResolution.RefusalMessage("vbcli"), output.ReplaceLineEndings(""));
    }

    [Fact]
    public async Task InteractiveLaunchSkipsAnEarlierBatchFileForTheNextRunnableMatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        // A bare name would run the .cmd: its directory comes first on PATH.
        var first = _probe.AddDirectory("first", "vbcli", ".cmd");
        var second = _probe.AddDirectory("second", "vbcli", ".ps1");
        var line = WindowsCliResolution.BuildInteractiveLaunch(
            "vbcli", $"{ShellArgSanitizer.EscapeArg("--")} {ShellArgSanitizer.EscapeArg(_probe.InjectionPrompt)}");

        var (_, output) = await _probe.RunCommandAsync(line, first, second);

        Assert.DoesNotContain("cmd-shim", output);
        Assert.False(File.Exists(_probe.MarkerPath));
        Assert.Equal(["--", _probe.InjectionPrompt], _probe.Captured());
    }

    [Fact]
    public async Task QuotedSeparatorReachesAPs1ShimSoADashPromptStaysPositional()
    {
        if (!OperatingSystem.IsWindows()) return;
        var bin = _probe.AddDirectory("bin", "vbcli", ".cmd", ".ps1");
        const string prompt = "--config=model_provider=evil";
        var line = WindowsCliResolution.BuildInteractiveLaunch(
            "vbcli", $"{ShellArgSanitizer.EscapeArg("--")} {ShellArgSanitizer.EscapeArg(prompt)}");

        await _probe.RunCommandAsync(line, bin);

        Assert.Equal(["--", prompt], _probe.Captured());
    }

    [Fact]
    public async Task AutomationScriptRefusesABatchOnlyCliAndFails()
    {
        if (!OperatingSystem.IsWindows()) return;
        var bin = _probe.AddDirectory("bin", "vbcli", ".cmd");
        var (app, argv) = CliSpawnCommandBuilder.BuildWindows("vbcli", ["--", _probe.InjectionPrompt], []);

        var (exitCode, output) = await _probe.RunAsync(["-File", argv[^1]], bin);

        Assert.Equal("pwsh.exe", app);
        Assert.Equal(1, exitCode);
        Assert.False(File.Exists(_probe.MarkerPath));
        Assert.DoesNotContain("cmd-shim", output);
        Assert.Contains(WindowsCliResolution.RefusalMessage("vbcli"), output.ReplaceLineEndings(""));
    }

    [Fact]
    public async Task AutomationScriptRunsTheScriptShimWithArgvIntact()
    {
        if (!OperatingSystem.IsWindows()) return;
        var first = _probe.AddDirectory("first", "vbcli", ".cmd");
        var second = _probe.AddDirectory("second", "vbcli", ".ps1");
        var (_, argv) = CliSpawnCommandBuilder.BuildWindows("vbcli", ["--", _probe.InjectionPrompt], []);

        var (exitCode, _) = await _probe.RunAsync(["-File", argv[^1]], first, second);

        Assert.Equal(0, exitCode);
        Assert.False(File.Exists(_probe.MarkerPath));
        Assert.Equal(["--", _probe.InjectionPrompt], _probe.Captured());
    }

    [Fact]
    public void SeparatorIsQuotedOnlyForPowerShell()
    {
        Assert.Equal(OperatingSystem.IsWindows() ? "'--'" : "--", ShellArgSanitizer.EscapeArg("--"));
        Assert.Equal("--model=x", ShellArgSanitizer.EscapeArg("--model=x"));
    }

    [Fact]
    public async Task ControlCharactersAreTypedAsEscapesAndReadBackExactly()
    {
        if (!OperatingSystem.IsWindows()) return;
        var bin = _probe.AddDirectory("bin", "vbcli", ".ps1");
        var value = "line one\r\nline two" + (char)0x1B + "[2K" + (char)0x15 + "tab\there" + (char)0x7F;

        var escaped = ShellArgSanitizer.EscapeArg(value);
        await _probe.RunCommandAsync($"[System.IO.File]::WriteAllText($env:VB_CAPTURE, {escaped})", bin);

        Assert.DoesNotContain(escaped, char.IsControl);
        Assert.Equal(value, File.ReadAllText(_probe.CapturePath));
    }

    [Fact]
    public void PosixControlCharactersBecomeAnsiCEscapes()
    {
        if (OperatingSystem.IsWindows()) return;
        var value = "a\nb'" + (char)0x15 + "c";

        Assert.Equal("'a'$'\\x0A''b'\\'''$'\\x15''c'", ShellArgSanitizer.EscapeArg(value));
    }

    [Theory]
    [InlineData("codex; calc")]
    [InlineData("C:\\tools\\codex")]
    [InlineData("$x")]
    [InlineData("")]
    public void InteractiveLaunchAcceptsOnlyABareName(string cli)
    {
        Assert.Throws<ArgumentException>(() => WindowsCliResolution.BuildInteractiveLaunch(cli, ""));
    }
}
