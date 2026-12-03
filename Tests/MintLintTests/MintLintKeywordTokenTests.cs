using MintLint;
using Xunit;

namespace Tests.MintLintTests;

/// <summary>
/// VIBE-369: a name written onto a member access is a member, whatever it is spelled like
/// (<see cref="MintLintLanguageIsolationTests"/> has the JavaScript cases). A dot that stands
/// alone is not an access, and what follows it is still a keyword. The second review of the
/// card found the first version taking every dot for one: a shell line that ended in
/// <c>.</c> hid the <c>if</c> on the next line.
/// </summary>
public sealed class MintLintKeywordTokenTests
{
    [Theory]
    // The current directory ends the line; the `if` on the next line is a branch.
    [InlineData("build.sh", "build() {\n  docker build -t app .\n  if [ -f app ]; then\n    echo built\n  fi\n}\n", "build", 2)]
    // `..` is a directory; `&&` and `if` both count.
    [InlineData("up.sh", "up() {\n  cd .. && if [ -f x ]; then echo y; fi\n}\n", "up", 3)]
    [InlineData("Build.ps1", "function Build-App {\n    docker build -t app .\n    if ($LASTEXITCODE -ne 0) {\n        Write-Host failed\n    }\n}\n", "Build-App", 2)]
    // A word written onto a dot is part of a file name, not a loop.
    [InlineData("fortran.sh", "build() {\n  gfortran main.for -o main\n  if [ -f main ]; then\n    echo built\n  fi\n}\n", "build", 2)]
    // `.` concatenates in PHP; `match` is the expression.
    [InlineData("kind.php", "<?php\nfunction kind($x) {\n    return 'kind: ' . match ($x) { 1 => 'a', default => 'b' };\n}\n", "kind", 2)]
    // The same without the spaces: in PHP a dot never reaches a member.
    [InlineData("kind.php", "<?php\nfunction kind($x) {\n    return 'kind: '.match ($x) { 1 => 'a', default => 'b' };\n}\n", "kind", 2)]
    // `->` does reach one.
    [InlineData("pick.php", "<?php\nfunction pick($o, $x) {\n    return $o->match($x);\n}\n", "pick", 1)]
    public void KeywordAfterADotThatStandsAlone_IsStillAKeyword(string path, string source, string function, int cyclomatic)
    {
        Assert.Equal(cyclomatic, Function(Analyze(path, source), function).Cyclomatic);
    }

    [Fact]
    public void PowerShell_MethodNamedLikeAKeyword_IsNotADecision()
    {
        const string source = """
            function Show-All {
                param($list)
                $list.ForEach({ Write-Host $_ })
            }
            """;

        Assert.Equal(1, Function(Analyze("Show-All.ps1", source), "Show-All").Cyclomatic);
    }

    [Fact]
    public void Python_MatchAsANameAtTheStartOfALine_IsNotAStatement()
    {
        const string source = """
            def first(match, line):
                match[0] = line
                match.append(line)
                match (line)
                return match
            """;

        // A `match` statement ends its line with the colon that opens its block; none of
        // these lines does.
        Assert.Equal(1, Function(Analyze("first.py", source), "first").Cyclomatic);
    }

    [Fact]
    public void Python_MatchWithASubjectOverSeveralLines_IsAStatement()
    {
        const string source = """
            def run(command, args):
                match (
                    command,
                    args,
                ):
                    case ("go", _):
                        return 1
                    case _:
                        return 0

            def pick(a, b):
                match a, \
                      b:
                    case (1, _):
                        return 1
                return 0
            """;

        FileMetrics metrics = Analyze("run.py", source);

        // The statement ends in its colon, wherever its brackets or a backslash carry it:
        // base 1 + `match` + the cases.
        Assert.Equal(4, Function(metrics, "run").Cyclomatic);
        Assert.Equal(3, Function(metrics, "pick").Cyclomatic);
    }

    [Fact]
    public void Python_BackslashInAComment_DoesNotJoinLines()
    {
        const string source = """
            def kind(token):
                match token:  # a number is \d+, a path is C:\temp
                    case 1:
                        return "one"
                    case _:
                        return "other"

            def check(match, line, x):
                match (line)  # matches \d+
                if x:
                    return 1
                return 0
            """;

        FileMetrics metrics = Analyze("kind.py", source);

        // In `kind` the statement ends at its colon, before the comment: base 1 + `match` +
        // two cases. In `check` the call is not joined to the `if` line below it, whose
        // colon would have made it a statement: base 1 + `if`.
        Assert.Equal(4, Function(metrics, "kind").Cyclomatic);
        Assert.Equal(2, Function(metrics, "check").Cyclomatic);
    }

    [Fact]
    public void Python_MatchAsADictionaryKeyOnItsOwnLine_IsNotAStatement()
    {
        const string source = """
            def table(match):
                return {
                    match.group(1):
                        1,
                }
            """;

        // The line starts with `match` and ends in a colon, but no subject follows the name.
        Assert.Equal(1, Function(Analyze("table.py", source), "table").Cyclomatic);
    }

    private static FileMetrics Analyze(string path, string source)
    {
        return Assert.Single(MintLintAnalyzer.AnalyzeSources([new SourceInput(path, source)]));
    }

    private static FunctionMetrics Function(FileMetrics metrics, string name)
    {
        return Assert.Single(metrics.Functions, function => function.Name == name);
    }
}
