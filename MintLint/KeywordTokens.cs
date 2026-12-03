using System;
using System.Collections.Generic;

namespace MintLint;

/// <summary>
/// Tells a keyword from a name that is spelled like one. <see cref="LanguageKeywords"/> says
/// which words a language reserves; whether a given token is that word depends on where it
/// stands.
/// </summary>
internal static class KeywordTokens
{
    private static readonly HashSet<string> AccessOperators = new(StringComparer.Ordinal) { ".", "?.", "->", "::" };

    // What can begin the subject of a Python `match` statement, besides a name or a literal.
    private static readonly HashSet<string> PythonSubjectOpeners = new(StringComparer.Ordinal)
    {
        "(", "[", "{", "-", "*", "~"
    };

    /// <summary>
    /// The token's text for a keyword test, or empty when it only looks like a keyword. A name
    /// after a member access is a member (<c>text.match(...)</c>, <c>promise.catch(...)</c>,
    /// <c>Symbol.for(...)</c>): counted as branches, sixteen <c>assert.match</c> calls read as
    /// cyclomatic complexity 17. Python's <c>match</c> is a statement only where one can start.
    /// </summary>
    public static string TextAt(ParsedSource parsed, int index)
    {
        List<Token> tokens = parsed.Tokens;
        if (index > 0 && AccessOperators.Contains(tokens[index - 1].Text))
        {
            return string.Empty;
        }

        string text = tokens[index].Text;
        bool pythonName = text == "match" && parsed.Language == SourceLanguage.Python && !IsPythonMatchStatement(tokens, index);
        return pythonName ? string.Empty : text;
    }

    /// <summary>
    /// <c>match</c> opens a statement when it is first on its line and a subject follows it.
    /// Anywhere else it is a name: <c>match = pattern.search(line)</c>, <c>if match:</c>.
    /// </summary>
    private static bool IsPythonMatchStatement(List<Token> tokens, int index)
    {
        int next = index + 1;
        return StartsPythonLine(tokens, index)
            && next < tokens.Count
            && tokens[next].Line == tokens[index].Line
            && StartsPythonExpression(tokens[next]);
    }

    /// <summary>The tokenizer writes an indent or a dedent as a zero-width brace on the line that follows it.</summary>
    private static bool StartsPythonLine(List<Token> tokens, int index)
    {
        if (index == 0)
        {
            return true;
        }

        Token previous = tokens[index - 1];
        return previous.Line != tokens[index].Line || previous.Start == previous.End;
    }

    private static bool StartsPythonExpression(Token token)
    {
        return token.Kind is not (TokenKind.Operator or TokenKind.Punctuation) || PythonSubjectOpeners.Contains(token.Text);
    }
}
