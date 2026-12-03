using MintLint;
using Xunit;

namespace Tests.MintLintTests;

/// <summary>
/// Pins the boundary between languages.
///
/// One metric engine scores every language, so a keyword added for a new language will
/// silently rescore every existing one unless the lookup is gated on the source language.
/// These tests fail if that gating regresses: each one feeds a language a word that is
/// reserved somewhere else but an ordinary identifier here.
/// </summary>
public sealed class MintLintLanguageIsolationTests
{
    [Fact]
    public void CSharp_CatchFilter_CountsTheCatchOnce()
    {
        // `when` is a Ruby case arm, but in C# it is part of the catch it filters. Counting
        // it as its own decision would score this method 3 instead of 2.
        const string source = """
            using System;

            public static class Loader
            {
                public static string Read(string path)
                {
                    try
                    {
                        return path;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException)
                    {
                        return string.Empty;
                    }
                }
            }
            """;

        Assert.Equal(2, Function(Analyze("Loader.cs", source), "Read").Cyclomatic);
    }

    [Fact]
    public void CSharp_SwitchArmGuard_CountsOnlyTheArms()
    {
        const string source = """
            public static class Router
            {
                public static int Route(int value, bool flag)
                {
                    switch (value)
                    {
                        case 1 when flag:
                            return 10;
                        case 2:
                            return 20;
                        default:
                            return 0;
                    }
                }
            }
            """;

        // Two `case` arms; the `when` guard qualifies the first rather than adding a third.
        Assert.Equal(3, Function(Analyze("Router.cs", source), "Route").Cyclomatic);
    }

    [Theory]
    [InlineData("until")]
    [InlineData("unless")]
    [InlineData("rescue")]
    [InlineData("when")]
    [InlineData("match")]
    [InlineData("loop")]
    [InlineData("select")]
    public void CSharp_LocalNamedAfterAnotherLanguagesKeyword_IsNotADecision(string name)
    {
        // Each of these is reserved in Ruby, Rust or Go and an ordinary C# identifier. A
        // straight token-text match would score every read of the variable as a branch.
        string source = $$"""
            public static class Sample
            {
                public static int Run()
                {
                    int {{name}} = 1;
                    return {{name}} + {{name}};
                }
            }
            """;

        Assert.Equal(1, Function(Analyze("Sample.cs", source), "Run").Cyclomatic);
    }

    [Fact]
    public void JavaScript_PromiseChainAndCommonJs_AreOperandsNotKeywords()
    {
        // `then`, `require`, and `module` are Bash/Ruby/PHP keywords. Treating them as
        // operators here would shift Halstead volume for essentially every CommonJS file.
        const string source = """
            const fs = require('fs');

            function load(path) {
                return fs.read(path).then(text => text.trim());
            }

            module.exports = { load };
            """;

        FileMetrics withKeywords = Analyze("loader.js", source);
        FileMetrics withPlainNames = Analyze(
            "loader.js",
            source.Replace("then", "map").Replace("require", "load1").Replace("module", "exportsHost"));

        // Renaming the identifiers must not move the score: they were never keywords here.
        Assert.Equal(withPlainNames.HalsteadVolume, withKeywords.HalsteadVolume);
    }

    [Theory]
    [InlineData("match")]
    [InlineData("loop")]
    [InlineData("select")]
    public void JavaScript_NameThatIsAKeywordElsewhere_IsNotADecision(string name)
    {
        // VIBE-369: `const match = pattern.exec(text)` is everyday JavaScript, and every later
        // read of `match` counted as a branch.
        string source = $$"""
            function first(text) {
                const {{name}} = find(text);
                return {{name}} ? {{name}}[0] : null;
            }
            """;

        FunctionMetrics first = Function(Analyze("first.js", source), "first");

        Assert.Equal(2, first.Cyclomatic); // the conditional
        Assert.Equal(1, first.Cognitive);
    }

    [Fact]
    public void JavaScript_MemberNamedLikeAKeyword_IsNotADecision()
    {
        // A name after a member access is a member, whatever it is spelled like. Sixteen
        // `assert.match` calls in one test read as cyclomatic complexity 17.
        const string source = """
            function check(text, promise) {
                assert.match(text, 'a');
                promise?.catch(report);
                const key = Symbol.for('key');
                return registry.do(key).if(text);
            }
            """;

        FunctionMetrics check = Function(Analyze("check.js", source), "check");

        Assert.Equal(1, check.Cyclomatic);
        Assert.Equal(0, check.Cognitive);
        Assert.Equal(1, check.NPath);
    }

    [Fact]
    public void Rust_MatchAndLoop_AreStillDecisions()
    {
        const string source = """
            fn drain(queue: &mut Vec<i32>) -> i32 {
                loop {
                    match queue.pop() {
                        Some(value) => return value,
                        None => continue,
                    }
                }
            }
            """;

        // Base 1 + `loop` + `match`.
        Assert.Equal(3, Function(Analyze("drain.rs", source), "drain").Cyclomatic);
    }

    [Fact]
    public void Go_Select_IsStillADecision()
    {
        const string source = """
            package main

            func wait(ready chan bool, stop chan bool) int {
                select {
                case <-ready:
                    return 1
                case <-stop:
                    return 0
                }
            }
            """;

        // Base 1 + `select` + two `case` arms.
        Assert.Equal(4, Function(Analyze("wait.go", source), "wait").Cyclomatic);
    }

    [Fact]
    public void Python_Match_IsAStatementOnlyWhereOneStarts()
    {
        const string source = """
            def classify(command, line):
                match = PATTERN.match(line)
                if match:
                    return match.group(1)
                match command:
                    case "go":
                        return 1
                    case _:
                        return 0
            """;

        // Base 1 + `if` + the `match` statement + two `case` arms. The variable named
        // `match` (assigned, tested, read) and the method `PATTERN.match` add nothing.
        Assert.Equal(5, Function(Analyze("classify.py", source), "classify").Cyclomatic);
    }

    [Fact]
    public void Java_IdentifierNamedWhen_IsNotADecision()
    {
        const string source = """
            public class Scheduler {
                int run(int when) {
                    return when + when;
                }
            }
            """;

        Assert.Equal(1, Function(Analyze("Scheduler.java", source), "run").Cyclomatic);
    }

    [Fact]
    public void Ruby_CaseArms_EachCountAsADecision()
    {
        const string source = """
            def classify(value)
              case value
              when 1 then :one
              when 2 then :two
              else :other
              end
            end
            """;

        // Base 1 plus one per `when`; the `case` header itself is not a decision.
        Assert.Equal(3, Function(Analyze("classify.rb", source), "classify").Cyclomatic);
    }

    [Fact]
    public void Ruby_UnlessAndUntil_AreDecisions()
    {
        const string source = """
            def drain(queue)
              unless queue.empty?
                until queue.empty?
                  queue.pop
                end
              end
            end
            """;

        Assert.Equal(3, Function(Analyze("drain.rb", source), "drain").Cyclomatic);
    }

    [Fact]
    public void PowerShell_LogicalOperators_AreDecisions()
    {
        const string source = """
            function Test-Value {
                param([int]$Value)
                if ($Value -gt 0 -and $Value -lt 10) {
                    return $true
                }
                return $false
            }
            """;

        // Base 1 + `if` + `-and`.
        Assert.Equal(3, Function(Analyze("Test-Value.ps1", source), "Test-Value").Cyclomatic);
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
