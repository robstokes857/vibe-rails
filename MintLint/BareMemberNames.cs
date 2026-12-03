using System;
using System.Collections.Generic;

namespace MintLint;

/// <summary>
/// Reads the bare names of one method body in C#, Java and C++, where a member may be
/// written without <c>this.</c>.
///
/// A bare name counts as a member when the file declares a field or a method of that name.
/// In C# two more bare names are members declared elsewhere, since the language has nothing
/// else they could be: a <c>_name</c>, which by convention is never a local, and a capitalised
/// <c>Name(...)</c> call, since C# has no free functions. Without that, each file of a partial
/// type and each type that works through its base read as unrelated methods.
///
/// The rules read names, not symbols. They leave out a name the method declares as a
/// parameter and a name that labels something else (<c>new Row { Name = value }</c>,
/// <c>Send(name: value)</c>). A local variable, a local function or a type that shares a
/// member's name still reads as that member, which can only join two methods, never
/// separate them.
/// </summary>
internal sealed class BareMemberNames
{
    private static readonly HashSet<string> Openers = new(StringComparer.Ordinal) { "(", "[", "{" };

    private static readonly HashSet<string> Closers = new(StringComparer.Ordinal) { ")", "]", "}" };

    // A name between one of the first and one of the second can be a label, not a use.
    private static readonly HashSet<string> LabelLeaders = new(StringComparer.Ordinal) { "{", "(", "[", "," };

    private static readonly HashSet<string> LabelFollowers = new(StringComparer.Ordinal) { "=", ":" };

    private readonly ParsedSource _parsed;
    private readonly List<Token> _tokens;
    private readonly FunctionSpan _method;
    private readonly HashSet<string> _parameters;

    // The innermost bracket open around each token of the body, and the braces that hold
    // statements: together they tell `{ Count = 1; }` from `new Row { Count = 1 }`.
    private readonly int[] _enclosing;
    private readonly HashSet<int> _statementBraces = [];

    public BareMemberNames(ParsedSource parsed, FunctionSpan method)
    {
        _parsed = parsed;
        _tokens = parsed.Tokens;
        _method = method;
        _parameters = ParameterNames(parsed, method);
        _enclosing = MapBrackets();
    }

    /// <summary>Whether a member of the type can be written without a qualifier in this language.</summary>
    public static bool AppliesTo(SourceLanguage language)
    {
        return language is SourceLanguage.CSharp or SourceLanguage.Java or SourceLanguage.Cpp;
    }

    public MemberUse UseAt(int index)
    {
        string text = _tokens[index].Text;
        if (_parameters.Contains(text) || _tokens[index - 1].Text == "new" || LabelsSomethingElse(index))
        {
            return MemberUse.None;
        }

        return IsDeclaredElsewhereInCSharp(index) ? MemberUse.Own : MemberUse.IfDeclared;
    }

    private bool IsDeclaredElsewhereInCSharp(int index)
    {
        string text = _tokens[index].Text;
        if (_parsed.Language != SourceLanguage.CSharp)
        {
            return false;
        }

        if (text[0] == '_')
        {
            // `_count` is a field by convention; `_` and `__` are discards.
            return text.TrimStart('_').Length > 0;
        }

        return char.IsUpper(text[0]) && _tokens[index + 1].Text == "(";
    }

    /// <summary>
    /// A name before `=` or `:` that is not this type's member: a property of the object an
    /// initializer, `with` expression or pattern is about, or the name of an argument, a
    /// tuple element or an annotation element.
    /// </summary>
    private bool LabelsSomethingElse(int index)
    {
        if (!LabelFollowers.Contains(_tokens[index + 1].Text) || !LabelLeaders.Contains(_tokens[index - 1].Text))
        {
            return false;
        }

        int open = _enclosing[index - _method.BodyStartIndex];
        if (open < 0)
        {
            return false;
        }

        if (_tokens[open].Text == "{")
        {
            return !_statementBraces.Contains(open);
        }

        // `Send(name: value)` labels an argument. `name = value` in parentheses assigns, as
        // in `Write(count = 1)`, except in the arguments of a Java annotation.
        return _tokens[index + 1].Text == ":" || IsAnnotationArguments(open);
    }

    /// <summary>Whether the parenthesis at <paramref name="open"/> follows `@Name` or `@pkg.Name`.</summary>
    private bool IsAnnotationArguments(int open)
    {
        int name = open - 1;
        while (name > 1 && _tokens[name - 1].Text == "." && _tokens[name - 2].Kind == TokenKind.Identifier)
        {
            name -= 2;
        }

        return name > 0 && _tokens[name].Kind == TokenKind.Identifier && _tokens[name - 1].Text == "@";
    }

    private int[] MapBrackets()
    {
        int start = _method.BodyStartIndex;
        int[] enclosing = new int[Math.Max(0, _method.EndIndex - start)];
        Stack<int> open = new();
        for (int i = start + 1; i < _method.EndIndex; i++)
        {
            enclosing[i - start] = open.Count > 0 ? open.Peek() : -1;
            if (_tokens[i].Kind == TokenKind.Punctuation)
            {
                Track(open, i);
            }
        }

        return enclosing;
    }

    private void Track(Stack<int> open, int index)
    {
        string text = _tokens[index].Text;
        if (Openers.Contains(text))
        {
            open.Push(index);
        }
        else if (Closers.Contains(text))
        {
            open.TryPop(out _);
        }
        else if (text == ";" && open.Count > 0)
        {
            _statementBraces.Add(open.Peek());
        }
    }

    /// <summary>The names the method's own parameter list declares; each hides a member of the same name.</summary>
    private static HashSet<string> ParameterNames(ParsedSource parsed, FunctionSpan method)
    {
        List<Token> tokens = parsed.Tokens;
        HashSet<string> names = new(StringComparer.Ordinal);
        int open = method.StartIndex;
        while (open < method.BodyStartIndex && tokens[open].Text != "(")
        {
            open++;
        }

        int close = open < method.BodyStartIndex ? parsed.ParenPartner[open] : -1;
        int start = open + 1;
        while (start < close)
        {
            int end = ParameterEnd(parsed, start, close);
            int name = ParameterNameIndex(parsed, start, end);
            if (name >= 0)
            {
                names.Add(tokens[name].Text);
            }

            start = end + 1;
        }

        return names;
    }

    /// <summary>The comma that ends the parameter starting at <paramref name="start"/>, or the closing parenthesis.</summary>
    private static int ParameterEnd(ParsedSource parsed, int start, int close)
    {
        List<Token> tokens = parsed.Tokens;
        for (int i = start; i < close; i++)
        {
            string text = tokens[i].Text;
            if (text == ",")
            {
                return i;
            }

            if (Openers.Contains(text))
            {
                i = ParserUtilities.SkipPaired(parsed, i);
            }
            else if (text == "<")
            {
                // The commas of `Dictionary<string, int> map` separate type arguments.
                i = Math.Max(i, ParserUtilities.FindMatchingCloseAngle(tokens, i, close - 1));
            }
        }

        return close;
    }

    /// <summary>A parameter's name: its last identifier before any default value.</summary>
    private static int ParameterNameIndex(ParsedSource parsed, int start, int end)
    {
        List<Token> tokens = parsed.Tokens;
        int name = -1;
        for (int i = start; i < end && tokens[i].Text != "="; i++)
        {
            if (Openers.Contains(tokens[i].Text))
            {
                i = ParserUtilities.SkipPaired(parsed, i);
            }
            else if (tokens[i].Kind == TokenKind.Identifier)
            {
                name = i;
            }
        }

        return name;
    }
}
