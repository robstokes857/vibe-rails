using VibeRails.DTOs;

namespace VibeRails.Data.Sqlite;

public sealed partial class LaunchStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<SessionLaunchReference>> GetSessionLaunchesAsync(string sessionId, CancellationToken ct = default)
    {
        using var db = Open();
        using var cmd = Command(db, $"SELECT {RunColumns} FROM Runs WHERE SessionId=$session ORDER BY Sequence;",
            null, ("$session", sessionId));
        using var reader = await cmd.ExecuteReaderAsync(ct);
        List<SessionLaunchReference> result = [];
        while (await reader.ReadAsync(ct))
        {
            var run = ReadRun(reader);
            var snapshot = run.Snapshot;
            var context = snapshot.Context;
            result.Add(new("launch", run.Id, sessionId, run.DefinitionType, run.DefinitionId,
                snapshot.Preset?.Name ?? snapshot.Action!.Name, context.TriggerKind, context.OccurrenceId,
                snapshot.Preset?.Purpose)
            {
                // Runs.SessionId is the only recording a launch run links.
                Relationships = ["main"],
                DefinitionRevision = snapshot.Revision,
                BindingId = context.BindingId,
                SessionOrigin = context.SessionOrigin,
                BoardId = context.BoardId,
                CardId = context.CardId,
                LaneEntryId = context.LaneEntryId,
                SourceRunId = run.SourceRunId,
                BaseCommit = context.RuleViolation?.BaseCommit,
                StagedTree = context.RuleViolation?.StagedTree
            });
        }
        return result;
    }
}
