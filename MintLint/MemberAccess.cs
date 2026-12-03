using System;
using System.Collections.Generic;

namespace MintLint;

/// <summary>
/// Which operators reach a member of what stands before them. The same characters mean other
/// things elsewhere: <c>.</c> concatenates in PHP and is a directory in a shell script, and
/// <c>-&gt;</c> is a lambda or switch arrow in Java, a lambda in Ruby and a return type in
/// Rust and Python.
/// </summary>
internal static class MemberAccess
{
    private static readonly HashSet<SourceLanguage> ArrowAccess =
    [
        SourceLanguage.C, SourceLanguage.Cpp, SourceLanguage.Php, SourceLanguage.CSharp
    ];

    private static readonly HashSet<SourceLanguage> NoDotAccess = [SourceLanguage.Php, SourceLanguage.Bash];

    /// <summary>Whether <paramref name="text"/> is a member access operator in <paramref name="language"/>.</summary>
    public static bool IsOperator(SourceLanguage language, string text)
    {
        return text switch
        {
            "." => !NoDotAccess.Contains(language),
            "->" => ArrowAccess.Contains(language),
            "?." => true,
            "::" => true,
            _ => false
        };
    }
}
