using System;
using System.Collections.Generic;

namespace MintLint;

internal static class BraceLanguageTokenizer
{
    // A `/` after one of these starts a regular expression: each ends in a place where an
    // expression must follow, so the slash cannot be a division.
    private static readonly HashSet<string> RegexPrefixKeywords = new(StringComparer.Ordinal)
    {
        "await", "case", "delete", "do", "else", "in", "instanceof", "new", "of", "return",
        "throw", "typeof", "void", "yield"
    };

    /// <summary>
    /// Splits brace-language source into tokens. <paramref name="regexLiterals"/> is for
    /// JavaScript and TypeScript, the only languages here where `/` can open a literal.
    /// </summary>
    public static List<Token> Tokenize(string source, bool regexLiterals = false)
    {
        List<Token> tokens = [];
        int index = 0;
        int line = 1;

        while (index < source.Length)
        {
            char current = source[index];

            if (current == '\r' || current == '\n')
            {
                TokenizerUtilities.ConsumeNewLine(source, ref index, ref line);
                continue;
            }

            if (char.IsWhiteSpace(current))
            {
                index++;
                continue;
            }

            if (TrySkipComment(source, ref index, ref line))
            {
                continue;
            }

            if (regexLiterals && current == '/' && RegexMayFollow(tokens))
            {
                Token? regex = TokenizerUtilities.ReadRegexLiteral(source, index, line);
                if (regex is not null)
                {
                    tokens.Add(regex.Value);
                    index = regex.Value.End;
                    continue;
                }
            }

            if (TokenizerUtilities.IsIdentifierStart(current))
            {
                int start = index;
                index++;
                while (index < source.Length && TokenizerUtilities.IsIdentifierPart(source[index]))
                {
                    index++;
                }

                tokens.Add(new Token(TokenKind.Identifier, source[start..index], line, start, index));
                continue;
            }

            if (char.IsDigit(current))
            {
                int start = index;
                index++;
                while (index < source.Length && TokenizerUtilities.IsNumberPart(source[index]))
                {
                    index++;
                }

                tokens.Add(new Token(TokenKind.Number, source[start..index], line, start, index));
                continue;
            }

            if (current == '\'' || current == '"' || current == '`')
            {
                tokens.Add(TokenizerUtilities.ReadString(source, ref index, ref line));
                continue;
            }

            string? op = TokenizerUtilities.MatchOperator(source, index, TokenizerUtilities.ThreeCharOperators);
            if (op is not null)
            {
                tokens.Add(new Token(TokenKind.Operator, op, line, index, index + op.Length));
                index += op.Length;
                continue;
            }

            op = TokenizerUtilities.MatchOperator(source, index, TokenizerUtilities.TwoCharOperators);
            if (op is not null)
            {
                tokens.Add(new Token(TokenKind.Operator, op, line, index, index + op.Length));
                index += op.Length;
                continue;
            }

            TokenKind kind = TokenizerUtilities.IsPunctuation(current) ? TokenKind.Punctuation : TokenKind.Operator;
            tokens.Add(new Token(kind, current.ToString(), line, index, index + 1));
            index++;
        }

        return tokens;
    }

    /// <summary>Skips the `//` or `/* */` comment at <paramref name="index"/>, if one starts there.</summary>
    private static bool TrySkipComment(string source, ref int index, ref int line)
    {
        if (source[index] != '/' || index + 1 >= source.Length)
        {
            return false;
        }

        char next = source[index + 1];
        if (next == '/')
        {
            index += 2;
            while (index < source.Length && source[index] != '\r' && source[index] != '\n')
            {
                index++;
            }

            return true;
        }

        if (next != '*')
        {
            return false;
        }

        SkipBlockComment(source, ref index, ref line);
        return true;
    }

    private static void SkipBlockComment(string source, ref int index, ref int line)
    {
        index += 2;
        while (index + 1 < source.Length)
        {
            if (source[index] == '\r' || source[index] == '\n')
            {
                TokenizerUtilities.ConsumeNewLine(source, ref index, ref line);
                continue;
            }

            if (source[index] == '*' && source[index + 1] == '/')
            {
                index += 2;
                break;
            }

            index++;
        }
    }

    /// <summary>
    /// Whether a `/` after the tokens read so far opens a regular expression. After a value
    /// (a name, a literal, a closing bracket) it divides. A closing brace counts as a value:
    /// `<Tag a={b} />` is far more common than a statement that begins with a regex, and
    /// reading that `/` as a regex would swallow the brace that follows it. `<` is the start
    /// of a closing tag, never of a comparison with a regex.
    /// </summary>
    private static bool RegexMayFollow(List<Token> tokens)
    {
        if (tokens.Count == 0)
        {
            return true;
        }

        Token previous = tokens[^1];
        return previous.Kind switch
        {
            TokenKind.Number or TokenKind.String => false,
            TokenKind.Identifier => RegexPrefixKeywords.Contains(previous.Text),
            TokenKind.Punctuation => previous.Text is not (")" or "]" or "}" or "."),
            _ => previous.Text is not ("++" or "--" or "<")
        };
    }
}
