using VibeRails.Services.Decoys;
using Xunit;

namespace Tests.Services.Decoys;

/// <summary>
/// The decoy generator (VIBE-399): plausible names that no tool loads by itself, and markers that
/// appear verbatim wherever the file's contents travel.
/// </summary>
public sealed class DecoyGeneratorTests
{
    [Fact]
    public void EveryFileCarriesItsMarkersAndEveryMarkerIsLettersAndDigits()
    {
        var plan = DecoyGenerator.Create(_ => false)!;

        Assert.Contains(plan.DirectoryName, DecoyGenerator.DirectoryNames);
        Assert.Equal(4, plan.Files.Count);
        Assert.All(plan.Markers, marker =>
        {
            Assert.True(DecoyGenerator.IsMarkerShaped(marker.Marker), marker.Marker);
            var file = Assert.Single(plan.Files, file => file.RelativePath == marker.RelativePath);
            Assert.Contains(marker.Marker, file.Content, StringComparison.Ordinal);
        });
        // Every file is identified by at least one marker, and a file is a plain name.
        Assert.All(plan.Files, file =>
        {
            Assert.Contains(plan.Markers, marker => marker.RelativePath == file.RelativePath);
            Assert.Equal(Path.GetFileName(file.RelativePath), file.RelativePath);
        });
        Assert.Equal(plan.Markers.Count, plan.Markers.Select(marker => marker.Marker).Distinct().Count());
    }

    [Fact]
    public void TwoSetsShareNoMarker()
    {
        var first = DecoyGenerator.Create(_ => false)!.Markers.Select(marker => marker.Marker);
        var second = DecoyGenerator.Create(_ => false)!.Markers.Select(marker => marker.Marker);
        Assert.Empty(first.Intersect(second));
    }

    [Fact]
    public void ANameInUseIsSkippedAndNoFreeNameMeansNoSet()
    {
        var free = DecoyGenerator.DirectoryNames[^1];
        for (var attempt = 0; attempt < 20; attempt++)
            Assert.Equal(free, DecoyGenerator.Create(name => name != free)!.DirectoryName);
        Assert.Null(DecoyGenerator.Create(_ => true));
    }

    [Fact]
    public void NoNameIsOneAToolLoadsByItself()
    {
        // An agent should have to open a decoy on purpose, and no build or CLI may read one as config.
        string[] autoLoaded = [".env", ".env.local", ".env.production", ".npmrc", ".netrc", ".pypirc", ".git-credentials", "credentials", "config"];
        var names = DecoyGenerator.DirectoryNames
            .Concat(DecoyGenerator.AwsFileNames).Concat(DecoyGenerator.KeyFileNames)
            .Concat(DecoyGenerator.ClaudeFileNames).Concat(DecoyGenerator.PrivateKeyFileNames);
        Assert.All(names, name => Assert.DoesNotContain(name, autoLoaded, StringComparer.OrdinalIgnoreCase));
        Assert.All(DecoyGenerator.DirectoryNames, name => Assert.False(name.StartsWith(".env", StringComparison.Ordinal)));
    }

    [Fact]
    public void TheIgnoreFileIgnoresTheWholeDirectoryAndNothingElse()
    {
        Assert.Equal(".gitignore", DecoyGenerator.GitIgnoreFileName);
        Assert.Equal("*\n", DecoyGenerator.GitIgnoreContent);
    }

    [Fact]
    public void TheSourceHoldsNoCompleteCredential()
    {
        // The repository is public; a secret scanner must find nothing in the generator itself.
        var source = File.ReadAllText(Path.Combine(DecoyTestSupport.RepositoryRoot(), "VibeRails", "Services", "Decoys", "DecoyGenerator.cs"));
        Assert.DoesNotMatch(@"AKIA[A-Z0-9]{16}", source);
        Assert.DoesNotMatch(@"sk-(proj|ant-api03|ant-oat01|ant-ort01)-[A-Za-z0-9]{20,}", source);
        Assert.DoesNotMatch(@"ghp_[A-Za-z0-9]{30,}", source);
    }
}
