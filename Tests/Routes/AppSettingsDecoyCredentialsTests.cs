using System.Text.Json;
using Moq;
using Tests.Services.Decoys;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Interfaces;
using VibeRails.Routes;
using VibeRails.Services;
using VibeRails.Services.AgentTools;
using VibeRails.Services.Decoys;
using VibeRails.Services.Environments.Steps;
using VibeRails.Services.LlmProxy;
using VibeRails.Services.Terminal;
using VibeRails.Utils;
using Xunit;

namespace Tests.Routes;

/// <summary>
/// Settings > LLMs > "Decoy credentials" (<see cref="Settings.DecoyCredentials"/>, VIBE-399): off
/// unless the user turns it on, read when a terminal starts, and only for launches the proxy watches.
/// </summary>
[Collection("ProcessEnvIsolation")]
public sealed class AppSettingsDecoyCredentialsTests
{
    [Fact]
    public void NewAndOlderSettingsLeaveItOff()
    {
        Assert.False(new Settings().DecoyCredentials);
        Assert.False(JsonSerializer.Deserialize("{}", ConfigJsonContext.Default.Settings)!.DecoyCredentials);
        Assert.Null(JsonSerializer.Deserialize("{}", AppJsonSerializerContext.Default.AppSettingsDto)!.DecoyCredentials);
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    public void SettingsRoundTripPreservesAnOmittedValueAndSavesAnExplicitChoice(bool stored, bool? requested, bool expected)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"viberails-decoy-settings-{Guid.NewGuid():N}");
        var remote = ParserConfigs.GetRemoteAccess();
        var key = ParserConfigs.GetApiKey();
        var theme = ParserConfigs.GetUseVsCodeTheme();
        var mcp = ParserConfigs.GetMcpEnabled();
        var relay = ParserConfigs.GetRouteThroughVibeRailsAi();
        try
        {
            using var store = new SettingsFile(Path.Combine(directory, "settings.json"));
            store.Save(new Settings { DecoyCredentials = stored });
            var read = AppSettingsRoutes.UpdateComputerName(new UpdateComputerNameDto("Fixture"), store);
            Assert.Equal(stored, read.DecoyCredentials);

            var saved = AppSettingsRoutes.UpdateSettings(read with { DecoyCredentials = requested }, store);
            Assert.Equal(expected, saved.DecoyCredentials);
            using (var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "settings.json"))))
                Assert.Equal(expected, file.RootElement.GetProperty("DecoyCredentials").GetBoolean());
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(saved, AppJsonSerializerContext.Default.AppSettingsDto));
            Assert.Equal(expected, json.RootElement.GetProperty("decoyCredentials").GetBoolean());
            Assert.False(AppSettingsRoutes.RequiresPresence(read with { DecoyCredentials = !stored }, store.LoadFresh()));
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
        var runner = Runner(() => { reads++; return new Settings { DecoyCredentials = chosen }; });

        Assert.Equal(chosen, runner.PlantsDecoys());
        Assert.Equal(chosen, runner.PlantsDecoys());
        Assert.Equal(2, reads);
        Assert.False(Runner(() => throw new IOException("settings.json is locked")).PlantsDecoys());
    }

    [Fact]
    public void DecoyMonitoringIsPreparedBeforeSpawnAndReleasedWithTheSession()
    {
        var source = File.ReadAllText(Path.Combine(DecoyTestSupport.RepositoryRoot(), "VibeRails", "Services", "Terminal", "Core", "TerminalRunner.cs"));
        var plant = source.IndexOf("await PlantDecoysAsync(", StringComparison.Ordinal);
        var spawn = source.IndexOf("terminal = await Terminal.CreateAsync(", StringComparison.Ordinal);
        Assert.True(plant >= 0 && spawn >= 0 && plant < spawn);
        Assert.Contains("prepared.ModelProxied", source);
        Assert.Contains("prepared.OpenCodeStandalone", source);
        Assert.Contains("llm == LLM.Shell", source);
        // Released with the session's other leases, including on a failed start.
        Assert.Contains("if (s_decoyLeases.TryRemove(sessionId, out var decoys)) decoys.Dispose();", source);
    }

    [Fact]
    public async Task TheStatusListsWhatIsPlantedAndTheLatestAlerts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"viberails-decoy-status-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = DecoyTestSupport.Store(directory);
            var live = DecoyTestSupport.Bait(directory, "prod.creds", DecoyTestSupport.Marker());
            var removed = DecoyTestSupport.Bait(directory, "keys.txt", DecoyTestSupport.Marker()) with { Directory = Path.Combine(directory, ".ops-keys") };
            await store.AddBaitAsync(live, TestContext.Current.CancellationToken);
            await store.AddBaitAsync(removed, TestContext.Current.CancellationToken);
            await store.MarkRemovedAsync(removed.Id, DateTime.UtcNow, TestContext.Current.CancellationToken);
            await store.TryAddAlertAsync(new DecoyAlert("a", "k", removed.Id, "keys.txt", DecoyRequestInspector.PathInToolCall,
                null, "openai", "api.openai.com", 200, "shell", "cat .ops-keys/keys.txt", null, DateTime.UtcNow), TestContext.Current.CancellationToken);

            var status = await DecoyRoutes.ReadStatusAsync(store, enabled: true, TestContext.Current.CancellationToken);

            Assert.True(status.Enabled);
            var planted = Assert.Single(status.Planted);
            Assert.Equal(live.Directory, planted.Directory);
            Assert.Equal(["prod.creds"], planted.Files);
            var alert = Assert.Single(status.Alerts);
            Assert.Equal(removed.Directory, alert.BaitDirectory);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static TerminalRunner Runner(Func<Settings> loadSettings) => new(
        Mock.Of<ITerminalStateService>(), Mock.Of<ICommandService>(), Mock.Of<ILocalToolApiContext>(),
        Mock.Of<ILlmProxySessionState>(), Mock.Of<IAutomationConsumer>(), Mock.Of<IRepository>(),
        Mock.Of<IEnvironmentStepRunner>(), Mock.Of<IAppEventBus>(), loadSettings: loadSettings);
}
