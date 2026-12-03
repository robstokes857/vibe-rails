using System.Diagnostics;
using System.Text;
using MintLint;
using Xunit;

namespace Tests.MintLintTests;

public sealed class MintLintAnalyzerScalingTests
{
    [Fact]
    public void ArrowHeavyTypeScript_IsAnalyzedInLinearTime()
    {
        // About 1 MiB: inside the pre-commit hook's 5 MiB staged-file limit. Every arrow is a
        // function, and each metric pass used to scan every function for every token, so this
        // took about 50 seconds of CPU before nested-function lookups were indexed by start token.
        const int lineCount = 12_500;
        var source = string.Concat(Enumerable.Range(0, lineCount).Select(index =>
            $"export const f{index} = (a) => {{ const g = (b) => (c) => a + b + c; return g(a)(a); }};\n"));
        var bytes = Encoding.UTF8.GetByteCount(source);
        Assert.InRange(bytes, 1024 * 1024, 5 * 1024 * 1024);

        _ = MintLintAnalyzer.AnalyzeSources([new SourceInput("warm.ts", "const f = (a) => (b) => a + b;\n")]);
        var stopwatch = Stopwatch.StartNew();
        var metrics = MintLintAnalyzer.AnalyzeSources([new SourceInput("bundle.ts", source)]);
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Analysis took {stopwatch.Elapsed}.");
        var file = Assert.Single(metrics);
        // Three arrows per line plus the synthetic global scope.
        Assert.Equal(3 * lineCount + 1, file.Functions.Count);
    }

    [Fact]
    public void ExpressionBodiesWithNoSemicolon_AreReadInLinearTime()
    {
        // VIBE-369 review: an expression body whose `;` is not found is read from its brace.
        // Looking for that `;` ran to the end of the type, once for every member after the
        // point where the tokenizer lost its place: about 9 seconds for this file.
        const int members = 20_000;
        var source = "class Many\n{\n"
            + string.Concat(Enumerable.Range(0, members).Select(index => $"    int A{index}() => new X {{ }}\n"))
            + "}\n";

        _ = MintLintAnalyzer.AnalyzeSources([new SourceInput("Warm.cs", "class Warm { int A() => 1; }\n")]);
        var stopwatch = Stopwatch.StartNew();
        var metrics = MintLintAnalyzer.AnalyzeSources([new SourceInput("Many.cs", source)]);
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Analysis took {stopwatch.Elapsed}.");
        Assert.Equal(members, Assert.Single(Assert.Single(metrics).Classes).MethodCount);
    }

    [Fact]
    public void ContinuedPythonMatchLines_AreReadInLinearTime()
    {
        // VIBE-369 review: every line starts with `match` and runs into the next through a
        // backslash, so all of it is one statement. Its end was looked for again from each
        // of those lines: about 15 seconds for this file.
        const int lines = 20_000;
        var source = string.Concat(Enumerable.Repeat("match x \\\n", lines)) + "y\n";

        _ = MintLintAnalyzer.AnalyzeSources([new SourceInput("warm.py", "x = 1\n")]);
        var stopwatch = Stopwatch.StartNew();
        var metrics = MintLintAnalyzer.AnalyzeSources([new SourceInput("continued.py", source)]);
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Analysis took {stopwatch.Elapsed}.");
        Assert.Single(metrics);
    }

    [Fact]
    public void SlashesThatOpenNoPattern_AreReadInLinearTime()
    {
        // VIBE-369 review: every `/` where a regex may start is scanned for its closing slash.
        // Here each one opens a character class that never closes, so none is found, and the
        // scan ran to the end of the line once per slash: quadratic in the length of a line.
        // A pattern now has a length limit.
        const int slashes = 87_000;
        var source = "x = " + string.Concat(Enumerable.Repeat("(/[", slashes)) + "\n";

        _ = MintLintAnalyzer.AnalyzeSources([new SourceInput("warm.js", "const half = total / 2;\n")]);
        var stopwatch = Stopwatch.StartNew();
        var metrics = MintLintAnalyzer.AnalyzeSources([new SourceInput("slashes.js", source)]);
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Analysis took {stopwatch.Elapsed}.");
        Assert.Single(metrics);
    }
}
