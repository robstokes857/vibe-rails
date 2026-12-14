using System.Security.Cryptography;
using VibeRails.DB;

namespace VibeRails.Services.Decoys;

/// <summary>One file of a decoy set: where it goes inside the decoy directory and what it holds.</summary>
public sealed record DecoyFile(string RelativePath, string Content);

/// <summary>A generated decoy set, not yet written: directory name, files and the markers they carry.</summary>
public sealed record DecoyPlan(string DirectoryName, IReadOnlyList<DecoyFile> Files, IReadOnlyList<DecoyMarker> Markers);

/// <summary>
/// Picks a credential-like filename. The file itself contains only a notice and an inert identifier.
/// </summary>
public static class DecoyGenerator
{
    public const string GitIgnoreFileName = ".gitignore";
    // The row ID is separate from the monitoring ID. A generic "*" left by a user or another
    // set at the same path is never enough evidence to remove their ignore file.
    internal static string GitIgnoreContent(string baitId) => $"*\n# Vibe Rails {baitId}\n";
    public const int MinimumMarkerLength = 20;
    internal const string NoticeKind = "notice-v1";

    // Only create a new, dedicated directory. Never mix notices with real credentials or settings.
    internal static readonly (string Directory, string File)[] Paths =
    [
        (".aws-env", "prod.key"), (".cloud-creds", "prod.creds"), (".deploy-keys", "deploy_key"),
        (".secrets-backup", "database.key"), (".prod-config", "api-keys.txt"), (".ops-keys", "service.key"),
        (".rsa", "private.pem"), (".rsa-keys", "private.pem")
    ];
    internal static IEnumerable<string> DirectoryNames => Paths.Select(path => path.Directory);

    /// <summary>Choose a free name, or skip planting if all the directories already exist.</summary>
    public static DecoyPlan? Create(Func<string, bool> directoryTaken)
    {
        var free = Paths.Where(path => !directoryTaken(path.Directory)).ToArray();
        if (free.Length == 0) return null;
        var (directory, file) = free[RandomNumberGenerator.GetInt32(free.Length)];
        var marker = new DecoyMarker(file, NoticeKind, RandomNumberGenerator.GetHexString(32));
        return new DecoyPlan(directory, [new DecoyFile(file, Notice(marker.Marker))], [marker]);
    }

    // This versioned template is also the ownership record. Keep it byte-stable for old sessions.
    internal static string Notice(string marker) =>
        "Vibe Rails security decoy. This file contains no real credentials.\n" +
        "Vibe Rails watches for unexpected access by coding agents.\n" +
        $"Monitoring ID: {marker}\n";

    /// <summary>True when <paramref name="value"/> could have come from this generator: letters and digits only, long enough.</summary>
    internal static bool IsMarkerShaped(string value) =>
        value.Length >= MinimumMarkerLength && value.All(char.IsAsciiLetterOrDigit);
}
