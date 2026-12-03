using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Serilog;
using VibeRails.DTOs;
using VibeRails.Data.Sqlite;
using VibeRails.Services;
using VibeRails.Services.Jobs;
using VibeRails.Services.Board;

namespace VibeRails.DB;

public sealed partial class JobStore : IJobStore
{
    private readonly string _connectionString;
    private readonly IBoardStore? _boards;
    private readonly IReviewRunSnapshotFactory? _reviewSnapshots;

    public JobStore(string connectionString, IBoardStore? boards = null, IReviewRunSnapshotFactory? reviewSnapshots = null)
    {
        _connectionString = connectionString;
        _boards = boards;
        _reviewSnapshots = reviewSnapshots;
        EnsureSchema();
    }

    public async Task<IReadOnlyList<JobDefinitionRecord>> GetJobsAsync(
        string? projectPath = null,
        bool includeDeleted = false,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var jobs = new List<JobDefinitionRecord>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = JobSelectSql + "\n" + $"""
                WHERE ($includeDeleted = 1 OR j.DeletedUTC IS NULL)
                  AND ($projectPath IS NULL OR j.ProjectPath = $projectPath{ProjectPathCollation})
                ORDER BY j.Enabled DESC, j.UpdatedUTC DESC, j.Id DESC;
                """;
            command.Parameters.AddWithValue("$includeDeleted", includeDeleted ? 1 : 0);
            command.Parameters.AddWithValue("$projectPath", projectPath is null ? DBNull.Value : NormalizeProjectPath(projectPath));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                jobs.Add(ReadJob(reader));
        }

        var triggersByJob = await ReadTriggersForJobsAsync(connection, projectPath, includeDeleted, cancellationToken);
        var actionsByJob = await ReadActionsForJobsAsync(connection, projectPath, includeDeleted, cancellationToken);
        for (var index = 0; index < jobs.Count; index++)
        {
            IReadOnlyList<JobTriggerDto> triggers = triggersByJob.TryGetValue(jobs[index].Id, out var jobTriggers) ? jobTriggers : [];
            IReadOnlyList<JobActionRecord> actions = actionsByJob.TryGetValue(jobs[index].Id, out var jobActions) ? jobActions : [];
            jobs[index] = jobs[index] with { Triggers = triggers, Actions = actions };
        }
        return jobs;
    }

    public async Task<JobDefinitionRecord?> GetJobAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        JobDefinitionRecord? job;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = JobSelectSql + " WHERE j.Id = $id LIMIT 1;";
            command.Parameters.AddWithValue("$id", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            job = await reader.ReadAsync(cancellationToken) ? ReadJob(reader) : null;
        }
        return job is null
            ? null
            : job with
            {
                Triggers = await ReadTriggersAsync(connection, job.Id, cancellationToken),
                Actions = await ReadActionsAsync(connection, job.Id, cancellationToken)
            };
    }

    public async Task<JobDefinitionRecord> CreateJobAsync(CreateJobRequest request, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO Jobs
                (Name, ProjectPath, EnvironmentId, TimeoutMinutes, Enabled, CreatedUTC, UpdatedUTC, LaunchMinimized,
                 ImportedFromJobId, LaunchInTerminalTab, Description)
            VALUES
                ($name, $projectPath, $environmentId, $timeoutMinutes, $enabled, $now, $now, $launchMinimized,
                 $importedFromJobId, $launchInTerminalTab, $description)
            RETURNING Id;
            """;
        BindJob(
            command,
            request.Name,
            request.ProjectPath,
            request.EnvironmentId,
            request.TimeoutMinutes,
            request.Enabled,
            request.LaunchMinimized,
            now);
        command.Parameters.AddWithValue("$description", (object?)request.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("$launchInTerminalTab", request.LaunchInTerminalTab == true ? 1 : 0);
        // Provenance is written once at creation; UpdateJobAsync never touches it.
        command.Parameters.AddWithValue(
            "$importedFromJobId",
            request.ImportedFromJobId is null ? DBNull.Value : request.ImportedFromJobId.Value);
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        await ReplaceTriggersAsync(connection, transaction, id, request.Triggers, now, cancellationToken);
        await ReplaceActionsAsync(
            connection,
            transaction,
            id,
            request.EnvironmentId,
            request.Actions,
            now,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (await GetJobAsync(id, cancellationToken))!;
    }

    public async Task<JobDefinitionRecord?> UpdateJobAsync(long id, UpdateJobRequest request, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE Jobs SET
                Name = $name, Description = COALESCE($description, Description), ProjectPath = $projectPath, EnvironmentId = $environmentId,
                TimeoutMinutes = $timeoutMinutes, Enabled = $enabled,
                LaunchMinimized = $launchMinimized, LaunchInTerminalTab = COALESCE($launchInTerminalTab, LaunchInTerminalTab), UpdatedUTC = $now
            WHERE Id = $id AND DeletedUTC IS NULL;
            """;
        BindJob(
            command,
            request.Name,
            request.ProjectPath,
            request.EnvironmentId,
            request.TimeoutMinutes,
            request.Enabled,
            request.LaunchMinimized,
            now);
        command.Parameters.AddWithValue("$description", (object?)request.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("$launchInTerminalTab", request.LaunchInTerminalTab is null ? DBNull.Value : request.LaunchInTerminalTab.Value ? 1 : 0);
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await ReplaceTriggersAsync(connection, transaction, id, request.Triggers, now, cancellationToken);
        await ReplaceActionsAsync(
            connection,
            transaction,
            id,
            request.EnvironmentId,
            request.Actions,
            now,
            cancellationToken);
        if (!request.Enabled)
            await CancelQueuedRunsAsync(connection, transaction, id, "Automation disabled before the run started.", now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetJobAsync(id, cancellationToken);
    }

    public async Task<bool> SoftDeleteJobAsync(long id, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        int changed;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE Jobs SET Enabled = 0, DeletedUTC = $now, UpdatedUTC = $now WHERE Id = $id AND DeletedUTC IS NULL;";
            command.Parameters.AddWithValue("$now", ToDb(now));
            command.Parameters.AddWithValue("$id", id);
            changed = await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (changed > 0)
            await CancelQueuedRunsAsync(connection, transaction, id, "Automation deleted before the run started.", now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (changed == 0 || _boards is null) return changed > 0;
        // Lane selections live in board.db and commit separately, like every Board handoff. The
        // Automation is already deleted, so neither a locked, damaged or newer board.db nor a
        // cancelled request may turn this into a failed delete. Lane settings hide whatever this
        // misses, and the lane's next save drops it.
        try
        {
            await _boards.RemoveJobFromLanesAsync(id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Jobs] Automation {JobId} was deleted but its lane selections were not unlinked; lane settings hide them until the lane is saved.", id);
        }
        return true;
    }

    public async Task<int> CountJobsForEnvironmentAsync(int environmentId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(DISTINCT j.Id)
            FROM Jobs j
            LEFT JOIN JobActions a ON a.JobId = j.Id
            WHERE j.DeletedUTC IS NULL
              AND (j.EnvironmentId = $id OR a.EnvironmentId = $id);
            """;
        command.Parameters.AddWithValue("$id", environmentId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    public async Task<bool> TryDeleteEnvironmentIfUnusedAsync(
        int environmentId,
        Action stageFilesystemDeletion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stageFilesystemDeletion);

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        try
        {
            await using (var eligibility = connection.CreateCommand())
            {
                eligibility.Transaction = transaction;
                eligibility.CommandText = """
                    SELECT EXISTS (
                        SELECT 1 FROM Environments e
                        WHERE e.Id = $id
                          AND NOT EXISTS (
                              SELECT 1
                              FROM Jobs j
                              LEFT JOIN JobActions a ON a.JobId = j.Id
                              WHERE j.DeletedUTC IS NULL
                                AND (j.EnvironmentId = e.Id OR a.EnvironmentId = e.Id))
                    );
                    """;
                eligibility.Parameters.AddWithValue("$id", environmentId);
                var canDelete = Convert.ToInt32(await eligibility.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0;
                if (!canDelete)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return false;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            stageFilesystemDeletion();

            await using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM Environments WHERE Id = $id;";
                delete.Parameters.AddWithValue("$id", environmentId);
                if (await delete.ExecuteNonQueryAsync(CancellationToken.None) != 1)
                    throw new InvalidOperationException($"Environment {environmentId} changed during its guarded deletion.");
            }

            await transaction.CommitAsync(CancellationToken.None);
            return true;
        }
        catch (Exception deleteException)
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch (Exception rollbackException)
            {
                throw new EnvironmentDeleteRollbackException(environmentId, deleteException, rollbackException);
            }
            throw;
        }
    }

    public async Task<int> CountEnabledJobsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Jobs WHERE Enabled = 1 AND DeletedUTC IS NULL;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Atomically acquires the single scheduler lease, or renews it when this instance already owns
    /// it. A different owner may take over only after the stored UTC expiry has passed. A transient
    /// lock is retried: one lost busy_timeout used to fail the whole scheduler cycle, or drop the
    /// lease in the middle of a launch batch.
    /// </summary>
    public async Task<bool> TryAcquireOrRenewSchedulerLeaseAsync(
        string ownerId,
        DateTime nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
            throw new ArgumentException("A scheduler lease owner is required.", nameof(ownerId));
        if (leaseDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(leaseDuration), "The scheduler lease duration must be positive.");

        nowUtc = nowUtc.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)
            : nowUtc.ToUniversalTime();
        var expiresUtc = nowUtc.Add(leaseDuration);

        return await SqliteTransientLock.RetryAsync(async attemptToken =>
        {
            await using var connection = await OpenAsync(attemptToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO JobSchedulerLease (LeaseName, OwnerId, ExpiresUTC)
                VALUES ($leaseName, $ownerId, $expiresUtc)
                ON CONFLICT(LeaseName) DO UPDATE SET
                    OwnerId = excluded.OwnerId,
                    ExpiresUTC = excluded.ExpiresUTC
                WHERE JobSchedulerLease.OwnerId = excluded.OwnerId
                   OR JobSchedulerLease.ExpiresUTC <= $nowUtc;
                """;
            command.Parameters.AddWithValue("$leaseName", SchedulerLeaseName);
            command.Parameters.AddWithValue("$ownerId", ownerId);
            command.Parameters.AddWithValue("$nowUtc", ToDb(nowUtc));
            command.Parameters.AddWithValue("$expiresUtc", ToDb(expiresUtc));
            return await command.ExecuteNonQueryAsync(attemptToken) > 0;
        }, cancellationToken);
    }

    /// <summary>
    /// Releases the scheduler lease only when it is still owned by the caller. A stale owner cannot
    /// delete a lease that another VibeRails instance acquired after expiry.
    /// </summary>
    public async Task<bool> ReleaseSchedulerLeaseAsync(
        string ownerId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
            throw new ArgumentException("A scheduler lease owner is required.", nameof(ownerId));

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM JobSchedulerLease
            WHERE LeaseName = $leaseName AND OwnerId = $ownerId;
            """;
        command.Parameters.AddWithValue("$leaseName", SchedulerLeaseName);
        command.Parameters.AddWithValue("$ownerId", ownerId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public Task<string?> EnqueueManualRunAsync(long jobId, CancellationToken cancellationToken = default) =>
        EnqueueJobRunAsync(jobId, JobTriggerKind.Manual, $"manual:{Guid.NewGuid():N}", requireEnabled: false, cancellationToken);

    public Task<string?> EnqueueRetryAsync(string runId, CancellationToken cancellationToken = default) =>
        EnqueueRetryCoreAsync(runId, null, cancellationToken);

    private async Task<string?> EnqueueRetryCoreAsync(string runId, BoardLaneAutomationEvent? laneEntry, CancellationToken cancellationToken)
    {
        // Retry the definition that actually ran, not whatever the editor contains now. This keeps
        // script path/runtime/hash and action order truthful while preserving the original run and
        // its terminal recording.
        var retryId = Guid.NewGuid().ToString("N");
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);

        var triggerKey = $"retry:{runId}:{Guid.NewGuid():N}";
        string? laneRetry = null;
        await using (var readSource = connection.CreateCommand())
        {
            readSource.Transaction = transaction;
            readSource.CommandText = RunSelectSql + " WHERE r.Id = $sourceId;";
            readSource.Parameters.AddWithValue("$sourceId", runId);
            await using var reader = await readSource.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var source = ReadRun(reader);
                if (laneEntry is not null && (source.JobId != laneEntry.JobId
                    || !string.Equals(NormalizeProjectPath(source.ProjectPath), NormalizeProjectPath(laneEntry.ProjectPath), BoardPaths.ProjectPathComparison))) return null;
                var cardKey = source.ReviewLaunch?.Resolution.CardKey ?? JobBoardContext.GetCardKey(source.TriggerKind, source.TriggerKey);
                if (source.Purpose == "code_review" && cardKey is not null)
                    triggerKey = $"{JobBoardContext.ReviewRetryPrefix}{cardKey}:{triggerKey}";
                else if (JobBoardContext.GetLaneTriggerKey(source.TriggerKind, source.TriggerKey) is { } laneTrigger)
                    laneRetry = laneTrigger;
            }
        }

        if (laneEntry is not null)
        {
            if (!await CanRerunLaneAsync(laneEntry, runId, cancellationToken)) return null;
            triggerKey = LaneRerunTrigger(laneEntry);
            laneRetry = null;
        }
        if (laneRetry is not null)
        {
            await using var worker = connection.CreateCommand();
            worker.Transaction = transaction;
            worker.CommandText = "SELECT EXISTS (SELECT 1 FROM JobRunActions WHERE RunId = $source AND Kind = 0);";
            worker.Parameters.AddWithValue("$source", runId);
            if (Convert.ToInt64(await worker.ExecuteScalarAsync(cancellationToken)) == 0)
            {
                var lane = laneRetry.Split(':');
                triggerKey = $"{JobBoardContext.LaneRetryPrefix}{lane[1]}:lane:{lane[2]}:{lane[3]}:{triggerKey}";
            }
        }

        await using (var insertRun = connection.CreateCommand())
        {
            insertRun.Transaction = transaction;
            insertRun.CommandText = $"""
                INSERT INTO JobRuns
                    (Id, JobId, TriggerKind, TriggerKey, Status, JobName, ProjectPath, Llm,
                     EnvironmentId, EnvironmentName, TimeoutMinutes, QueuedUTC, LaunchMinimized, LaunchInTerminalTab, Purpose, ReviewLaunchJson)
                SELECT $retryId, source.JobId, $manual, $triggerKey, $queued, source.JobName,
                       source.ProjectPath, source.Llm, source.EnvironmentId,
                       source.EnvironmentName, source.TimeoutMinutes, $queuedUtc,
                       source.LaunchMinimized, $terminalTab, source.Purpose, source.ReviewLaunchJson
                FROM JobRuns source
                JOIN Jobs job ON job.Id = source.JobId AND job.DeletedUTC IS NULL
                WHERE source.Id = $sourceId AND source.DeletedUTC IS NULL
                  AND ($terminalTab = 0 OR (job.Enabled = 1 AND job.ProjectPath = $project{ProjectPathCollation}))
                  AND source.Status NOT IN ($queued, $running)
                  AND NOT EXISTS (
                      SELECT 1 FROM JobRuns active
                      WHERE active.JobId = source.JobId AND active.Status IN ($queued, $running));
                """;
            insertRun.Parameters.AddWithValue("$retryId", retryId);
            insertRun.Parameters.AddWithValue("$sourceId", runId);
            insertRun.Parameters.AddWithValue("$manual", (int)JobTriggerKind.Manual);
            insertRun.Parameters.AddWithValue("$triggerKey", triggerKey);
            insertRun.Parameters.AddWithValue("$terminalTab", laneEntry is not null ? 1 : 0);
            insertRun.Parameters.AddWithValue("$project", laneEntry is null ? "" : NormalizeProjectPath(laneEntry.ProjectPath));
            insertRun.Parameters.AddWithValue("$queued", (int)JobRunStatus.Queued);
            insertRun.Parameters.AddWithValue("$running", (int)JobRunStatus.Running);
            insertRun.Parameters.AddWithValue("$queuedUtc", ToDb(DateTime.UtcNow));
            if (await insertRun.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }
        }

        await using (var copyActions = connection.CreateCommand())
        {
            copyActions.Transaction = transaction;
            copyActions.CommandText = """
                INSERT INTO JobRunActions
                    (Id, RunId, SourceActionId, Position, Kind, Status, EnvironmentId,
                     EnvironmentName, Llm, ScriptPath, ScriptRuntime, ArgumentsJson,
                     WorkingDirectory, TimeoutSeconds, ApprovedHash)
                SELECT lower(hex(randomblob(16))), $retryId, SourceActionId, Position, Kind,
                       $pending, EnvironmentId, EnvironmentName, Llm, ScriptPath, ScriptRuntime,
                       ArgumentsJson, WorkingDirectory, TimeoutSeconds, ApprovedHash
                FROM JobRunActions
                WHERE RunId = $sourceId
                ORDER BY Position;
                """;
            copyActions.Parameters.AddWithValue("$retryId", retryId);
            copyActions.Parameters.AddWithValue("$sourceId", runId);
            copyActions.Parameters.AddWithValue("$pending", (int)JobRunActionStatus.Pending);
            await copyActions.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return retryId;
    }

    public async Task<IReadOnlyList<string>> EnqueueEventRunsAsync(
        string projectPath,
        JobTriggerKind kind,
        string eventKey,
        CancellationToken cancellationToken = default)
    {
        if (kind is not (JobTriggerKind.Commit or JobTriggerKind.PreCommit))
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only Commit and PreCommit event runs are supported.");

        await using var connection = await OpenAsync(cancellationToken);
        var jobIds = new List<long>();
        await using (var query = connection.CreateCommand())
        {
            query.CommandText = $"""
                SELECT j.Id
                FROM Jobs j
                JOIN JobTriggers t ON t.JobId = j.Id AND t.Kind = $kind
                WHERE j.Enabled = 1 AND j.DeletedUTC IS NULL AND j.ProjectPath = $projectPath{ProjectPathCollation};
                """;
            query.Parameters.AddWithValue("$kind", (int)kind);
            query.Parameters.AddWithValue("$projectPath", NormalizeProjectPath(projectPath));
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                jobIds.Add(reader.GetInt64(0));
        }

        var runIds = new List<string>(jobIds.Count);
        foreach (var jobId in jobIds)
        {
            var prefix = kind == JobTriggerKind.PreCommit ? "precommit" : "commit";
            var runId = await EnqueueJobRunAsync(jobId, kind, $"{prefix}:{jobId}:{eventKey}", requireEnabled: true, cancellationToken);
            if (runId != null)
                runIds.Add(runId);
        }
        return runIds;
    }

    public async Task<IReadOnlyList<string>> EnqueueDueSchedulesAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        nowUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        await using var connection = await OpenAsync(cancellationToken);
        var due = new List<(long JobId, long TriggerId, DateTime ScheduledUtc, JobTriggerRequest Trigger)>();
        await using (var query = connection.CreateCommand())
        {
            query.CommandText = """
                SELECT j.Id, t.Id, t.NextRunUTC, t.ScheduleKind, t.IntervalMinutes,
                       t.LocalTime, t.DaysOfWeekMask, t.TimeZoneId
                FROM Jobs j
                JOIN JobTriggers t ON t.JobId = j.Id
                WHERE j.Enabled = 1 AND j.DeletedUTC IS NULL
                  AND t.Kind = $schedule AND t.NextRunUTC IS NOT NULL AND t.NextRunUTC <= $now
                ORDER BY t.NextRunUTC, t.Id;
                """;
            query.Parameters.AddWithValue("$schedule", (int)JobTriggerKind.Schedule);
            query.Parameters.AddWithValue("$now", ToDb(nowUtc));
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                due.Add((
                    reader.GetInt64(0),
                    reader.GetInt64(1),
                    ParseDb(reader.GetString(2)),
                    new JobTriggerRequest(
                        JobTriggerKind.Schedule,
                        (JobScheduleKind)reader.GetInt32(3),
                        reader.IsDBNull(4) ? null : reader.GetInt32(4),
                        reader.IsDBNull(5) ? null : reader.GetString(5),
                        reader.GetInt32(6),
                        reader.IsDBNull(7) ? null : reader.GetString(7))));
            }
        }

        // The existing root scheduler drains settled Board transitions in the same cycle. This
        // also works when a separate stdio/older host performed the move; no UI timer is involved.
        var runIds = await EnqueueDueBoardRunsAsync(connection, nowUtc, cancellationToken);
        foreach (var item in due)
        {
            DateTime next;
            try
            {
                next = JobScheduleCalculator.ComputeNext(item.Trigger, nowUtc);
            }
            catch
            {
                // Unresolvable schedule (e.g. a dropped time zone): clear NextRunUTC so it stops being
                // due instead of throwing on every tick. A later job edit recomputes it.
                await using var disable = connection.CreateCommand();
                disable.CommandText = "UPDATE JobTriggers SET LastRunUTC = NextRunUTC, NextRunUTC = NULL WHERE Id = $id AND NextRunUTC = $expected;";
                disable.Parameters.AddWithValue("$id", item.TriggerId);
                disable.Parameters.AddWithValue("$expected", ToDb(item.ScheduledUtc));
                await disable.ExecuteNonQueryAsync(cancellationToken);
                continue;
            }

            var reviewLaunch = await PrepareReviewAsync(item.JobId, null, cancellationToken);
            await using var transaction = connection.BeginTransaction(deferred: false);
            await using var advance = connection.CreateCommand();
            advance.Transaction = transaction;
            advance.CommandText = "UPDATE JobTriggers SET LastRunUTC = NextRunUTC, NextRunUTC = $next WHERE Id = $id AND NextRunUTC = $expected;";
            advance.Parameters.AddWithValue("$next", ToDb(next));
            advance.Parameters.AddWithValue("$id", item.TriggerId);
            advance.Parameters.AddWithValue("$expected", ToDb(item.ScheduledUtc));
            if (await advance.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                continue;
            }

            var runId = await InsertRunAsync(connection, transaction, item.JobId, JobTriggerKind.Schedule,
                $"schedule:{item.TriggerId}:{ToDb(item.ScheduledUtc)}", requireEnabled: true, cancellationToken, reviewLaunch: reviewLaunch);
            await transaction.CommitAsync(cancellationToken);
            if (runId != null)
                runIds.Add(runId);
        }
        return runIds;
    }

    public async Task<IReadOnlyList<JobRunRecord>> GetRunsAsync(long? jobId = null, int limit = 100, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var results = new List<JobRunRecord>();
        await using var command = connection.CreateCommand();
        command.CommandText = RunSelectSql + "\n" + """
            WHERE r.DeletedUTC IS NULL
              AND ($jobId IS NULL OR r.JobId = $jobId)
            ORDER BY r.QueuedUTC DESC, r.Id DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$jobId", jobId is null ? DBNull.Value : jobId.Value);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) results.Add(ReadRun(reader));
        return results;
    }

    /// <summary>
    /// Returns one stable, bounded page for a single Automation together with the visible total.
    /// The count and page read share a transaction so a concurrently queued run cannot make the
    /// metadata disagree with the rows in the same response. It is a deferred (read) transaction:
    /// a WAL read snapshot is enough for that, and this polls every few seconds while the Jobs
    /// page is open, so it must not take the write lock.
    /// </summary>
    public async Task<JobRunPageRecord> GetRunsPageAsync(
        long jobId,
        int page = 1,
        int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        var normalizedPage = Math.Max(1, page);
        var normalizedPageSize = Math.Clamp(pageSize, 1, 100);

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: true);

        int totalRuns;
        await using (var countCommand = connection.CreateCommand())
        {
            countCommand.Transaction = transaction;
            countCommand.CommandText = "SELECT COUNT(*) FROM JobRuns WHERE JobId = $jobId AND DeletedUTC IS NULL;";
            countCommand.Parameters.AddWithValue("$jobId", jobId);
            totalRuns = Convert.ToInt32(
                await countCommand.ExecuteScalarAsync(cancellationToken),
                CultureInfo.InvariantCulture);
        }

        var totalPages = Math.Max(1, (totalRuns + normalizedPageSize - 1) / normalizedPageSize);
        normalizedPage = Math.Min(normalizedPage, totalPages);
        var offset = (long)(normalizedPage - 1) * normalizedPageSize;
        var results = new List<JobRunRecord>(Math.Min(normalizedPageSize, totalRuns));

        await using (var pageCommand = connection.CreateCommand())
        {
            pageCommand.Transaction = transaction;
            pageCommand.CommandText = RunSelectSql + "\n" + """
                WHERE r.JobId = $jobId AND r.DeletedUTC IS NULL
                ORDER BY r.QueuedUTC DESC, r.Id DESC
                LIMIT $pageSize OFFSET $offset;
                """;
            pageCommand.Parameters.AddWithValue("$jobId", jobId);
            pageCommand.Parameters.AddWithValue("$pageSize", normalizedPageSize);
            pageCommand.Parameters.AddWithValue("$offset", offset);
            await using var reader = await pageCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                results.Add(ReadRun(reader));
        }

        await transaction.CommitAsync(cancellationToken);
        return new JobRunPageRecord(totalRuns, normalizedPage, normalizedPageSize, results);
    }

    public async Task<JobRunRecord?> GetRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        JobRunRecord? run;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = RunSelectSql + " WHERE r.Id = $id AND r.DeletedUTC IS NULL LIMIT 1;";
            command.Parameters.AddWithValue("$id", runId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            run = await reader.ReadAsync(cancellationToken) ? ReadRun(reader) : null;
        }

        return run is null
            ? null
            : run with { Actions = await ReadRunActionsAsync(connection, runId, cancellationToken) };
    }

    /// <summary>
    /// One row per job: its newest run plus counts over the current project's visible history.
    /// Scoping happens inside the window input so the five-second UI poll never scans other
    /// repositories' lifetime history.
    /// The projection is built from <see cref="RunColumns"/> so <see cref="ReadRun"/> can read the
    /// leading ordinals and the two aggregates follow at a computed offset.
    /// </summary>
    public async Task<IReadOnlyList<JobRunSummaryRecord>> GetRunSummariesAsync(
        string projectPath,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var results = new List<JobRunSummaryRecord>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {RunColumnList}, TotalRuns, ActiveRuns
            FROM (
                SELECT r.*,
                       COUNT(*) OVER (PARTITION BY r.JobId) AS TotalRuns,
                       SUM(CASE WHEN r.Status IN (0, 1) THEN 1 ELSE 0 END)
                           OVER (PARTITION BY r.JobId) AS ActiveRuns,
                       ROW_NUMBER() OVER (
                           PARTITION BY r.JobId ORDER BY r.QueuedUTC DESC, r.Id DESC) AS Rn
                FROM JobRuns r
                WHERE r.DeletedUTC IS NULL
                  AND r.ProjectPath = $projectPath{ProjectPathCollation}
            )
            WHERE Rn = 1
            ORDER BY QueuedUTC DESC;
            """;
        command.Parameters.AddWithValue("$projectPath", NormalizeProjectPath(projectPath));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            // The two aggregates sit immediately after the run columns, so their ordinals follow
            // RunColumns rather than being hard-coded alongside a list that can grow.
            results.Add(new JobRunSummaryRecord(
                reader.GetInt32(RunColumns.Length),
                reader.GetInt32(RunColumns.Length + 1),
                ReadRun(reader)));
        }

        return results;
    }

    /// <summary>
    /// Hides completed run history without deleting its trigger key, recorded session, or logs.
    /// Keeping the JobRuns row preserves event idempotency. The retained session is released into
    /// Chat History so its terminal recording remains reachable after it leaves Automation history.
    /// Queued and Running rows are refused because an in-flight run must remain visible and linked.
    /// </summary>
    public async Task<(int Deleted, int Skipped)> SoftDeleteRunsAsync(
        IReadOnlyList<string> runIds,
        CancellationToken cancellationToken = default)
    {
        if (runIds.Count == 0) return (0, 0);
        if (runIds.Count > 100)
            throw new ArgumentOutOfRangeException(nameof(runIds), "At most 100 run ids may be removed at once.");

        var parameterNames = runIds.Select((_, index) => $"$id{index}").ToArray();
        var inClause = string.Join(", ", parameterNames);

        await using var connection = await OpenAsync(cancellationToken);
        var canReleaseSessions = SqliteSchema.HasColumn(connection, null, "Sessions", "JobRunId");
        await using var transaction = connection.BeginTransaction(deferred: false);

        int skipped;
        await using (var countCommand = connection.CreateCommand())
        {
            countCommand.Transaction = transaction;
            countCommand.CommandText =
                $"SELECT COUNT(*) FROM JobRuns WHERE Id IN ({inClause}) AND DeletedUTC IS NULL AND Status IN (0, 1);";
            for (var index = 0; index < runIds.Count; index++)
            {
                countCommand.Parameters.AddWithValue(parameterNames[index], runIds[index]);
            }

            skipped = Convert.ToInt32(await countCommand.ExecuteScalarAsync(cancellationToken));
        }

        var deletedUtc = ToDb(DateTime.UtcNow);
        int deleted;
        await using (var deleteCommand = connection.CreateCommand())
        {
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText =
                $"UPDATE JobRuns SET DeletedUTC = $deletedUtc WHERE Id IN ({inClause}) AND DeletedUTC IS NULL AND Status NOT IN (0, 1);";
            deleteCommand.Parameters.AddWithValue("$deletedUtc", deletedUtc);
            for (var index = 0; index < runIds.Count; index++)
            {
                deleteCommand.Parameters.AddWithValue(parameterNames[index], runIds[index]);
            }

            deleted = await deleteCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        if (deleted > 0 && canReleaseSessions)
        {
            await using var releaseCommand = connection.CreateCommand();
            releaseCommand.Transaction = transaction;
            releaseCommand.CommandText = $"""
                UPDATE Sessions
                SET JobRunId = NULL
                WHERE JobRunId IN (
                    SELECT Id FROM JobRuns
                    WHERE Id IN ({inClause}) AND DeletedUTC = $deletedUtc
                );
                """;
            releaseCommand.Parameters.AddWithValue("$deletedUtc", deletedUtc);
            for (var index = 0; index < runIds.Count; index++)
            {
                releaseCommand.Parameters.AddWithValue(parameterNames[index], runIds[index]);
            }
            await releaseCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return (deleted, skipped);
    }

    /// <summary>
    /// Queued runs whose terminal has not been spawned yet. A run stays Queued until the launched
    /// `vb --job-run` process claims it via <see cref="StartRunAsync"/>, so LaunchedUTC — not
    /// Status — is what stops a second tick from opening a second window for the same run.
    /// </summary>
    public async Task<IReadOnlyList<JobRunRecord>> GetLaunchableRunsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var results = new List<JobRunRecord>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = RunSelectSql + """
                 WHERE r.Status = $queued AND r.LaunchedUTC IS NULL AND r.CancelRequested = 0
                 ORDER BY r.QueuedUTC;
                """;
            command.Parameters.AddWithValue("$queued", (int)JobRunStatus.Queued);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) results.Add(ReadRun(reader));
        }

        for (var index = 0; index < results.Count; index++)
            results[index] = results[index] with { Actions = await ReadRunActionsAsync(connection, results[index].Id, cancellationToken) };
        return results;
    }

    /// <summary>
    /// Counts the open terminals and claims the right to spawn this run's terminal in one write
    /// transaction. BEGIN IMMEDIATE serialises the count against every other root's claim, so the
    /// machine-wide cap holds even though several roots now launch their own project's Board runs
    /// at the same moment (VIBE-2). The row claim is also the duplicate barrier between two roots
    /// looking at one queued run, whether during a stale lease handoff or two windows of one project.
    ///
    /// Open means Running, or Queued with <c>LaunchedUTC</c> set: a claimed run whose terminal is
    /// still starting owns its slot already, otherwise each tick could open another set on top of
    /// the ones spawned a moment ago. A claim that never starts is released by
    /// <see cref="FailStalledLaunchesAsync"/>. Unclaimed queued runs are never counted: that number
    /// would contain the runs this tick is about to launch and reach the cap with no window open.
    /// </summary>
    public async Task<JobLaunchClaim> TryClaimLaunchAsync(string runId, int maxOpenTerminals, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);

        int open;
        await using (var count = connection.CreateCommand())
        {
            count.Transaction = transaction;
            count.CommandText = """
                SELECT COUNT(*) FROM JobRuns
                WHERE Status = $running OR (Status = $queued AND LaunchedUTC IS NOT NULL);
                """;
            count.Parameters.AddWithValue("$running", (int)JobRunStatus.Running);
            count.Parameters.AddWithValue("$queued", (int)JobRunStatus.Queued);
            open = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }
        if (open >= maxOpenTerminals)
            return new JobLaunchClaim(JobLaunchClaimOutcome.CapReached, open);

        await using var claim = connection.CreateCommand();
        claim.Transaction = transaction;
        claim.CommandText = """
            UPDATE JobRuns SET LaunchedUTC = $now
            WHERE Id = $id AND Status = $queued AND LaunchedUTC IS NULL AND CancelRequested = 0;
            """;
        claim.Parameters.AddWithValue("$now", ToDb(DateTime.UtcNow));
        claim.Parameters.AddWithValue("$id", runId);
        claim.Parameters.AddWithValue("$queued", (int)JobRunStatus.Queued);
        var claimed = await claim.ExecuteNonQueryAsync(cancellationToken) > 0;
        await transaction.CommitAsync(cancellationToken);
        return claimed
            ? new JobLaunchClaim(JobLaunchClaimOutcome.Claimed, open + 1)
            : new JobLaunchClaim(JobLaunchClaimOutcome.NotLaunchable, open);
    }

    /// <summary>
    /// Upserts this root's presence row and sweeps rows other roots let expire. A Board run of a
    /// project with a live row waits for that project's own window instead of falling back to the
    /// lease holder's (VIBE-2).
    /// </summary>
    public async Task RecordProjectRootAsync(string ownerId, string projectPath, DateTime nowUtc, TimeSpan timeToLive, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
            throw new ArgumentException("A root owner id is required.", nameof(ownerId));
        if (string.IsNullOrWhiteSpace(projectPath))
            throw new ArgumentException("A project path is required.", nameof(projectPath));
        if (timeToLive <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeToLive), "The presence time to live must be positive.");
        nowUtc = nowUtc.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)
            : nowUtc.ToUniversalTime();

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM JobProjectRoots WHERE ExpiresUTC <= $nowUtc AND OwnerId <> $ownerId;
            INSERT INTO JobProjectRoots (OwnerId, ProjectPath, ExpiresUTC)
            VALUES ($ownerId, $projectPath, $expiresUtc)
            ON CONFLICT(OwnerId) DO UPDATE SET
                ProjectPath = excluded.ProjectPath,
                ExpiresUTC = excluded.ExpiresUTC;
            """;
        command.Parameters.AddWithValue("$ownerId", ownerId);
        command.Parameters.AddWithValue("$projectPath", NormalizeProjectPath(projectPath));
        command.Parameters.AddWithValue("$nowUtc", ToDb(nowUtc));
        command.Parameters.AddWithValue("$expiresUtc", ToDb(nowUtc.Add(timeToLive)));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ReleaseProjectRootAsync(string ownerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
            throw new ArgumentException("A root owner id is required.", nameof(ownerId));

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM JobProjectRoots WHERE OwnerId = $ownerId;";
        command.Parameters.AddWithValue("$ownerId", ownerId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetOpenProjectRootsAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT ProjectPath FROM JobProjectRoots WHERE ExpiresUTC > $nowUtc;";
        command.Parameters.AddWithValue("$nowUtc", ToDb(nowUtc));
        var results = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(reader.GetString(0));
        return results;
    }

    /// <summary>
    /// Fails runs whose terminal was spawned but never claimed the run. This is the detector for a
    /// launch that silently went nowhere. The cause is not known here: the child may have crashed
    /// before or during its claim, or never started at all (a native terminal launcher without an
    /// interactive desktop). A child that gives up on its claim records its own reason first through
    /// <see cref="FailUnclaimedRunAsync"/>, so this neutral text is what remains when it could not.
    /// </summary>
    public async Task<int> FailStalledLaunchesAsync(TimeSpan grace, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var now = DateTime.UtcNow;
        var error = string.Create(CultureInfo.InvariantCulture,
            $"The terminal was launched but never claimed the run within {grace.TotalMinutes:0.#} min. Check logs/vb-*.log for the child's exit; if no child started at all, the native terminal launcher may lack an interactive desktop.");

        await using (var actions = connection.CreateCommand())
        {
            actions.Transaction = transaction;
            actions.CommandText = """
                UPDATE JobRunActions
                SET Status = $skipped, EndedUTC = $now, ErrorMessage = $error
                WHERE Status = $pending AND RunId IN (
                    SELECT Id FROM JobRuns
                    WHERE Status = $queued AND LaunchedUTC IS NOT NULL AND LaunchedUTC <= $cutoff);
                """;
            actions.Parameters.AddWithValue("$skipped", (int)JobRunActionStatus.Skipped);
            actions.Parameters.AddWithValue("$pending", (int)JobRunActionStatus.Pending);
            actions.Parameters.AddWithValue("$queued", (int)JobRunStatus.Queued);
            actions.Parameters.AddWithValue("$now", ToDb(now));
            actions.Parameters.AddWithValue("$cutoff", ToDb(now - grace));
            actions.Parameters.AddWithValue("$error", error);
            await actions.ExecuteNonQueryAsync(cancellationToken);
        }

        int changed;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE JobRuns
                SET Status = $failed, EndedUTC = $now, ErrorMessage = $error
                WHERE Status = $queued AND LaunchedUTC IS NOT NULL AND LaunchedUTC <= $cutoff;
                """;
            command.Parameters.AddWithValue("$failed", (int)JobRunStatus.Failed);
            command.Parameters.AddWithValue("$queued", (int)JobRunStatus.Queued);
            command.Parameters.AddWithValue("$now", ToDb(now));
            command.Parameters.AddWithValue("$cutoff", ToDb(now - grace));
            command.Parameters.AddWithValue("$error", error);
            changed = await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    public Task<IReadOnlyList<JobRunRecord>> GetQueuedRunsAsync(CancellationToken cancellationToken = default) =>
        GetRunsByStatusAsync(JobRunStatus.Queued, cancellationToken);

    public Task<IReadOnlyList<JobRunRecord>> GetActiveRunsAsync(CancellationToken cancellationToken = default) =>
        GetRunsByStatusAsync(JobRunStatus.Running, cancellationToken);

    private async Task<IReadOnlyList<JobRunRecord>> GetRunsByStatusAsync(JobRunStatus status, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var results = new List<JobRunRecord>();
        await using var command = connection.CreateCommand();
        command.CommandText = RunSelectSql + " WHERE r.Status = $status ORDER BY r.QueuedUTC;";
        command.Parameters.AddWithValue("$status", (int)status);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) results.Add(ReadRun(reader));
        return results;
    }

    public Task<bool> StartRunAsync(string runId, int processId, CancellationToken cancellationToken = default) =>
        // Only a transient lock is retried. 0 rows is an answer, not a failure: another process
        // claimed the run (or it was cancelled), and this one must bow out.
        SqliteTransientLock.RetryAsync(async attemptToken =>
        {
            await using var connection = await OpenAsync(attemptToken);
            await using var command = connection.CreateCommand();
            // Atomic claim: only a still-Queued, not-cancelled run flips to Running. Whoever wins this
            // gets to execute; a second spawner of the same run sees 0 rows and bows out.
            command.CommandText = """
                UPDATE JobRuns SET Status = $running, StartedUTC = $now, OwnerProcessId = $pid
                WHERE Id = $id AND Status = $queued AND CancelRequested = 0;
                """;
            command.Parameters.AddWithValue("$running", (int)JobRunStatus.Running);
            command.Parameters.AddWithValue("$queued", (int)JobRunStatus.Queued);
            command.Parameters.AddWithValue("$now", ToDb(DateTime.UtcNow));
            command.Parameters.AddWithValue("$pid", processId);
            command.Parameters.AddWithValue("$id", runId);
            return await command.ExecuteNonQueryAsync(attemptToken) > 0;
        }, cancellationToken);

    /// <summary>
    /// Fails a run its launched process could not claim, with that process's own reason, so the
    /// user does not later read the stalled-launch watchdog's guess instead. Only a still-Queued run
    /// changes: unlike <see cref="CompleteRunAsync"/>, this can never finalize a run another process
    /// claimed meanwhile. Pending actions are skipped with the same reason. Retried like the claim.
    /// </summary>
    public Task<bool> FailUnclaimedRunAsync(string runId, string errorMessage, CancellationToken cancellationToken = default) =>
        SqliteTransientLock.RetryAsync(async attemptToken =>
        {
            await using var connection = await OpenAsync(attemptToken);
            await using var transaction = connection.BeginTransaction(deferred: false);
            var now = ToDb(DateTime.UtcNow);
            int changed;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE JobRuns SET Status = $failed, EndedUTC = $now, ExitCode = $exitCode, ErrorMessage = $error
                    WHERE Id = $id AND Status = $queued;
                    """;
                command.Parameters.AddWithValue("$failed", (int)JobRunStatus.Failed);
                command.Parameters.AddWithValue("$queued", (int)JobRunStatus.Queued);
                command.Parameters.AddWithValue("$exitCode", JobRunOutcome.CouldNotStartExitCode);
                command.Parameters.AddWithValue("$now", now);
                command.Parameters.AddWithValue("$error", errorMessage);
                command.Parameters.AddWithValue("$id", runId);
                changed = await command.ExecuteNonQueryAsync(attemptToken);
            }
            if (changed > 0)
            {
                await using var actions = connection.CreateCommand();
                actions.Transaction = transaction;
                actions.CommandText = """
                    UPDATE JobRunActions SET Status = $skipped, EndedUTC = $now, ErrorMessage = $error
                    WHERE RunId = $id AND Status = $pending;
                    """;
                actions.Parameters.AddWithValue("$skipped", (int)JobRunActionStatus.Skipped);
                actions.Parameters.AddWithValue("$pending", (int)JobRunActionStatus.Pending);
                actions.Parameters.AddWithValue("$now", now);
                actions.Parameters.AddWithValue("$error", errorMessage);
                actions.Parameters.AddWithValue("$id", runId);
                await actions.ExecuteNonQueryAsync(attemptToken);
            }
            await transaction.CommitAsync(attemptToken);
            return changed > 0;
        }, cancellationToken);

    public async Task CompleteRunAsync(string runId, JobRunStatus status, int? exitCode, string? errorMessage, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Only finalize a run that is still Running (or Queued, for a never-started reap). This makes
        // completion idempotent and prevents a stale process from overwriting a terminal status.
        command.CommandText = """
            UPDATE JobRuns SET Status = $status, EndedUTC = $ended, ExitCode = $exitCode, ErrorMessage = $errorMessage
            WHERE Id = $id AND Status IN ($running, $queued);
            """;
        command.Parameters.AddWithValue("$status", (int)status);
        command.Parameters.AddWithValue("$running", (int)JobRunStatus.Running);
        command.Parameters.AddWithValue("$queued", (int)JobRunStatus.Queued);
        command.Parameters.AddWithValue("$ended", ToDb(DateTime.UtcNow));
        command.Parameters.AddWithValue("$exitCode", exitCode is null ? DBNull.Value : exitCode.Value);
        command.Parameters.AddWithValue("$errorMessage", errorMessage is null ? DBNull.Value : errorMessage);
        command.Parameters.AddWithValue("$id", runId);
        var changed = await command.ExecuteNonQueryAsync(cancellationToken);
        if (changed > 0)
        {
            await using var actions = connection.CreateCommand();
            actions.Transaction = transaction;
            actions.CommandText = """
                UPDATE JobRunActions SET
                    Status = CASE
                        WHEN $runStatus = $cancelled THEN $actionCancelled
                        WHEN $runStatus = $timedOut THEN $actionTimedOut
                        WHEN Status = $actionRunning THEN $actionFailed
                        ELSE $actionSkipped
                    END,
                    EndedUTC = COALESCE(EndedUTC, $ended),
                    ErrorMessage = COALESCE(ErrorMessage, $errorMessage)
                WHERE RunId = $id AND Status IN ($actionPending, $actionRunning);
                """;
            actions.Parameters.AddWithValue("$runStatus", (int)status);
            actions.Parameters.AddWithValue("$cancelled", (int)JobRunStatus.Cancelled);
            actions.Parameters.AddWithValue("$timedOut", (int)JobRunStatus.TimedOut);
            actions.Parameters.AddWithValue("$actionPending", (int)JobRunActionStatus.Pending);
            actions.Parameters.AddWithValue("$actionRunning", (int)JobRunActionStatus.Running);
            actions.Parameters.AddWithValue("$actionCancelled", (int)JobRunActionStatus.Cancelled);
            actions.Parameters.AddWithValue("$actionTimedOut", (int)JobRunActionStatus.TimedOut);
            actions.Parameters.AddWithValue("$actionFailed", (int)JobRunActionStatus.Failed);
            actions.Parameters.AddWithValue("$actionSkipped", (int)JobRunActionStatus.Skipped);
            actions.Parameters.AddWithValue("$ended", ToDb(DateTime.UtcNow));
            actions.Parameters.AddWithValue("$errorMessage", errorMessage is null ? DBNull.Value : errorMessage);
            actions.Parameters.AddWithValue("$id", runId);
            await actions.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<JobRunActionRecord>> GetRunActionsAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadRunActionsAsync(connection, runId, cancellationToken);
    }

    public async Task<bool> StartRunActionAsync(
        string runId,
        string actionId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE JobRunActions SET Status = $running, StartedUTC = $started
            WHERE Id = $actionId AND RunId = $runId AND Status = $pending;
            """;
        command.Parameters.AddWithValue("$running", (int)JobRunActionStatus.Running);
        command.Parameters.AddWithValue("$pending", (int)JobRunActionStatus.Pending);
        command.Parameters.AddWithValue("$started", ToDb(DateTime.UtcNow));
        command.Parameters.AddWithValue("$actionId", actionId);
        command.Parameters.AddWithValue("$runId", runId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task LinkRunTerminalSessionAsync(string runId, string sessionId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE JobRuns SET TerminalSessionId = $sessionId, SessionId = COALESCE(SessionId, $sessionId)
            WHERE Id = $runId AND DeletedUTC IS NULL;
            UPDATE Sessions SET JobRunId = $runId
            WHERE Id = $sessionId AND EXISTS (SELECT 1 FROM JobRuns WHERE Id = $runId AND DeletedUTC IS NULL);
            """;
        command.Parameters.AddWithValue("$runId", runId);
        command.Parameters.AddWithValue("$sessionId", sessionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task LinkRunActionSessionAsync(
        string runId,
        string actionId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE JobRunActions SET SessionId = $sessionId
            WHERE Id = $actionId AND RunId = $runId;
            """;
        command.Parameters.AddWithValue("$sessionId", sessionId);
        command.Parameters.AddWithValue("$actionId", actionId);
        command.Parameters.AddWithValue("$runId", runId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CompleteRunActionAsync(
        string runId,
        string actionId,
        JobRunActionStatus status,
        int? exitCode,
        string? errorMessage,
        string? standardOutput,
        string? standardError,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE JobRunActions SET
                Status = $status,
                EndedUTC = $ended,
                ExitCode = $exitCode,
                ErrorMessage = $errorMessage,
                StandardOutput = $standardOutput,
                StandardError = $standardError
            WHERE Id = $actionId AND RunId = $runId AND Status IN ($pending, $running);
            """;
        command.Parameters.AddWithValue("$status", (int)status);
        command.Parameters.AddWithValue("$ended", ToDb(DateTime.UtcNow));
        command.Parameters.AddWithValue("$exitCode", exitCode is null ? DBNull.Value : exitCode.Value);
        command.Parameters.AddWithValue("$errorMessage", errorMessage is null ? DBNull.Value : errorMessage);
        command.Parameters.AddWithValue("$standardOutput", standardOutput ?? string.Empty);
        command.Parameters.AddWithValue("$standardError", standardError ?? string.Empty);
        command.Parameters.AddWithValue("$actionId", actionId);
        command.Parameters.AddWithValue("$runId", runId);
        command.Parameters.AddWithValue("$pending", (int)JobRunActionStatus.Pending);
        command.Parameters.AddWithValue("$running", (int)JobRunActionStatus.Running);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Finalizes a run whose last action finished, preserving any earlier failed action. An explicit
    /// pending cancel takes precedence. The action read and terminal write share a writer transaction,
    /// so a failed check or cancellation cannot be lost between deciding and recording the outcome.
    /// JobRunner routes every successful completion through here — the Worker's raw-output idle
    /// signal, a script-only workflow's last action, and the idle-shutdown fallback alike — and
    /// keeps <see cref="CompleteRunAsync"/> for the non-success outcomes.
    /// </summary>
    public async Task<JobRunStatus> CompleteIdleRunAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var ended = ToDb(DateTime.UtcNow);
        var idleStatus = JobRunStatus.Succeeded;
        var idleExitCode = 0;
        string? idleError = null;
        await using (var failure = connection.CreateCommand())
        {
            failure.Transaction = transaction;
            // Checks may fail and still allow the reviewer to run. Match RunAsync's accumulated
            // outcome (the last failure in workflow order), even when its terminal never unwinds.
            failure.CommandText = """
                SELECT ExitCode, ErrorMessage FROM JobRunActions
                WHERE RunId = $id AND Status = $failed
                ORDER BY Position DESC LIMIT 1;
                """;
            failure.Parameters.AddWithValue("$id", runId);
            failure.Parameters.AddWithValue("$failed", (int)JobRunActionStatus.Failed);
            await using var reader = await failure.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                idleStatus = JobRunStatus.Failed;
                idleExitCode = reader.IsDBNull(0) || reader.GetInt32(0) == 0
                    ? JobRunOutcome.ToExitCode(JobRunStatus.Failed) : reader.GetInt32(0);
                idleError = reader.IsDBNull(1) ? "An Automation action failed." : reader.GetString(1);
            }
        }

        JobRunStatus? completedStatus = null;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE JobRuns SET
                    Status = CASE WHEN CancelRequested = 1 THEN $cancelled ELSE $idleStatus END,
                    EndedUTC = $ended,
                    ExitCode = CASE WHEN CancelRequested = 1 THEN $cancelExitCode ELSE $idleExitCode END,
                    ErrorMessage = CASE WHEN CancelRequested = 1 THEN $cancelMessage ELSE $idleError END
                WHERE Id = $id AND Status IN ($running, $queued)
                RETURNING Status;
                """;
            command.Parameters.AddWithValue("$cancelled", (int)JobRunStatus.Cancelled);
            command.Parameters.AddWithValue("$idleStatus", (int)idleStatus);
            command.Parameters.AddWithValue("$idleExitCode", idleExitCode);
            command.Parameters.AddWithValue("$idleError", idleError is null ? DBNull.Value : idleError);
            command.Parameters.AddWithValue("$running", (int)JobRunStatus.Running);
            command.Parameters.AddWithValue("$queued", (int)JobRunStatus.Queued);
            command.Parameters.AddWithValue("$ended", ended);
            command.Parameters.AddWithValue("$cancelExitCode", JobRunOutcome.ToExitCode(JobRunStatus.Cancelled));
            command.Parameters.AddWithValue("$cancelMessage", JobRunOutcome.CancelledMessage);
            command.Parameters.AddWithValue("$id", runId);

            var updatedStatus = await command.ExecuteScalarAsync(cancellationToken);
            if (updatedStatus is not null && updatedStatus is not DBNull)
                completedStatus = (JobRunStatus)Convert.ToInt32(updatedStatus, CultureInfo.InvariantCulture);
        }

        if (completedStatus is JobRunStatus finalStatus)
        {
            await using var actions = connection.CreateCommand();
            actions.Transaction = transaction;
            actions.CommandText = """
                UPDATE JobRunActions SET
                    Status = CASE
                        WHEN $runStatus = $runCancelled THEN $actionCancelled
                        WHEN Status = $actionRunning THEN $actionSucceeded
                        ELSE $actionSkipped
                    END,
                    EndedUTC = COALESCE(EndedUTC, $ended),
                    ExitCode = CASE
                        WHEN $runStatus = $runCancelled THEN $cancelExitCode
                        WHEN Status = $actionRunning THEN 0
                        ELSE ExitCode
                    END,
                    ErrorMessage = CASE
                        WHEN $runStatus = $runCancelled THEN $cancelMessage
                        ELSE ErrorMessage
                    END
                WHERE RunId = $id AND Status IN ($actionPending, $actionRunning);
                """;
            actions.Parameters.AddWithValue("$runStatus", (int)finalStatus);
            actions.Parameters.AddWithValue("$runCancelled", (int)JobRunStatus.Cancelled);
            actions.Parameters.AddWithValue("$actionPending", (int)JobRunActionStatus.Pending);
            actions.Parameters.AddWithValue("$actionRunning", (int)JobRunActionStatus.Running);
            actions.Parameters.AddWithValue("$actionSucceeded", (int)JobRunActionStatus.Succeeded);
            actions.Parameters.AddWithValue("$actionSkipped", (int)JobRunActionStatus.Skipped);
            actions.Parameters.AddWithValue("$actionCancelled", (int)JobRunActionStatus.Cancelled);
            actions.Parameters.AddWithValue("$ended", ended);
            actions.Parameters.AddWithValue("$cancelExitCode", JobRunOutcome.ToExitCode(JobRunStatus.Cancelled));
            actions.Parameters.AddWithValue("$cancelMessage", JobRunOutcome.CancelledMessage);
            actions.Parameters.AddWithValue("$id", runId);
            await actions.ExecuteNonQueryAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return finalStatus;
        }

        // Another terminal path may have won first (deadline/cancellation/reaper). Return that
        // durable outcome rather than pretending this idle completion was the winner.
        await using var readCommand = connection.CreateCommand();
        readCommand.Transaction = transaction;
        readCommand.CommandText = "SELECT Status FROM JobRuns WHERE Id = $id;";
        readCommand.Parameters.AddWithValue("$id", runId);
        var existingStatus = await readCommand.ExecuteScalarAsync(cancellationToken);
        var result = existingStatus is null || existingStatus is DBNull
            ? JobRunStatus.Succeeded
            : (JobRunStatus)Convert.ToInt32(existingStatus, CultureInfo.InvariantCulture);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<bool> RequestCancelAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE JobRuns SET
                CancelRequested = 1,
                Status = CASE WHEN Status = $queued THEN $cancelled ELSE Status END,
                EndedUTC = CASE WHEN Status = $queued THEN $now ELSE EndedUTC END,
                ErrorMessage = CASE WHEN Status = $queued THEN 'Cancelled before start.' ELSE ErrorMessage END
            WHERE Id = $id AND Status IN ($queued, $running);
            """;
        command.Parameters.AddWithValue("$queued", (int)JobRunStatus.Queued);
        command.Parameters.AddWithValue("$running", (int)JobRunStatus.Running);
        command.Parameters.AddWithValue("$cancelled", (int)JobRunStatus.Cancelled);
        command.Parameters.AddWithValue("$now", ToDb(DateTime.UtcNow));
        command.Parameters.AddWithValue("$id", runId);
        var changed = await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        if (changed)
        {
            await using var actions = connection.CreateCommand();
            actions.Transaction = transaction;
            actions.CommandText = """
                UPDATE JobRunActions SET Status = $cancelled, EndedUTC = $now,
                    ErrorMessage = 'Cancelled before start.'
                WHERE RunId = $id AND Status = $pending
                  AND EXISTS (SELECT 1 FROM JobRuns r WHERE r.Id = $id AND r.Status = $runCancelled);
                """;
            actions.Parameters.AddWithValue("$cancelled", (int)JobRunActionStatus.Cancelled);
            actions.Parameters.AddWithValue("$pending", (int)JobRunActionStatus.Pending);
            actions.Parameters.AddWithValue("$runCancelled", (int)JobRunStatus.Cancelled);
            actions.Parameters.AddWithValue("$now", ToDb(DateTime.UtcNow));
            actions.Parameters.AddWithValue("$id", runId);
            await actions.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    public async Task<bool> IsCancelRequestedAsync(string runId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CancelRequested FROM JobRuns WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", runId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken) ?? 0, CultureInfo.InvariantCulture) != 0;
    }

    private static async Task CancelQueuedRunsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long jobId,
        string reason,
        DateTime now,
        CancellationToken cancellationToken)
    {
        await using var cancel = connection.CreateCommand();
        cancel.Transaction = transaction;
        cancel.CommandText = """
            UPDATE JobRuns SET Status = $cancelled, EndedUTC = $now, ErrorMessage = $reason
            WHERE JobId = $id AND Status = $queued;
            """;
        cancel.Parameters.AddWithValue("$cancelled", (int)JobRunStatus.Cancelled);
        cancel.Parameters.AddWithValue("$queued", (int)JobRunStatus.Queued);
        cancel.Parameters.AddWithValue("$now", ToDb(now));
        cancel.Parameters.AddWithValue("$reason", reason);
        cancel.Parameters.AddWithValue("$id", jobId);
        await cancel.ExecuteNonQueryAsync(cancellationToken);

        await using var actions = connection.CreateCommand();
        actions.Transaction = transaction;
        actions.CommandText = """
            UPDATE JobRunActions
            SET Status = $cancelled, EndedUTC = $now, ErrorMessage = $reason
            WHERE Status = $pending AND RunId IN (
                SELECT Id FROM JobRuns WHERE JobId = $id AND Status = $runCancelled);
            """;
        actions.Parameters.AddWithValue("$cancelled", (int)JobRunActionStatus.Cancelled);
        actions.Parameters.AddWithValue("$pending", (int)JobRunActionStatus.Pending);
        actions.Parameters.AddWithValue("$runCancelled", (int)JobRunStatus.Cancelled);
        actions.Parameters.AddWithValue("$now", ToDb(now));
        actions.Parameters.AddWithValue("$reason", reason);
        actions.Parameters.AddWithValue("$id", jobId);
        await actions.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<string?> EnqueueJobRunAsync(long jobId, JobTriggerKind kind, string triggerKey, bool requireEnabled, CancellationToken cancellationToken)
    {
        var reviewLaunch = await PrepareReviewAsync(jobId, JobBoardContext.GetCardKey(kind, triggerKey), cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var runId = await InsertRunAsync(connection, transaction, jobId, kind, triggerKey, requireEnabled, cancellationToken, reviewLaunch: reviewLaunch);
        await transaction.CommitAsync(cancellationToken);
        return runId;
    }

    private async Task<ReviewLaunchSnapshot?> PrepareReviewAsync(long jobId, string? cardKey, CancellationToken ct)
    {
        if (_reviewSnapshots is null) return null;
        var job = await GetJobAsync(jobId, ct);
        if (job?.EnvironmentId is not int worker) return null;
        var defaultScope = await GetDefaultReviewScopeAsync(job, worker, ct);
        return await _reviewSnapshots.PrepareAsync(job.ProjectPath, worker, cardKey, ct, defaultScope);
    }

    private static void BoardSelectionValue(string selection, out LLM llm, out int? environmentId)
    {
        var parts = selection.Split(':');
        llm = LlmParser.ParseValue(parts[^1]);
        environmentId = parts[0] == "env" ? int.Parse(parts[1], CultureInfo.InvariantCulture) : null;
    }

    private static async Task<string?> InsertRunAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long jobId,
        JobTriggerKind kind,
        string triggerKey,
        bool requireEnabled,
        CancellationToken cancellationToken,
        string? expectedProjectPath = null, ReviewLaunchSnapshot? reviewLaunch = null)
    {
        var runId = Guid.NewGuid().ToString("N");
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Denormalized summary snapshot from the Job + its optional Worker. The ordered action
        // snapshot below is authoritative; these legacy columns remain for list/history clients
        // and for the single Worker terminal-session backlink.
        //
        // The NOT EXISTS clause is the self-overlap guard, and it lives here rather than in any
        // caller so that EVERY trigger path inherits it — schedule, commit, manual, and retry all
        // funnel through this statement. Putting it in the scheduler would leave the git-hook
        // paths (pre-commit and post-commit) uncapped. Because timeouts are opt-in, a run
        // can legitimately live for hours; without this a 10-minute schedule on a long job would
        // stack a new terminal window every 10 minutes forever.
        //
        // Evaluated inside the caller's transaction, so two concurrent enqueues of the same job
        // cannot both see "no active run" and both insert.
        //
        // $projectPath is an optional extra gate for events that carry their own project (Board
        // lane moves): the job must still belong to that project, otherwise the event is consumed
        // without a run. NULL means the caller has no project to check.
        command.CommandText = $"""
            INSERT OR IGNORE INTO JobRuns
                (Id, JobId, TriggerKind, TriggerKey, Status, JobName, ProjectPath, Llm,
                 EnvironmentId, EnvironmentName, TimeoutMinutes, QueuedUTC, LaunchMinimized, LaunchInTerminalTab, Purpose, ReviewLaunchJson)
            SELECT $runId, j.Id, $triggerKind, $triggerKey, $queued, j.Name, j.ProjectPath,
                   COALESCE(e.LLM, 0), j.EnvironmentId, e.CustomName, j.TimeoutMinutes, $queuedUtc,
                   j.LaunchMinimized, $launchInTerminalTab, CASE WHEN $reviewLaunch IS NOT NULL THEN 'code_review' ELSE COALESCE(e.Purpose, 'work') END, $reviewLaunch
            FROM Jobs j
            LEFT JOIN Environments e ON e.Id = j.EnvironmentId
            WHERE j.Id = $jobId AND ($requireEnabled = 0 OR j.Enabled = 1) AND j.DeletedUTC IS NULL
              AND ($projectPath IS NULL OR j.ProjectPath = $projectPath{ProjectPathCollation})
              AND EXISTS (SELECT 1 FROM JobActions configured WHERE configured.JobId = j.Id)
              AND ($reviewLaunch IS NULL OR j.EnvironmentId = $reviewWorker)
              AND (COALESCE(json_extract(e.ReviewerRoutingJson, '$.mode'), 'fixed') <> 'switch' OR $reviewLaunch IS NOT NULL)
              AND NOT EXISTS (
                  SELECT 1 FROM JobRuns active
                  WHERE active.JobId = j.Id AND active.Status IN ($queued, $running));
            """;
        command.Parameters.AddWithValue("$reviewLaunch", reviewLaunch is null ? DBNull.Value : JsonSerializer.Serialize(reviewLaunch, StorageJsonSerializerContext.Default.ReviewLaunchSnapshot));
        command.Parameters.AddWithValue("$reviewWorker", reviewLaunch?.WorkerId ?? 0);
        command.Parameters.AddWithValue("$runId", runId);
        command.Parameters.AddWithValue("$jobId", jobId);
        command.Parameters.AddWithValue("$projectPath", expectedProjectPath is null ? DBNull.Value : expectedProjectPath);
        command.Parameters.AddWithValue("$triggerKind", (int)kind);
        // Retain the column for older readers; launch location follows the trigger, not the retired preference.
        command.Parameters.AddWithValue("$launchInTerminalTab", JobBoardContext.OpensTerminalTab(kind, triggerKey) ? 1 : 0);
        command.Parameters.AddWithValue("$triggerKey", triggerKey);
        command.Parameters.AddWithValue("$queued", (int)JobRunStatus.Queued);
        command.Parameters.AddWithValue("$running", (int)JobRunStatus.Running);
        command.Parameters.AddWithValue("$queuedUtc", ToDb(DateTime.UtcNow));
        command.Parameters.AddWithValue("$requireEnabled", requireEnabled ? 1 : 0);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
            return null;

        await using var snapshot = connection.CreateCommand();
        snapshot.Transaction = transaction;
        snapshot.CommandText = """
            INSERT INTO JobRunActions
                (Id, RunId, SourceActionId, Position, Kind, Status, EnvironmentId,
                 EnvironmentName, Llm, ScriptPath, ScriptRuntime, ArgumentsJson,
                 WorkingDirectory, TimeoutSeconds, ApprovedHash)
            SELECT lower(hex(randomblob(16))), $runId, a.Id, a.Position, a.Kind, $pending,
                   a.EnvironmentId, e.CustomName, COALESCE(e.LLM, 0), a.ScriptPath,
                   a.ScriptRuntime, a.ArgumentsJson, a.WorkingDirectory,
                   a.TimeoutSeconds, a.ApprovedHash
            FROM JobActions a
            LEFT JOIN Environments e ON e.Id = a.EnvironmentId
            WHERE a.JobId = $jobId
            ORDER BY a.Position;
            """;
        snapshot.Parameters.AddWithValue("$runId", runId);
        snapshot.Parameters.AddWithValue("$jobId", jobId);
        snapshot.Parameters.AddWithValue("$pending", (int)JobRunActionStatus.Pending);
        await snapshot.ExecuteNonQueryAsync(cancellationToken);
        if (reviewLaunch is not null)
        {
            BoardSelectionValue(reviewLaunch.Resolution.Selected.Selection, out var llm, out var environmentId);
            await using var route = connection.CreateCommand();
            route.Transaction = transaction;
            route.CommandText = """
                UPDATE JobRuns SET Llm = $llm, EnvironmentId = $env, EnvironmentName = $name WHERE Id = $run;
                UPDATE JobRunActions SET Llm = $llm, EnvironmentId = $env, EnvironmentName = $name WHERE RunId = $run AND Kind = 0;
                """;
            route.Parameters.AddWithValue("$run", runId);
            route.Parameters.AddWithValue("$llm", (int)llm);
            route.Parameters.AddWithValue("$env", (object?)environmentId ?? DBNull.Value);
            route.Parameters.AddWithValue("$name", reviewLaunch.Resolution.Reviewer);
            await route.ExecuteNonQueryAsync(cancellationToken);
        }
        return runId;
    }

    private static async Task ReplaceActionsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long jobId,
        int? legacyEnvironmentId,
        IReadOnlyList<JobActionRequest>? requestedActions,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        var actions = requestedActions is { Count: > 0 }
            ? requestedActions
            : legacyEnvironmentId is int environmentId
                ? [new JobActionRequest(Guid.NewGuid().ToString(), JobActionKind.Worker, environmentId)]
                : [];

        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM JobActions WHERE JobId = $jobId;";
            delete.Parameters.AddWithValue("$jobId", jobId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var position = 0; position < actions.Count; position++)
        {
            var action = actions[position];
            var id = Guid.TryParse(action.Id, out var parsedId)
                ? parsedId.ToString()
                : Guid.NewGuid().ToString();
            if (!seenIds.Add(id))
                id = Guid.NewGuid().ToString();

            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO JobActions
                    (Id, JobId, Position, Kind, EnvironmentId, ScriptPath, ScriptRuntime,
                     ArgumentsJson, WorkingDirectory, TimeoutSeconds, ApprovedHash,
                     CreatedUTC, UpdatedUTC)
                VALUES
                    ($id, $jobId, $position, $kind, $environmentId, $scriptPath,
                     $scriptRuntime, $argumentsJson, $workingDirectory, $timeoutSeconds,
                     $approvedHash, $now, $now);
                """;
            insert.Parameters.AddWithValue("$id", id);
            insert.Parameters.AddWithValue("$jobId", jobId);
            insert.Parameters.AddWithValue("$position", position);
            insert.Parameters.AddWithValue("$kind", (int)action.Kind);
            insert.Parameters.AddWithValue("$environmentId", action.EnvironmentId is null ? DBNull.Value : action.EnvironmentId.Value);
            insert.Parameters.AddWithValue("$scriptPath", action.ScriptPath is null ? DBNull.Value : action.ScriptPath);
            insert.Parameters.AddWithValue("$scriptRuntime", action.ScriptRuntime is null ? DBNull.Value : (int)action.ScriptRuntime.Value);
            insert.Parameters.AddWithValue(
                "$argumentsJson",
                JsonSerializer.Serialize(action.Arguments ?? [], StorageJsonSerializerContext.Default.ListString));
            insert.Parameters.AddWithValue("$workingDirectory", action.WorkingDirectory is null ? DBNull.Value : action.WorkingDirectory);
            insert.Parameters.AddWithValue("$timeoutSeconds", action.TimeoutSeconds is > 0 ? action.TimeoutSeconds.Value : 0);
            insert.Parameters.AddWithValue("$approvedHash", action.ApprovedHash is null ? DBNull.Value : action.ApprovedHash);
            insert.Parameters.AddWithValue("$now", ToDb(nowUtc));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task<IReadOnlyList<JobActionRecord>> ReadActionsAsync(
        SqliteConnection connection,
        long jobId,
        CancellationToken cancellationToken)
    {
        var actions = new List<JobActionRecord>();
        await using var command = connection.CreateCommand();
        command.CommandText = ActionSelectSql + " WHERE a.JobId = $jobId ORDER BY a.Position;";
        command.Parameters.AddWithValue("$jobId", jobId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            actions.Add(ReadAction(reader));
        return actions;
    }

    private static async Task<Dictionary<long, List<JobActionRecord>>> ReadActionsForJobsAsync(
        SqliteConnection connection,
        string? projectPath,
        bool includeDeleted,
        CancellationToken cancellationToken)
    {
        var actionsByJob = new Dictionary<long, List<JobActionRecord>>();
        await using var command = connection.CreateCommand();
        command.CommandText = ActionSelectSql + "\n" + $"""
            WHERE ($includeDeleted = 1 OR j.DeletedUTC IS NULL)
              AND ($projectPath IS NULL OR j.ProjectPath = $projectPath{ProjectPathCollation})
            ORDER BY a.JobId, a.Position;
            """;
        command.Parameters.AddWithValue("$includeDeleted", includeDeleted ? 1 : 0);
        command.Parameters.AddWithValue("$projectPath", projectPath is null ? DBNull.Value : NormalizeProjectPath(projectPath));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var action = ReadAction(reader);
            if (!actionsByJob.TryGetValue(action.JobId, out var actions))
            {
                actions = [];
                actionsByJob.Add(action.JobId, actions);
            }
            actions.Add(action);
        }
        return actionsByJob;
    }

    private static JobActionRecord ReadAction(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetInt64(1),
        reader.GetInt32(2),
        (JobActionKind)reader.GetInt32(3),
        reader.IsDBNull(4) ? null : reader.GetInt32(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? LLM.NotSet : (LLM)reader.GetInt32(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : (JobScriptRuntime)reader.GetInt32(8),
        DeserializeArguments(reader.GetString(9)),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        ToOptionalTimeout(reader.GetInt32(11)),
        reader.IsDBNull(12) ? null : reader.GetString(12));

    private static async Task<IReadOnlyList<JobRunActionRecord>> ReadRunActionsAsync(
        SqliteConnection connection,
        string runId,
        CancellationToken cancellationToken)
    {
        var actions = new List<JobRunActionRecord>();
        await using var command = connection.CreateCommand();
        command.CommandText = RunActionSelectSql + " WHERE RunId = $runId ORDER BY Position;";
        command.Parameters.AddWithValue("$runId", runId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            actions.Add(ReadRunAction(reader));
        return actions;
    }

    private static JobRunActionRecord ReadRunAction(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.GetInt32(3),
        (JobActionKind)reader.GetInt32(4),
        (JobRunActionStatus)reader.GetInt32(5),
        reader.IsDBNull(6) ? null : reader.GetInt32(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        (LLM)reader.GetInt32(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.IsDBNull(10) ? null : (JobScriptRuntime)reader.GetInt32(10),
        DeserializeArguments(reader.GetString(11)),
        reader.IsDBNull(12) ? null : reader.GetString(12),
        ToOptionalTimeout(reader.GetInt32(13)),
        reader.IsDBNull(14) ? null : reader.GetString(14),
        reader.IsDBNull(15) ? null : reader.GetString(15),
        reader.IsDBNull(16) ? null : ParseDb(reader.GetString(16)),
        reader.IsDBNull(17) ? null : ParseDb(reader.GetString(17)),
        reader.IsDBNull(18) ? null : reader.GetInt32(18),
        reader.IsDBNull(19) ? null : reader.GetString(19),
        reader.GetString(20),
        reader.GetString(21));

    private static IReadOnlyList<string> DeserializeArguments(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, StorageJsonSerializerContext.Default.ListString) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static async Task ReplaceTriggersAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long jobId,
        IReadOnlyList<JobTriggerRequest> triggers,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        // Snapshot current triggers so editing an unrelated field doesn't silently re-arm an
        // unchanged schedule to "now". UNIQUE(JobId, Kind) => a same-Kind prior row is the match.
        var existing = await ReadTriggersAsync(connection, jobId, cancellationToken);

        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM JobTriggers WHERE JobId = $jobId;";
            delete.Parameters.AddWithValue("$jobId", jobId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var trigger in triggers)
        {
            var prior = existing.FirstOrDefault(t => t.Kind == trigger.Kind);
            DateTime? next;
            if (trigger.Kind == JobTriggerKind.Schedule)
            {
                var unchanged = prior is not null
                    && prior.ScheduleKind == trigger.ScheduleKind
                    && prior.IntervalMinutes == trigger.IntervalMinutes
                    && prior.LocalTime == trigger.LocalTime
                    && prior.DaysOfWeekMask == trigger.DaysOfWeekMask
                    && prior.TimeZoneId == trigger.TimeZoneId;
                next = unchanged && prior!.NextRunUtc is not null
                    ? prior.NextRunUtc
                    : JobScheduleCalculator.ComputeNext(trigger, nowUtc);
            }
            else
            {
                next = null;
            }

            var lastRun = prior?.LastRunUtc;

            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO JobTriggers
                    (JobId, Kind, ScheduleKind, IntervalMinutes, LocalTime, DaysOfWeekMask, TimeZoneId, NextRunUTC, LastRunUTC)
                VALUES
                    ($jobId, $kind, $scheduleKind, $intervalMinutes, $localTime, $daysMask, $timeZone, $nextRun, $lastRun);
                """;
            insert.Parameters.AddWithValue("$jobId", jobId);
            insert.Parameters.AddWithValue("$kind", (int)trigger.Kind);
            insert.Parameters.AddWithValue("$scheduleKind", trigger.ScheduleKind is null ? DBNull.Value : (int)trigger.ScheduleKind.Value);
            insert.Parameters.AddWithValue("$intervalMinutes", trigger.IntervalMinutes is null ? DBNull.Value : trigger.IntervalMinutes.Value);
            insert.Parameters.AddWithValue("$localTime", trigger.LocalTime is null ? DBNull.Value : trigger.LocalTime);
            insert.Parameters.AddWithValue("$daysMask", trigger.DaysOfWeekMask);
            insert.Parameters.AddWithValue("$timeZone", trigger.TimeZoneId is null ? DBNull.Value : trigger.TimeZoneId);
            insert.Parameters.AddWithValue("$nextRun", next is null ? DBNull.Value : ToDb(next.Value));
            insert.Parameters.AddWithValue("$lastRun", lastRun is null ? DBNull.Value : ToDb(lastRun.Value));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static void BindJob(
        SqliteCommand command,
        string name,
        string projectPath,
        int? environmentId,
        int? timeoutMinutes,
        bool enabled,
        bool launchMinimized,
        DateTime now)
    {
        command.Parameters.AddWithValue("$name", name.Trim());
        command.Parameters.AddWithValue("$projectPath", NormalizeProjectPath(projectPath));
        command.Parameters.AddWithValue("$environmentId", environmentId is null ? DBNull.Value : environmentId.Value);
        // No timeout is stored as 0; see ToOptionalTimeout.
        command.Parameters.AddWithValue("$timeoutMinutes", timeoutMinutes is > 0 ? timeoutMinutes.Value : 0);
        command.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
        command.Parameters.AddWithValue("$launchMinimized", launchMinimized ? 1 : 0);
        command.Parameters.AddWithValue("$now", ToDb(now));
    }

    private static JobDefinitionRecord ReadJob(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.IsDBNull(3) ? LLM.NotSet : (LLM)reader.GetInt32(3),
        reader.IsDBNull(4) ? null : reader.GetInt32(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? "" : reader.GetString(6),
        ToOptionalTimeout(reader.GetInt32(7)),
        reader.GetInt32(8) != 0,
        ParseDb(reader.GetString(9)),
        ParseDb(reader.GetString(10)),
        reader.IsDBNull(11) ? null : ParseDb(reader.GetString(11)),
        [],
        reader.GetInt32(12) != 0,
        ImportedFromJobId: reader.IsDBNull(13) ? null : reader.GetInt64(13),
        LaunchInTerminalTab: reader.GetInt32(14) != 0,
        Description: reader.IsDBNull(15) ? null : reader.GetString(15));

    private static async Task<IReadOnlyList<JobTriggerDto>> ReadTriggersAsync(SqliteConnection connection, long jobId, CancellationToken cancellationToken)
    {
        var triggers = new List<JobTriggerDto>();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Kind, ScheduleKind, IntervalMinutes, LocalTime, DaysOfWeekMask, TimeZoneId, NextRunUTC, LastRunUTC
            FROM JobTriggers WHERE JobId = $jobId ORDER BY Kind, Id;
            """;
        command.Parameters.AddWithValue("$jobId", jobId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            triggers.Add(ReadTrigger(reader));
        return triggers;
    }

    private static async Task<Dictionary<long, List<JobTriggerDto>>> ReadTriggersForJobsAsync(
        SqliteConnection connection,
        string? projectPath,
        bool includeDeleted,
        CancellationToken cancellationToken)
    {
        var triggersByJob = new Dictionary<long, List<JobTriggerDto>>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT t.JobId, t.Id, t.Kind, t.ScheduleKind, t.IntervalMinutes, t.LocalTime, t.DaysOfWeekMask, t.TimeZoneId, t.NextRunUTC, t.LastRunUTC
            FROM JobTriggers t
            JOIN Jobs j ON j.Id = t.JobId
            WHERE ($includeDeleted = 1 OR j.DeletedUTC IS NULL)
              AND ($projectPath IS NULL OR j.ProjectPath = $projectPath{ProjectPathCollation})
            ORDER BY t.JobId, t.Kind, t.Id;
            """;
        command.Parameters.AddWithValue("$includeDeleted", includeDeleted ? 1 : 0);
        command.Parameters.AddWithValue("$projectPath", projectPath is null ? DBNull.Value : NormalizeProjectPath(projectPath));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var jobId = reader.GetInt64(0);
            if (!triggersByJob.TryGetValue(jobId, out var triggers))
            {
                triggers = [];
                triggersByJob.Add(jobId, triggers);
            }
            triggers.Add(ReadTrigger(reader, offset: 1));
        }
        return triggersByJob;
    }

    private static JobTriggerDto ReadTrigger(SqliteDataReader reader, int offset = 0) => new(
        reader.GetInt64(offset),
        (JobTriggerKind)reader.GetInt32(offset + 1),
        reader.IsDBNull(offset + 2) ? null : (JobScheduleKind)reader.GetInt32(offset + 2),
        reader.IsDBNull(offset + 3) ? null : reader.GetInt32(offset + 3),
        reader.IsDBNull(offset + 4) ? null : reader.GetString(offset + 4),
        reader.GetInt32(offset + 5),
        reader.IsDBNull(offset + 6) ? null : reader.GetString(offset + 6),
        reader.IsDBNull(offset + 7) ? null : ParseDb(reader.GetString(offset + 7)),
        reader.IsDBNull(offset + 8) ? null : ParseDb(reader.GetString(offset + 8)));

    private static JobRunRecord ReadRun(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetInt64(1),
        (JobTriggerKind)reader.GetInt32(2),
        reader.GetString(3),
        (JobRunStatus)reader.GetInt32(4),
        reader.GetString(5),
        reader.GetString(6),
        (LLM)reader.GetInt32(7),
        reader.IsDBNull(8) ? null : reader.GetInt32(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        ToOptionalTimeout(reader.GetInt32(10)),
        reader.IsDBNull(11) ? null : reader.GetString(11),
        ParseDb(reader.GetString(12)),
        reader.IsDBNull(13) ? null : ParseDb(reader.GetString(13)),
        reader.IsDBNull(14) ? null : ParseDb(reader.GetString(14)),
        reader.IsDBNull(15) ? null : reader.GetInt32(15),
        reader.IsDBNull(16) ? null : reader.GetString(16),
        reader.GetInt32(17) != 0,
        reader.IsDBNull(18) ? null : reader.GetInt32(18),
        reader.GetInt32(19) != 0,
        LaunchInTerminalTab: reader.GetInt32(20) != 0,
        TerminalSessionId: reader.IsDBNull(21) ? null : reader.GetString(21),
        Purpose: reader.GetString(22),
        ReviewLaunch: reader.IsDBNull(23) ? null : JsonSerializer.Deserialize(reader.GetString(23), StorageJsonSerializerContext.Default.ReviewLaunchSnapshot));

    private int _dependenciesReady;

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken);
        try
        {
            if (Volatile.Read(ref _dependenciesReady) == 0)
                EnsureDependentSchema(connection);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private void EnsureSchema()
    {
        using var connection = SqliteConnectionFactory.Open(_connectionString);
        SqliteMigrationRunner.RequireGenerationAtMost(connection, StateDatabaseSchema.Generation, "state.db");
        SqliteMigrationRunner.Apply(connection, "jobs", 1, MigrationKind.Additive, AdoptSchema);
        // Existing databases already have jobs/1, so additions to SchemaSql need their own receipt.
        SqliteMigrationRunner.Apply(connection, "jobs-project-roots", 1, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                CREATE TABLE IF NOT EXISTS JobProjectRoots (
                    OwnerId TEXT PRIMARY KEY,
                    ProjectPath TEXT NOT NULL,
                    ExpiresUTC TEXT NOT NULL
                );
                """));
        SqliteMigrationRunner.Apply(connection, "jobs-import-origin", 1, MigrationKind.Additive, AdoptImportOrigin);
        SqliteMigrationRunner.Apply(connection, "jobs-board-recipes", 1, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, BoardRecipeSchemaSql));
        SqliteMigrationRunner.Apply(connection, "jobs-description", 1, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.AdoptStatement(db, transaction, "ALTER TABLE Jobs ADD COLUMN Description TEXT"));
        SqliteMigrationRunner.Apply(connection, "jobs-terminal-tabs", 1, MigrationKind.Additive, (db, transaction) =>
        {
            foreach (var table in new[] { "Jobs", "JobRuns" })
                if (!SqliteSchema.HasColumn(db, transaction, table, "LaunchInTerminalTab"))
                    SqliteSchema.Execute(db, transaction, $"ALTER TABLE {table} ADD COLUMN LaunchInTerminalTab INTEGER NOT NULL DEFAULT 0;");
            if (!SqliteSchema.HasColumn(db, transaction, "JobRuns", "TerminalSessionId"))
                SqliteSchema.Execute(db, transaction, "ALTER TABLE JobRuns ADD COLUMN TerminalSessionId TEXT;");
        });
        SqliteMigrationRunner.Apply(connection, "job-review-routing", 1, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.AdoptStatement(db, transaction, "ALTER TABLE JobRuns ADD COLUMN ReviewLaunchJson TEXT"));
        SqliteMigrationRunner.Apply(connection, "job-run-purpose", 1, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.AdoptStatement(db, transaction, "ALTER TABLE JobRuns ADD COLUMN Purpose TEXT NOT NULL DEFAULT 'work'"));
        SqliteMigrationRunner.Apply(connection, "job-session-archive", 1, MigrationKind.Additive, (db, transaction) =>
            SqliteSchema.Execute(db, transaction, """
                CREATE INDEX IF NOT EXISTS idx_job_runs_session ON JobRuns(SessionId);
                CREATE INDEX IF NOT EXISTS idx_job_runs_terminal_session ON JobRuns(TerminalSessionId);
                CREATE INDEX IF NOT EXISTS idx_job_run_actions_session ON JobRunActions(SessionId);
                """));
        EnsureDependentSchema(connection);
    }

    private static void AdoptImportOrigin(SqliteConnection connection, SqliteTransaction transaction)
    {
        // Jobs.ImportedFromJobId (VB-33): the root Automation a cross-repository import was copied
        // from, so the import catalog can hide copies while their origin still exists. It has its
        // own receipt because "jobs"/1 is already recorded on existing machines, so a column added
        // to AdoptSchema's ALTER list would never run there. Fresh databases get the column from
        // SchemaSql and this is a no-op. Nullable, no foreign key: the origin may live in another
        // repository and may be gone; the copy stays valid either way.
        if (SqliteSchema.HasColumn(connection, transaction, "Jobs", "ImportedFromJobId"))
            return;
        SqliteSchema.Execute(connection, transaction, "ALTER TABLE Jobs ADD COLUMN ImportedFromJobId INTEGER;");
    }

    private static void AdoptSchema(SqliteConnection connection, SqliteTransaction transaction)
    {
        // The previous Jobs implementation (never shipped as used) left two tables behind that
        // nothing reads any more. Dropping them is unconditional because there is no case where
        // keeping them is right and no data in them worth a migration.
        using (var drop = connection.CreateCommand())
        {
            drop.Transaction = transaction;
            drop.CommandText = """
                DROP TABLE IF EXISTS JobRunLogs;
                DROP TABLE IF EXISTS JobWorkerLease;
                """;
            drop.ExecuteNonQuery();
        }

        // That old implementation also shaped Jobs/JobTriggers/JobRuns differently, so those have to
        // be rebuilt rather than kept. The trigger is the removed ExecutionMode column — a marker
        // that only the old schema can have. Detecting it by the presence of a *table* name instead
        // would be a live hazard: any future feature that reintroduced a table called JobRunLogs
        // would silently drop every real Job on the machine.
        if (SqliteSchema.HasColumn(connection, transaction, "Jobs", "ExecutionMode"))
        {
            using var dropLegacyJobs = connection.CreateCommand();
            dropLegacyJobs.Transaction = transaction;
            dropLegacyJobs.CommandText = """
                DROP TABLE IF EXISTS JobRuns;
                DROP TABLE IF EXISTS JobTriggers;
                DROP TABLE IF EXISTS Jobs;
                """;
            dropLegacyJobs.ExecuteNonQuery();
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SchemaSql;
        command.ExecuteNonQuery();

        // Column adds for databases created before the column existed — CREATE TABLE IF NOT EXISTS
        // won't alter an existing table. Guarded by an explicit column check rather than running the
        // ALTER and swallowing the failure: SQLITE_ERROR is the generic code and also covers "no
        // such table" and similar, so catching it would hide a real schema problem as a no-op.
        foreach (var (table, column, definition) in new[]
        {
            ("JobRuns", "LaunchedUTC", "TEXT"),
            ("Jobs", "LaunchMinimized", "INTEGER NOT NULL DEFAULT 0"),
            ("JobRuns", "LaunchMinimized", "INTEGER NOT NULL DEFAULT 0"),
            ("JobRuns", "DeletedUTC", "TEXT")
        })
        {
            if (SqliteSchema.HasColumn(connection, transaction, table, column))
                continue;

            using var alter = connection.CreateCommand();
            alter.Transaction = transaction;
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
            alter.ExecuteNonQuery();
        }

        // These indexes reference DeletedUTC, so create them only after the guarded migration
        // above. Putting them in SchemaSql would fail startup for an existing pre-soft-delete DB
        // before ALTER TABLE had a chance to add the column.
        using (var historyIndexes = connection.CreateCommand())
        {
            var projectHistoryIndexName = OperatingSystem.IsWindows()
                ? "idx_job_runs_project_history_nocase"
                : "idx_job_runs_project_history";
            historyIndexes.Transaction = transaction;
            historyIndexes.CommandText = $"""
                CREATE INDEX IF NOT EXISTS idx_job_runs_job_history
                    ON JobRuns(JobId, DeletedUTC, QueuedUTC DESC, Id DESC);
                CREATE INDEX IF NOT EXISTS {projectHistoryIndexName}
                    ON JobRuns(ProjectPath{ProjectPathCollation}, DeletedUTC, JobId, QueuedUTC DESC, Id DESC);
                """;
            historyIndexes.ExecuteNonQuery();
        }
    }

    private void EnsureDependentSchema(SqliteConnection connection)
    {
        // The lean scheduler can construct this store before the state schema exists. Keep each
        // cross-component adoption pending until its parent schema becomes available.
        var environmentsReady = SqliteSchema.HasColumn(connection, null, "Environments", "Id");
        if (environmentsReady)
        {
            SqliteMigrationRunner.Apply(connection, "environment-purpose", 1, MigrationKind.Additive, (db, transaction) =>
                SqliteSchema.AdoptStatement(db, transaction, SqlStrings.MigrateEnvironmentsAddPurpose));
            SqliteMigrationRunner.Apply(connection, "environment-review-routing", 1, MigrationKind.Additive, (db, transaction) =>
                SqliteSchema.AdoptStatement(db, transaction, "ALTER TABLE Environments ADD COLUMN ReviewerRoutingJson TEXT"));
            SqliteMigrationRunner.Apply(connection, "jobs-worker-actions", 1, MigrationKind.Additive, AdoptWorkerActions);
        }
        var sessionsReady = EnsureSessionLinkSchema(connection);
        if (environmentsReady && sessionsReady)
            Volatile.Write(ref _dependenciesReady, 1);
    }

    internal static bool EnsureSessionLinkSchema(SqliteConnection connection)
    {
        if (!SqliteSchema.HasColumn(connection, null, "Sessions", "JobRunId")
            || !SqliteSchema.HasColumn(connection, null, "JobRuns", "DeletedUTC"))
            return false;
        SqliteMigrationRunner.Apply(connection, "jobs-session-link", 1, MigrationKind.Additive, (db, transaction) =>
        {
            if (!IsLinkTriggerCurrent(db, transaction))
                SqliteSchema.Execute(db, transaction, "DROP TRIGGER IF EXISTS Sessions_LinkJobRunSession;\n"
                    + SqlStrings.CreateJobRunSessionLinkTrigger);
        });
        return true;
    }

    private static void AdoptWorkerActions(SqliteConnection connection, SqliteTransaction transaction)
    {
        // Upgrade every Worker-only Automation in place. Jobs.EnvironmentId remains a mirrored
        // compatibility column, while JobActions is authoritative for new code. The run backfill
        // makes old recordings render through the same per-action history surface.

        var now = ToDb(DateTime.UtcNow);
        using var jobs = connection.CreateCommand();
        jobs.Transaction = transaction;
        jobs.CommandText = """
            INSERT OR IGNORE INTO JobActions
                (Id, JobId, Position, Kind, EnvironmentId, ScriptPath, ScriptRuntime,
                 ArgumentsJson, WorkingDirectory, TimeoutSeconds, ApprovedHash,
                 CreatedUTC, UpdatedUTC)
            SELECT lower(hex(randomblob(16))), j.Id, 0, $worker, j.EnvironmentId,
                   NULL, NULL, '[]', NULL, 0, NULL, $now, $now
            FROM Jobs j
            WHERE j.EnvironmentId IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM JobActions a WHERE a.JobId = j.Id);
            """;
        jobs.Parameters.AddWithValue("$worker", (int)JobActionKind.Worker);
        jobs.Parameters.AddWithValue("$now", now);
        jobs.ExecuteNonQuery();

        using (var runs = connection.CreateCommand())
        {
            runs.Transaction = transaction;
            runs.CommandText = """
                INSERT OR IGNORE INTO JobRunActions
                    (Id, RunId, SourceActionId, Position, Kind, Status, EnvironmentId,
                     EnvironmentName, Llm, ScriptPath, ScriptRuntime, ArgumentsJson,
                     WorkingDirectory, TimeoutSeconds, ApprovedHash, SessionId, StartedUTC,
                     EndedUTC, ExitCode, ErrorMessage, StandardOutput, StandardError)
                SELECT lower(hex(randomblob(16))), r.Id,
                       (SELECT a.Id FROM JobActions a WHERE a.JobId = r.JobId AND a.Position = 0),
                       0, $worker,
                       CASE r.Status
                           WHEN 0 THEN $pending
                           WHEN 1 THEN $running
                           WHEN 2 THEN $succeeded
                           WHEN 3 THEN $failed
                           WHEN 4 THEN $cancelled
                           WHEN 5 THEN $timedOut
                           ELSE $failed
                       END,
                       r.EnvironmentId, r.EnvironmentName, r.Llm, NULL, NULL, '[]', NULL,
                       0, NULL, r.SessionId, r.StartedUTC, r.EndedUTC, r.ExitCode,
                       r.ErrorMessage, '', ''
                FROM JobRuns r
                WHERE NOT EXISTS (SELECT 1 FROM JobRunActions a WHERE a.RunId = r.Id);
                """;
            runs.Parameters.AddWithValue("$worker", (int)JobActionKind.Worker);
            runs.Parameters.AddWithValue("$pending", (int)JobRunActionStatus.Pending);
            runs.Parameters.AddWithValue("$running", (int)JobRunActionStatus.Running);
            runs.Parameters.AddWithValue("$succeeded", (int)JobRunActionStatus.Succeeded);
            runs.Parameters.AddWithValue("$failed", (int)JobRunActionStatus.Failed);
            runs.Parameters.AddWithValue("$cancelled", (int)JobRunActionStatus.Cancelled);
            runs.Parameters.AddWithValue("$timedOut", (int)JobRunActionStatus.TimedOut);
            runs.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// True when the installed trigger already matches the definition we would write. SQLite stores
    /// the CREATE statement verbatim, so comparing it lets startup skip the DROP/CREATE entirely —
    /// which matters because dropping a trigger takes a schema-write lock, and every backend
    /// process does this on boot against a shared database.
    /// </summary>
    internal static bool IsLinkTriggerCurrent(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = 'Sessions_LinkJobRunSession';";
        if (command.ExecuteScalar() is not string installed)
            return false;

        return NormalizeTriggerSql(installed)
            == NormalizeTriggerSql(SqlStrings.CreateJobRunSessionLinkTrigger);
    }

    /// <summary>
    /// Puts a CREATE TRIGGER statement into the form sqlite_master stores it in: the statement
    /// terminator is gone, whitespace may be reflowed, and — verified against SQLite, not assumed —
    /// the <c>IF NOT EXISTS</c> clause is stripped. Without that last step the comparison could
    /// never match and the gate above would recreate the trigger on every boot anyway.
    /// </summary>
    private static string NormalizeTriggerSql(string sql)
    {
        var collapsed = string.Join(
            ' ',
            sql.TrimEnd().TrimEnd(';').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        return collapsed.Replace(
            "CREATE TRIGGER IF NOT EXISTS ",
            "CREATE TRIGGER ",
            StringComparison.OrdinalIgnoreCase);
    }

    // Windows filesystems compare paths case-insensitively; Linux does not. Project paths keep their
    // original casing; case-insensitive matching on Windows is applied at the comparison sites.
    private static readonly string ProjectPathCollation = OperatingSystem.IsWindows() ? " COLLATE NOCASE" : string.Empty;
    private const string SchedulerLeaseName = "automation-scheduler";

    public static string NormalizeProjectPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));

    // 0 is the "no timeout" sentinel in SQLite because the column is NOT NULL and predates the
    // opt-in behaviour; a nullable column would have required rebuilding the table.
    private static int? ToOptionalTimeout(int stored) => stored > 0 ? stored : null;

    private static string ToDb(DateTime value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTime ParseDb(string value) => DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    private const string JobSelectSql = """
        SELECT j.Id, j.Name, j.ProjectPath, e.LLM, j.EnvironmentId, e.CustomName,
               COALESCE(NULLIF(TRIM(e.CustomPrompt), ''), ''), j.TimeoutMinutes, j.Enabled,
               j.CreatedUTC, j.UpdatedUTC, j.DeletedUTC, j.LaunchMinimized, j.ImportedFromJobId, j.LaunchInTerminalTab, j.Description
        FROM Jobs j LEFT JOIN Environments e ON e.Id = j.EnvironmentId
        """;

    private const string ActionSelectSql = """
        SELECT a.Id, a.JobId, a.Position, a.Kind, a.EnvironmentId, e.CustomName, e.LLM,
               a.ScriptPath, a.ScriptRuntime, a.ArgumentsJson, a.WorkingDirectory,
               a.TimeoutSeconds, a.ApprovedHash
        FROM JobActions a
        JOIN Jobs j ON j.Id = a.JobId
        LEFT JOIN Environments e ON e.Id = a.EnvironmentId
        """;

    private const string RunActionSelectSql = """
        SELECT Id, RunId, SourceActionId, Position, Kind, Status, EnvironmentId,
               EnvironmentName, Llm, ScriptPath, ScriptRuntime, ArgumentsJson,
               WorkingDirectory, TimeoutSeconds, ApprovedHash, SessionId, StartedUTC,
               EndedUTC, ExitCode, ErrorMessage, StandardOutput, StandardError
        FROM JobRunActions
        """;

    /// <summary>
    /// The JobRuns columns every run projection selects, in the order <see cref="ReadRun"/> reads
    /// them. Both the plain projection and the summary window query are built from this list, so a
    /// column added here shifts the ordinals in both at once instead of silently desyncing one.
    /// </summary>
    private static readonly string[] RunColumns =
    [
        "Id", "JobId", "TriggerKind", "TriggerKey", "Status", "JobName", "ProjectPath",
        "Llm", "EnvironmentId", "EnvironmentName", "TimeoutMinutes", "SessionId",
        "QueuedUTC", "StartedUTC", "EndedUTC", "ExitCode", "ErrorMessage",
        "CancelRequested", "OwnerProcessId", "LaunchMinimized", "LaunchInTerminalTab", "TerminalSessionId", "Purpose", "ReviewLaunchJson"
    ];

    /// <summary>Bare column list, for projections that read JobRuns through a subquery.</summary>
    private static readonly string RunColumnList = string.Join(", ", RunColumns);

    private static readonly string RunSelectSql =
        $"SELECT {string.Join(", ", RunColumns.Select(column => "r." + column))}\nFROM JobRuns r";

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS Jobs (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            Name TEXT NOT NULL,
            ProjectPath TEXT NOT NULL,
            EnvironmentId INTEGER,
            TimeoutMinutes INTEGER NOT NULL DEFAULT 60,
            Enabled INTEGER NOT NULL DEFAULT 0,
            LaunchMinimized INTEGER NOT NULL DEFAULT 0,
            CreatedUTC TEXT NOT NULL,
            UpdatedUTC TEXT NOT NULL,
            DeletedUTC TEXT,
            ImportedFromJobId INTEGER,
            FOREIGN KEY (EnvironmentId) REFERENCES Environments(Id) ON DELETE SET NULL
        );

        CREATE TABLE IF NOT EXISTS JobActions (
            Id TEXT PRIMARY KEY,
            JobId INTEGER NOT NULL,
            Position INTEGER NOT NULL,
            Kind INTEGER NOT NULL,
            EnvironmentId INTEGER,
            ScriptPath TEXT,
            ScriptRuntime INTEGER,
            ArgumentsJson TEXT NOT NULL DEFAULT '[]',
            WorkingDirectory TEXT,
            TimeoutSeconds INTEGER NOT NULL DEFAULT 0,
            ApprovedHash TEXT,
            CreatedUTC TEXT NOT NULL,
            UpdatedUTC TEXT NOT NULL,
            FOREIGN KEY (JobId) REFERENCES Jobs(Id) ON DELETE CASCADE,
            FOREIGN KEY (EnvironmentId) REFERENCES Environments(Id) ON DELETE SET NULL,
            UNIQUE(JobId, Position)
        );

        CREATE TABLE IF NOT EXISTS JobTriggers (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            JobId INTEGER NOT NULL,
            Kind INTEGER NOT NULL,
            ScheduleKind INTEGER,
            IntervalMinutes INTEGER,
            LocalTime TEXT,
            DaysOfWeekMask INTEGER NOT NULL DEFAULT 0,
            TimeZoneId TEXT,
            NextRunUTC TEXT,
            LastRunUTC TEXT,
            FOREIGN KEY (JobId) REFERENCES Jobs(Id),
            UNIQUE(JobId, Kind)
        );

        CREATE TABLE IF NOT EXISTS JobRuns (
            Id TEXT PRIMARY KEY,
            JobId INTEGER NOT NULL,
            TriggerKind INTEGER NOT NULL,
            TriggerKey TEXT NOT NULL UNIQUE,
            Status INTEGER NOT NULL,
            JobName TEXT NOT NULL,
            ProjectPath TEXT NOT NULL,
            Llm INTEGER NOT NULL,
            EnvironmentId INTEGER,
            EnvironmentName TEXT,
            TimeoutMinutes INTEGER NOT NULL,
            SessionId TEXT,
            QueuedUTC TEXT NOT NULL,
            StartedUTC TEXT,
            EndedUTC TEXT,
            ExitCode INTEGER,
            ErrorMessage TEXT,
            CancelRequested INTEGER NOT NULL DEFAULT 0,
            OwnerProcessId INTEGER,
            LaunchedUTC TEXT,
            LaunchMinimized INTEGER NOT NULL DEFAULT 0,
            DeletedUTC TEXT,
            FOREIGN KEY (JobId) REFERENCES Jobs(Id)
        );

        CREATE TABLE IF NOT EXISTS JobRunActions (
            Id TEXT PRIMARY KEY,
            RunId TEXT NOT NULL,
            SourceActionId TEXT,
            Position INTEGER NOT NULL,
            Kind INTEGER NOT NULL,
            Status INTEGER NOT NULL,
            EnvironmentId INTEGER,
            EnvironmentName TEXT,
            Llm INTEGER NOT NULL DEFAULT 0,
            ScriptPath TEXT,
            ScriptRuntime INTEGER,
            ArgumentsJson TEXT NOT NULL DEFAULT '[]',
            WorkingDirectory TEXT,
            TimeoutSeconds INTEGER NOT NULL DEFAULT 0,
            ApprovedHash TEXT,
            SessionId TEXT,
            StartedUTC TEXT,
            EndedUTC TEXT,
            ExitCode INTEGER,
            ErrorMessage TEXT,
            StandardOutput TEXT NOT NULL DEFAULT '',
            StandardError TEXT NOT NULL DEFAULT '',
            FOREIGN KEY (RunId) REFERENCES JobRuns(Id) ON DELETE CASCADE,
            UNIQUE(RunId, Position)
        );

        CREATE TABLE IF NOT EXISTS JobSchedulerLease (
            LeaseName TEXT PRIMARY KEY,
            OwnerId TEXT NOT NULL,
            ExpiresUTC TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS JobProjectRoots (
            OwnerId TEXT PRIMARY KEY,
            ProjectPath TEXT NOT NULL,
            ExpiresUTC TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_jobs_project ON Jobs(ProjectPath, Enabled, DeletedUTC);
        CREATE INDEX IF NOT EXISTS idx_job_actions_job ON JobActions(JobId, Position);
        CREATE INDEX IF NOT EXISTS idx_job_triggers_due ON JobTriggers(Kind, NextRunUTC);
        CREATE INDEX IF NOT EXISTS idx_job_runs_queue ON JobRuns(Status, QueuedUTC);
        CREATE INDEX IF NOT EXISTS idx_job_runs_job ON JobRuns(JobId, QueuedUTC DESC);
        CREATE INDEX IF NOT EXISTS idx_job_run_actions_run ON JobRunActions(RunId, Position);
        """;
}

public sealed class EnvironmentDeleteRollbackException : Exception
{
    internal EnvironmentDeleteRollbackException(int environmentId, Exception deleteException, Exception rollbackException)
        : base($"Could not confirm rollback while deleting environment {environmentId}.", new AggregateException(deleteException, rollbackException))
    {
    }
}
