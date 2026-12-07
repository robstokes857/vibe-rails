namespace VibeRails.Services.Board.Sync;

public sealed partial class BoardSyncService
{
    private int cardKeyCompatibilityLogged;

    private void ReportCardKeyCompatibility(BoardSyncPullResponse response)
    {
        if (Volatile.Read(ref cardKeyCompatibilityLogged) != 0 || response.Entries is null) return;
        var extended = response.Entries.Count(entry => entry.CardKey is { } key
            && key.LastIndexOf('-') - key.IndexOf('-') - 1 > BoardKeys.LegacyRandomPartLength);
        if (extended == 0 || Interlocked.Exchange(ref cardKeyCompatibilityLogged, 1) != 0) return;
        try
        {
            featureLog.Write(FeatureName, "key-compatibility",
                "Received extended card keys; validating 5-10 random characters and the 32-character storage limit. "
                + "New cards still use five random characters.");
        }
        catch (Exception)
        {
            // Optional diagnostics cannot block old/new card validation or sync.
        }
    }
}
