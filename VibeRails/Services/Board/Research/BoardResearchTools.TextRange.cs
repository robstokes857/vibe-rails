using System.Text;
using System.Text.RegularExpressions;

namespace VibeRails.Services.Board.Research;

public sealed partial class BoardResearchTools
{
    // Bound displayed text independently of the input. Avoid splitting an entire large report
    // into an array of lines, and center a grep excerpt on its match even on a minified line.
    private sealed record TextRange(int Start, int End, int Offset = 0, int Length = 3500, int Context = 0,
        string? Pattern = null, bool IgnoreCase = false, Regex? Matcher = null)
    {
        internal string Read(string text, CancellationToken ct)
        {
            if (Offset >= text.Length) return "";
            var pos = Offset;
            var number = 1 + text.AsSpan(0, Offset).Count('\n');
            while (number < Start && pos < text.Length)
            {
                if (number % 4096 == 0) ct.ThrowIfCancellationRequested();
                var newline = text.IndexOf('\n', pos);
                if (newline < 0) return "";
                pos = newline + 1;
                number++;
            }
            var output = new StringBuilder();
            var before = new Queue<(int Start, int End, int Line)>();
            int remaining = Length, after = 0;
            while (pos < text.Length && number <= End)
            {
                if (number % 4096 == 0) ct.ThrowIfCancellationRequested();
                int limit = text.IndexOf('\n', pos);
                if (limit < 0) limit = text.Length;
                int found = Match(text.AsSpan(pos, limit - pos));
                if (found >= 0 || after > 0)
                {
                    if (output.Length >= 3000 || remaining <= 0) return More(pos);
                    while (before.TryDequeue(out var previous) && output.Length < 2300)
                        WriteLine(previous.Start, Math.Min(previous.End, previous.Start + 180), previous.Line);
                    int start = pos;
                    if (Pattern != null && found >= 0 && limit - pos > 500)
                    {
                        start = Math.Max(pos, pos + found - Math.Min(120, remaining / 3));
                        output.Append("[match offset ").Append(pos + found).AppendLine("]");
                    }
                    var end = Math.Min(limit, start + Math.Min(remaining, 3500 - output.Length));
                    if (end < text.Length && end > start && char.IsHighSurrogate(text[end - 1]))
                        end += end - start == 1 ? 1 : -1;
                    WriteLine(start, end, number);
                    if (end < limit) return More(end);
                    remaining -= end - start + 1;
                    after = found >= 0 ? Context : after - 1;
                }
                else if (Context > 0)
                {
                    if (before.Count == Context) before.Dequeue();
                    before.Enqueue((pos, limit, number));
                }
                pos = limit + 1;
                number++;
            }
            return output.ToString();

            void WriteLine(int start, int end, int line) =>
                output.Append(line).Append(": ").Append(text, start, end - start).Append('\n');
            string More(int next) => output.Append("[continue with offset ").Append(next).Append(']').ToString();
        }

        private int Match(ReadOnlySpan<char> line)
        {
            if (Pattern is null) return 0;
            if (Matcher is null) return line.IndexOf(Pattern,
                IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            foreach (var match in Matcher.EnumerateMatches(line)) return match.Index;
            return -1;
        }
    }
}
