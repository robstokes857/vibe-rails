using System.Collections.Generic;

namespace MintLint;

/// <summary>
/// Which operators reach a member of what stands before them. The same characters mean other
/// things elsewhere: <c>.</c> concatenates in PHP, and <c>-&gt;</c> is a lambda or switch arrow
/// in Java, a lambda in Ruby and a return type in Rust and Python. A shell script has no
/// members, but a word written onto a dot there is part of a file name (<c>main.for</c>),
/// which is no more a keyword than a member is, so the dot stays an access for Bash.
/// </summary>
internal static class MemberAccess
{
    private static readonly HashSet<SourceLanguage> ArrowAccess =
    [
        SourceLanguage.C, SourceLanguage.Cpp, SourceLanguage.Php, SourceLanguage.CSharp
    ];

    /// <summary>Whether <paramref name="text"/> is a member access operator in <paramref name="language"/>.</summary>
    public static bool IsOperator(SourceLanguage language, string text)
    {
        return text switch
        {
            "." => language != SourceLanguage.Php,
            "->" => ArrowAccess.Contains(language),
            "?." => true,
            "::" => true,
            _ => false
        };
    }
}
