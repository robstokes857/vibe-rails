using System.Text.Json;
using VibeRails.DTOs;
using VibeRails.Routes;
using VibeRails.Utils;
using Xunit;

namespace Tests.Routes;

[Collection("ProcessEnvIsolation")]
public sealed class AppSettingsSpellCheckTests
{
    [Theory]
    [InlineData(false, null)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void SettingsAlwaysReportSpellingOnAndPreserveLegacyFileValue(bool stored, bool? requested)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"viberails-spelling-settings-{Guid.NewGuid():N}");
        var remote = ParserConfigs.GetRemoteAccess();
        var key = ParserConfigs.GetApiKey();
        var theme = ParserConfigs.GetUseVsCodeTheme();
        var mcp = ParserConfigs.GetMcpEnabled();
        var relay = ParserConfigs.GetRouteThroughVibeRailsAi();
        try
        {
            using var store = new SettingsFile(Path.Combine(directory, "settings.json"));
            store.Save(new Settings { VsCodeSpellCheck = stored });
            var read = AppSettingsRoutes.UpdateComputerName(new UpdateComputerNameDto("Fixture"), store);
            Assert.True(read.VsCodeSpellCheck);
            var saved = AppSettingsRoutes.UpdateSettings(read with { VsCodeSpellCheck = requested }, store);
            Assert.True(saved.VsCodeSpellCheck);
            using var reopened = new SettingsFile(Path.Combine(directory, "settings.json"));
            Assert.Equal(stored, reopened.LoadFresh().VsCodeSpellCheck);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(saved, AppJsonSerializerContext.Default.AppSettingsDto));
            Assert.True(json.RootElement.GetProperty("vsCodeSpellCheck").GetBoolean());
            Assert.False(AppSettingsRoutes.RequiresPresence(read with { VsCodeSpellCheck = !stored }, store.LoadFresh()));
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
}
