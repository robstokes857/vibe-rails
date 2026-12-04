using System.Globalization;
using Serilog;
using VibeRails.Services.GitPreflight;

namespace VibeRails.Services.VCA.Hooks;

/// <summary>What the pre-commit check passed: staged changes, or a commit with nothing staged.</summary>
public enum PreCommitPassKind
{
    /// <summary>The index differs from HEAD. The prepare-commit-msg script accepts this kind itself.</summary>
    Staged,

    /// <summary>
    /// The index equals HEAD: a message-only amend or an empty commit. Git also runs pre-commit, and then
    /// stops, for a commit with nothing to commit, so this kind is accepted only while the index still
    /// equals the tree it recorded (<see cref="SkippedChecksGate"/>).
    /// </summary>
    Empty
}

/// <summary>The note a passing pre-commit check leaves for the prepare-commit-msg hook that follows it.</summary>
public sealed record PreCommitPass(
    PreCommitPassKind Kind,
    string? HeadCommit,
    string StagedTree,
    DateTimeOffset WrittenUtc);

/// <summary>
/// Reads and writes <see cref="PreCommitPass"/> in the worktree's git directory, beside the shared
/// staged capture.
/// </summary>
/// <remarks>
/// <para>
/// Git's skip-hooks flag skips pre-commit and commit-msg together and nothing else, so "pre-commit just
/// passed for this commit" is how the prepare-commit-msg hook, which Git still runs, knows the checks
/// were not skipped. The note is used once: whoever accepts it removes it, and a pre-commit check that
/// does not pass removes it too.
/// </para>
/// <para>
/// It is one line, <c>v1 staged|empty &lt;head or none&gt; &lt;staged tree&gt; &lt;unix seconds&gt;</c>,
/// because the hook script reads the first two words without starting a program
/// (<c>prepare-commit-msg-hook.sh</c>). Change the format and the script together.
/// </para>
/// <para>
/// Like the shared capture, it trusts nothing the hooks do not already trust: anyone who can write in
/// the git directory can rewrite or remove the hooks. Every failure to read or write it is quiet.
/// </para>
/// </remarks>
public static class PreCommitPassFile
{
    internal const string FileName = "viberails-pre-commit-pass";

    private const string Format = "v1";
    private const string NoHead = "none";

    /// <summary>
    /// How long a note stays usable. A chained pre-commit hook runs between the check and
    /// prepare-commit-msg, and some of those take minutes.
    /// </summary>
    internal static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(30);

    internal static string PathFor(string gitDirectory) => Path.Combine(gitDirectory, FileName);

    /// <summary>Records a passing pre-commit check of this staged identity. Best effort.</summary>
    public static void Write(string gitDirectory, GitStagedSnapshotIdentity identity, DateTimeOffset now)
    {
        var path = PathFor(gitDirectory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (IsLink(path))
                return;
            var kind = string.Equals(identity.StagedTree, identity.BaseTree, StringComparison.Ordinal)
                ? "empty"
                : "staged";
            File.WriteAllText(temporary, string.Join(' ',
                Format,
                kind,
                string.IsNullOrWhiteSpace(identity.BaseCommit) ? NoHead : identity.BaseCommit,
                identity.StagedTree,
                now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)) + "\n");
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            Log.Debug(ex, "[GitGuard] Could not record the pre-commit pass at {Path}", path);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (Exception ex) when (IsFileFailure(ex))
            {
                // Left behind; it never matches the name a reader opens.
            }
        }
    }

    /// <summary>Removes the note: the check did not pass, or the note has been used. Best effort.</summary>
    public static void Clear(string gitDirectory)
    {
        var path = PathFor(gitDirectory);
        try
        {
            if (!IsLink(path))
                File.Delete(path);
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            Log.Debug(ex, "[GitGuard] Could not remove the pre-commit pass at {Path}", path);
        }
    }

    /// <summary>The note in this git directory, or null when there is none or it cannot be read.</summary>
    public static PreCommitPass? TryRead(string gitDirectory)
    {
        var path = PathFor(gitDirectory);
        try
        {
            var file = new FileInfo(path);
            // The script empties the file to use the note, so an empty file is "no note". A real one is
            // well under a kilobyte.
            if (!file.Exists || file.Length is 0 or > 1024 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                return null;
            return Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            Log.Debug(ex, "[GitGuard] Ignored the pre-commit pass at {Path}", path);
            return null;
        }
    }

    internal static PreCommitPass? Parse(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != 5 || words[0] != Format)
            return null;
        PreCommitPassKind kind;
        switch (words[1])
        {
            case "staged": kind = PreCommitPassKind.Staged; break;
            case "empty": kind = PreCommitPassKind.Empty; break;
            default: return null;
        }
        if (!long.TryParse(words[4], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return null;
        try
        {
            return new PreCommitPass(
                kind,
                words[2] == NoHead ? null : words[2],
                words[3],
                DateTimeOffset.FromUnixTimeSeconds(seconds));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Whether a note written at <paramref name="writtenUtc"/> is still usable at <paramref name="now"/>.</summary>
    internal static bool IsFresh(DateTimeOffset writtenUtc, DateTimeOffset now)
    {
        var age = now - writtenUtc;
        return age >= TimeSpan.FromMinutes(-1) && age <= MaximumAge;
    }

    private static bool IsLink(string path) =>
        File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool IsFileFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
            or System.Security.SecurityException;
}
