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
    private const char LineContinuation = '\\';

    // What can begin the subject of a Python `match` statement, besides a name or a literal.
    private static readonly HashSet<string> PythonSubjectOpeners = new(StringComparer.Ordinal)
    {
        "(", "[", "{", "-", "*", "~"
    };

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
        bool pythonName = text == "match" && parsed.Language == SourceLanguage.Python && !IsPythonMatchStatement(parsed, index);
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
    /// the statement ends in the colon that opens its block. Anywhere else it is a name:
    /// <c>match = pattern.search(line)</c>, <c>if match:</c>, <c>match[0] = first</c>, and
    /// <c>match.group(1):</c> as a dictionary key on a line of its own.
    /// </summary>
    private static bool IsPythonMatchStatement(ParsedSource parsed, int index)
    {
        List<Token> tokens = parsed.Tokens;
        int subject = index + 1;
        if (!StartsPythonLine(parsed, index) || subject >= tokens.Count || !StartsPythonSubject(tokens[index], tokens[subject]))
        {
            return false;
        }

        int last = EndOfPythonStatement(parsed, index);
        return last > subject && tokens[last].Text == ":";
    }

    private static bool StartsPythonSubject(Token match, Token next)
    {
        bool expression = next.Kind is not (TokenKind.Operator or TokenKind.Punctuation) || PythonSubjectOpeners.Contains(next.Text);
        return expression && next.Line == match.Line;
    }

    /// <summary>
    /// The last token of the statement that starts at <paramref name="index"/>. A statement
    /// runs past the end of its line inside brackets and after a backslash.
    /// </summary>
    private static int EndOfPythonStatement(ParsedSource parsed, int index)
    {
        List<Token> tokens = parsed.Tokens;
        int last = index;
        while (last + 1 < tokens.Count)
        {
            Token next = tokens[last + 1];
            if (next.Line != tokens[last].Line && !IsContinuedLine(parsed, tokens[last], next))
            {
                break;
            }

            last = ParserUtilities.SkipPaired(parsed, last + 1);
        }

        return last;
    }

    /// <summary>
    /// A backslash that is the first thing after <paramref name="last"/> and the last thing on
    /// its line joins that line to the next. A backslash in a comment does not:
    /// <c>match token:  # a path is C:\temp</c> ends there.
    /// </summary>
    private static bool IsContinuedLine(ParsedSource parsed, Token last, Token next)
    {
        ReadOnlySpan<char> gap = parsed.Text.AsSpan(last.End, Math.Max(0, next.Start - last.End)).TrimStart(" \t");
        return gap.Length > 1 && gap[0] == LineContinuation && gap[1] is '\r' or '\n';
    }

    /// <summary>
    /// Whether the token starts a statement's line. The tokenizer writes an indent or a dedent
    /// as a zero-width brace on the line that follows it, and a line the previous one
    /// continues into with a backslash starts nothing.
    /// </summary>
    private static bool StartsPythonLine(ParsedSource parsed, int index)
    {
        List<Token> tokens = parsed.Tokens;
        if (index == 0)
        {
            return true;
        }

        Token previous = tokens[index - 1];
        bool newLine = previous.Line != tokens[index].Line && !IsContinuedLine(parsed, previous, tokens[index]);
        return newLine || previous.Start == previous.End;
    }
}
