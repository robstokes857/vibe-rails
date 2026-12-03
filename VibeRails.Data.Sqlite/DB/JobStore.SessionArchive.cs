using System.Globalization;
using VibeRails.DTOs;

namespace VibeRails.DB;

public sealed partial class JobStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<SessionLaunchReference>> GetSessionLaunchesAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // Keep removed history: its recording and run remain stored. Each branch uses its session
        // index; UNION deduplicates runs linked through more than one relationship. The three
        // relationship flags follow RunColumns so ReadRun keeps its leading ordinals. Built here,
        // not in a static field: initializer order across partial files is unspecified.
        command.CommandText = $"""
            SELECT {string.Join(", ", RunColumns.Select(column => "r." + column))},
                   r.SessionId IS $session, r.TerminalSessionId IS $session,
                   EXISTS (SELECT 1 FROM JobRunActions a WHERE a.RunId = r.Id AND a.SessionId = $session)
            FROM JobRuns r
            WHERE r.Id IN (
                SELECT Id FROM JobRuns WHERE SessionId=$session
                UNION SELECT Id FROM JobRuns WHERE TerminalSessionId=$session
                UNION SELECT RunId FROM JobRunActions WHERE SessionId=$session)
            ORDER BY r.QueuedUTC, r.Id;
            """;
        command.Parameters.AddWithValue("$session", sessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        List<SessionLaunchReference> result = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            var run = ReadRun(reader);
            var review = run.ReviewLaunch?.Resolution;
            List<string> relationships = [];
            if (reader.GetInt64(RunColumns.Length) != 0) relationships.Add("main");
            if (reader.GetInt64(RunColumns.Length + 1) != 0) relationships.Add("terminal");
            if (reader.GetInt64(RunColumns.Length + 2) != 0) relationships.Add("action");
            result.Add(new("job", run.Id, sessionId, "job", run.JobId.ToString(CultureInfo.InvariantCulture),
                run.JobName, run.TriggerKind.ToString(), run.TriggerKey, run.Purpose)
            {
                Relationships = relationships,
                // Same card identity the store uses for retries: the review snapshot, else the
                // card recorded in a lane/Board-card trigger key. Never the card's latest run.
                CardKey = review?.CardKey ?? JobBoardContext.GetCardKey(run.TriggerKind, run.TriggerKey),
                SourceSessionId = review?.Source.SessionId,
                BaseCommit = review?.BaseCommit,
                HeadCommit = review?.HeadCommit
            });
        }
        return result;
    }
}
