using System;

namespace MintLint;

internal static class TokenizerUtilities
{
    public static readonly string[] ThreeCharOperators =
    [
        "===", "!==", ">>>", "**=", "<<=", ">>=", "&&=", "||=", "??=", "..."
    ];

    public static readonly string[] TwoCharOperators =
    [
        "=>", "->", "::", "&&", "||", "??", "?.", "==", "!=", "<=", ">=", "++", "--",
        "+=", "-=", "*=", "/=", "%=", "**", "<<", ">>", "&=", "|=", "^=", ":="
    ];

    public static Token ReadString(string source, ref int index, ref int line)
    {
        // The token text keeps the surrounding quotes (matching the Python tokenizer). This
        // is what stops a literal such as "{" or "class" from later being mistaken for a
        // structural token or keyword, since the quoted lexeme can never equal a bare symbol.
        char quote = source[index];
        int start = index;
        int startLine = line;
        index++;
        bool escaped = false;

        while (index < source.Length)
        {
            char current = source[index];
            if (current == '\r' || current == '\n')
            {
                ConsumeNewLine(source, ref index, ref line);
                escaped = false;
                continue;
            }

            if (escaped)
            {
                escaped = false;
                index++;
                continue;
            }

            if (current == '\\')
            {
                escaped = true;
                index++;
                continue;
            }

            if (current == quote)
            {
                index++;
                return new Token(TokenKind.String, source[start..index], startLine, start, index);
            }

            index++;
        }

        return new Token(TokenKind.String, source[start..index], startLine, start, index);
    }

    // A pattern longer than this is read as code, as every pattern was before VIBE-369. Real
    // ones are far shorter, and without a limit a long line of slashes that open no pattern
    // is scanned to its end once per slash.
    private const int MaxRegexPatternLength = 4096;
    private static readonly System.Buffers.SearchValues<char> ClassDelimiters =
        System.Buffers.SearchValues.Create("\\]\r\n");

    private const string RegexFlags = "dgimsuvy";

    private const string MarkupAfterPattern = "\"'`<>";

    /// <summary>
    /// Reads the regular expression literal that starts at the `/` at <paramref name="start"/>,
    /// flags included. The token is a string, so a brace, bracket, `?` or keyword inside the
    /// pattern is never read as code. Null when the line ends before the pattern does: a regex
    /// cannot span lines, so that slash is a division.
    /// </summary>
    public static Token? ReadRegexLiteral(string source, int start, int line)
    {
        int end = FindRegexPatternEnd(source, start);
        end = end < 0 ? -1 : RegexFlagsEnd(source, end + 1);
        return end < 0 ? null : new Token(TokenKind.String, source[start..end], line, start, end);
    }

    /// <summary>
    /// The end of the flags after a pattern's closing slash, or -1 when what stands there
    /// shows that no pattern ended: a letter that is not a flag, or a quote or an angle
    /// bracket touching it. JSX text gets here, as in `Sign in / <Link to="/signup">`,
    /// where the second slash sits inside an attribute. Valid JavaScript has neither.
    /// </summary>
    private static int RegexFlagsEnd(string source, int index)
    {
        while (index < source.Length && IsIdentifierPart(source[index]))
        {
            if (!RegexFlags.Contains(source[index]))
            {
                return -1;
            }

            index++;
        }

        return index < source.Length && MarkupAfterPattern.Contains(source[index]) ? -1 : index;
    }

    /// <summary>The closing `/` of the pattern opened at <paramref name="start"/>, or -1. A slash inside `[...]` does not close it.</summary>
    private static int FindRegexPatternEnd(string source, int start)
    {
        bool inClass = false;
        int limit = Math.Min(source.Length, start + MaxRegexPatternLength);
        for (int cursor = start + 1; cursor < limit && !IsLineEnd(source, cursor); cursor++)
        {
            // Inside a character class neither another '[' nor '/' changes the state.
            // Skip straight to an escape, closing bracket or line end, within the same bound.
            if (inClass)
            {
                int offset = source.AsSpan(cursor, limit - cursor).IndexOfAny(ClassDelimiters);
                if (offset < 0 || IsLineEnd(source, cursor + offset)) return -1;
                cursor += offset;
            }
            switch (source[cursor])
            {
                // Skips the escaped character; an escaped line end is still a line end.
                case '\\' when !IsLineEnd(source, cursor + 1):
                    cursor++;
                    break;
                case '[':
                    inClass = true;
                    break;
                case ']':
                    inClass = false;
                    break;
                case '/' when !inClass:
                    return cursor;
            }
        }

        return -1;
    }

    private static bool IsLineEnd(string source, int index)
    {
        return index >= source.Length || source[index] is '\r' or '\n';
    }

    public static void ConsumeNewLine(string source, ref int index, ref int line)
    {
        if (source[index] == '\r' && index + 1 < source.Length && source[index + 1] == '\n')
        {
            index += 2;
        }
        else
        {
            index++;
        }

        line++;
    }

    public static string? MatchOperator(string source, int index, string[] candidates)
    {
        foreach (string candidate in candidates)
        {
            if (index + candidate.Length <= source.Length &&
                string.CompareOrdinal(source, index, candidate, 0, candidate.Length) == 0)
            {
                return candidate;
            }
        }

        return null;
    }

    public static bool IsIdentifierStart(char value)
    {
        return value == '_' || value == '$' || char.IsLetter(value);
    }

    public static bool IsIdentifierPart(char value)
    {
        return value == '_' || value == '$' || char.IsLetterOrDigit(value);
    }

    public static bool IsNumberPart(char value)
    {
        return char.IsLetterOrDigit(value) || value == '_' || value == '.' || value == 'x' || value == 'X';
    }

    public static bool IsPunctuation(char value)
    {
        return value is '(' or ')' or '{' or '}' or '[' or ']' or ';' or ',' or ':' or '.';
    }
}
