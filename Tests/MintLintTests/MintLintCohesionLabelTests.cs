using MintLint;
using Xunit;

namespace Tests.MintLintTests;

/// <summary>
/// VIBE-369: in C#, Java and C++ a bare name can be a member of the type, a parameter that
/// hides one, or the label of something else. These pin which is which for LCOM4; see
/// <see cref="MintLintCohesionTests"/> for the measurement itself.
/// </summary>
public sealed class MintLintCohesionLabelTests
{
    [Fact]
    public void CSharp_NamesThatLabelSomethingElse_DoNotJoin()
    {
        const string source = """
            public sealed class Mapper(int size, string name)
            {
                public Row ToRow(Source source) => new Row { size = source.size, name = source.name };

                public Row Blank() => Rows.Create(size: 0, name: "");

                public int Scale(int size) => size * 2;

                public int Area() => size * size;

                public string Label() => name + size;
            }
            """;

        ClassMetrics mapper = Assert.Single(Analyze("Mapper.cs", source).Classes);

        // Only Area and Label use the type's own size. ToRow names the new Row's properties,
        // Blank names arguments, and Scale's parameter hides the field: four groups.
        Assert.Equal(2, mapper.FieldCount);
        Assert.Equal(4, mapper.Lcom4);
    }

    [Theory]
    [InlineData("C.cs", "class C { int count; void Set() { System.Console.WriteLine(count = 1); } int Get() => count; }")]
    [InlineData("C.java", "class C { int count; void set() { System.out.println(count = 1); } int get() { return count; } }")]
    [InlineData("C.cs", "class C { int count; void Reset() { for (count = 0; count < 3; count++) { } } int Get() => count; }")]
    public void AssignmentInsideParentheses_IsAUseOfTheField(string path, string source)
    {
        // Review of 4f74f499: `name = value` in an argument list assigns. It was taken for
        // the label of an attribute argument, so the setter and the getter came apart.
        ClassMetrics type = Assert.Single(Analyze(path, source).Classes);

        Assert.Equal(2, type.MethodCount);
        Assert.Equal(1, type.Lcom4);
    }

    [Fact]
    public void Java_AnnotationElement_IsNotAUseOfTheField()
    {
        const string source = """
            public class Holder {
                private int value;

                public int get() {
                    return value;
                }

                public Object cast(Object input) {
                    @SuppressWarnings(value = "unchecked")
                    Object result = input;
                    return result;
                }
            }
            """;

        ClassMetrics holder = Assert.Single(Analyze("Holder.java", source).Classes);

        // `value` in the annotation names the annotation's element, not the field: cast
        // shares nothing with get. Two groups.
        Assert.Equal(2, holder.Lcom4);
    }

    [Fact]
    public void CSharp_Discards_AreNotMembers()
    {
        const string source = """
            public sealed class Wiring
            {
                public void First() => Changed += (_, __) => { };

                public void Second() => Closed += (_, __) => { };
            }
            """;

        ClassMetrics wiring = Assert.Single(Analyze("Wiring.cs", source).Classes);

        // `_count` reads as a field declared elsewhere; `_` and `__` are discards, so the
        // two methods share nothing. Two groups.
        Assert.Equal(2, wiring.MethodCount);
        Assert.Equal(2, wiring.Lcom4);
    }

    private static FileMetrics Analyze(string path, string source)
    {
        return Assert.Single(MintLintAnalyzer.AnalyzeSources([new SourceInput(path, source)]));
    }
}
