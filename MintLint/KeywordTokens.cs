using System.Collections.Generic;

namespace MintLint;

/// <summary>
/// Tells a keyword from a name that is spelled like one. <see cref="LanguageKeywords"/> says
/// which words a language reserves; whether a given token is that word depends on where it
/// stands.
/// </summary>
internal static class KeywordTokens
{
    /// <summary>
    /// The token's text for a keyword test, or empty when it only looks like a keyword. A name
    /// written onto a member access is a member (<c>text.match(...)</c>,
    /// <c>promise.catch(...)</c>, <c>Symbol.for(...)</c>): counted as branches, sixteen
    /// <c>assert.match</c> calls read as cyclomatic complexity 17. Python's <c>match</c> is a
    /// statement only where one can start.
    /// </summary>
    public static string TextAt(ParsedSource parsed, int index)
    {
        List<Token> tokens = parsed.Tokens;
        if (IsMemberName(parsed, index))
        {
            return string.Empty;
        }

        string text = tokens[index].Text;
        bool pythonName = text == "match" && parsed.Language == SourceLanguage.Python && !IsPythonMatchStatement(tokens, index);
        return pythonName ? string.Empty : text;
    }

    /// <summary>
    /// A name that touches the access operator before it. A dot that stands alone is not an
    /// access: <c>docker build -t app .</c> ends a shell line and <c>cd ..</c> names a
    /// directory. Nor is every dot or arrow an access in every language
    /// (<see cref="MemberAccess"/>): PHP's <c>'kind: '.match ($x)</c> concatenates. The
    /// keyword or operator after such a token is still one.
    /// </summary>
    private static bool IsMemberName(ParsedSource parsed, int index)
    {
        List<Token> tokens = parsed.Tokens;
        if (index == 0 || tokens[index].Kind != TokenKind.Identifier)
        {
            return false;
        }

        Token access = tokens[index - 1];
        return access.End == tokens[index].Start && MemberAccess.IsOperator(parsed.Language, access.Text);
    }

    /// <summary>
    /// <c>match</c> opens a statement when it is first on its line, a subject follows it and
    /// the line ends in the colon that opens its block. Anywhere else it is a name:
    /// <c>match = pattern.search(line)</c>, <c>if match:</c>, <c>match[0] = first</c>.
    /// </summary>
    private static bool IsPythonMatchStatement(List<Token> tokens, int index)
    {
        if (!StartsPythonLine(tokens, index))
        {
            return false;
        }

        int last = index;
        while (last + 1 < tokens.Count && tokens[last + 1].Line == tokens[index].Line)
        {
            last++;
        }

        return last > index + 1 && tokens[last].Text == ":";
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
}
