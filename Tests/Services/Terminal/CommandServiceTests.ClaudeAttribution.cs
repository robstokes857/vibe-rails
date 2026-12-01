using VibeRails.Services;
using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Services.Terminal;

public partial class CommandServiceTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("saved-claude")]
    public async Task ClaudeLaunch_TurnsAttributionOffForTheSession(string? envName)
    {
        var prepared = await CreateService().PrepareSessionAsync(LLM.Claude, envName, null, initialPrompt: "hello");

        var argv = prepared.Argv!.ToList();
        var settings = argv.IndexOf("--settings");
        Assert.InRange(settings, 0, argv.IndexOf("--") - 2);
        Assert.Equal(ClaudeAttributionSettings.SettingsJson, argv[settings + 1]);
        Assert.Contains("--settings", prepared.LaunchCommand);
    }

    [Fact]
    public async Task ClaudeLaunch_MergesAttributionIntoPresetSettings()
    {
        // LaunchOptionBuilder passes a preset's fastMode as --settings; Claude Code keeps only one.
        var prepared = await CreateService().PrepareSessionAsync(
            LLM.Claude, null, ["--settings", "{\"fastMode\":true}"], authorizeBoardTools: true);

        var argv = prepared.Argv!.ToList();
        Assert.Single(argv, arg => arg == "--settings");
        var json = argv[argv.IndexOf("--settings") + 1];
        Assert.Contains("\"fastMode\":true", json);
        ClaudeAttributionSettingsTests.AssertAttributionOff(json);
    }

    [Theory]
    [InlineData(LLM.Codex)]
    [InlineData(LLM.Copilot)]
    [InlineData(LLM.OpenCode)]
    [InlineData(LLM.Grok46)]
    public async Task OtherCliLaunches_GetNoClaudeAttributionSettings(LLM llm)
    {
        var prepared = await CreateService().PrepareSessionAsync(llm, null, null);

        Assert.DoesNotContain(prepared.Argv!, arg => arg.Contains("attribution"));
    }

    /// <summary>
    /// Claude's one <c>--settings</c> value turns attribution off and carries nothing else (no
    /// Antigravity permissions or model provider); no other CLI gets the flag at all.
    /// </summary>
    internal static void AssertOnlyClaudeAttributionSettings(LLM llm, IReadOnlyList<string>? argv)
    {
        argv ??= [];
        var flags = Enumerable.Range(0, argv.Count)
            .Where(i => argv[i] == "--settings" || argv[i].StartsWith("--settings=", StringComparison.Ordinal))
            .ToList();
        if (llm != LLM.Claude)
        {
            Assert.Empty(flags);
            return;
        }

        var flag = Assert.Single(flags);
        Assert.Equal("--settings", argv[flag]);
        Assert.Equal(ClaudeAttributionSettings.SettingsJson, argv[flag + 1]);
    }
}
