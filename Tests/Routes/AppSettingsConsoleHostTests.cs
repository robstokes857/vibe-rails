using System.Text.Json;
using VibeRails.DTOs;
using VibeRails.Routes;
using VibeRails.Utils;
using Xunit;

namespace Tests.Routes;

/// <summary>
/// Windows terminals always use the built-in host. Preserve both retired preferences for
/// older versions that share settings.json and ignore writes from stale clients.
/// </summary>
[Collection("ProcessEnvIsolation")]
public sealed class AppSettingsConsoleHostTests
{
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void SettingsAlwaysReportTheBuiltInHostAndPreserveLegacyValues(bool stored, bool? requested)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"viberails-console-host-settings-{Guid.NewGuid():N}");
        var remote = ParserConfigs.GetRemoteAccess();
        var key = ParserConfigs.GetApiKey();
        var theme = ParserConfigs.GetUseVsCodeTheme();
        var mcp = ParserConfigs.GetMcpEnabled();
        var relay = ParserConfigs.GetRouteThroughVibeRailsAi();
        try
        {
            using var store = new SettingsFile(Path.Combine(directory, "settings.json"));
            store.Save(new Settings { BuiltInConsoleHost = stored, ModernConsoleHost = !stored });
            var read = AppSettingsRoutes.UpdateComputerName(new UpdateComputerNameDto("Fixture"), store);
            Assert.True(read.BuiltInConsoleHost);

            var update = read with { BuiltInConsoleHost = requested };
            Assert.False(AppSettingsRoutes.RequiresPresence(update, store.LoadFresh()));
            var saved = AppSettingsRoutes.UpdateSettings(update, store);
            Assert.True(saved.BuiltInConsoleHost);
            using var reopened = new SettingsFile(Path.Combine(directory, "settings.json"));
            var legacy = reopened.LoadFresh();
            Assert.Equal(stored, legacy.BuiltInConsoleHost);
            Assert.Equal(!stored, legacy.ModernConsoleHost);

            using var json = JsonDocument.Parse(JsonSerializer.Serialize(saved, AppJsonSerializerContext.Default.AppSettingsDto));
            Assert.True(json.RootElement.GetProperty("builtInConsoleHost").GetBoolean());
            Assert.False(json.RootElement.TryGetProperty("modernConsoleHost", out _));
            // A cached settings page only offers a choice when the availability flag is present.
            Assert.False(json.RootElement.TryGetProperty("bundledConsoleHostAvailable", out _));
            Assert.False(json.RootElement.TryGetProperty("bundledConsoleHostUnavailableReason", out _));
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

    [Fact]
    public void NewSettingsAlsoDefaultToBuiltInForOlderReaders()
    {
        Assert.True(new Settings().BuiltInConsoleHost);
        Assert.True(JsonSerializer.Deserialize("{}", ConfigJsonContext.Default.Settings)!.BuiltInConsoleHost);
    }
}
