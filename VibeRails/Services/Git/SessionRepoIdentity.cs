using System.Security.Cryptography;
using System.Text;
using VibeRails.DB;

namespace VibeRails.Services.Git;

/// <summary>Snapshots the repository at launch without contacting any remote.</summary>
internal sealed class SessionRepoIdentity : ISessionRepoIdentity
{
    public async Task<string?> CaptureAsync(string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || GitCli.FindRoot(workingDirectory) is null)
            return null;

        // NUL-terminated name/value pairs. Read local config only. Never log
        // either pipe or pass a credential-bearing URL as a process argument.
        var result = await GitCommandRunner.RunTextAsync(workingDirectory,
            ["config", "--local", "--null", "--get-regexp", @"^remote\..+\.url$"],
            CancellationToken.None, TimeSpan.FromSeconds(2), maxOutputChars: 32768);
        if (result.ExitCode != 0 || result.TimedOut || result.OutputLimitExceeded) return null;
        var remotes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in result.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = entry.IndexOf('\n');
            if (separator <= "remote..url".Length) return null;
            // Multiple URLs on one remote use the first fetch URL.
            remotes.TryAdd(entry[7..(separator - 4)], entry[(separator + 1)..]);
        }
        if (remotes.TryGetValue("origin", out var origin)) return Digest(origin);
        return remotes.Count == 1 ? Digest(remotes.Values.Single()) : null;
    }

    internal static string? Digest(string remote)
    {
        if (remote.Length > 4096 || remote.Any(char.IsControl) || remote.Contains('\\')) return null;
        if (!remote.Contains("://", StringComparison.Ordinal))
        {
            // SCP syntax (user@host:path). Exclude drives and remote helpers.
            var colon = remote.IndexOf(':');
            if (colon <= 1 || remote[..colon].Contains('/') || remote.AsSpan(colon + 1).StartsWith(":")) return null;
            remote = "ssh://" + remote[..colon] + "/" + remote[(colon + 1)..];
        }
        if (!Uri.TryCreate(remote, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http" or "ssh" or "git")
            || string.IsNullOrEmpty(uri.Host)) return null;
        var path = uri.AbsolutePath.Trim('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) path = path[..^4].TrimEnd('/');
        if (path.Length == 0) return null;
        var canonical = uri.IdnHost.ToLowerInvariant() + "/" + path;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}
