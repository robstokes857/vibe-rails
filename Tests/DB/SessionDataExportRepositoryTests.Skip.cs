using VibeRails.DB;
using Xunit;

namespace Tests.DB;

/// <summary>
/// VIBE-388: the automatic upload stamps ExportSkippedUTC on Automation noise instead of sending
/// it. A stamped session leaves the ordinary queue and stops holding a spool, but an explicit
/// share still uploads it.
/// </summary>
public sealed partial class SessionDataExportRepositoryTests
{
    [Fact]
    public async Task TheOrdinaryQueueCarriesWhereTheSessionStartedAndPassesOverSkippedSessions()
    {
        var ct = TestContext.Current.CancellationToken;
        var repository = new Repository(_connectionString);
        Assert.True(await ColumnExistsAsync(_connectionString, "Sessions", "ExportSkippedUTC"));
        Assert.True(await IndexExistsAsync(_connectionString, "idx_sessions_retention_skipped"));
        var cutoff = Utc(2026, 9, 3, 12, 0, 0);
        var action = await EndedSessionAsync(repository, "Shell", SessionStart.Automation, cutoff.AddMinutes(-30));
        var picked = await EndedSessionAsync(repository, "Claude", SessionStart.TerminalCli, cutoff.AddMinutes(-20));
        var legacy = await EndedSessionAsync(repository, "Codex", null, cutoff.AddMinutes(-10));

        var head = await repository.GetOldestUnexportedSessionAsync(cutoff, cutoff, ct);
        Assert.Equal(new UnexportedSessionRefShape(action, "automation", "Shell"), Shape(head));

        Assert.True(await repository.MarkSessionExportSkippedAsync(action, cutoff, ct));
        Assert.False(await repository.MarkSessionExportSkippedAsync(action, cutoff.AddMinutes(1), ct));
        Assert.Equal(cutoff.ToString("O"), await ScalarAsync<string>(_connectionString,
            "SELECT ExportSkippedUTC FROM Sessions WHERE Id=$id", ("$id", action)));
        Assert.Equal(1L, await ScalarAsync<long>(_connectionString,
            "SELECT COUNT(*) FROM Sessions WHERE Id=$id AND ExportedUTC IS NULL", ("$id", action)));

        Assert.Equal(new UnexportedSessionRefShape(picked, "terminal_cli", "Claude"),
            Shape(await repository.GetOldestUnexportedSessionAsync(cutoff, cutoff, ct)));
        Assert.True(await repository.MarkSessionExportedAsync(picked, cutoff, null, null, ct));
        // An exported session is never stamped afterwards.
        Assert.False(await repository.MarkSessionExportSkippedAsync(picked, cutoff, ct));

        // A session from before VIBE-51 has no recorded start.
        Assert.Equal(new UnexportedSessionRefShape(legacy, null, "Codex"),
            Shape(await repository.GetOldestUnexportedSessionAsync(cutoff, cutoff, ct)));
    }

    [Fact]
    public async Task ALiveSessionIsNeverStamped()
    {
        var ct = TestContext.Current.CancellationToken;
        var repository = new Repository(_connectionString);
        var live = Guid.NewGuid().ToString("D");
        await repository.CreateSessionAsync(live, "Shell", null, _root, Environment.ProcessId, start: SessionStart.Automation);

        Assert.False(await repository.MarkSessionExportSkippedAsync(live, DateTime.UtcNow, ct));
    }

    [Fact]
    public async Task ASkippedSessionDropsItsSpoolButAShareStillUploadsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var repository = new Repository(_connectionString);
        var now = Utc(2026, 9, 3, 12, 0, 0);
        var id = await EndedSessionAsync(repository, "Codex", SessionStart.Automation, now.AddMinutes(-5));
        Assert.True(await repository.SessionAwaitsExportAsync(id, ct));
        Assert.True(await repository.CanExportSessionToKeyAsync(id, ["key-a"], ct));

        Assert.True(await repository.MarkSessionExportSkippedAsync(id, now, ct));
        Assert.False(await repository.SessionAwaitsExportAsync(id, ct));
        Assert.False(await repository.CanExportSessionToKeyAsync(id, ["key-a"], ct));

        Assert.True(await repository.QueueSessionShareUploadAsync(id, "key-a", now, ct));
        Assert.Equal(id, (await repository.GetNextSharedSessionAsync(["key-a"], now, ct))?.SessionId);
        Assert.True(await repository.SessionAwaitsExportAsync(id, ct));
        Assert.True(await repository.CanExportSessionToKeyAsync(id, ["key-a"], ct));
        Assert.True(await repository.AcknowledgeSessionExportAsync(["key-a"], id, now, "included", 3, ct));
        Assert.Null(await repository.GetNextSharedSessionAsync(["key-a"], now, ct));
        Assert.Null(await repository.GetOldestUnexportedSessionAsync(now, now, ct));
    }

    private sealed record UnexportedSessionRefShape(string SessionId, string? StartSource, string? Cli);

    private static UnexportedSessionRefShape? Shape(VibeRails.DTOs.UnexportedSessionRef? selected) =>
        selected is null ? null : new(selected.SessionId, selected.StartSource, selected.Cli);

    private async Task<string> EndedSessionAsync(Repository repository, string cli, SessionStart? start, DateTime endedUtc)
    {
        var id = Guid.NewGuid().ToString("D");
        await repository.CreateSessionAsync(id, cli, null, _root, Environment.ProcessId, start: start);
        await repository.CompleteSessionAsync(id, 0);
        await ExecuteAsync(_connectionString, "UPDATE Sessions SET EndedUTC=$ended WHERE Id=$id",
            ("$ended", endedUtc.ToString("O")), ("$id", id));
        return id;
    }
}
