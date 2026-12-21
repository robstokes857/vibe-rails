using System.Text;

namespace VibeRails.Services.Board.Research;

/// <summary>Text decoding for explicit attachments and path exclusions for automatic research.</summary>
internal static class BoardResearchTextFiles
{
    internal const int MaxBytes = 16 * 1024 * 1024;
    private static readonly Encoding[] Encodings =
    [
        new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true),
        new UTF8Encoding(true, true)
    ];

    // Always check the whole file before returning an excerpt. A binary tail must not be
    // hidden by a short read, and a caller-supplied filename or MIME type cannot grant access.
    internal static string? DecodePlainText(byte[] bytes)
    {
        if (bytes.Length > MaxBytes || bytes.AsSpan().StartsWith("%PDF-"u8)
            || BoardService.DetectAttachmentMimeType("", bytes).StartsWith("image/", StringComparison.Ordinal)) return null;
        try
        {
            // UTF-32 LE starts with the UTF-16 LE preamble. Test the longer ones first.
            var encoding = Encodings.FirstOrDefault(e => bytes.AsSpan().StartsWith(e.Preamble));
            var offset = encoding?.Preamble.Length ?? 0;
            var value = (encoding ?? Encodings[^1]).GetString(bytes, offset, bytes.Length - offset);
            foreach (var c in value)
                if (char.IsControl(c) && c is not ('\n' or '\r' or '\t' or '\f')) return null;
            return value;
        }
        catch (DecoderFallbackException) { return null; }
    }

    // Recognize a PEM key file by its header. Don't scan assignments or reject source code
    // and documentation that discuss authentication or contain a hardcoded credential.
    internal static string? DecodeText(byte[] bytes)
    {
        var text = DecodePlainText(bytes);
        var header = text.AsSpan().TrimStart();
        return header.StartsWith("-----BEGIN ") && header[..Math.Min(80, header.Length)].Contains("PRIVATE KEY-----",
            StringComparison.Ordinal) ? null : text;
    }

    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "idrsa", "iddsa", "idecdsa", "ided25519", "htpasswd", "shadow", "netrc", "pgpass", "keystore", "keychain",
        "cookies", "logins", "logindata", "localstate", "key4", "cert9", "kubeconfig", "userdata", "firefox",
        "chromium", "googlechrome", "mozilla", "safari", "microsoftedge", "bravesoftware", "keychains", "gnupg",
        "ssh", "browserprofiles", "appdata", "programdata", "system32", "syswow64", "systemvolumeinformation",
        "localsettings", "gcloud", "azureprofile", "azureauth", "msaltokencache", "accesstokens", "awscredentials",
        "awsconfig", "applicationdefaultcredentials", "serviceaccount", "serviceaccountkey", "googlecredentials"
    };
    private static readonly string[] CredentialNames = ["password", "passwords", "passwd", "apikey", "apikeys",
        "credential", "credentials", "privatekey", "clientsecret", "accesskeys", "secret", "secrets",
        "accesstoken", "refreshtoken", "authtoken", "connectionstrings"];
    private static readonly HashSet<string> ProtectedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pem", ".key", ".pfx", ".p12", ".p8", ".ppk", ".der", ".jks", ".kdbx", ".kdb", ".gpg", ".keychain-db",
        ".sqlite", ".sqlite3", ".db", ".db3", ".rdp", ".ovpn", ".lnk", ".url", ".har", ".p7b", ".env"
    };

    internal static bool AllowedPart(string part)
    {
        if (string.IsNullOrWhiteSpace(part) || part.StartsWith('.') || part.EndsWith('.') || part != part.Trim()
            || part.IndexOfAny(['/', '\\', ':']) >= 0 || part.Any(char.IsControl)
            || ProtectedExtensions.Contains(Path.GetExtension(part))
            || part.Contains(".env.", StringComparison.OrdinalIgnoreCase)) return false;
        // Limit credential names to likely stores. Auth/, PasswordHasher.cs, token.md,
        // password-reset.png and api-key-setup.md are ordinary project evidence.
        var extension = Path.GetExtension(part).ToLowerInvariant();
        if (extension is not ("" or ".json" or ".yaml" or ".yml" or ".ini" or ".config" or ".xml" or ".toml"
            or ".txt" or ".csv" or ".md" or ".dat" or ".bin" or ".bak" or ".conf" or ".properties" or ".log")) return true;
        var stem = new string(Path.GetFileNameWithoutExtension(part).Where(char.IsLetterOrDigit).ToArray());
        return !ProtectedNames.Contains(stem)
            && !CredentialNames.Any(name => stem.EndsWith(name, StringComparison.OrdinalIgnoreCase))
            && !stem.StartsWith("privatekey", StringComparison.OrdinalIgnoreCase)
            && !(extension == ".json" && (stem.EndsWith("serviceaccount", StringComparison.OrdinalIgnoreCase)
                || stem.Contains("firebaseadminsdk", StringComparison.OrdinalIgnoreCase)))
            && !part.StartsWith("client_secret_", StringComparison.OrdinalIgnoreCase);
    }
}
