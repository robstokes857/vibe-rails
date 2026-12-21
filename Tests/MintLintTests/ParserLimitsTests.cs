using MintLint;
using Xunit;

namespace Tests.MintLintTests;

public sealed class ParserLimitsTests
{
    [Theory]
    [InlineData("a.php", "use+")]
    [InlineData("a.rs", "use+")]
    [InlineData("a.java", "import+")]
    [InlineData("a.c", "#include <")]
    [InlineData("a.c", "import+")]
    public void UnterminatedImports_DoNotRetainOrRebuildOverlappingTails(string path, string fragment)
    {
        var input = string.Concat(Enumerable.Repeat(fragment, 128 * 1024 / fragment.Length));
        SourceOutline.Read(path, fragment);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var outline = SourceOutline.Read(path, input);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(bytes < 32 * 1024 * 1024, $"Allocated {bytes:N0} bytes.");
        Assert.True(outline.ImportEvidenceTruncated);
        Assert.Empty(outline.Imports);
    }

    [Fact]
    public void SeparateStatements_KeepCompleteNamesWithinTheFileBudget()
    {
        var source = "use First;use Second;" + string.Concat(Enumerable.Range(0, 10)
            .Select(i => $"use A{i}{new string('x', 50_000)};"));
        var outline = SourceOutline.Read("a.php", source);
        Assert.Equal(["First", "Second"], outline.Imports.Take(2));
        Assert.Equal(7, outline.Imports.Count);
        Assert.True(outline.Imports.Sum(name => name.Length) <= 256 * 1024);
        Assert.True(outline.ImportEvidenceTruncated);
    }

    [Fact]
    public void FailedLookaheads_ShareSuffixResults()
    {
        SourceOutline.Read("a.java", string.Concat(Enumerable.Repeat("class C < ", 10_000)));
        SourceOutline.Read("a.js", string.Concat(Enumerable.Repeat("x => ", 10_000)) + "x");
        MintLintAnalyzer.AnalyzeSources([new("a.js", string.Concat(Enumerable.Repeat("x ? ", 20_000)))]);
    }

    [Fact]
    public void DeeplyOverlappingMetrics_StopAtTheFileBudget()
    {
        var source = string.Concat(Enumerable.Repeat("function f(){", 1_500)) + new string('}', 1_500);
        Assert.Throws<MintLintWorkLimitException>(() => MintLintAnalyzer.AnalyzeSources([new("a.js", source)]));
    }

    [Fact]
    public void BothEntryPoints_ObserveCancellation()
    {
        var token = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => SourceOutline.Read("a.php", "use A;", token));
        Assert.Throws<OperationCanceledException>(() => MintLintAnalyzer.AnalyzeSources(
            [new("a.cs", "class C {}")], new MintLintOptions { CancellationToken = token }));
    }
}
