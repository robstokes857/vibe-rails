using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;

namespace MintLint;

/// <summary>Analysis stopped before producing partial metrics for an unusually expensive file.</summary>
public sealed class MintLintWorkLimitException(string path)
    : InvalidOperationException($"MintLint exceeded the per-file analysis work limit for {path}.");

/// <summary>
/// All parser and metric passes on a file share one read-only view. Charge indexed reads,
/// including helper lookaheads and repeated visits to nested bodies, against the same budget.
/// </summary>
internal sealed class TokenStream(List<Token> tokens, string path, CancellationToken cancellationToken) : IReadOnlyList<Token>
{
    // Allow linear passes plus headroom for small files. Never allow an unbounded depth multiplier.
    private int remaining = (int)Math.Min(128_000_000L, 65_536L + 160L * tokens.Count);
    private int[]? closeAngles;

    public int Count => tokens.Count;

    public Token this[int index]
    {
        get
        {
            Charge();
            return tokens[index];
        }
    }

    public void Charge()
    {
        if ((--remaining & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
        if (remaining < 0) throw new MintLintWorkLimitException(path);
    }

    public IEnumerator<Token> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public int CloseAngle(int open, int end)
    {
        int close = (closeAngles ??= BuildAngles())[open];
        return close <= end ? close : -1;
    }

    private int[] BuildAngles()
    {
        int[] result = new int[Count];
        Array.Fill(result, -1);
        Stack<int> opens = new();
        Stack<int> scopes = new();
        // An angle inside parentheses, brackets or braces cannot close an outer generic.
        int floor = 0;
        for (int i = 0; i < Count; i++)
        {
            string text = this[i].Text;
            if (text is "(" or "[" or "{")
            {
                scopes.Push(floor);
                floor = opens.Count;
            }
            else if (text is ")" or "]" or "}")
            {
                while (opens.Count > floor) opens.Pop();
                floor = scopes.Count > 0 ? scopes.Pop() : 0;
            }
            else if (text == "<") opens.Push(i);
            else
            {
                for (int n = ParserUtilities.CloseAngleCount(text); n > 0 && opens.Count > floor; n--)
                    result[opens.Pop()] = i;
            }
        }
        return result;
    }
}
