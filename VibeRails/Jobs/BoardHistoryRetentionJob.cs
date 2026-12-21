using VibeRails.Services;
using VibeRails.Services.Board;
using VibeRails.Services.Board.Sync;

namespace VibeRails.Jobs;

/// <summary>Bounded maintenance of local Board history while a root backend is open.</summary>
public sealed class BoardHistoryRetentionJob(ILogger<BoardHistoryRetentionJob> logger,
    ISystemResourceService resources, IBoardStore boards, BoardSyncLock syncLock) : JobBase(logger, resources)
{
    private BoardHistoryCursor _cursor;
    protected override TimeSpan Interval => TimeSpan.FromMinutes(5);
    protected override TimeSpan NextDelay => _cursor == default ? Interval : TimeSpan.FromSeconds(2);

    protected override async Task ExecuteJob(CancellationToken cancellationToken)
    {
        // A destination switch, rebuild or pull may span several commits. Yield to it.
        using var lease = syncLock.TryAcquire();
        if (lease is null) return;
        var pass = await boards.PruneHistoryAsync(_cursor, cancellationToken);
        _cursor = pass.Next;
        if (pass.Layouts + pass.Changes > 0)
            Serilog.Log.Information("[BoardHistory] Removed {Layouts} layout events and compacted {Changes} superseded edits",
                pass.Layouts, pass.Changes);
    }
}
