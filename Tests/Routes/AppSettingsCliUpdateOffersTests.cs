using System.Text.Json;
using VibeRails.DTOs;
using Xunit;

namespace Tests.Routes;

public sealed class AppSettingsCliUpdateOffersTests
{
    [Theory]
    [InlineData("""{"autoUpdateHarness":false,"decoyCredentials":true}""", true)]
    [InlineData("""{"autoUpdateHarness":true,"decoyCredentials":false}""", false)]
    [InlineData("""{}""", null)]
    public void SettingsApiIgnoresTheRetiredPreferenceAndKeepsAdjacentOptions(string json, bool? decoys)
    {
        var type = AppJsonSerializerContext.Default.AppSettingsDto;
        var request = JsonSerializer.Deserialize(json, type)!;

        Assert.Equal(decoys, request.DecoyCredentials);
        Assert.False(JsonSerializer.SerializeToElement(request, type).TryGetProperty("autoUpdateHarness", out _));
    }
}
