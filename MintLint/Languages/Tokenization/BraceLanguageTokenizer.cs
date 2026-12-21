using System.Collections.Generic;

namespace MintLint;

internal static class BraceLanguageTokenizer
{
    /// <summary>
    /// Splits brace-language source into tokens. <paramref name="regexLiterals"/> is for
    /// JavaScript and TypeScript, the only languages here where `/` can open a literal.
    /// </summary>
    public static List<Token> Tokenize(string source, bool regexLiterals = false, System.Threading.CancellationToken cancellationToken = default)
    {
        List<Token> tokens = [];
        RegexContext regexContext = new(regexLiterals);
        int index = 0;
        int line = 1;

        while (index < source.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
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

            if (current == '/' && regexContext.MayStartRegex(tokens, source, index))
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
}
