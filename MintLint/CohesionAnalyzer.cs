using System;
using System.Collections.Generic;

namespace MintLint;

/// <summary>
/// LCOM4: the number of groups a type's methods fall into when two methods are joined by a
/// field both use, or by one using the other. One group is a cohesive type; more suggests
/// the type does unrelated jobs.
///
/// How a method names a member of its own type depends on the language:
/// <list type="bullet">
/// <item><c>this.name</c>, <c>self.name</c>, <c>$this->name</c>, <c>Self::name</c> or
/// <c>TypeName.name</c>, and Ruby's <c>@name</c>;</item>
/// <item>the bare <c>name</c> in C#, Java and C++, where the qualifier is optional. Until
/// VIBE-369 only the qualified form was read, so in those languages every method was a group
/// of its own and the measurement was the method count under another name;</item>
/// <item><c>receiver.name</c> in Go, where the receiver is a parameter the method names.</item>
/// </list>
/// A use inside a lambda or a local function belongs to the method that contains it. A method
/// with no body (an abstract member) joins the methods that call it and is never a group of its
/// own. An interface measures 0: it holds no state, and its default members are stubs.
///
/// <see cref="MemberUseReader"/> decides what each name in a method is; this class joins the
/// methods that use the same member and counts what is left.
/// </summary>
internal static class CohesionAnalyzer
{
    public static int Lcom4(ParsedSource parsed, ClassSpan type)
    {
        List<int> methods = type.MethodFunctionIndexes;
        if (methods.Count == 0 || parsed.Tokens[type.StartIndex].Text == "interface")
        {
            return 0;
        }

        MemberGraph graph = new(parsed, type);
        for (int ordinal = 0; ordinal < methods.Count; ordinal++)
        {
            FunctionSpan method = parsed.Functions[methods[ordinal]];
            if (HasBody(method))
            {
                graph.JoinMembersUsedBy(ordinal, method);
            }
        }

        HashSet<int> groups = [];
        for (int ordinal = 0; ordinal < methods.Count; ordinal++)
        {
            if (HasBody(parsed.Functions[methods[ordinal]]))
            {
                groups.Add(graph.GroupOf(ordinal));
            }
        }

        return groups.Count;
    }

    private static bool HasBody(FunctionSpan method)
    {
        return method.BodyStartIndex < method.EndIndex;
    }

    /// <summary>The type's methods as nodes, joined as their uses of each other and of fields are read.</summary>
    private sealed class MemberGraph
    {
        private readonly ParsedSource _parsed;
        private readonly ClassSpan _type;
        private readonly HashSet<string> _fields;
        private readonly Dictionary<string, List<int>> _methodsByName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _firstUserOf = new(StringComparer.Ordinal);
        private readonly int[] _parent;

        public MemberGraph(ParsedSource parsed, ClassSpan type)
        {
            _parsed = parsed;
            _type = type;
            _fields = new HashSet<string>(type.FieldNames, StringComparer.Ordinal);
            _parent = new int[type.MethodFunctionIndexes.Count];
            for (int ordinal = 0; ordinal < _parent.Length; ordinal++)
            {
                _parent[ordinal] = ordinal;

                // Overloads share a name, and a use of the name may be any of them.
                string name = parsed.Functions[type.MethodFunctionIndexes[ordinal]].Name;
                if (!_methodsByName.TryGetValue(name, out List<int>? namesakes))
                {
                    _methodsByName[name] = namesakes = [];
                }

                namesakes.Add(ordinal);
            }
        }

        public void JoinMembersUsedBy(int ordinal, FunctionSpan method)
        {
            MemberUseReader reader = new(_parsed, _type, method);
            for (int i = method.BodyStartIndex + 1; i < method.EndIndex; i++)
            {
                MemberUse use = reader.UseAt(i);
                if (use != MemberUse.None)
                {
                    Join(ordinal, _parsed.Tokens[i].Text, use);
                }
            }
        }

        public int GroupOf(int ordinal)
        {
            while (_parent[ordinal] != ordinal)
            {
                _parent[ordinal] = _parent[_parent[ordinal]];
                ordinal = _parent[ordinal];
            }

            return ordinal;
        }

        private void Join(int ordinal, string member, MemberUse use)
        {
            bool field = _fields.Contains(member);
            if (!field && _methodsByName.TryGetValue(member, out List<int>? namesakes))
            {
                foreach (int other in namesakes)
                {
                    Union(ordinal, other);
                }
            }
            else if (field || use == MemberUse.Own)
            {
                // Methods that use the same state, or the same member declared elsewhere, are joined.
                if (_firstUserOf.TryAdd(member, ordinal))
                {
                    return;
                }

                Union(ordinal, _firstUserOf[member]);
            }
        }

        private void Union(int left, int right)
        {
            int leftGroup = GroupOf(left);
            int rightGroup = GroupOf(right);
            if (leftGroup != rightGroup)
            {
                _parent[leftGroup] = rightGroup;
            }
        }
    }
}
