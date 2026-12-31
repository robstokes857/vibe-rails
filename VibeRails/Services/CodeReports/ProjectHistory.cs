using System.Globalization;
using VibeRails.DTOs;
using VibeRails.Services.Git;

namespace VibeRails.Services.CodeReports;

/// <summary>Recent commits reachable from HEAD. No caller-supplied revision or path.</summary>
internal static class ProjectHistory
{
    internal static async Task<ProjectHistoryResponse?> ReadAsync(string root, CancellationToken cancellationToken)
    {
        var log = await GitCommandRunner.RunTextAsync(root,
            ["--no-pager", "log", "--no-show-signature", "--no-notes", "-50", "-z",
             "--format=%H%x00%ct%x00%an%x00%s", "HEAD", "--"],
            cancellationToken, maxOutputChars: 512 * 1024, killOnOutputLimit: true);
        if (log.TimedOut || log.OutputLimitExceeded) return null;
        if (log.ExitCode != 0)
        {
            // A new repository has a symbolic HEAD but no commit yet.
            var head = await GitCommandRunner.RunTextAsync(root,
                ["rev-parse", "--verify", "--quiet", "HEAD"], cancellationToken, maxOutputChars: 256);
            return head.ExitCode == 1 && !head.TimedOut ? new ProjectHistoryResponse([]) : null;
        }

        var fields = log.StdOut.Split('\0');
        var commits = new List<ProjectCommit>();
        for (var i = 0; i + 3 < fields.Length; i += 4)
        {
            if (fields[i].Length is not (40 or 64) || !fields[i].All(char.IsAsciiHexDigit)
                || !long.TryParse(fields[i + 1], CultureInfo.InvariantCulture, out var seconds)
                || seconds < DateTimeOffset.MinValue.ToUnixTimeSeconds()
                || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                return null;
            commits.Add(new(fields[i], fields[i + 2], fields[i + 3],
                DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime));
        }
        return new ProjectHistoryResponse(commits);
    }
}
