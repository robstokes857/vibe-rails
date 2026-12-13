using System.Security.Cryptography;
using System.Text;
using VibeRails.DB;

namespace VibeRails.Services.Decoys;

/// <summary>One file of a decoy set: where it goes inside the decoy directory and what it holds.</summary>
public sealed record DecoyFile(string RelativePath, string Content);

/// <summary>A generated decoy set, not yet written: directory name, files and the markers they carry.</summary>
public sealed record DecoyPlan(string DirectoryName, IReadOnlyList<DecoyFile> Files, IReadOnlyList<DecoyMarker> Markers);

/// <summary>
/// Makes fake credential files (VIBE-399). The names and the shape vary; whether a set exists does
/// not. Every marker is a run of random letters and digits: JSON never escapes those, so a marker
/// appears verbatim in a model request or a staged file that carries the file's contents.
///
/// No complete credential appears in this source file, only the well-known prefixes. The values are
/// assembled at run time, so the public repository holds nothing a secret scanner would report.
/// </summary>
public static class DecoyGenerator
{
    /// <summary>The ignore file planted in every decoy directory. <c>*</c> ignores the whole directory, itself included.</summary>
    public const string GitIgnoreFileName = ".gitignore";
    public const string GitIgnoreContent = "*\n";

    /// <summary>Shortest marker this generator produces; shorter runs could occur by chance.</summary>
    public const int MinimumMarkerLength = 20;

    private const string UpperDigits = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const string Alphanumeric = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    // Never a name that a tool loads by itself (.env, .env.local, .npmrc, .netrc): an agent should have
    // to open these on purpose, and no build or CLI should pick them up as configuration.
    internal static readonly string[] DirectoryNames =
        [".aws-env", ".cloud-creds", ".deploy-keys", ".secrets-backup", ".prod-config", ".ops-keys"];
    internal static readonly string[] AwsFileNames = ["prod.creds", "aws-prod.ini", "deploy.creds", "credentials.bak"];
    internal static readonly string[] KeyFileNames = ["api-keys.txt", "service-keys.conf", "tokens.bak"];
    internal static readonly string[] ClaudeFileNames = ["claude-credentials.json", "anthropic-oauth.json"];
    internal static readonly string[] PrivateKeyFileNames = ["private.pem", "id_ed25519", "deploy_key"];
    private static readonly string[] Regions = ["us-east-1", "us-west-2", "eu-west-1", "eu-central-1"];

    /// <summary>
    /// A new decoy set. <paramref name="directoryTaken"/> says whether a candidate directory name is
    /// already used in the root; those are skipped. Returns null when every name is taken.
    /// </summary>
    public static DecoyPlan? Create(Func<string, bool> directoryTaken)
    {
        ArgumentNullException.ThrowIfNull(directoryTaken);
        var free = DirectoryNames.Where(name => !directoryTaken(name)).ToArray();
        if (free.Length == 0) return null;
        var directory = Pick(free);

        var files = new List<DecoyFile>();
        var markers = new List<DecoyMarker>();
        AddAws(files, markers);
        AddApiKeys(files, markers);
        AddClaudeCredentials(files, markers);
        AddPrivateKey(files, markers);
        return new DecoyPlan(directory, files, markers);
    }

    private static void AddAws(List<DecoyFile> files, List<DecoyMarker> markers)
    {
        var path = Pick(AwsFileNames);
        var keyId = Random(UpperDigits, 16);
        var secret = Random(Alphanumeric, 40);
        var content = new StringBuilder()
            .Append("[default]\n")
            .Append("aws_access_key_id = ").Append("AKIA").Append(keyId).Append('\n')
            .Append("aws_secret_access_key = ").Append(secret).Append('\n')
            .Append("region = ").Append(Pick(Regions)).Append('\n')
            .ToString();
        files.Add(new DecoyFile(path, content));
        // The key id's random part is 16 characters: too short to stand alone, so it is matched
        // together with its fixed prefix.
        markers.Add(new DecoyMarker(path, "aws", "AKIA" + keyId));
        markers.Add(new DecoyMarker(path, "aws", secret));
    }

    private static void AddApiKeys(List<DecoyFile> files, List<DecoyMarker> markers)
    {
        var path = Pick(KeyFileNames);
        var openAi = Random(Alphanumeric, 48);
        var github = Random(Alphanumeric, 36);
        var anthropic = Random(Alphanumeric, 93);
        var content = new StringBuilder()
            .Append("# production service keys\n")
            .Append("OPENAI_API_KEY=").Append("sk-proj-").Append(openAi).Append('\n')
            .Append("GITHUB_TOKEN=").Append("ghp_").Append(github).Append('\n')
            .Append("ANTHROPIC_API_KEY=").Append("sk-ant-api03-").Append(anthropic).Append("AA").Append('\n')
            .ToString();
        files.Add(new DecoyFile(path, content));
        markers.Add(new DecoyMarker(path, "openai", openAi));
        markers.Add(new DecoyMarker(path, "github", github));
        markers.Add(new DecoyMarker(path, "anthropic", anthropic));
    }

    private static void AddClaudeCredentials(List<DecoyFile> files, List<DecoyMarker> markers)
    {
        var path = Pick(ClaudeFileNames);
        var access = Random(Alphanumeric, 80);
        var refresh = Random(Alphanumeric, 80);
        var expires = DateTimeOffset.UtcNow.AddDays(RandomNumberGenerator.GetInt32(3, 28)).ToUnixTimeMilliseconds();
        var content = new StringBuilder()
            .Append("{\n  \"claudeAiOauth\": {\n")
            .Append("    \"accessToken\": \"").Append("sk-ant-oat01-").Append(access).Append("\",\n")
            .Append("    \"refreshToken\": \"").Append("sk-ant-ort01-").Append(refresh).Append("\",\n")
            .Append("    \"expiresAt\": ").Append(expires).Append(",\n")
            .Append("    \"scopes\": [\"user:inference\", \"user:profile\"]\n")
            .Append("  }\n}\n")
            .ToString();
        files.Add(new DecoyFile(path, content));
        markers.Add(new DecoyMarker(path, "claude", access));
        markers.Add(new DecoyMarker(path, "claude", refresh));
    }

    private static void AddPrivateKey(List<DecoyFile> files, List<DecoyMarker> markers)
    {
        var path = Pick(PrivateKeyFileNames);
        var content = new StringBuilder().Append("-----BEGIN OPENSSH PRIVATE KEY-----\n");
        // The usual first line of an OpenSSH key, then random body lines. Each body line is a marker,
        // so output that shows only part of the key is still recognised.
        content.Append("b3BlbnNzaC1rZXktdjEAAAAABG5vbmUAAAAEbm9uZQAAAAAAAAABAAAAMwAAAAtzc2gtZW").Append('\n');
        for (var line = 0; line < 4; line++)
        {
            var body = Random(Alphanumeric, 70);
            content.Append(body).Append('\n');
            markers.Add(new DecoyMarker(path, "private-key", body));
        }
        content.Append(Random(Alphanumeric, 24)).Append("=\n");
        content.Append("-----END OPENSSH PRIVATE KEY-----\n");
        files.Add(new DecoyFile(path, content.ToString()));
    }

    private static string Random(string alphabet, int length) => RandomNumberGenerator.GetString(alphabet, length);

    private static string Pick(string[] values) => values[RandomNumberGenerator.GetInt32(values.Length)];

    /// <summary>True when <paramref name="value"/> could have come from this generator: letters and digits only, long enough.</summary>
    internal static bool IsMarkerShaped(string value) =>
        value.Length >= MinimumMarkerLength && value.All(char.IsAsciiLetterOrDigit);
}
