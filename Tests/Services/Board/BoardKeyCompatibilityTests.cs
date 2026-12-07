using VibeRails.Services.Board;
using VibeRails.Services.VCA.Hooks;
using Xunit;

namespace Tests.Services.Board;

public sealed class BoardKeyCompatibilityTests
{
    [Theory]
    [InlineData(5, true)]
    [InlineData(6, true)]
    [InlineData(10, true)]
    [InlineData(11, false)]
    [InlineData(20, false)]
    [InlineData(4, false)]
    [InlineData(21, false)]
    public void StoredKeysAndReferencesAcceptBoundedMiddleParts(int length, bool expected)
    {
        var key = "VB-" + new string('A', length) + "-42";
        Assert.Equal(expected, BoardKeys.TryParseStored(key, out var parsed));
        Assert.Equal(expected ? key : "", parsed);
        Assert.Equal(expected, BoardKeys.TryParseStored(" " + key.ToLowerInvariant() + " ", out _));
        var sentence = "See (" + key + ") for work";
        Assert.Equal(expected ? new[] { key } : [], BoardRecallService.ExtractKeys(sentence));
        Assert.Equal(expected ? new[] { key } : [], HumanSignatureBoardCards.NamedReferences(sentence));
    }

    [Theory]
    [InlineData("ABCDEFGH-ABCDEFGHIJ-2147483647", true)]
    [InlineData("VB-ABCDEFGHIJKLMNOPQRST-123456789", false)]
    [InlineData("VB-ABCDE_-1", false)]
    [InlineData("VB-ABCDEF-0", false)]
    [InlineData("VB-ABCDEF-2147483648", false)]
    [InlineData("VB-ABCDEF-1x", false)]
    [InlineData("VB-ABCＤEF-1", false)]
    [InlineData("VB-ABCDEF--1", false)]
    [InlineData(null, false)]
    public void StoredKeysRejectMalformedAndOversizedExtensions(string? key, bool expected)
        => Assert.Equal(expected, BoardKeys.TryParseStored(key, out _));

    [Fact]
    public void GenerationStillUsesFive_AndLegacyLookupBehaviorSurvives()
    {
        for (var n = 1; n <= 100; n++)
        {
            var key = BoardKeys.NewStoredKey("VB", n);
            Assert.Equal(5, key.Split('-')[1].Length);
            Assert.True(BoardKeys.TryParseStored(key, out var parsed));
            Assert.Equal(key, parsed);
        }
        Assert.True(BoardKeys.TryParse(" vb-42 ", out var number));
        Assert.Equal(42, number);
        Assert.True(BoardKeys.TryParseStored(" vb-abc12-00042 ", out var stored));
        Assert.Equal("VB-ABC12-00042", stored);
    }
}
