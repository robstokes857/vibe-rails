using MintLint;
using Xunit;

namespace Tests.MintLintTests;

/// <summary>
/// VIBE-369: `->` reaches a member in C, C++ and PHP. In Java it is a lambda or a switch
/// arrow, and the name after it is an ordinary use. The third review of the card found those
/// names dropped, so a method that touched its type only inside an expression lambda shared
/// nothing with the rest of it.
/// </summary>
public sealed class MintLintCohesionArrowTests
{
    [Theory]
    // Both lambdas call handle: one group.
    [InlineData("class Panel { void wire(Button a) { a.onClick(e -> handle(e)); } void rewire(Button b) { b.onClick(e -> handle(e)); } void handle(Object e) { } }", 3)]
    // The lambda adds to the list that size reads.
    [InlineData("class Queue { List<String> items; Runnable adder(String x) { return () -> items.add(x); } int size() { return items.size(); } }", 2)]
    // Both switch arms change the count that get returns.
    [InlineData("class Tally { int count; void move(int k) { switch (k) { case 1 -> count++; default -> count--; } } int get() { return count; } }", 2)]
    public void Java_NameAfterAnArrow_IsAUse(string source, int methods)
    {
        ClassMetrics type = Assert.Single(Analyze("Sample.java", source).Classes);

        Assert.Equal(methods, type.MethodCount);
        Assert.Equal(1, type.Lcom4);
    }

    [Fact]
    public void Cpp_ArrowStillReachesAMember()
    {
        const string source = """
            class Counter {
            public:
                void add() { this->count_++; }
                int get() { return this->count_; }
                int other(Counter* peer) { return peer->count_; }
            private:
                int count_;
            };
            """;

        ClassMetrics counter = Assert.Single(Analyze("counter.cpp", source).Classes);

        // add and get share this->count_. In other, count_ belongs to peer: two groups.
        Assert.Equal(3, counter.MethodCount);
        Assert.Equal(2, counter.Lcom4);
    }

    private static FileMetrics Analyze(string path, string source)
    {
        return Assert.Single(MintLintAnalyzer.AnalyzeSources([new SourceInput(path, source)]));
    }
}
