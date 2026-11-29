using VibeRails.Services.Integrations.VibeCodeRemote;

namespace VibeRails.Services.Backups;

/// <summary>
/// The per-account folders of a backup spool (complete backups and Board data backups). A folder is
/// named by the fingerprint of the API key that filled it, and every "Link account" mints a new key,
/// so linking the same account again used to start an empty folder: a full re-upload, while the old
/// folders, half-staged snapshots included, were never reclaimed (VIBE-377). Before a tick uses the
/// current key's folder, this adopts the same account's earlier folder and removes the rest of that
/// account's superseded folders. "Same account" is only what <see cref="HostedAccountKeys"/> proves;
/// another account's folder is never touched, so linking that account again resumes it.
/// </summary>
internal static class AccountSpool
{
    /// <summary>
    /// Caller holds the spool's machine lock. When the current key's folder is missing, or holds no
    /// delivered receipt (<paramref name="hasReceipt"/>) while an earlier folder of the same account
    /// does, the earlier folder becomes the current one: its receipts still name this account, so an
    /// unchanged source is not sent again. Any other folder of the same account is deleted: it only
    /// stages copies of local data for an account whose delivery now continues in the current folder.
    /// Never throws; a folder that cannot be moved or deleted is left for the next tick.
    /// </summary>
    public static void Adopt(string spool, string credential, HostedAccountKeys? accounts, Func<string, bool> hasReceipt)
    {
        if (accounts is null || string.IsNullOrWhiteSpace(credential)) return;
        var current = HostedAccountKeys.Fingerprint(credential);
        if (accounts.Find(current) is not { } account) return;
        var target = Path.Combine(spool, current);
        try
        {
            var superseded = Directory.EnumerateDirectories(spool)
                .Where(path => Path.GetFileName(path) is var name && name != current && IsFingerprint(name)
                    && accounts.Find(name) == account)
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .ToList();
            if (superseded.Count == 0) return;
            var targetExists = Directory.Exists(target);
            if (!targetExists || !hasReceipt(target))
            {
                var adopted = superseded.FirstOrDefault(hasReceipt) ?? (targetExists ? null : superseded[0]);
                if (adopted is not null)
                {
                    if (targetExists) Directory.Delete(target, recursive: true);
                    Directory.Move(adopted, target);
                    superseded.Remove(adopted);
                    Serilog.Log.Information("[Backups] Continued an earlier backup folder of the same account after it was linked again");
                }
            }
            foreach (var folder in superseded) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Serilog.Log.Debug("[Backups] An earlier backup folder of the same account was not reclaimed this tick ({ExceptionType})", ex.GetType().Name);
        }
    }

    private static bool IsFingerprint(string value) =>
        value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
