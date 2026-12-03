using System;
using System.Collections.Generic;

namespace MintLint;

/// <summary>How sure a name is to be a member of the method's own type.</summary>
internal enum MemberUse
{
    /// <summary>Not a member.</summary>
    None,

    /// <summary>A member if this file declares a field or a method of that name.</summary>
    IfDeclared,

    /// <summary>A member wherever it is declared.</summary>
    Own
}

/// <summary>
/// Reads one method's tokens for the names that are members of the method's own type, for
/// <see cref="CohesionAnalyzer"/>.
///
/// A qualified name (<c>this.name</c>, <c>self.name</c>, <c>TypeName.name</c>, a Go receiver's
/// <c>r.name</c>) is the type's member wherever it is declared: in a base type, in another
/// file of a partial type, or by assignment in a constructor. Bare names are read by
/// <see cref="BareMemberNames"/>, in the languages where the qualifier is optional.
/// </summary>
internal sealed class MemberUseReader
{
    private static readonly HashSet<string> AccessOperators = new(StringComparer.Ordinal) { ".", "->", "::", "?." };

    private static readonly HashSet<string> OwnQualifiers = new(StringComparer.Ordinal) { "this", "self", "Self" };

    private readonly ParsedSource _parsed;
    private readonly List<Token> _tokens;
    private readonly string _typeName;
    private readonly string? _receiver;
    private readonly BareMemberNames? _bareNames;

    public MemberUseReader(ParsedSource parsed, ClassSpan type, FunctionSpan method)
    {
        _parsed = parsed;
        _tokens = parsed.Tokens;
        _typeName = type.Name;
        _receiver = parsed.Language == SourceLanguage.Go ? GoReceiverName(parsed, method) : null;
        _bareNames = BareMemberNames.AppliesTo(parsed.Language) ? new BareMemberNames(parsed, method) : null;
    }

    /// <summary>Whether the token at <paramref name="index"/> names a member of the method's own type.</summary>
    public MemberUse UseAt(int index)
    {
        Token token = _tokens[index];
        if (token.Kind != TokenKind.Identifier)
        {
            return MemberUse.None;
        }

        if (AccessOperators.Contains(_tokens[index - 1].Text))
        {
            return IsOwnQualifier(index - 2) ? MemberUse.Own : MemberUse.None;
        }

        if (_parsed.Language == SourceLanguage.Ruby && token.Text.StartsWith('@'))
        {
            return MemberUse.Own;
        }

        return _bareNames?.UseAt(index) ?? MemberUse.None;
    }

    private bool IsOwnQualifier(int index)
    {
        if (index < 0)
        {
            return false;
        }

        string text = _tokens[index].Text;
        return OwnQualifiers.Contains(text) || text == _typeName || text == _receiver;
    }

    /// <summary>The `r` of `func (r *Repo) Get()`: Go's name for what other languages call `this`.</summary>
    private static string? GoReceiverName(ParsedSource parsed, FunctionSpan method)
    {
        List<Token> tokens = parsed.Tokens;
        int close = method.StartIndex - 1;
        if (close < 1 || tokens[close].Text != ")")
        {
            return null;
        }

        int open = parsed.ParenPartner[close];
        bool named = open >= 0 && open + 2 < close && tokens[open + 1].Kind == TokenKind.Identifier;
        return named ? tokens[open + 1].Text : null;
    }
}
