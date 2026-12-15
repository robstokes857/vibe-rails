using VibeRails.Utils;

namespace VibeRails.Services.Board.Tracker;

/// <summary>
/// The OS file lock that lets one writing pull (or delivery drain) of one tracker run at a time
/// across every VibeRails process on this machine (browser app and VS Code can both be root
/// backends). Each tracker names its own file (<c>.jira-pull.lock</c>, <c>.ado-pull.lock</c>), so
/// a Jira pull never waits on an Azure DevOps one. Released by the OS if the process dies mid-pull.
/// </summary>
public class TrackerPullLock(string path)
{
    /// <summary>The lock file <paramref name="fileName"/> beside the state database.</summary>
    public static string PathBesideStateDatabase(string fileName) =>
        CrossProcessFileLock.BesideStateDatabase(ParserConfigs.GetStatePath(), fileName);

    internal CrossProcessFileLock? TryAcquire() => CrossProcessFileLock.TryAcquire(path);

    /// <summary>How long a person's save, test, unlink, pull or explicit comment waits for the lock.</summary>
    public static readonly TimeSpan InteractiveWait = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Waits up to <see cref="InteractiveWait"/> for the lock, or null. The activity drain takes it
    /// every five seconds, usually for milliseconds, so an action someone started waits that out
    /// instead of failing as busy. Scheduled work keeps <see cref="TryAcquire"/> and never waits.
    /// </summary>
    internal async Task<CrossProcessFileLock?> AcquireInteractiveAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + InteractiveWait;
        while (true)
        {
            var held = TryAcquire();
            if (held is not null || DateTime.UtcNow >= deadline)
                return held;
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }
}
