using System.Text.Json;
using VibeRails.Services;
using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Services.Terminal;

/// <summary>
/// Claude launches carry session-only <c>--settings</c> that turn attribution off, so no
/// "Generated with Claude Code" line reaches a pull request description, which no git hook can see.
/// </summary>
public class ClaudeAttributionSettingsTests
{
    [Fact]
    public void AddsSessionSettingsThatHideEveryAttribution()
    {
        var args = ClaudeAttributionSettings.Apply(LLM.Claude, ["--model", "opus"]);

        Assert.Equal(["--model", "opus", "--settings", ClaudeAttributionSettings.SettingsJson], args);
        AssertAttributionOff(args[^1]);
    }

    [Fact]
    public void GoesBeforeThePromptDelimiterAndIgnoresWhatFollowsIt()
    {
        string[] original = ["--model", "opus", "--", "--settings", "{}"];

        var args = ClaudeAttributionSettings.Apply(LLM.Claude, original);

        Assert.Equal(
            ["--model", "opus", "--settings", ClaudeAttributionSettings.SettingsJson, "--", "--settings", "{}"],
            args);
    }

    [Theory]
    [InlineData(new[] { "--settings", "{\"fastMode\":true}" }, 1, "")]
    [InlineData(new[] { "--settings={\"fastMode\":true}" }, 0, "--settings=")]
    public void MergesIntoInlineSettingsInsteadOfAddingASecondFlag(string[] original, int valueIndex, string prefix)
    {
        // Claude Code keeps only the last --settings, so a second flag would drop a preset's fastMode.
        var args = ClaudeAttributionSettings.Apply(LLM.Claude, original);

        Assert.Equal(original.Length, args.Length);
        Assert.StartsWith(prefix, args[valueIndex]);
        var json = args[valueIndex][prefix.Length..];
        using var document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.GetProperty("fastMode").GetBoolean());
        AssertAttributionOff(json);
    }

    [Fact]
    public void MergesIntoTheLastSettingsValue()
    {
        string[] original = ["--settings", "{\"fastMode\":false}", "--settings", "{\"model\":\"opus\"}"];

        var args = ClaudeAttributionSettings.Apply(LLM.Claude, original);

        Assert.Equal(original[..3], args[..3]);
        using var document = JsonDocument.Parse(args[3]);
        Assert.Equal("opus", document.RootElement.GetProperty("model").GetString());
        AssertAttributionOff(args[3]);
    }

    [Theory]
    [InlineData("{\"attribution\":{\"pr\":\"Made with care\"}}")] // the caller's own choice
    [InlineData("C:\\Users\\me\\claude-settings.json")]          // a settings file, never read here
    [InlineData("{not json")]
    [InlineData("[1, 2]")]
    public void LeavesSettingsItShouldNotOrCannotMergeAlone(string value)
    {
        string[] original = ["--settings", value, "--", "prompt"];

        Assert.Equal(original, ClaudeAttributionSettings.Apply(LLM.Claude, original));
    }

    [Fact]
    public void LeavesADanglingSettingsFlagForClaudeToReport()
    {
        string[] alone = ["--settings"];
        string[] beforeDelimiter = ["--settings", "--", "prompt"];

        Assert.Equal(alone, ClaudeAttributionSettings.Apply(LLM.Claude, alone));
        Assert.Equal(beforeDelimiter, ClaudeAttributionSettings.Apply(LLM.Claude, beforeDelimiter));
    }

    [Theory]
    [InlineData(LLM.Codex)]
    [InlineData(LLM.Antigravity)]
    [InlineData(LLM.Copilot)]
    [InlineData(LLM.OpenCode)]
    [InlineData(LLM.Grok46)]
    public void LeavesOtherClisAlone(LLM llm)
    {
        string[] original = ["--settings", "{\"fastMode\":true}"];

        Assert.Same(original, ClaudeAttributionSettings.Apply(llm, original));
    }

    internal static void AssertAttributionOff(string json)
    {
        using var document = JsonDocument.Parse(json);
        var attribution = document.RootElement.GetProperty("attribution");
        // The object form: older Claude Code versions reject a boolean and skip the whole value.
        Assert.Equal(JsonValueKind.Object, attribution.ValueKind);
        Assert.Equal("", attribution.GetProperty("commit").GetString());
        Assert.Equal("", attribution.GetProperty("pr").GetString());
        Assert.False(attribution.GetProperty("sessionUrl").GetBoolean());
    }
}
