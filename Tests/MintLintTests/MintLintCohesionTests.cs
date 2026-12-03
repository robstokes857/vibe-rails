using MintLint;
using Xunit;

namespace Tests.MintLintTests;

/// <summary>
/// VIBE-369: LCOM4 counts the groups a type's methods fall into. Until this card only
/// <c>this.name</c> and <c>self.name</c> joined two methods, so in C#, Java, C++ and Go, where
/// that is not how a member is written, every method was a group and the measurement was the
/// method count. Each expected value here is worked out by hand in the comment beside it.
/// </summary>
public sealed class MintLintCohesionTests
{
    [Fact]
    public void CSharp_BareFieldsAndCalls_JoinTheMethodsThatUseThem()
    {
        const string source = """
            public sealed class Ledger
            {
                private readonly List<int> _entries = [];
                private int _total;

                public int Balance { get; private set; }

                public void Add(int amount)
                {
                    _entries.Add(amount);
                    Recalculate();
                }

                public int Count() => _entries.Count;

                private void Recalculate()
                {
                    _total = 0;
                    foreach (int entry in _entries)
                    {
                        _total += entry;
                    }

                    Balance = _total;
                }

                public string Describe() => Balance.ToString();

                public static string Format(int value) => value.ToString("N0");

                public static int Parse(string text) => int.Parse(text);
            }
            """;

        ClassMetrics ledger = Assert.Single(Analyze("Ledger.cs", source).Classes);

        // Add, Count and Recalculate share _entries; Describe reads the Balance that
        // Recalculate writes. Format and Parse touch nothing of the type: three groups.
        Assert.Equal(6, ledger.MethodCount);
        Assert.Equal(3, ledger.Lcom4);
    }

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

    [Fact]
    public void CSharp_LambdasOverloadsAndAbstractMembers_JoinTheirCallers()
    {
        const string source = """
            public abstract class Pipeline
            {
                private readonly List<string> _log = [];

                protected abstract void Step(string item);

                protected abstract void Unused();

                public void RunAll(IEnumerable<string> items)
                {
                    foreach (string item in items.Where(item => Accept(item)))
                    {
                        Step(item);
                    }
                }

                public void RunOne(string item) => Step(item);

                private bool Accept(string item) => Accept(item, 0);

                private bool Accept(string item, int depth) => depth < 3 && _log.Count == 0;

                public void Note(string text) => Task.Run(() => _log.Add(text));
            }

            public interface IStage
            {
                string Name => "stage";

                void Enter();

                void Leave() { }
            }
            """;

        FileMetrics metrics = Analyze("Pipeline.cs", source);
        ClassMetrics pipeline = Assert.Single(metrics.Classes, type => type.Name == "Pipeline");
        ClassMetrics stage = Assert.Single(metrics.Classes, type => type.Name == "IStage");

        // RunAll and RunOne both call Step; RunAll's lambda calls Accept, whose overloads call
        // each other; the second overload and Note's lambda share _log. One group. Unused has
        // no body and no caller, so it is not a group of its own.
        Assert.Equal(7, pipeline.MethodCount);
        Assert.Equal(1, pipeline.Lcom4);

        // An interface has no state for its members to share.
        Assert.Equal(2, stage.MethodCount);
        Assert.Equal(0, stage.Lcom4);
    }

    [Fact]
    public void CSharp_MembersDeclaredInAnotherFileOrABaseType_StillJoin()
    {
        const string source = """
            public sealed partial class Store : StoreBase
            {
                public void Save(Row row)
                {
                    using var connection = Open();
                    _writes++;
                }

                public Row Load(int id)
                {
                    using var connection = Open();
                    return Read(connection, id);
                }

                public void Touch() => _writes++;

                public static string Quote(string text) => text.Replace("'", "''");
            }
            """;

        ClassMetrics store = Assert.Single(Analyze("Store.Rows.cs", source).Classes);

        // This file declares no field, yet Save and Load both call Open and Save and Touch
        // both count _writes: one group. Quote uses nothing of the type: two groups.
        Assert.Equal(0, store.FieldCount);
        Assert.Equal(2, store.Lcom4);
    }

    [Fact]
    public void Java_BareFieldsAndCalls_JoinTheMethodsThatUseThem()
    {
        const string source = """
            public class Counter {
                private int count;
                private final String label;

                public Counter(String label) {
                    this.label = label;
                }

                public void increment() {
                    count++;
                }

                public int current() {
                    return count;
                }

                public String describe() {
                    return label + ":" + format(count);
                }

                private String format(int value) {
                    return Integer.toString(value);
                }

                public static Counter named(String label) {
                    return new Counter(label);
                }
            }
            """;

        ClassMetrics counter = Assert.Single(Analyze("Counter.java", source).Classes);

        // increment, current and describe share count; describe calls format and reads the
        // label the constructor sets. In `named`, label is the parameter and Counter follows
        // `new`: two groups.
        Assert.Equal(6, counter.MethodCount);
        Assert.Equal(2, counter.Lcom4);
    }

    [Fact]
    public void Go_ReceiverFieldsAndCalls_JoinTheMethodsThatUseThem()
    {
        const string source = """
            package store

            type Repo struct {
                items map[string]int
                hits  int
            }

            func (r *Repo) Get(key string) int {
                r.hits++
                return r.items[key]
            }

            func (r *Repo) Put(key string, value int) {
                r.items[key] = value
            }

            func (r *Repo) Reset() {
                r.clear()
            }

            func (r *Repo) clear() {
                r.hits = 0
            }

            func (Repo) Version() string {
                return "1"
            }
            """;

        ClassMetrics repo = Assert.Single(Analyze("repo.go", source).Classes);

        // Get and Put share items, Get and clear share hits, Reset calls clear. Version has
        // no receiver to reach anything through: two groups.
        Assert.Equal(5, repo.MethodCount);
        Assert.Equal(2, repo.Lcom4);
    }

    [Fact]
    public void JavaScript_ThisMembersTheClassNeverDeclares_AndArrowFunctions_Join()
    {
        const string source = """
            class Cart {
                constructor() {
                    this.items = [];
                }

                add(item) {
                    this.items.push(item);
                }

                total() {
                    return this.items.reduce((sum, item) => sum + this.price(item), 0);
                }

                price(item) {
                    return item.cost;
                }

                static empty() {
                    return new Cart();
                }
            }
            """;

        ClassMetrics cart = Assert.Single(Analyze("cart.js", source).Classes);

        // The constructor, add and total share this.items, which no field declaration names;
        // total's arrow function calls price. empty uses nothing of an instance: two groups.
        Assert.Equal(5, cart.MethodCount);
        Assert.Equal(2, cart.Lcom4);
    }

    private static FileMetrics Analyze(string path, string source)
    {
        return Assert.Single(MintLintAnalyzer.AnalyzeSources([new SourceInput(path, source)]));
    }
}
