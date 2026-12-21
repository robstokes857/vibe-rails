using System;
using System.Collections.Generic;
using System.Text;

namespace MintLint;

internal sealed class CSharpLanguageParser : ILanguageParser
{
    private static readonly HashSet<string> StraySeparators = new(StringComparer.Ordinal) { ";", ",", "}" };

    private static readonly HashSet<string> GroupOpeners = new(StringComparer.Ordinal) { "(", "[", "{" };

    public SourceLanguage Language => SourceLanguage.CSharp;

    public IReadOnlyCollection<string> Extensions { get; } = [".cs"];

    public ParsedSource Parse(string path, string displayPath, string source, System.Threading.CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ParsedSource parsed = new(path, displayPath, source, Language, BraceLanguageTokenizer.Tokenize(source, cancellationToken: cancellationToken), cancellationToken);
        ExtractImports(parsed);
        ExtractTypes(parsed);
        ParserUtilities.AssignFunctionParents(parsed);
        return parsed;
    }

    private static void ExtractImports(ParsedSource parsed)
    {
        var tokens = parsed.Tokens;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Text != "using")
            {
                continue;
            }

            int next = ParserUtilities.NextSignificant(tokens, i + 1);
            if (next < 0 || tokens[next].Text is "(" or "static")
            {
                continue;
            }

            int cursor = next;
            parsed.AddImport(ReadDottedName(tokens, ref cursor, tokens[i].Line));
        }
    }

    private static void ExtractTypes(ParsedSource parsed)
    {
        for (int i = 0; i < parsed.Tokens.Count; i++)
        {
            int end = ExtractType(parsed, i, 0);
            if (end >= 0)
            {
                i = end;
            }
        }
    }

    /// <summary>
    /// Reads the type declared at <paramref name="keywordIndex"/>, its members and the types
    /// nested in it. Returns its closing brace, the `;` of a positional record without a body
    /// (`record Point(int X, int Y);`), or -1 when no type is declared there.
    /// </summary>
    private static int ExtractType(ParsedSource parsed, int keywordIndex, int depth)
    {
        int nameIndex = TypeNameIndex(parsed.Tokens, keywordIndex);
        if (nameIndex < 0)
        {
            return -1;
        }

        (int bodyStart, int terminator) = FindTypeBody(parsed, nameIndex + 1);
        int end = bodyStart >= 0 ? parsed.BracePartner[bodyStart] : terminator;
        if (end < 0)
        {
            return -1;
        }

        int classIndex = parsed.Classes.Count;
        ClassSpan span = new(parsed.Tokens[nameIndex].Text, keywordIndex, bodyStart >= 0 ? bodyStart : terminator, end);
        parsed.Classes.Add(span);
        CapturePositionalParameters(parsed, nameIndex + 1, span.BodyStartIndex, span);
        if (bodyStart >= 0)
        {
            // Recursive type declarations can exhaust the thread stack before a token budget.
            if (depth >= 128) throw new MintLintWorkLimitException(parsed.DisplayPath);
            ExtractClassMembers(parsed, span, classIndex, depth);
        }

        return end;
    }

    private static int TypeNameIndex(TokenStream tokens, int keywordIndex)
    {
        if (!IsTypeDeclaration(tokens, keywordIndex))
        {
            return -1;
        }

        // `record class`/`record struct` carry two keywords before the name.
        int nameIndex = keywordIndex + 1;
        if (tokens[keywordIndex].Text == "record" && nameIndex < tokens.Count && tokens[nameIndex].Text is "class" or "struct")
        {
            nameIndex++;
        }

        return nameIndex < tokens.Count && ParserUtilities.IsNameToken(tokens[nameIndex]) ? nameIndex : -1;
    }

    /// <summary>
    /// Reads a type or enum declared as a member of another type and returns where it ends,
    /// or -1 when the member is not one. Until VIBE-369 a nested type was read as a member:
    /// `class Run(A a, B b) { ... }` as a method named Run whose body was the whole type and
    /// whose parameters were its constructor's, a positional record as a method with one
    /// parameter per component, any other type as a field, and in each case its own methods
    /// as code belonging to no function.
    /// </summary>
    private static int ExtractNestedType(ParsedSource parsed, int declarationStart, int classEnd, int depth)
    {
        var tokens = parsed.Tokens;
        int keyword = declarationStart;
        while (keyword < classEnd && IsTypeModifier(tokens[keyword].Text))
        {
            keyword++;
        }

        if (keyword >= classEnd || tokens[keyword].Text != "enum")
        {
            return keyword < classEnd ? ExtractType(parsed, keyword, depth + 1) : -1;
        }

        // An enum has no members to measure, and it is not a field of its container.
        (int bodyStart, int terminator) = FindTypeBody(parsed, keyword + 1);
        return bodyStart >= 0 ? parsed.BracePartner[bodyStart] : terminator;
    }

    private static bool IsTypeModifier(string text)
    {
        return ParserUtilities.IsMemberModifier(text) || text is "partial" or "ref" or "file";
    }

    private static bool IsTypeDeclaration(TokenStream tokens, int index)
    {
        string text = tokens[index].Text;
        if (text is "class" or "struct" or "interface")
        {
            return true;
        }

        if (text != "record")
        {
            return false;
        }

        // `record` is a contextual keyword, so confirm it introduces a declaration
        // rather than being used as an identifier (`var record = ...`).
        int next = index + 1;
        if (next >= tokens.Count)
        {
            return false;
        }

        if (tokens[next].Text is "class" or "struct")
        {
            return true;
        }

        if (!ParserUtilities.IsNameToken(tokens[next]))
        {
            return false;
        }

        int after = next + 1;
        return after < tokens.Count && tokens[after].Text is "(" or "{" or ":" or "<" or ";";
    }

    private static (int BodyStart, int Terminator) FindTypeBody(ParsedSource parsed, int start)
    {
        var tokens = parsed.Tokens;
        for (int i = start; i < tokens.Count; i++)
        {
            string text = tokens[i].Text;
            if (text is "(" or "[")
            {
                i = ParserUtilities.SkipPaired(parsed, i);
                continue;
            }

            if (text == "{")
            {
                return (i, -1);
            }

            if (text == ";")
            {
                return (-1, i);
            }
        }

        return (-1, -1);
    }

    private static void CapturePositionalParameters(ParsedSource parsed, int start, int limit, ClassSpan classSpan)
    {
        var tokens = parsed.Tokens;
        int open = -1;
        for (int i = start; i < limit; i++)
        {
            if (tokens[i].Text == "(")
            {
                open = i;
                break;
            }
        }

        if (open < 0)
        {
            return;
        }

        int close = parsed.ParenPartner[open];
        if (close < 0)
        {
            return;
        }

        int segmentStart = open + 1;
        for (int i = open + 1; i <= close; i++)
        {
            string text = tokens[i].Text;
            if (text is "(" or "[" or "{")
            {
                i = ParserUtilities.SkipPaired(parsed, i);
                continue;
            }

            if (i == close || (text == "," && i < close))
            {
                int nameIndex = FindLastNameToken(tokens, segmentStart, i - 1);
                if (nameIndex >= 0)
                {
                    classSpan.AddField(tokens[nameIndex].Text);
                }

                segmentStart = i + 1;
            }
        }
    }

    private static void ExtractClassMembers(ParsedSource parsed, ClassSpan classSpan, int classIndex, int depth)
    {
        var tokens = parsed.Tokens;
        int i = classSpan.BodyStartIndex + 1;
        int semicolonSearchEnd = classSpan.EndIndex;
        while (i < classSpan.EndIndex)
        {
            int memberStart = SkipToMember(parsed, i, classSpan.EndIndex);
            if (memberStart != i)
            {
                i = memberStart;
                continue;
            }

            int declarationStart = i;
            int nestedEnd = ExtractNestedType(parsed, declarationStart, classSpan.EndIndex, depth);
            if (nestedEnd >= 0)
            {
                i = nestedEnd + 1;
                continue;
            }

            int boundary = FindMemberBoundary(parsed, declarationStart, classSpan.EndIndex);
            if (boundary < 0)
            {
                break;
            }

            (int signatureEnd, int arrow) = ReadSignature(parsed, declarationStart, boundary);
            if (arrow >= 0 && tokens[boundary].Text == "{")
            {
                // `=> new Row { ... };` and `=> value switch { ... };`: the brace is part of the
                // expression, not the member's body, which runs to the `;`.
                boundary = FindExpressionEnd(parsed, boundary, ref semicolonSearchEnd);
            }

            if (tokens[boundary].Text == "{")
            {
                int bodyEnd = parsed.BracePartner[boundary];
                int openParen = FindLastTopLevelToken(parsed, "(", declarationStart, signatureEnd);
                if (openParen >= 0)
                {
                    int nameIndex = ResolveNameBeforeParameters(tokens, openParen);
                    if (nameIndex >= declarationStart && ParserUtilities.IsNameToken(tokens[nameIndex]))
                    {
                        FunctionSpan method = new(tokens[nameIndex].Text, nameIndex, boundary, bodyEnd, isMethod: true, classIndex);
                        classSpan.MethodFunctionIndexes.Add(parsed.Functions.Count);
                        parsed.Functions.Add(method);
                        i = bodyEnd + 1;
                        continue;
                    }
                }

                int propertyName = FindLastNameToken(tokens, declarationStart, signatureEnd);
                if (propertyName >= 0)
                {
                    classSpan.AddField(tokens[propertyName].Text);
                }

                i = bodyEnd + 1;
                continue;
            }

            // An expression-bodied member: `ReturnType Name(params) => expression;`.
            if (arrow >= 0)
            {
                int arrowOpenParen = FindLastTopLevelToken(parsed, "(", declarationStart, signatureEnd);
                if (arrowOpenParen >= 0 && parsed.ParenPartner[arrowOpenParen] == signatureEnd)
                {
                    int methodName = ResolveNameBeforeParameters(tokens, arrowOpenParen);
                    if (methodName >= declarationStart && ParserUtilities.IsNameToken(tokens[methodName]))
                    {
                        FunctionSpan method = new(tokens[methodName].Text, methodName, arrow, boundary, isMethod: true, classIndex);
                        classSpan.MethodFunctionIndexes.Add(parsed.Functions.Count);
                        parsed.Functions.Add(method);
                        i = boundary + 1;
                        continue;
                    }
                }
            }

            // A `;`-terminated member shaped like `ReturnType Name(params);` is an
            // abstract or interface method declaration with no body.
            int abstractOpenParen = FindLastTopLevelToken(parsed, "(", declarationStart, signatureEnd);
            if (abstractOpenParen >= 0 && parsed.ParenPartner[abstractOpenParen] == signatureEnd)
            {
                int methodName = ResolveNameBeforeParameters(tokens, abstractOpenParen);
                if (methodName >= declarationStart && ParserUtilities.IsNameToken(tokens[methodName]))
                {
                    FunctionSpan declaration = new(tokens[methodName].Text, methodName, boundary, boundary, isMethod: true, classIndex);
                    classSpan.MethodFunctionIndexes.Add(parsed.Functions.Count);
                    parsed.Functions.Add(declaration);
                    i = boundary + 1;
                    continue;
                }
            }

            int fieldName = FindLastNameToken(tokens, declarationStart, signatureEnd);
            if (fieldName >= 0)
            {
                classSpan.AddField(tokens[fieldName].Text);
            }

            i = boundary + 1;
        }
    }

    /// <summary>
    /// Steps over what cannot start a member: a stray separator, a bracketed group such as an
    /// attribute list, or a preprocessor line. `#region Helpers`, `#pragma warning disable` and
    /// `#if DEBUG` are each their whole line; read as the start of the member after them, they
    /// hid a nested type's keyword. Returns <paramref name="index"/> when a member starts there.
    /// </summary>
    private static int SkipToMember(ParsedSource parsed, int index, int classEnd)
    {
        var tokens = parsed.Tokens;
        string text = tokens[index].Text;
        if (StraySeparators.Contains(text))
        {
            return index + 1;
        }

        if (GroupOpeners.Contains(text))
        {
            return ParserUtilities.SkipPaired(parsed, index) + 1;
        }

        int line = tokens[index].Line;
        while (text == "#" && index < classEnd && tokens[index].Line == line)
        {
            index++;
        }

        return index;
    }

    /// <summary>
    /// Where a member's signature ends, and its `=>` if it has an expression body. Initializers
    /// and expression bodies contain calls, not declaration parameters. Constraints likewise
    /// contain `new()`, which must not replace the method's own list.
    /// </summary>
    private static (int SignatureEnd, int Arrow) ReadSignature(ParsedSource parsed, int declarationStart, int boundary)
    {
        int assignment = FindFirstTopLevelToken(parsed, "=", declarationStart, boundary - 1);
        int signatureEnd = assignment >= 0 ? assignment - 1 : boundary - 1;
        int arrow = FindFirstTopLevelToken(parsed, "=>", declarationStart, signatureEnd);
        if (arrow >= 0)
        {
            signatureEnd = arrow - 1;
        }

        int constraint = FindConstraint(parsed, declarationStart, signatureEnd);
        return (constraint >= 0 ? constraint - 1 : signatureEnd, arrow);
    }

    /// <summary>The `where` that opens a method's generic constraints: the first one after a parameter list.</summary>
    private static int FindConstraint(ParsedSource parsed, int declarationStart, int signatureEnd)
    {
        int constraint = FindFirstTopLevelToken(parsed, "where", declarationStart, signatureEnd);
        while (constraint >= 0 && (constraint == declarationStart || parsed.Tokens[constraint - 1].Text != ")"))
        {
            constraint = FindFirstTopLevelToken(parsed, "where", constraint + 1, signatureEnd);
        }

        return constraint;
    }

    private static int FindMemberBoundary(ParsedSource parsed, int startIndex, int classEnd)
    {
        for (int i = startIndex; i < classEnd; i++)
        {
            string text = parsed.Tokens[i].Text;
            if (text is "(" or "[")
            {
                i = ParserUtilities.SkipPaired(parsed, i);
                continue;
            }

            if (text is "{" or ";")
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// The `;` that ends the expression body whose first brace is at <paramref name="startIndex"/>.
    /// When there is none, the tokenizer has lost its place (in practice inside a raw string
    /// literal, which it does not read as one token) and the brace is returned: the member
    /// is then read as it was before expression bodies ran to their semicolon, not dropped.
    /// <paramref name="searchEnd"/> is then pulled back so that the type's later members do
    /// not each repeat a search that runs to the end of the type.
    /// </summary>
    private static int FindExpressionEnd(ParsedSource parsed, int startIndex, ref int searchEnd)
    {
        for (int i = startIndex; i < searchEnd; i++)
        {
            string text = parsed.Tokens[i].Text;
            if (GroupOpeners.Contains(text))
            {
                i = ParserUtilities.SkipPaired(parsed, i);
            }
            else if (text == ";")
            {
                return i;
            }
        }

        searchEnd = 0;
        return startIndex;
    }

    private static int FindFirstTopLevelToken(ParsedSource parsed, string text, int startIndex, int endIndex)
    {
        for (int i = startIndex; i <= endIndex; i++)
        {
            if (parsed.Tokens[i].Text == text)
            {
                return i;
            }

            if (parsed.Tokens[i].Text is "(" or "[")
            {
                int paired = ParserUtilities.SkipPaired(parsed, i);
                if (paired > i)
                {
                    i = paired;
                }
            }
        }

        return -1;
    }

    private static int FindLastTopLevelToken(ParsedSource parsed, string text, int startIndex, int endIndex)
    {
        int found = -1;
        for (int i = startIndex; i <= endIndex; i++)
        {
            if (parsed.Tokens[i].Text == text)
            {
                found = i;
            }

            if (parsed.Tokens[i].Text is "(" or "[")
            {
                int paired = ParserUtilities.SkipPaired(parsed, i);
                if (paired > i)
                {
                    i = paired;
                }
            }
        }

        return found;
    }

    private static int FindLastNameToken(TokenStream tokens, int startIndex, int endIndex)
    {
        for (int i = endIndex; i >= startIndex; i--)
        {
            if (ParserUtilities.IsNameToken(tokens[i]) &&
                !ParserUtilities.IsMemberModifier(tokens[i].Text) &&
                !ParserUtilities.IsBuiltInType(tokens[i].Text))
            {
                return i;
            }
        }

        return -1;
    }

    private static int ResolveNameBeforeParameters(TokenStream tokens, int openParen)
    {
        int nameIndex = openParen - 1;
        if (nameIndex >= 0 && ParserUtilities.CloseAngleCount(tokens[nameIndex].Text) > 0)
        {
            int openAngle = ParserUtilities.FindMatchingOpenAngleBack(tokens, nameIndex);
            nameIndex = openAngle - 1;
        }

        return nameIndex;
    }

    private static string ReadDottedName(TokenStream tokens, ref int index, int line)
    {
        // Append each segment once: repeated concatenation was quadratic in the segment count.
        StringBuilder result = new();
        bool expectName = true;

        while (index < tokens.Count && tokens[index].Line == line)
        {
            Token token = tokens[index];
            if (expectName)
            {
                if (token.Kind != TokenKind.Identifier)
                {
                    break;
                }

                if (result.Length > 0)
                {
                    result.Append('.');
                }

                result.Append(token.Text);
                expectName = false;
                index++;
                continue;
            }

            if (token.Text == ".")
            {
                expectName = true;
                index++;
                continue;
            }

            break;
        }

        return result.ToString();
    }
}
