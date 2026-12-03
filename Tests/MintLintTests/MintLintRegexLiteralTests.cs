using MintLint;
using Xunit;

namespace Tests.MintLintTests;

/// <summary>
/// VIBE-369: JavaScript and TypeScript regular expression literals are strings, not code. A
/// brace, `?` or keyword inside a pattern used to move function boundaries and count as a
/// branch. Whether a `/` opens a pattern or divides is decided by what stands before it.
/// </summary>
public sealed class MintLintRegexLiteralTests
{
    [Fact]
    public void JavaScript_RegexLiterals_AreNotReadAsCode()
    {
        // VIBE-369: a brace, `if`, `?` or `class` inside a regular expression was read as code.
        // The first test below swallowed the second and came out as one function with
        // branches it does not have, and `class="page"` declared a type.
        const string source = """
            import assert from 'node:assert/strict';

            function block(css, selector) {
                const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
                return css.match(new RegExp(`${escaped}\\s*\\{([^}]*)\\}`))[1];
            }

            test('the header keeps its actions', () => {
                const header = html.match(/<header class="page">([\s\S]*?)<\/header>/)[1];
                assert.match(header, /if \(ready\) \{/);
                assert.match(header, /\{\s*padding-top: 14px;/);
                assert.doesNotMatch(header, /a|b ? c : d/);
                assert.match(header, /[/{]+x/, 'a slash inside a class does not end the pattern');
            });

            test('a division is still a division', () => {
                const half = total / 2;
                const ratio = (used + 1) / total / half;
                return rows[0] / half > ratio ? half : ratio;
            });
            """;

        FileMetrics metrics = Analyze("header.test.mjs", source);

        Assert.Equal(
            [("block", 3, 1), ("anonymous: test", 8, 1), ("anonymous: test", 16, 2)],
            [.. metrics.Functions
                .Where(function => function.Name != "global")
                .OrderBy(function => function.Line)
                .Select(function => (function.Name, function.Line, function.Cyclomatic))]);
        Assert.Empty(metrics.Classes);
        Assert.Equal(0, Function(metrics, "global").Cyclomatic);
    }

    [Fact]
    public void JavaScript_SlashAfterAValueOrInAClosingTag_IsNotARegexLiteral()
    {
        // `/>` after `{item.icon}` and the `/` of `</i>` would each read to the next slash on
        // the line as a pattern, taking an opening brace with them and unbalancing the file.
        const string source = """
            function Row({ item, total }) {
                const share = item.count / total;
                return <li className="row"><Icon name={item.icon} />{share > 0.5 ? <i>most</i> : null}</li>;
            }

            function after() {
                return 1;
            }
            """;

        FileMetrics metrics = Analyze("row.jsx", source);

        Assert.Equal(["Row", "after"], MemberFunctionNames(metrics));
        Assert.Equal(2, Function(metrics, "Row").Cyclomatic); // the conditional
        Assert.Equal(6, Function(metrics, "after").Line);
    }

    [Theory]
    [InlineData("half.ts", "function half(x: number | undefined, ready: boolean) { return x! / (ready ? 2 : 3) / 2; }")]
    [InlineData("half.js", "function half(obj, ready) { return obj.return / (ready ? 2 : 3) / 2; }")]
    [InlineData("half.js", "function half(list, ready) { return list[0] / (ready ? 2 : 3) / total++ / 2; }")]
    [InlineData("half.js", "function half(of, ready) { return of / (ready ? 2 : 3) / 2; }")]
    public void JavaScript_SlashAfterAValue_Divides(string path, string source)
    {
        // Review of 4f74f499: `x!` is TypeScript's non-null assertion and `obj.return` is a
        // member, so each ends a value. Read as the start of a regex, the first slash took
        // the conditional between it and the next slash into a string.
        Assert.Equal(2, Function(Analyze(path, source), "half").Cyclomatic);
    }

    [Theory]
    [InlineData("function scan(ok, text) { if (ok) /[}]/.test(text); return ok ? 1 : 0; } function after() { return 1; }", 3)]
    [InlineData("function scan(ok, text) { while (ok) !/[}]/.test(text) && stop(); return ok ? 1 : 0; } function after() { return 1; }", 4)]
    public void JavaScript_RegexAfterAStatementHeader_IsARegexLiteral(string source, int cyclomatic)
    {
        // The parenthesis that closes an `if` or `while` header does not end a value: a
        // statement follows. Read as a division, the pattern's brace closed `scan` early and
        // left its `return` outside every function.
        FileMetrics metrics = Analyze("scan.js", source);

        Assert.Equal(["scan", "after"], MemberFunctionNames(metrics));
        Assert.Equal(cyclomatic, Function(metrics, "scan").Cyclomatic);
        Assert.Equal(0, Function(metrics, "global").Cyclomatic);
    }

    [Fact]
    public void JavaScript_PatternAfterExportDefault_IsARegexLiteral()
    {
        // `default` is followed by an expression, so the slash opens a pattern. Read as a
        // division, the `if` inside it was a branch of the file's top-level code.
        const string source = "export default /^[{] if [}]$/;\nexport function after() { return 1; }\n";

        FileMetrics metrics = Analyze("pattern.mjs", source);

        Assert.Equal(["after"], MemberFunctionNames(metrics));
        Assert.Equal(0, Function(metrics, "global").Cyclomatic);
    }

    [Theory]
    // Text between two tags holds a slash, and so does each quoted attribute.
    [InlineData("Footer", 1, "function Footer() {\n  return <p><a href=\"/terms\">Terms</a> / <a href=\"/privacy\">Privacy</a></p>;\n}\n")]
    // Text that starts with a slash, then an expression with a division.
    [InlineData("Usage", 1, "function Usage({ bytes }) {\n  return <small>/ {Math.round(bytes / 1024)} KB</small>;\n}\n")]
    // An attribute named like a keyword before the slash that closes its tag.
    [InlineData("Routes", 2, "function Routes({ user }) {\n  return <Router><NotFound default /> {user ? <Menu /> : <Login />}</Router>;\n}\n")]
    // A word that is a keyword in code, then a slash, then a slash inside an attribute.
    [InlineData("SignIn", 1, "function SignIn() {\n  return <p>Sign in / <Link to=\"/signup\">Sign up</Link></p>;\n}\n")]
    // The same where the letters after the second slash would all pass for regex flags.
    [InlineData("LogIn", 1, "function LogIn() {\n  return <p>Log in / <a href=\"/id\">here</a></p>;\n}\n")]
    // The attribute's path is made of letters that would all pass for regex flags.
    [InlineData("Account", 1, "function Account() {\n  return <p>Sign in / <Link to=\"/my/account\">Account</Link></p>;\n}\n")]
    [InlineData("Logo", 1, "function Logo() {\n  return <p>Log in / <img src=\"/img/logo.png\" alt=\"\" /></p>;\n}\n")]
    [InlineData("Region", 1, "function Region() {\n  return <p>Check in / <a href=\"/us/en\">US</a></p>;\n}\n")]
    // An operator character or a comma before the slash.
    [InlineData("Add", 1, "function Add() {\n  return <td>- / <a href=\"/add\">add</a></td>;\n}\n")]
    [InlineData("Either", 1, "function Either() {\n  return <p>Yes, / <a href=\"/no\">no</a></p>;\n}\n")]
    public void Jsx_SlashInTextOrAfterAnAttribute_IsNotARegexLiteral(string name, int cyclomatic, string component)
    {
        // Fourth review of VIBE-369: after a tag's `>` the slash opened a pattern that ran to
        // the next slash on the line. Ending inside a quoted attribute it swapped code and
        // strings to the end of the file; ending inside `{...}` it took a brace with it.
        FileMetrics metrics = Analyze("view.jsx", component + "function after(a, b) {\n  return a ? b : null;\n}\n");

        Assert.Equal(
            [name, "after"],
            [.. metrics.Functions.Where(function => function.Name != "global").OrderBy(function => function.Line).Select(function => function.Name)]);
        Assert.Equal(cyclomatic, Function(metrics, name).Cyclomatic);
        Assert.Equal(4, Function(metrics, "after").Line);
        Assert.Equal(2, Function(metrics, "after").Cyclomatic);
    }

    [Fact]
    public void JavaScript_PatternThatStartsWithAClosingAngle_IsARegexLiteral()
    {
        // A pattern that matches markup often begins with `>`. Only right after a keyword is
        // `/>` the end of a JSX tag; read as code here, `and` would count as a branch.
        const string source = "test('rows', () => {\n  assert.match(html, />Stop and skip</);\n  assert.match(html, />Retry</, 'offered');\n});\n";

        FileMetrics metrics = Analyze("rows.test.mjs", source);

        Assert.Equal(1, Function(metrics, "anonymous: test").Cyclomatic);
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
