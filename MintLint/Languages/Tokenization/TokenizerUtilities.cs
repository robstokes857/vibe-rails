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

    /// <summary>
    /// Reads the regular expression literal that starts at the `/` at <paramref name="start"/>,
    /// flags included. The token is a string, so a brace, bracket, `?` or keyword inside the
    /// pattern is never read as code. Null when the line ends before the pattern does: a regex
    /// cannot span lines, so that slash is a division.
    /// </summary>
    public static Token? ReadRegexLiteral(string source, int start, int line)
    {
        int end = FindRegexPatternEnd(source, start);
        if (end < 0)
        {
            return null;
        }

        end++;
        while (end < source.Length && IsIdentifierPart(source[end]))
        {
            end++;
        }

        return new Token(TokenKind.String, source[start..end], line, start, end);
    }

    /// <summary>The closing `/` of the pattern opened at <paramref name="start"/>, or -1. A slash inside `[...]` does not close it.</summary>
    private static int FindRegexPatternEnd(string source, int start)
    {
        bool inClass = false;
        int limit = Math.Min(source.Length, start + MaxRegexPatternLength);
        for (int cursor = start + 1; cursor < limit && !IsLineEnd(source, cursor); cursor++)
        {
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
