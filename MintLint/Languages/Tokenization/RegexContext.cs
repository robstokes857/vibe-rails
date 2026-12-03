using System;
using System.Collections.Generic;

namespace MintLint;

/// <summary>
/// Follows JavaScript or TypeScript tokens as they are read and answers one question: would
/// a `/` here open a regular expression, or divide?
///
/// It divides after a value and opens a regex anywhere else. What ends a value:
/// <list type="bullet">
/// <item>a name or a literal. A keyword such as <c>return</c> is not a value, unless it is
/// written after a member access (<c>obj.return / 2</c>);</item>
/// <item>a closing bracket. The parenthesis that closes an <c>if</c>, <c>while</c>,
/// <c>for</c> or <c>with</c> header is the exception: a statement follows it, so
/// <c>if (ok) /x/.test(text);</c> holds a regex;</item>
/// <item>a closing brace, always: <c>&lt;Tag a={b} /&gt;</c> is far more common than a
/// statement that begins with a regex, and reading that slash as a regex would swallow the
/// brace after it;</item>
/// <item>a postfix operator: <c>i++</c>, and TypeScript's <c>value!</c>.</item>
/// </list>
/// <c>&lt;</c> and <c>&gt;</c> count as values too. The slash after <c>&lt;</c> closes a tag,
/// and what follows a tag's <c>&gt;</c> is JSX text, where a slash is only a slash:
/// <c>&lt;a&gt;Terms&lt;/a&gt; / &lt;a&gt;Privacy&lt;/a&gt;</c>. Nothing compares a value with a pattern.
///
/// JSX text is not JavaScript, and this reader does not know where it starts. A slash in
/// text after an operator character, a comma or a word such as <c>return</c> can still open a
/// pattern. <see cref="TokenizerUtilities.ReadRegexLiteral"/> gives most of those up by what
/// follows their closing slash; MintLint's README lists the shapes that get through.
/// </summary>
internal sealed class RegexContext
{
    // An expression must follow each of these, so a slash after one cannot divide. Left out
    // on purpose, because no real code begins a pattern after them and each is a common word
    // in JSX text: `in` ("Sign in / Sign up"), `new`, `delete`, `void`, `typeof` and
    // `instanceof`; and `of`, an ordinary name outside a `for` header. A variable that is
    // itself named `await` or `yield`, legal in old scripts, is read as the keyword.
    private static readonly HashSet<string> ExpressionKeywords = new(StringComparer.Ordinal)
    {
        "await", "case", "default", "do", "else", "return", "throw", "yield"
    };

    private static readonly HashSet<string> HeaderKeywords = new(StringComparer.Ordinal) { "if", "while", "for", "with" };

    private static readonly HashSet<string> ValueEndingOperators = new(StringComparer.Ordinal) { "++", "--", "<", ">" };

    // For each parenthesis still open: whether it opened a statement header.
    private readonly Stack<bool> _headerParentheses = new();
    private readonly bool _languageHasRegexLiterals;
    private int _read;
    private bool _afterValue;
    private bool _afterMemberAccess;
    private bool _afterHeaderKeyword;

    /// <param name="languageHasRegexLiterals">False for every language but JavaScript and TypeScript: a slash never opens a literal there.</param>
    public RegexContext(bool languageHasRegexLiterals)
    {
        _languageHasRegexLiterals = languageHasRegexLiterals;
    }

    /// <summary>Whether the `/` at <paramref name="slash"/>, after <paramref name="tokens"/>, opens a regular expression.</summary>
    public bool MayStartRegex(List<Token> tokens, string source, int slash)
    {
        if (!_languageHasRegexLiterals)
        {
            return false;
        }

        // Tokens are read once each, however many slashes ask.
        for (; _read < tokens.Count; _read++)
        {
            Read(tokens[_read]);
        }

        return !_afterValue && !ClosesTagAfterKeyword(tokens, source, slash);
    }

    /// <summary>
    /// `<Route default />`: after an attribute named like a keyword, `/>` closes a JSX tag.
    /// After anything else a pattern may well begin with `>`, as in `/>Skip</`.
    /// </summary>
    private static bool ClosesTagAfterKeyword(List<Token> tokens, string source, int slash)
    {
        bool closesTag = slash + 1 < source.Length && source[slash + 1] == '>';
        return closesTag && tokens.Count > 0 && ExpressionKeywords.Contains(tokens[^1].Text);
    }

    private void Read(Token token)
    {
        bool member = _afterMemberAccess;
        _afterMemberAccess = token.Text is "." or "?.";
        _afterValue = token.Kind switch
        {
            TokenKind.Identifier => member || !ExpressionKeywords.Contains(token.Text),
            TokenKind.Punctuation => EndsValue(token.Text),
            TokenKind.Operator => token.Text == "!" ? _afterValue : ValueEndingOperators.Contains(token.Text),
            _ => true
        };
        _afterHeaderKeyword = !member && HeaderKeywords.Contains(token.Text);
    }

    private bool EndsValue(string punctuation)
    {
        switch (punctuation)
        {
            case "(":
                _headerParentheses.Push(_afterHeaderKeyword);
                return false;
            case ")":
                return !(_headerParentheses.TryPop(out bool header) && header);
            case "]" or "}" or ".":
                return true;
            default:
                return false;
        }
    }
}
