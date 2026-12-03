using MintLint;
using Xunit;

namespace Tests.MintLintTests;

/// <summary>
/// VIBE-369: what the C# parser takes for a type, a member and a member's body. A type
/// declared inside another type is a type, and an expression body runs to its semicolon.
/// </summary>
public sealed class MintLintCSharpTypeTests
{
    [Fact]
    public void CSharp_NestedTypes_AreTypesAndTheirMethodsKeepTheirNames()
    {
        // VIBE-369: a type declared inside another was read as a member of it. `Run` and
        // `Buffer` were methods named after the type (and after its base type) with the whole
        // type as their body, `Row` was a method with nine parameters, `Kind` and `IReader`
        // were fields, and Next, Flush, Shift, Reset and Read belonged to no function.
        const string source = """
            namespace Sample;

            public static class Reports
            {
                private const int Limit = 3;

                public static int Count(Row row) => row.Values.Length;

                private sealed record Row(string Name, int[] Values, int A, int B, int C, int D, int E, int F, int G);

                private enum Kind { Small, Large }

                private sealed class Run(Reader reader, Writer writer)
                {
                    private int _count;

                    public int Next()
                    {
                        if (reader.More)
                        {
                            _count++;
                        }

                        return _count;
                    }

                    public void Flush() => writer.Write(_count);

                    private readonly record struct Mark(int Line, int Column)
                    {
                        public Mark Shift(int by)
                        {
                            return new Mark(Line + by, Column);
                        }
                    }
                }

                private sealed class Buffer(int size) : MemoryStream(size)
                {
                    public void Reset()
                    {
                        Position = 0;
                    }
                }

                public interface IReader
                {
                    bool More { get; }

                    string Read(int count);
                }
            }
            """;

        FileMetrics metrics = Analyze("Reports.cs", source);

        Assert.Equal(
            [("Count", 7), ("Next", 17), ("Flush", 27), ("Shift", 31), ("Reset", 40), ("Read", 50)],
            [.. metrics.Functions
                .Where(function => function.Name != "global")
                .OrderBy(function => function.Line)
                .Select(function => (function.Name, function.Line))]);
        Assert.Equal(2, Function(metrics, "Next").Cyclomatic);
        Assert.Equal(1, metrics.MaxParameterCount);

        // A record's components and a primary constructor's parameters are the type's fields,
        // as they already were for a type that is not nested.
        Assert.Equal(
            [("Reports", 1, 1), ("Row", 0, 9), ("Run", 2, 3), ("Mark", 1, 2), ("Buffer", 1, 1), ("IReader", 1, 1)],
            [.. metrics.Classes.Select(type => (type.Name, type.MethodCount, type.FieldCount))]);
    }

    [Fact]
    public void CSharp_ExpressionBodyWithABrace_RunsToItsSemicolon()
    {
        // VIBE-369: the first brace of an expression body was taken for the member's body.
        // `.ToString()` after an initializer and `IsHash(...)` after a pattern were then read
        // as methods of those names, and IsValid stopped at the pattern, before its `&&`s.
        const string source = """
            public sealed class Manifest
            {
                public string Connection => new Builder { Source = Path, Pooled = false }.ToString();

                public string Path { get; init; } = "";

                public static bool IsValid(Manifest m) => m.Path is { Length: > 0 } && m.Path != "." && IsHash(m.Path);

                public Row ToRow(int id) => new Row { Id = id, Path = id > 0 ? Path : "" };
            }
            """;

        FileMetrics metrics = Analyze("Manifest.cs", source);

        Assert.Equal(["IsValid", "ToRow"], MemberFunctionNames(metrics));
        Assert.Equal(3, Function(metrics, "IsValid").Cyclomatic); // two `&&`
        Assert.Equal(2, Function(metrics, "ToRow").Cyclomatic);   // the conditional
        ClassMetrics manifest = Assert.Single(metrics.Classes);
        Assert.Equal(2, manifest.MethodCount);
        Assert.Equal(2, manifest.FieldCount);
    }

    [Fact]
    public void CSharp_NestedTypeAfterAPreprocessorLine_IsStillAType()
    {
        // `#region`, `#pragma` and `#if` lines were read as the start of the member after
        // them, which hid its `class` or `struct` keyword: the type became a field of its
        // container and its methods belonged to no function.
        const string source = """
            public static class Native
            {
            #region Handles
                private sealed class Handle
                {
                    public void Close() { }
                }
            #endregion

            #pragma warning disable CS0649
                internal struct Attributes
                {
                    public int Length;

                    public bool IsEmpty() => Length == 0;
                }
            #pragma warning restore CS0649

            #if DEBUG
                private sealed class Trace
                {
                    public void Write(string text) { }
                }
            #endif
            }
            """;

        FileMetrics metrics = Analyze("Native.cs", source);

        Assert.Equal(
            [("Native", 0, 0), ("Handle", 1, 0), ("Attributes", 1, 1), ("Trace", 1, 0)],
            [.. metrics.Classes.Select(type => (type.Name, type.MethodCount, type.FieldCount))]);
        Assert.Equal(
            ["Close", "IsEmpty", "Write"],
            [.. metrics.Functions.Where(function => function.Name != "global").OrderBy(function => function.Line).Select(function => function.Name)]);
    }

    [Fact]
    public void CSharp_ExpressionBodyWithNoSemicolonInSight_IsStillAMethod()
    {
        // An interpolated raw string is not read as one token, so after it the tokenizer has
        // lost its place and the `;` of this expression body is never found. The member was
        // dropped for it; it is read as before the card instead, from its first brace.
        const string source = """"
            public sealed class Replies
            {
                private static string Valid(string email) => Response(true, "valid", email);

                private static string Response(bool valid, string reason, string? email) =>
                    $$"""
                    {"valid":{{(valid ? "true" : "false")}},"reason":"{{reason}}","signer":{{(email is null ? "null" : $"\"{email}\"")}}}
                    """;
            }
            """";

        FileMetrics metrics = Analyze("Replies.cs", source);

        Assert.Equal(["Valid", "Response"], [.. metrics.Functions.Where(function => function.Name != "global").OrderBy(function => function.Line).Select(function => function.Name)]);
        Assert.Equal(3, Function(metrics, "Response").ParameterCount);
    }

    private static FileMetrics Analyze(string path, string source)
    {
        return Assert.Single(MintLintAnalyzer.AnalyzeSources([new SourceInput(path, source)]));
    }

    private static FunctionMetrics Function(FileMetrics metrics, string name)
    {
        return Assert.Single(metrics.Functions, function => function.Name == name);
    }

    private static string[] MemberFunctionNames(FileMetrics metrics)
    {
        return [.. metrics.Functions.Where(function => function.Name != "global").Select(function => function.Name)];
    }
}
