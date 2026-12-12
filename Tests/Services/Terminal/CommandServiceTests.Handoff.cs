using Pty.Net.Windows;
using Tests.Services.LlmClis;
using VibeRails.Services;
using VibeRails.Services.Environments;
using VibeRails.Services.Terminal;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services.Terminal;

public partial class CommandServiceTests
{
    private const string Cards = "\n\nAssociated cards\nVB-ABCDE-42\nVB-ABCDE-43";

    [Theory]
    [InlineData(LLM.OpenCode, "--prompt=")]
    [InlineData(LLM.Copilot, "--interactive=")]
    [InlineData(LLM.Antigravity, "--prompt-interactive=")]
    public async Task SendToAcceptsMarkdownListsAsOneNamedPrompt(LLM llm, string option)
    {
        const string text = "  - Check the failing tests\n- Review the fixes";
        var prepared = await CreateService().PrepareSessionAsync(llm, null, null, handoff: new(text, "source", Cards));
        Assert.EndsWith(text + Cards, prepared.InitialPrompt);
        Assert.False(prepared.InitialPrompt!.TrimStart().StartsWith('-'));
        Assert.Equal(option + prepared.InitialPrompt, prepared.Argv![^1]);
    }

    [Theory]
    [InlineData(18_000)]
    [InlineData(18_001)]
    [InlineData(20_000)]
    public async Task SendToLimitsTheCopyAndKeepsTheCards(int length)
    {
        var text = new string('x', length);
        var launch = await CreateService().PrepareSessionAsync(LLM.Claude, null, null,
            handoff: new(text, "source", Cards));
        Assert.StartsWith(text[..18_000], launch.InitialPrompt);
        Assert.DoesNotContain(new string('x', 18_001), launch.InitialPrompt);
        Assert.EndsWith(Cards, launch.InitialPrompt);
        Assert.Equal(launch.InitialPrompt, launch.Argv![^1]);
        Assert.Equal(length > 18_000, launch.LaunchCommand.Contains("get_session_handoff"));
        Assert.Contains("VB-ABCDE-42 VB-ABCDE-43", launch.LaunchCommand);
        Assert.DoesNotContain('\n', launch.LaunchCommand);
    }

    [Fact]
    public async Task SendToUsesAllThreeLevelsAndProtectsReferencesEvenForAShorterHandoff()
    {
        var levels = new[] { "App", "Project", "Board" }
            .Select(x => new ContextLevels.Level(x, x, new string('a', 4_000))).ToArray();
        var cards = new string('c', 2_500) + Cards;
        var launch = await CreateService().PrepareSessionAsync(LLM.Codex, null, null,
            handoff: new(new string('z', 17_000), "source", cards),
            resolveContext: _ => Task.FromResult<IReadOnlyList<ContextLevels.Level>>(levels));
        Assert.StartsWith(ContextLevels.Format(levels) + "\n\nzzz", launch.InitialPrompt);
        Assert.Equal(PromptPlaceholderService.MaxResolvedPromptChars, launch.InitialPrompt!.Length);
        Assert.Contains("get_session_handoff", launch.InitialPrompt);
        Assert.EndsWith(cards, launch.InitialPrompt);
        Assert.Contains("VB-ABCDE-43", launch.LaunchCommand);
    }

    [Fact]
    public async Task SendToKeepsWholeUnicodeCharactersAtTheCut()
    {
        var text = new string('a', 17_999) + "😀end";
        var launch = await CreateService().PrepareSessionAsync(LLM.Claude, null, null, handoff: new(text));
        Assert.StartsWith(text[..17_999] + "\n\n[VibeRails", launch.InitialPrompt);
        Assert.Contains("get_session_handoff", launch.LaunchCommand);
    }

    [Fact]
    public async Task SendToReservesSpaceForQuotedWindowsArgumentsAndCliPromptSyntax()
    {
        if (!OperatingSystem.IsWindows()) return;
        var text = string.Concat(Enumerable.Repeat("$\u201d", 8_500));
        var launch = await CreateService().PrepareSessionAsync(LLM.Claude, null, ["--model", new string('m', 250)],
            handoff: new(text, "source", Cards));
        Assert.InRange(launch.LaunchCommand.Length, 31_999, 32_000);
        Assert.Contains("get_session_handoff", launch.LaunchCommand);
        Assert.Contains("VB-ABCDE-43", launch.LaunchCommand);
        Assert.EndsWith(Cards, launch.InitialPrompt);
    }

    [Fact]
    public async Task SendToCountsNativeOptionsAndTrailingBackslashesInFixedText()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows native command-line budget.");
        var option = "a path " + new string('\\', 7_000);
        var launch = await CreateService().PrepareSessionAsync(LLM.Copilot, null, ["--model", option],
            handoff: new(new string('z', 18_000), "source", Cards));
        Assert.Contains("get_session_handoff", launch.LaunchCommand);
        Assert.EndsWith(Cards, launch.InitialPrompt);
        Assert.InRange(launch.Executable!.Length + 1 + WindowsArguments.Format(launch.Argv!.ToArray()).Length, 31_999, 32_000);

        var trailing = "VB-ABCDE-43 " + new string('\\', 16_000);
        await Assert.ThrowsAsync<PromptTooLongException>(() => CreateService().PrepareSessionAsync(
            LLM.Claude, null, null, handoff: new("recap", "source", trailing)));
    }

    [Theory]
    [InlineData(7_500, '"', false)]
    [InlineData(8_500, '"', true)]
    [InlineData(9_500, '"', true)]
    [InlineData(8_500, '\u201d', true)]
    public async Task SendToSurvivesPowerShellSerializingTheNativeCommand(int pairs, char quote, bool shortened)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows native argument serialization.");
        var text = "Start " + string.Concat(Enumerable.Repeat("\\" + quote, pairs)) + " End";
        var launch = await CreateService().PrepareSessionAsync(LLM.Claude, null, null,
            handoff: new(text, "source", Cards));

        // Run the prepared PowerShell arguments through a native pwsh.exe receiver. Put the
        // outer command in a file so the outer process never has to quote the entire script.
        using var probe = new WindowsShellProbe();
        var bin = probe.AddDirectory("bin", "capture", ".ps1");
        var script = Path.Combine(bin, "launch.ps1");
        var exe = ShellArgSanitizer.DecodedPowerShellLiteral(PathExecutable.Resolve("pwsh"));
        var receiver = ShellArgSanitizer.DecodedPowerShellLiteral(Path.Combine(bin, "capture.ps1"));
        var arguments = launch.LaunchCommand[(launch.Executable!.Length + 1)..];
        await File.WriteAllTextAsync(script, "$ErrorActionPreference = 'Stop'\n" +
            $"& {exe} -NoProfile -NonInteractive -File {receiver} {arguments}\nexit $LASTEXITCODE",
            TestContext.Current.CancellationToken);
        var (code, output) = await probe.RunAsync(["-File", script], bin);
        Assert.True(code == 0, output);
        var received = probe.Captured()[^1];
        Assert.Equal(shortened, received.Contains("get_session_handoff"));
        Assert.EndsWith("VB-ABCDE-42 VB-ABCDE-43", received);
        Assert.Equal(launch.InitialPrompt!.Replace('\n', ' ').Replace('\u201d', '"'), received);
    }

    [Fact]
    public async Task ImpossibleFixedContextFailsInsteadOfLosingReferences()
    {
        var cards = new string('c', 29_990) + "\nVB-1";
        var error = await Assert.ThrowsAsync<PromptTooLongException>(() =>
            CreateService().PrepareSessionAsync(LLM.Claude, null, null, handoff: new("longer recap", "source", cards)));
        Assert.Contains("Board references", error.Message);
    }
}
