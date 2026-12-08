using System.Text.Json;
using VibeRails.DTOs;
using VibeRails.Routes;
using VibeRails.Utils;
using Xunit;

namespace Tests.Routes;

[Collection("ProcessEnvIsolation")]
public sealed class AppSettingsVibeStoryTrackingTests
{
    [Fact]
    public void SettingsFilesWithoutNudgeValues_DefaultTheBaseNudgeOn()
    {
        Assert.True(new Settings().CreateVibeStoryTracking);
        Assert.False(new Settings().CreateVibeStoryTrackingCustomEnvs);
        var settings = JsonSerializer.Deserialize("{}", ConfigJsonContext.Default.Settings);
        Assert.True(settings!.CreateVibeStoryTracking);
        Assert.False(settings.CreateVibeStoryTrackingCustomEnvs);

        var disabled = JsonSerializer.Deserialize("""{"CreateVibeStoryTracking":false}""", ConfigJsonContext.Default.Settings);
        Assert.False(disabled!.CreateVibeStoryTracking);
        Assert.False(disabled.CreateVibeStoryTrackingCustomEnvs);
    }

    [Fact]
    public void OlderApiClients_OmitStoryTrackingWithoutResettingIt()
    {
        var dto = JsonSerializer.Deserialize("{}", AppJsonSerializerContext.Default.AppSettingsDto);
        Assert.Null(dto!.CreateVibeStoryTracking);
        Assert.Null(dto.CreateVibeStoryTrackingCustomEnvs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContextWorkspaceUpdatesOnlyTheBuiltInNudge(bool storedLegacyNudge)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"viberails-context-nudge-{Guid.NewGuid():N}");
        try
        {
            using var store = new SettingsFile(Path.Combine(directory, "settings.json"));
            store.Save(new Settings
            {
                ComputerName = "Named machine",
                UseVsCodeTheme = true,
                CreateVibeStoryTrackingCustomEnvs = storedLegacyNudge
            });

            Assert.Equal(new UpdateContextNudgeRequest(true, false), AppSettingsRoutes.UpdateContextNudge(new(null, !storedLegacyNudge), store));
            Assert.Equal(new UpdateContextNudgeRequest(false, false), AppSettingsRoutes.UpdateContextNudge(new(false, !storedLegacyNudge), store));
            var saved = store.LoadFresh();
            Assert.False(saved.CreateVibeStoryTracking);
            Assert.Equal(storedLegacyNudge, saved.CreateVibeStoryTrackingCustomEnvs);
            Assert.Equal("Named machine", saved.ComputerName);
            Assert.True(saved.UseVsCodeTheme);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    public static TheoryData<bool, bool, bool?, bool?> NudgeSettingsUpdates
    {
        get
        {
            var data = new TheoryData<bool, bool, bool?, bool?>();
            foreach (var storedBase in new[] { false, true })
            foreach (var storedCustom in new[] { false, true })
            foreach (var requestedBase in new bool?[] { null, false, true })
            foreach (var requestedCustom in new bool?[] { null, false, true })
                data.Add(storedBase, storedCustom, requestedBase, requestedCustom);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(NudgeSettingsUpdates))]
    public void SettingsReadsAndWrites_ReportLegacyNudgeOffAndPreserveItsSavedValue(
        bool storedBase, bool storedCustom, bool? requestedBase, bool? requestedCustom)
    {
        var expectedBase = requestedBase ?? storedBase;
        var directory = Path.Combine(Path.GetTempPath(), $"viberails-story-settings-{Guid.NewGuid():N}");
        var remoteAccess = ParserConfigs.GetRemoteAccess();
        var apiKey = ParserConfigs.GetApiKey();
        var theme = ParserConfigs.GetUseVsCodeTheme();
        var mcp = ParserConfigs.GetMcpEnabled();
        var relay = ParserConfigs.GetRouteThroughVibeRailsAi();
        try
        {
            using var store = new SettingsFile(Path.Combine(directory, "settings.json"));
            store.Save(new Settings
            {
                CreateVibeStoryTracking = storedBase,
                CreateVibeStoryTrackingCustomEnvs = storedCustom
            });
            var read = AppSettingsRoutes.UpdateComputerName(new UpdateComputerNameDto("Fixture"), store);
            Assert.Equal(storedBase, read.CreateVibeStoryTracking);
            Assert.False(read.CreateVibeStoryTrackingCustomEnvs);

            var saved = AppSettingsRoutes.UpdateSettings(read with
            {
                CreateVibeStoryTracking = requestedBase,
                CreateVibeStoryTrackingCustomEnvs = requestedCustom
            }, store);
            Assert.Equal(expectedBase, saved.CreateVibeStoryTracking);
            Assert.False(saved.CreateVibeStoryTrackingCustomEnvs);
            using var reopenedStore = new SettingsFile(Path.Combine(directory, "settings.json"));
            var reopened = reopenedStore.LoadFresh();
            Assert.Equal(expectedBase, reopened.CreateVibeStoryTracking);
            Assert.Equal(storedCustom, reopened.CreateVibeStoryTrackingCustomEnvs);

            var json = JsonSerializer.Serialize(saved, AppJsonSerializerContext.Default.AppSettingsDto);
            using var document = JsonDocument.Parse(json);
            Assert.Equal(expectedBase, document.RootElement.GetProperty("createVibeStoryTracking").GetBoolean());
            Assert.False(document.RootElement.GetProperty("createVibeStoryTrackingCustomEnvs").GetBoolean());
        }
        finally
        {
            ParserConfigs.SetRemoteAccess(remoteAccess);
            ParserConfigs.SetApiKey(apiKey);
            ParserConfigs.SetUseVsCodeTheme(theme);
            ParserConfigs.SetMcpEnabled(mcp);
            ParserConfigs.SetRouteThroughVibeRailsAi(relay);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
