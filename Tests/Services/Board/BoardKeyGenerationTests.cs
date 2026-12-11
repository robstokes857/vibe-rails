using VibeRails.Services.Board;
using Xunit;

namespace Tests.Services.Board;

// The rollback environment variable is process-wide; never change it alongside other tests.
[CollectionDefinition("Card key generation environment", DisableParallelization = true)]
public sealed class CardKeyGenerationEnvironmentCollection;

[Collection("Card key generation environment")]
public sealed class BoardKeyGenerationTests
{
    [Theory]
    [InlineData(null, 10)]
    [InlineData("false", 10)]
    [InlineData("invalid", 10)]
    [InlineData("true", 5)]
    public void RollbackOnlyChangesNewKeys(string? flag, int length)
    {
        var previous = Environment.GetEnvironmentVariable(BoardKeys.LegacyGenerationEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(BoardKeys.LegacyGenerationEnvironmentVariable, flag);
            var keys = Enumerable.Range(0, 20).Select(_ => BoardKeys.NewStoredKey("ABCDEFGH", int.MaxValue)).ToArray();
            Assert.True(keys.Distinct().Count() > 1);
            foreach (var key in keys)
            {
                Assert.Matches($"^ABCDEFGH-[A-Z0-9]{{{length}}}-2147483647$", key);
                Assert.InRange(key.Length, 1, BoardKeys.MaxStoredKeyLength);
                Assert.True(BoardKeys.TryParseStored(key, out var parsed));
                Assert.Equal(key, parsed);
            }
            foreach (var existing in new[] { "VB-ABCDE-42", "VB-ABCDEFGHIJ-42" })
            {
                Assert.True(BoardKeys.TryParseStored(existing, out var parsed));
                Assert.Equal(existing, parsed);
            }
            Assert.True(BoardKeys.TryParse("VB-42", out var number));
            Assert.Equal(42, number);
        }
        finally
        {
            Environment.SetEnvironmentVariable(BoardKeys.LegacyGenerationEnvironmentVariable, previous);
        }
    }
}
