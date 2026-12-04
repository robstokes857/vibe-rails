using System.Text.Json;
using Moq;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Interfaces;
using VibeRails.Routes;
using VibeRails.Services;
using VibeRails.Services.AgentTools;
using VibeRails.Services.Environments.Steps;
using VibeRails.Services.LlmProxy;
using VibeRails.Services.Terminal;
using VibeRails.Utils;
using Xunit;

namespace Tests.Routes;

/// <summary>
/// The CLI update popup (Codex and Claude Code, <c>Services/Terminal/Updates</c>) is behind App
/// settings > "CLI update offers" (<see cref="Settings.AutoUpdateHarness"/>), off unless the user
/// turns it on (owner decision, 2026-12-04). Off means a new terminal is not watched at all.
/// </summary>
[Collection("ProcessEnvIsolation")]
public sealed class AppSettingsCliUpdateOffersTests
{
    [Fact]
    public void NewAndOlderSettingsLeaveItOff()
    {
        Assert.False(new Settings().AutoUpdateHarness);
        Assert.False(JsonSerializer.Deserialize("{}", ConfigJsonContext.Default.Settings)!.AutoUpdateHarness);
        // An older or cached client that omits the field must not change the saved choice.
        Assert.Null(JsonSerializer.Deserialize("{}", AppJsonSerializerContext.Default.AppSettingsDto)!.AutoUpdateHarness);
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    public void SettingsRoundTripPreservesAnOmittedValueAndSavesAnExplicitChoice(bool stored, bool? requested, bool expected)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"viberails-cli-update-settings-{Guid.NewGuid():N}");
        var remote = ParserConfigs.GetRemoteAccess();
        var key = ParserConfigs.GetApiKey();
        var theme = ParserConfigs.GetUseVsCodeTheme();
        var mcp = ParserConfigs.GetMcpEnabled();
        var relay = ParserConfigs.GetRouteThroughVibeRailsAi();
        try
        {
            using var store = new SettingsFile(Path.Combine(directory, "settings.json"));
            store.Save(new Settings { AutoUpdateHarness = stored });
            var read = AppSettingsRoutes.UpdateComputerName(new UpdateComputerNameDto("Fixture"), store);
            Assert.Equal(stored, read.AutoUpdateHarness);

            var saved = AppSettingsRoutes.UpdateSettings(read with { AutoUpdateHarness = requested }, store);
            Assert.Equal(expected, saved.AutoUpdateHarness);
            using var reopened = new SettingsFile(Path.Combine(directory, "settings.json"));
            Assert.Equal(expected, reopened.LoadFresh().AutoUpdateHarness);
            using (var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "settings.json"))))
                Assert.Equal(expected, file.RootElement.GetProperty("AutoUpdateHarness").GetBoolean());

            using var json = JsonDocument.Parse(JsonSerializer.Serialize(saved, AppJsonSerializerContext.Default.AppSettingsDto));
            Assert.Equal(expected, json.RootElement.GetProperty("autoUpdateHarness").GetBoolean());
            // It only decides whether new local terminals are watched, so it needs no password,
            // PIN or dashboard code.
            Assert.False(AppSettingsRoutes.RequiresPresence(read with { AutoUpdateHarness = !stored }, store.LoadFresh()));
        }
        finally
        {
            ParserConfigs.SetRemoteAccess(remote);
            ParserConfigs.SetApiKey(key);
            ParserConfigs.SetUseVsCodeTheme(theme);
            ParserConfigs.SetMcpEnabled(mcp);
            ParserConfigs.SetRouteThroughVibeRailsAi(relay);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheRunnerReadsTheSettingWhenATerminalStarts(bool chosen)
    {
        var reads = 0;
        var runner = Runner(() => { reads++; return new Settings { AutoUpdateHarness = chosen }; });

        Assert.Equal(chosen, runner.OffersCliUpdates());
        // Read per start, never cached: the choice follows the shared settings file.
        Assert.Equal(chosen, runner.OffersCliUpdates());
        Assert.Equal(2, reads);
    }

    [Fact]
    public void AnUnreadableSettingsFileMeansNoWatchNotAFailedLaunch()
    {
        var runner = Runner(() => throw new IOException("settings.json is locked"));
        Assert.False(runner.OffersCliUpdates());
    }

    [Fact]
    public void TheSettingIsAskedBeforeTheInstallLookup()
    {
        // With the setting off nothing is probed or watched: the setting is checked first, and
        // the file checks behind ForNewSession run only when it is on.
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "VibeRails", "Services", "Terminal", "Core", "TerminalRunner.cs"));
        var setting = source.IndexOf("OffersCliUpdates()", StringComparison.Ordinal);
        var lookup = source.IndexOf("CliUpdateRecognizer.ForNewSession(", StringComparison.Ordinal);
        Assert.True(setting >= 0 && lookup >= 0 && setting < lookup);
        Assert.Equal(1, CountOf(source, "CliUpdateRecognizer.ForNewSession("));
    }

    private static TerminalRunner Runner(Func<Settings> loadSettings) => new(
        Mock.Of<ITerminalStateService>(), Mock.Of<ICommandService>(), Mock.Of<ILocalToolApiContext>(),
        Mock.Of<ILlmProxySessionState>(), Mock.Of<IAutomationConsumer>(), Mock.Of<IRepository>(),
        Mock.Of<IEnvironmentStepRunner>(), Mock.Of<IAppEventBus>(), loadSettings: loadSettings);

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VibeRails.slnx")))
                return directory.FullName;
        }
        throw new InvalidOperationException("VibeRails.slnx was not found above the test output directory.");
    }
}
