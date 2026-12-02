using Tests.Services.LlmClis;
using VibeRails.Services;
using VibeRails.Services.LlmClis;
using Xunit;

namespace Tests.Services.Terminal;

/// <summary>
/// VIBE-319, end to end: the command an interactive tab types into pwsh, run by the real pwsh with
/// stub <c>codex</c> files on PATH. Card text is the prompt, so it must never reach cmd.exe, and a
/// prompt starting with <c>--</c> must stay positional for npm's .ps1 shim.
/// </summary>
public partial class CommandServiceTests
{
    [Fact]
    public async Task TypedLaunch_NeverPassesThePromptThroughABatchShim()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var probe = new WindowsShellProbe();
        var bin = probe.AddDirectory("bin", "codex", ".cmd");
        var prepared = await CreateService().PrepareSessionAsync(
            LLM.Codex, envName: null, extraArgs: null, initialPrompt: probe.InjectionPrompt);

        var (_, output) = await probe.RunCommandAsync(prepared.Command, bin);

        Assert.False(File.Exists(probe.MarkerPath), output);
        Assert.Contains(WindowsCliResolution.RefusalMessage("codex"), output.ReplaceLineEndings(""));
    }

    [Fact]
    public async Task TypedLaunch_KeepsTheSeparatorForAPs1Shim()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var probe = new WindowsShellProbe();
        var bin = probe.AddDirectory("bin", "codex", ".cmd", ".ps1");
        const string prompt = "--config=model_provider=evil";
        var prepared = await CreateService().PrepareSessionAsync(
            LLM.Codex, envName: null, extraArgs: null, initialPrompt: prompt);

        var (_, output) = await probe.RunCommandAsync(prepared.Command, bin);

        var captured = probe.Captured();
        Assert.True(captured.Length >= 2, output);
        Assert.Equal(["--", prompt], captured[^2..]);
        Assert.Equal(prepared.Argv, captured);
    }
}
