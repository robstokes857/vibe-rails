using System.Text.RegularExpressions;
using System.Text;

namespace VibeRails.Utils;

/// <summary>
/// Validates and escapes CLI arguments for POSIX sh and PowerShell command strings.
/// It does not produce cmd.exe-compatible escaping.
/// CustomArgs are intended to be flags/values passed to LLM CLIs (claude, codex, agy).
/// </summary>
public static partial class ShellArgSanitizer
{
    /// <summary>
    /// Characters that cannot appear in CLI arguments under any circumstances.
    /// Every other shell metacharacter (<c>; | &amp; $ ` { } &lt; &gt; ! ( ) *</c>) is
    /// neutralized at emit time by <see cref="EscapeArg"/>, which wraps any arg that is
    /// not already shell-inert in single quotes (POSIX) or backtick-escaped double quotes
    /// (PowerShell). Inside those quotes those metacharacters are literal, so blocking them
    /// here would just reject legitimate prompts (<c>--system-prompt "Use $HOME!"</c>)
    /// without adding any safety. The chars below are different: they cannot survive our
    /// per-arg quoting (NUL terminates strings; CR/LF break command lines and our
    /// own argument tokenizer treats them as whitespace separators).
    /// </summary>
    private static readonly char[] DangerousChars = ['\0', '\n', '\r'];

    [GeneratedRegex(@"^--?[a-zA-Z][a-zA-Z0-9_-]*$")]
    private static partial Regex FlagPattern();

    /// <summary>
    /// An argument made up exclusively of these characters carries no shell metacharacter in
    /// either POSIX sh or PowerShell, so <see cref="EscapeArg"/> emits it bare. The allowlist is
    /// deliberately conservative — anything outside it (spaces, quotes, <c>$ ` ; | &amp; ( ) { } &lt; &gt; * ? ! ~ , @ % \</c>)
    /// falls through to full quoting — so skipping the quotes stays injection-safe while keeping
    /// clean launch commands like <c>opencode --model=zai/glm-5.2</c>.
    /// </summary>
    [GeneratedRegex(@"^[A-Za-z0-9_+=:./-]+$")]
    private static partial Regex ShellInertArgPattern();

    /// <summary>
    /// Validates a CustomArgs string (space-separated CLI args) for shell safety.
    /// Returns null if valid, or an error message describing the problem.
    /// </summary>
    public static string? Validate(string? customArgs)
    {
        if (string.IsNullOrWhiteSpace(customArgs))
            return null; // empty is fine

        foreach (var ch in customArgs)
        {
            if (Array.IndexOf(DangerousChars, ch) >= 0)
            {
                var display = ch switch
                {
                    '\n' => "\\n",
                    '\r' => "\\r",
                    '\0' => "\\0",
                    _ => ch.ToString()
                };
                return $"CustomArgs contains forbidden character '{display}'. " +
                       "Only CLI flags and values are allowed (e.g. \"--permission-mode plan\").";
            }
        }

        try
        {
            _ = ParseArguments(customArgs);
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }

        return null;
    }

    /// <summary>
    /// Splits a CustomArgs string into individual arguments and validates each one.
    /// Returns the parsed args array, or throws ArgumentException if invalid.
    /// </summary>
    public static string[] ParseAndValidate(string? customArgs)
    {
        if (string.IsNullOrWhiteSpace(customArgs))
            return [];

        var error = Validate(customArgs);
        if (error != null)
            throw new ArgumentException(error);

        return ParseArguments(customArgs);
    }

    /// <summary>
    /// A control character inside a value (a quoted TAB, an ESC) reaches the shell's interactive
    /// line editor when the launch command is typed into a terminal, where it acts as a key
    /// (completion, cancel) instead of text. Unquoted whitespace is a separator and never gets here.
    /// </summary>
    private static char RequirePrintable(char ch) => char.IsControl(ch)
        ? throw new ArgumentException(
            $"CustomArgs contains control character U+{(int)ch:X4}. "
            + "Only CLI flags and values are allowed (e.g. \"--permission-mode plan\").")
        : ch;

    private static string[] ParseArguments(string customArgs)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        var inQuote = false;
        var quoteChar = '\0';
        var escaping = false;
        var hasToken = false;

        foreach (var ch in customArgs)
        {
            if (escaping)
            {
                current.Append(RequirePrintable(ch));
                escaping = false;
                hasToken = true;
                continue;
            }

            if (inQuote)
            {
                if (ch == '\\')
                {
                    escaping = true;
                    continue;
                }

                if (ch == quoteChar)
                {
                    inQuote = false;
                    continue;
                }

                current.Append(RequirePrintable(ch));
                hasToken = true;
                continue;
            }

            if (ch == '"' || ch == '\'')
            {
                inQuote = true;
                quoteChar = ch;
                hasToken = true;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (hasToken)
                {
                    args.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                continue;
            }

            current.Append(RequirePrintable(ch));
            hasToken = true;
        }

        if (escaping)
        {
            current.Append('\\');
        }

        if (inQuote)
        {
            throw new ArgumentException("CustomArgs contains an unterminated quoted value.");
        }

        if (hasToken)
        {
            args.Add(current.ToString());
        }

        return args.ToArray();
    }

    /// <summary>
    /// Wraps a value in POSIX single quotes, escaping embedded single quotes
    /// (<c>' → '\''</c>). The canonical POSIX shell-quoting primitive — call this
    /// instead of re-implementing it (see MacTerminalCommandBuilder).
    /// </summary>
    public static string QuotePosixSingleQuoted(string value)
        => "'" + value.Replace("'", "'\\''") + "'";

    /// <summary>
    /// A PowerShell expression that evaluates to exactly <paramref name="value"/>. The value is
    /// emitted as UTF-8/Base64 and decoded when the expression runs, so none of its characters
    /// reaches PowerShell's parser. The canonical way to put a value into generated PowerShell
    /// text. Do not double the apostrophe instead: PowerShell also ends a single-quoted string at
    /// U+2018–U+201B, so a legal directory name such as <c>x’ + $(...) + ‘y</c> would run code.
    /// Parenthesized, so it is one value both in an expression and as a command argument.
    /// </summary>
    public static string DecodedPowerShellLiteral(string value)
        => "([System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('"
           + Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) + "')))";

    /// <summary>
    /// Escapes a single argument for safe inclusion in a POSIX sh command string, or in a
    /// PowerShell command string on Windows. This output is not intended for cmd.exe.
    /// </summary>
    public static string EscapeArg(string arg)
    {
        if (string.IsNullOrEmpty(arg))
            return "\"\"";

        // A bare -- is PowerShell's end-of-parameters token, not text: a .ps1 shim (npm's Codex)
        // never receives it. Quoted, it is an ordinary argument on every install (VIBE-319).
        if (arg == "--" && OperatingSystem.IsWindows())
            return "'--'";

        // Already shell-inert (e.g. --model=zai/glm-5.2, --auto): emit bare so launch commands read
        // cleanly. Callers rely on the =-form surviving without re-quoting (see CommandService's
        // WithPinnedModel). Anything containing a metacharacter falls through to the quoting below.
        if (ShellInertArgPattern().IsMatch(arg))
            return arg;

        // These commands are typed into an interactive shell, where a raw control character is a
        // keystroke rather than text: CR submits the line, Ctrl+U or Esc edits it. Each one is
        // written as an escape that the shell turns back into the same character (VIBE-319).
        if (OperatingSystem.IsWindows())
            return QuotePowerShellDoubleQuoted(arg);

        return arg.Any(IsTypedControl) ? QuotePosixWithControlEscapes(arg) : QuotePosixSingleQuoted(arg);
    }

    /// <summary>
    /// A backtick-escaped PowerShell double-quoted string. Control characters become
    /// <c>`u{..}</c> escapes, which pwsh (6 and later) reads back as the same character.
    /// </summary>
    private static string QuotePowerShellDoubleQuoted(string arg)
    {
        var escaped = new StringBuilder(arg.Length + 2).Append('"');
        foreach (var ch in arg)
        {
            // PowerShell also ends a double-quoted string at U+201C to U+201E. A backtick makes
            // any of them literal, as it does the ASCII quote.
            if (ch is '`' or '"' or '$' or >= LeftDoubleQuote and <= LowDoubleQuote)
                escaped.Append('`').Append(ch);
            else if (char.IsControl(ch))
                escaped.Append("`u{").Append(((int)ch).ToString("X")).Append('}');
            else
                escaped.Append(ch);
        }
        return escaped.Append('"').ToString();
    }

    private const char LeftDoubleQuote = (char)0x201C;
    private const char LowDoubleQuote = (char)0x201E;

    /// <summary>
    /// Single-quoted runs joined to ANSI-C <c>$'\xHH'</c> pieces, one per C0 control character or
    /// DEL; bash and zsh, the shells these commands are typed into, read each back as that byte.
    /// A C1 control is typed as a UTF-8 sequence, which no shell takes for a key, so it stays quoted.
    /// </summary>
    private static string QuotePosixWithControlEscapes(string arg)
    {
        var quoted = new StringBuilder();
        var start = 0;
        for (var i = 0; i < arg.Length; i++)
        {
            if (!IsTypedControl(arg[i]))
                continue;
            if (i > start)
                quoted.Append(QuotePosixSingleQuoted(arg[start..i]));
            quoted.Append("$'\\x").Append(((int)arg[i]).ToString("X2")).Append('\'');
            start = i + 1;
        }

        if (start < arg.Length)
            quoted.Append(QuotePosixSingleQuoted(arg[start..]));
        return quoted.ToString();
    }

    private static bool IsTypedControl(char ch) => ch < 0x80 && char.IsControl(ch);

    /// <summary>
    /// Takes validated args (already split) and produces a safe command fragment.
    /// Each arg is individually escaped for shell safety.
    /// </summary>
    public static string BuildSafeArgString(string[] args)
    {
        if (args.Length == 0)
            return "";

        return string.Join(" ", args.Select(EscapeArg));
    }
}
