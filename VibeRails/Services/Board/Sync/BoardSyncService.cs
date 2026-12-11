using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using VibeRails.DTOs;
using VibeRails.Services.LlmClis;
using VibeRails.Services.Board.Tracker;
using VibeRails.Services.Diagnostics;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Utils;

namespace VibeRails.Services.Board.Sync;

/// <summary>What the board editor shows: whether the board is published, where, and how the last sync went.</summary>
public sealed record BoardSyncStatus(
    string BoardId,
    bool Published,
    bool Enabled,
    string? RemoteBoardId,
    string? RemoteUrl,
    long Cursor,
    int Unsent,
    DateTime? LastSyncUtc,
    string? LastError,
    bool Configured,
    int Rejected = 0,
    IReadOnlyList<BoardSyncRejectedEntry>? RejectedEntries = null,
    int Skipped = 0,
    IReadOnlyList<BoardSyncSkippedEntry>? SkippedEntries = null,
    bool ActivityEnabled = false,
    bool IsJiraBoard = false,
    string? RemoteProvider = null,
    bool Shared = false,
    // "pro_required" while the stored reason is the Pro plan pause, with who pays ("account" or
    // "board_owner"), so the dashboard can offer Upgrade or say that the owner must renew.
    string? PausedCode = null,
    string? PausedPayer = null);

public interface IBoardSyncService
{
    /// <summary>Null when the board does not exist in the project.</summary>
    Task<BoardSyncStatus?> GetStatusAsync(string projectPath, string boardId, CancellationToken cancellationToken);

    /// <summary>
    /// Saves this board's publication choice. Enabling syncs immediately when configured.
    /// The retired includeActivity switch has no effect; activity follows board sync.
    /// </summary>
    Task<BoardSyncStatus?> SetPublishedAsync(string projectPath, string boardId, bool enabled, CancellationToken cancellationToken, bool includeActivity = false);

    /// <summary>Resumes publication and syncs this board now; sync errors land in the status.</summary>
    Task<BoardSyncStatus?> SyncNowAsync(string projectPath, string boardId, CancellationToken cancellationToken);

    /// <summary>Every new or unpaused local board when configured. One failure never stops the next.</summary>
    Task SyncDueAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Push-then-pull of Card Log entries between a local board and its copy on viberails.ai (VB-51).
/// Push sends every unsent entry oldest first and records the server sequence each received. Pull
/// reads the server's entries after the cursor and applies the ones this machine has never seen
/// through the store's stamped writes, so a web change becomes a normal local change (lane
/// Automations included) whose log row already counts as sent. Two sides editing the same field
/// are resolved on the server by arrival order; locally a field with an unsent edit is left alone,
/// because that edit reaches the server after the web one and wins there.
/// </summary>
public sealed partial class BoardSyncService(
    IBoardStore store,
    IBoardSyncClient client,
    BoardSyncLock syncLock,
    IFeatureLog featureLog,
    BoardSyncActivityCache activityCache,
    TimeProvider? timeProvider = null,
    IAccountEntitlements? entitlements = null,
    BoardSyncProPause? proPause = null,
    ModelCatalogClient? modelCatalog = null) : IBoardSyncService
{
    public const string FeatureName = "board-sync";

    /// <summary>
    /// VIBE-235: the owner's local board is the source of truth and collaborators read it on
    /// viberails.ai. A board imported from another account's share (VB-52) is kept but never syncs.
    /// </summary>
    public const string SharedBoardReadOnlyMessage = BoardAccess.ReadOnlyMessage;

    // Bounds one tick: 25 × 20 entries each way. A board further behind catches up over ticks.
    private const int MaxPushBatchesPerSync = 25;
    private const int PushBatchSize = 20;
    private const int PullPageSize = 20;
    private const int MaxPullPagesPerSync = 25;
    private const int MaxErrorLength = 500;
    // Per board link, how many retained rejections remained after this process last checked them with the hosted board.
    private static readonly ConcurrentDictionary<string, int> RejectionsChecked = new(StringComparer.Ordinal);

    public async Task<BoardSyncStatus?> GetStatusAsync(string projectPath, string boardId, CancellationToken cancellationToken)
    {
        var board = await store.GetBoardAsync(projectPath, boardId, cancellationToken);
        if (board is null)
            return null;
        return await StatusAsync(board, await store.GetSyncLinkAsync(projectPath, boardId, cancellationToken), cancellationToken);
    }

    public async Task<BoardSyncStatus?> SetPublishedAsync(string projectPath, string boardId, bool enabled, CancellationToken cancellationToken, bool includeActivity = false)
    {
        using var held = syncLock.TryAcquire()
            ?? throw new BoardValidationException("A Board sync is already running. Try again when it finishes.");
        var board = await store.GetBoardAsync(projectPath, boardId, cancellationToken);
        if (board is null)
            return null;
        if (enabled && await store.DedicatedProviderAsync(projectPath, boardId, cancellationToken) is { } tracker)
            throw TrackerBoardRefused(tracker);
        if (enabled && await store.GetSyncLinkAsync(projectPath, boardId, cancellationToken) is { Imported: true })
            throw new BoardValidationException(SharedBoardReadOnlyMessage);
        var wasEnabled = board.SyncEnabled;
        board = await store.SetBoardSyncEnabledAsync(projectPath, boardId, enabled, cancellationToken);
        if (board is null) return null;
        if (!enabled)
            return await StatusAsync(board, await store.GetSyncLinkAsync(projectPath, boardId, cancellationToken), cancellationToken);
        var link = await EnsurePublishedAsync(board, cancellationToken, force: !wasEnabled);
        if (link is not null && client.IsConfigured) link = await SyncLinkAsync(link, cancellationToken, forceActivity: true);
        return await StatusAsync(await store.GetBoardAsync(projectPath, boardId, cancellationToken) ?? board, link, cancellationToken);
    }

    private async Task<BoardSyncLinkRecord?> EnsurePublishedAsync(BoardRecord board, CancellationToken cancellationToken, bool force = false)
    {
        var projectPath = board.ProjectPath;
        var boardId = board.Id;
        var existing = await store.GetSyncLinkAsync(projectPath, boardId, cancellationToken);
        if (existing is not null && await store.GetPendingSyncRebuildAsync(boardId, cancellationToken) is { } rebuild)
        {
            // VIBE-88: a relink mints a new key, so the destination changes while the account may not.
            if (client.IsConfigured && client.DestinationKey is { } configured && configured != rebuild.DestinationKey)
                return await RebindRebuildAsync(existing, rebuild, configured, cancellationToken);
            return existing;
        }
        if (existing is { Imported: true })
        {
            // Never publish a collaborator's cached board as a new owner, and since VIBE-235 never
            // sync it either (SyncLinkAsync returns it untouched). An import made before
            // VIBE-85 stored ActivitySchema 0, which an older binary on this machine reads as "not
            // published yet": bring the link up to the value new imports store so it leaves the
            // board alone. This is the link's own state, written on its ordinary sync tick.
            if (existing.ActivitySchema < BoardStore.ImportedLinkActivitySchema)
                existing = await store.SaveSyncLinkAsync(existing with { ActivitySchema = BoardStore.ImportedLinkActivitySchema }, cancellationToken) ?? existing;
            return existing;
        }
        if (!client.IsConfigured)
            return existing;
        if (!board.SyncEnabled)
            board = await store.SetBoardSyncEnabledAsync(projectPath, boardId, true, cancellationToken)
                ?? throw new BoardValidationException("The board no longer exists.");
        if (!force && existing is { Enabled: true, ActivitySchema: >= 1 } && existing.DestinationKey == client.DestinationKey)
            return existing;

        var layout = await ReadLayoutAsync(projectPath, board, cancellationToken);
        var destination = client.DestinationKey ?? throw new BoardValidationException("Board sync is not configured.");
        BoardSyncPublishResponse published;
        try
        {
            published = await client.PublishAsync(new BoardSyncPublishRequest(board.Id, board.Name, layout.Prefix, layout.Lanes,
                board.EffectiveDisplayPrefix, SourceRepository(board.ProjectPath), SourceComputer()), cancellationToken, destination);
        }
        catch (BoardSyncClientException ex)
        {
            featureLog.Write(FeatureName, "publish", Trim(ex.Message), board.Id, existing?.RemoteBoardId, "failed", LogLevel.Warning);
            // The plan's denial stays typed, so the route can answer with its code and the
            // scheduler can pause instead of retrying.
            if (ex.Code == ProDenial.Code) throw;
            // A dead or under-privileged key already says what to do (link again); no prefix.
            if (BoardSyncCredentials.IsKnown(ex.Code)) throw new BoardValidationException(ex.Message);
            throw new BoardValidationException("Publishing failed: " + ex.Message);
        }

        var remoteBoardId = published.RemoteBoardId.ToString("D");
        // The same local board published under another account's key is a different remote board:
        // start its ledger and cursor over.
        var remoteChanged = existing is not null && !string.Equals(existing.RemoteBoardId, remoteBoardId, StringComparison.OrdinalIgnoreCase);
        // VIBE-88: unless that copy already holds this board's history, as when an account this board was
        // published under before is linked again. Read that history first, before anything local changes,
        // so a failure leaves the link as it was and the next tick publishes and reads again.
        var hosted = remoteChanged && published.LastSeq > 0
            ? await ReadHostedHistoryAsync(existing! with { RemoteBoardId = remoteBoardId, DestinationKey = destination },
                published.LastSeq, cancellationToken)
            : null;
        if (remoteChanged)
            await store.ResetSentMarksAsync(board.Id, cancellationToken);
        // Entries the copy already stores keep the sequences it gave them and are not sent again. Resending
        // them in local order would be refused: an entry pulled from that copy can sit locally after one this
        // desktop pushed to it later, so the copy's own sequences are not in local order.
        if (hosted is { Count: > 0 } && await store.AdoptHostedLogEntriesAsync(board.Id, hosted, cancellationToken) is var adopted and > 0)
            featureLog.Write(FeatureName, "adopt", $"{adopted} entr{(adopted == 1 ? "y" : "ies")} the hosted copy already stores were recorded as sent.",
                board.Id, remoteBoardId, "ok");
        var link = await store.SaveSyncLinkAsync(new BoardSyncLinkRecord(
            board.Id,
            remoteBoardId,
            Cursor: remoteChanged ? 0 : existing?.Cursor ?? 0,
            Enabled: true,
            LayoutHash: layout.Hash,
            LastSyncUtc: remoteChanged ? null : existing?.LastSyncUtc,
            LastError: null,
            CreatedUtc: existing?.CreatedUtc ?? default,
            UpdatedUtc: DateTime.UtcNow,
            projectPath,
            board.Name, destination,
            ActivitySchema: 1,
            ActivityAfter: remoteChanged ? null : existing?.ActivityAfter), cancellationToken)
            ?? throw new BoardValidationException("That board no longer exists. Open the board again and retry.");

        var baseline = await store.WriteSyncBaselineAsync(projectPath, board.Id, cancellationToken);
        featureLog.Write(FeatureName, "publish", $"Published board \"{board.Name}\"; {baseline} card(s) given a baseline entry.", board.Id, remoteBoardId, "ok");
        return link;
    }

    public Task<BoardSyncStatus?> SyncNowAsync(string projectPath, string boardId, CancellationToken cancellationToken) =>
        SetPublishedAsync(projectPath, boardId, true, cancellationToken);

    public async Task SyncDueAsync(CancellationToken cancellationToken)
    {
        // Without a key nothing can leave the machine; the status view says so per board.
        if (!client.IsConfigured)
            return;
        // A root backend that lost the scheduler lease mid-sync may still be syncing; skip rather
        // than run the same board twice. The next interval tries again.
        using var held = syncLock.TryAcquire();
        if (held is null)
            return;
        var boards = await store.GetBoardsForSyncAsync(cancellationToken);
        foreach (var board in boards)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Remote Boards are a Pro feature of the hosted service. When this account's plan is
            // known not to include them, say so once on each link and stop: no request per board,
            // and none on the next tick. Asked per board (a cached answer) because a denial from
            // the board before flips it; a board list with nothing to sync never asks at all.
            if (entitlements is not null && !await entitlements.AllowsAsync(ProFeatures.RemoteBoards, cancellationToken))
            {
                await RecordAccountPauseAsync(boards, cancellationToken);
                return;
            }
            // Its owner's plan refused this one board: the others carry on, and it is asked again later.
            if (proPause?.IsOwnerPaused(board.Id) == true) continue;
            try
            {
                // A dedicated Jira or Azure DevOps board never uploads, even if its sync flag is set.
                if (await store.DedicatedProviderAsync(board.ProjectPath, board.Id, cancellationToken) is not null) continue;
                // VIBE-88: the host said this exact key expired or was revoked. It never works again, so
                // wait for a different key (Link account) or an explicit Sync now instead of asking every minute.
                if (await store.GetSyncLinkAsync(board.ProjectPath, board.Id, cancellationToken) is { Imported: false } stored
                    && stored.DestinationKey == client.DestinationKey && BoardSyncCredentials.IsDeadKeyReason(stored.LastError))
                    continue;
                // An imported shared board only gets its VIBE-85 link state here; SyncLinkAsync skips it.
                var link = await EnsurePublishedAsync(board, cancellationToken);
                if (link is not null) await SyncLinkAsync(link, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                NotePlanDenial(board.Id, ex);
                var message = ex is BoardValidationException or BoardSyncClientException ? Trim(ex.Message) : "Automatic board publication failed; retrying next minute.";
                var link = await store.GetSyncLinkAsync(board.ProjectPath, board.Id, cancellationToken);
                if (link is not null) await store.SaveSyncLinkAsync(link with { LastError = message }, cancellationToken);
                featureLog.Write(FeatureName, "publish", message, board.Id, link?.RemoteBoardId, "failed", LogLevel.Warning);
            }
        }
    }

    /// <summary>
    /// Writes the account's Pro pause as the visible reason on every owned, published link that does
    /// not already carry it. Comparing the stored text makes this once per pause, not once per tick;
    /// the next successful sync clears it like any other error. Nothing is deleted or unpublished.
    /// </summary>
    private async Task RecordAccountPauseAsync(IReadOnlyList<BoardRecord> boards, CancellationToken cancellationToken)
    {
        // Signed out (the key went away mid-tick) is not a plan pause; the status view already says so.
        if (!client.IsConfigured) return;
        foreach (var board in boards)
        {
            if (await store.DedicatedProviderAsync(board.ProjectPath, board.Id, cancellationToken) is not null) continue;
            var link = await store.GetSyncLinkAsync(board.ProjectPath, board.Id, cancellationToken);
            if (link is null || link.Imported || link.LastError == BoardSyncProPause.AccountMessage) continue;
            await store.SaveSyncLinkAsync(link with { LastError = BoardSyncProPause.AccountMessage }, cancellationToken);
            featureLog.Write(FeatureName, "pause", BoardSyncProPause.AccountMessage, board.Id, link.RemoteBoardId, "paused");
        }
    }

    /// <summary>
    /// What a <c>pro_required</c> failure pauses. This account's plan: every remote Board, through
    /// the entitlement snapshot (the HTTP client has already noted it; repeating it is harmless).
    /// The Board owner's plan: this board only, in memory, until the scheduler's bounded recheck
    /// (also the fallback for a host that has no entitlement snapshot to consult).
    /// </summary>
    private void NotePlanDenial(string boardId, Exception ex)
    {
        if (ex is not BoardSyncClientException { Code: ProDenial.Code } denied) return;
        if (denied.Payer == ProDenial.BoardOwnerPayer || entitlements is null) proPause?.PauseOwner(boardId);
        else if (!denied.PlanDenialNoted) entitlements.NoteDenied(denied.Feature ?? ProFeatures.RemoteBoards);
    }

    // ------------------------------------------------------------------ one board

    /// <summary>Push then pull. Every failure is recorded on the link and never thrown, except cancellation.</summary>
    private async Task<BoardSyncLinkRecord> SyncLinkAsync(BoardSyncLinkRecord link, CancellationToken cancellationToken, bool forceActivity = false)
    {
        // VIBE-235: an imported shared board never pushes, pulls or publishes activity, and its link
        // is left as it is: no network call, no status write. Its local cards and discussion stay.
        if (link.Imported)
            return link;
        try
        {
            if (link.DestinationKey is null || link.DestinationKey != client.DestinationKey)
                throw new BoardValidationException("The account changed during sync. Retrying with the configured account next minute.");
            try
            {
                link = await SyncOnceAsync(link, cancellationToken, forceActivity);
            }
            catch (BoardSyncClientException ex) when (ex.Code == BoardSyncWire.CodeBoardNotFound && !link.Imported)
            {
                // A missing remote board may be an intentional deletion. Keep local work,
                // stop automatic publication, and require Sync now to publish again.
                await store.SetBoardSyncEnabledAsync(link.ProjectPath, link.BoardId, false, cancellationToken);
                throw new BoardValidationException("The remote board no longer exists. Sync is paused and local work is retained. Use Sync now in Board settings to publish it again.");
            }
            proPause?.Resume(link.BoardId);
            return await store.SaveSyncLinkAsync(link with { LastSyncUtc = DateTime.UtcNow, LastError = null }, cancellationToken) ?? link;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            NotePlanDenial(link.BoardId, ex);
            var message = ex is BoardSyncClientException or BoardValidationException
                ? ex.Message
                : "Sync failed (" + ex.GetType().Name + "). Retry or check the connection.";
            featureLog.Write(FeatureName, "sync", Trim(message), link.BoardId, link.RemoteBoardId, "failed", LogLevel.Warning);
            // Push and pull persist progress as they go (the layout hash after a batch, the cursor
            // after each page). Record the error on the stored link rather than on the stale copy
            // this method holds, so a failure on page three never rewinds the cursor past pages one
            // and two and forces every later tick to re-fetch them.
            var current = await store.GetSyncLinkAsync(link.ProjectPath, link.BoardId, CancellationToken.None) ?? link;
            var failed = current with { LastError = Trim(message) };
            return await store.SaveSyncLinkAsync(failed, CancellationToken.None) ?? failed;
        }
    }

    private async Task<BoardSyncLinkRecord> SyncOnceAsync(BoardSyncLinkRecord link, CancellationToken cancellationToken, bool forceActivity)
    {
        if (await store.GetPendingSyncRebuildAsync(link.BoardId, cancellationToken) is { } pending)
            link = await ContinueOwnedRebuildAsync(link, pending, cancellationToken);
        else if (!link.Imported)
            await ConfirmRejectedEntriesAsync(link, cancellationToken);
        try
        {
            link = await PushAsync(link, cancellationToken);
        }
        catch (BoardSyncClientException ex) when (!link.Imported && ex.Code == BoardSyncWire.CodeWriteConflict)
        {
            // Ordinary contention retries normally. Only a validated regressed remote counter
            // establishes the restore/corruption case that authorizes owner-copy replacement.
            var known = Math.Max(link.Cursor, await store.GetMaxAcknowledgedSequenceAsync(link.BoardId, cancellationToken));
            var probe = await client.PullAsync(link.RemoteBoardId, 0, 1, cancellationToken, link.DestinationKey);
            ValidatePullPage(probe, 0, 1);
            if (probe.LastSeq >= known) throw;
            link = await RecoverOwnedHistoryAsync(link, new(null, probe.LastSeq), cancellationToken);
            link = await PushAsync(link, cancellationToken);
        }
        catch (BoardSyncHistoryConflictException conflict) when (!link.Imported)
        {
            // A malformed ACK alone must never reset receipts. First read and validate the
            // hosted history, then let the store prove that recorded entry identities diverged.
            link = await RecoverOwnedHistoryAsync(link, conflict, cancellationToken);
            link = await PushAsync(link, cancellationToken);
        }
        // Recovery snapshots can span several bounded ticks. Finish the local outbox before
        // reading the hosted projection, including after a restart or a lost acknowledgement.
        if (!link.Imported && await store.HasPendingSyncRecoveryAsync(link.BoardId, cancellationToken))
            return link;
        if (await store.GetPendingSyncRebuildAsync(link.BoardId, cancellationToken) is { Phase: "upload" } completed
            && await store.CountUnsentLogEntriesAsync(link.BoardId, cancellationToken) == 0)
        {
            await store.CompleteSyncRebuildAsync(completed.Id, cancellationToken);
            featureLog.Write(FeatureName, "rebuild", "Rebuilt the hosted copy from the local owner's board.",
                link.BoardId, link.RemoteBoardId, "ok");
            forceActivity = true;
        }
        link = await RefreshLayoutAsync(link, cancellationToken);
        link = await PullAsync(link, cancellationToken);
        link = await RefreshLayoutAsync(link, cancellationToken);
        // The host attributes each snapshot to the authenticated publisher: the owner, since
        // imported boards never reach this point (VIBE-235).
        return await BoardSyncActivity.RefreshAsync(store, client, activityCache, link, cancellationToken, forceActivity);
    }

    private async Task<BoardSyncLinkRecord> RefreshLayoutAsync(BoardSyncLinkRecord link, CancellationToken ct)
    {
        BoardRemoteDescriptor? remote;
        try { remote = await client.DescribeAsync(link.RemoteBoardId, ct, link.DestinationKey); }
        catch (BoardSyncClientException ex) when (!link.Imported && ex.Code == "http_404") { return link; } // Older hosted version.
        if (remote is null) return link;
        if (!string.Equals(remote.RemoteBoardId, link.RemoteBoardId, StringComparison.OrdinalIgnoreCase))
            throw new BoardValidationException("The server returned a different board identity.");
        var board = await store.GetBoardAsync(link.ProjectPath, link.BoardId, ct);
        if (board is null) return link;
        var columns = await store.GetColumnsAsync(link.ProjectPath, ct, link.BoardId);
        var prefix = link.RemoteKeyPrefix ?? await store.EnsureProjectKeyPrefixAsync(link.ProjectPath, ct);
        var hash = BoardLayoutHash.Compute(board.Name, prefix, board.EffectiveDisplayPrefix,
            columns.Select(c => new BoardRemoteLane(c.Id, c.Name, c.Color, c.Position)),
            columns.FirstOrDefault(c => c.IsDefaultForNewCards)?.Id);
        // A local change made during the network request belongs to the next push.
        if (hash != link.LayoutHash) return link;
        var applied = await store.ApplyRemoteLayoutAsync(link.ProjectPath, link.BoardId, remote, board, columns, ct);
        if (applied is null) return link;
        return await store.SaveSyncLinkAsync(link with { LayoutHash = applied }, ct)
            ?? link with { LayoutHash = applied };
    }

    private async Task<BoardSyncLinkRecord> PushAsync(BoardSyncLinkRecord link, CancellationToken cancellationToken)
    {
        var board = await store.GetBoardAsync(link.ProjectPath, link.BoardId, cancellationToken)
            ?? throw new BoardValidationException("The board no longer exists.");
        // A card an older binary created since publishing has no created entry, so without a baseline
        // nothing about it (its comments included) would ever leave the queue.
        var baseline = await store.WriteSyncBaselineAsync(link.ProjectPath, link.BoardId, cancellationToken);
        if (baseline > 0)
            featureLog.Write(FeatureName, "baseline", $"{baseline} card(s) without a created entry given a baseline entry.", link.BoardId, link.RemoteBoardId, "ok");
        var layout = await ReadLayoutAsync(link.ProjectPath, board, cancellationToken);
        var lastKnownSequence = Math.Max(link.Cursor, await store.GetMaxAcknowledgedSequenceAsync(link.BoardId, cancellationToken));
        var pushed = 0;
        for (var batch = 0; batch < MaxPushBatchesPerSync; batch++)
        {
            var unsent = await store.GetUnsentLogEntriesAsync(link.BoardId, PushBatchSize, cancellationToken);
            var sendLayout = !string.Equals(layout.Hash, link.LayoutHash, StringComparison.Ordinal);
            // Refresh owner source labels independently of the layout hash. An older persisted
            // layout hash must still match its unchanged layout so remote edits can be pulled.
            var sendSourceIdentity = !link.Imported && batch == 0;
            if (unsent.Count == 0 && !sendLayout && !sendSourceIdentity)
                break;

            var request = new BoardSyncPushRequest(
                sendLayout ? board.Name : null,
                sendLayout ? layout.Prefix : null,
                sendLayout ? layout.Lanes : null,
                unsent.Select(ToWire).ToList(), sendLayout ? board.EffectiveDisplayPrefix : null,
                link.Imported ? null : SourceRepository(board.ProjectPath), link.Imported ? null : SourceComputer());
            BoardSyncPushResponse response;
            try
            {
                response = await client.PushAsync(link.RemoteBoardId, request, cancellationToken, link.DestinationKey);
            }
            catch (BoardSyncClientException ex) when (ex.Code == BoardSyncWire.CodeInvalidEntry
                && ex.EntryId is { } rejectedId && unsent.Any(e => e.Entry.Id == rejectedId))
            {
                if (!await store.RejectLogEntryAsync(link.BoardId, ex.EntryId!, cancellationToken)) throw;
                featureLog.Write(FeatureName, "reject", "A rejected entry was retained locally; later entries can continue syncing.",
                    link.BoardId, link.RemoteBoardId, "rejected", LogLevel.Warning);
                continue;
            }
            ValidateAcknowledgement(response, unsent, lastKnownSequence);

            await store.MarkLogEntriesSentAsync(
                response.Accepted.Select(a => new KeyValuePair<string, long>(a.Id, a.Seq)).ToList(), cancellationToken);
            lastKnownSequence = response.LastSeq;
            pushed += response.Accepted.Count;
            if (sendLayout)
                link = await store.SaveSyncLinkAsync(link with { LayoutHash = layout.Hash }, cancellationToken) ?? link with { LayoutHash = layout.Hash };
            if (unsent.Count < PushBatchSize)
                break;
        }
        if (pushed > 0)
            featureLog.Write(FeatureName, "push", $"Pushed {pushed} Card Log entr{(pushed == 1 ? "y" : "ies")}.", link.BoardId, link.RemoteBoardId, "ok");
        return link;
    }

    /// <summary>
    /// VIBE-175. Hosted releases before 2026-10-25 compared a retried entry's timestamp at full precision with
    /// the stored, microsecond copy and answered "different content", so this desktop retained entries the
    /// board had in fact stored as rejected. A rejected creation also held back every later change to its card,
    /// and its protected fields made remote Start work report the card as unsynced. Ask the board which retained
    /// rejections it stores and record those as sent. Nothing is resent: an entry the board does not store stays
    /// rejected, and this process asks again only when the number of retained rejections changes.
    /// </summary>
    private async Task ConfirmRejectedEntriesAsync(BoardSyncLinkRecord link, CancellationToken ct)
    {
        var key = link.BoardId + "\n" + link.RemoteBoardId + "\n" + link.DestinationKey;
        var ids = await store.GetRejectedLogEntryIdsAsync(link.BoardId, ct);
        if (ids.Count == 0 || RejectionsChecked.TryGetValue(key, out var checkedCount) && checkedCount == ids.Count) return;
        var confirmed = 0;
        try
        {
            foreach (var chunk in ids.Chunk(BoardSyncHttpClient.MaxReceiptIds))
            {
                var response = await client.GetReceiptsAsync(link.RemoteBoardId, chunk, ct, link.DestinationKey);
                confirmed += await store.ConfirmRejectedLogEntriesAsync(link.BoardId,
                    [.. (response?.Receipts ?? []).OfType<BoardSyncReceiptWire>().Select(r => new BoardSyncHistoryEntry(r.Id, r.CardId, r.Kind, r.Seq))], ct);
            }
        }
        // A hosted release without the lookup, or one that refuses it, is asked again next tick. Any other
        // failure (plan, safety pause, network) is the push's own and fails this tick as the push would.
        catch (BoardSyncClientException ex) when (ex.Code is "http_404" or BoardSyncWire.CodeInvalidRequest) { return; }
        RejectionsChecked[key] = ids.Count - confirmed;
        if (confirmed > 0)
            featureLog.Write(FeatureName, "confirm-rejected",
                $"{confirmed} entr{(confirmed == 1 ? "y" : "ies")} kept as rejected were stored by the hosted board; recorded as sent.",
                link.BoardId, link.RemoteBoardId, "ok", LogLevel.Warning);
    }

    private static void ValidateAcknowledgement(BoardSyncPushResponse response, IReadOnlyList<BoardSyncOutboundEntry> sent, long cursor)
    {
        const string message = "The server returned an invalid sync acknowledgement; entries remain queued.";
        if (response.Accepted is null || response.Accepted.Count != sent.Count || response.LastSeq < 0)
            throw new BoardValidationException(message);
        var sequences = new HashSet<long>();
        long lastCreated = 0, lastOther = 0;
        for (var index = 0; index < sent.Count; index++)
        {
            var accepted = response.Accepted[index];
            if (accepted is null || accepted.Id != sent[index].Entry.Id || accepted.Seq <= 0
                || accepted.Seq > response.LastSeq || !sequences.Add(accepted.Seq))
                throw new BoardValidationException(message);
            // The outbox orders each group by insertion order. A new creation can move ahead
            // of a retried change whose ACK was lost; those groups may legitimately interleave
            // server sequences. Each group's own order must remain monotonic, including retries.
            if (sent[index].Entry.Kind == BoardSyncWire.KindCreated)
            {
                if (accepted.Seq <= lastCreated) throw new BoardValidationException(message);
                lastCreated = accepted.Seq;
            }
            else
            {
                if (accepted.Seq <= lastOther) throw new BoardValidationException(message);
                lastOther = accepted.Seq;
            }
        }
        if (response.LastSeq < cursor)
            throw new BoardSyncHistoryConflictException(null, response.LastSeq);
    }

    /// <summary>
    /// VIBE-88: the identity and sequence of every entry a hosted copy stores, read from the start in bounded
    /// pages, for <see cref="IBoardStore.AdoptHostedLogEntriesAsync"/>. Nothing is applied here; the ordinary
    /// pull that follows applies the entries this machine has never seen.
    /// </summary>
    private async Task<IReadOnlyList<BoardSyncHistoryEntry>> ReadHostedHistoryAsync(BoardSyncLinkRecord target, long lastSeq,
        CancellationToken ct)
    {
        const int pageSize = 200;
        const int maxPages = 1000;
        var history = new List<BoardSyncHistoryEntry>();
        long cursor = 0;
        try
        {
            for (var page = 0; page < maxPages; page++)
            {
                var response = await ReadRecoveryPageAsync(target, cursor, pageSize, ct);
                ValidatePullPage(response, cursor, pageSize);
                foreach (var entry in response.Entries)
                {
                    history.Add(new(entry.Id, entry.CardId, entry.Kind, entry.Seq));
                    cursor = entry.Seq;
                }
                if (!response.HasMore || cursor >= lastSeq) return history;
            }
        }
        catch (BoardSyncClientException ex) when (ex.Code != ProDenial.Code)
        {
            throw new BoardValidationException(BoardSyncCredentials.IsKnown(ex.Code) ? ex.Message : "Publishing failed: " + ex.Message);
        }
        throw new BoardValidationException("The hosted copy's history is too long to read; local work is retained.");
    }

    private async Task<BoardSyncLinkRecord> RecoverOwnedHistoryAsync(BoardSyncLinkRecord link,
        BoardSyncHistoryConflictException conflict, CancellationToken ct)
    {
        const int pageSize = 200;
        const int maxPages = 1000;
        var history = new List<BoardSyncHistoryEntry>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        long cursor = 0;
        long? boundary = null;
        for (var page = 0; page < maxPages; page++)
        {
            var response = await ReadRecoveryPageAsync(link, cursor, pageSize, ct);
            ValidatePullPage(response, cursor, pageSize);
            boundary ??= response.LastSeq;
            if (response.LastSeq < boundary)
                throw new BoardValidationException("Hosted history changed during recovery; entries remain queued for retry.");
            var reachedBoundary = false;
            foreach (var entry in response.Entries)
            {
                if (entry.Seq > boundary) { reachedBoundary = true; break; }
                if (!ids.Add(entry.Id))
                    throw new BoardValidationException("The server returned duplicate recovery identities; entries remain queued.");
                history.Add(new(entry.Id, entry.CardId, entry.Kind, entry.Seq));
                cursor = entry.Seq;
            }
            if (!response.HasMore || reachedBoundary || cursor >= boundary)
            {
                // A forged ACK which reused another entry's number is still invalid. The
                // server's actual history must corroborate this specific receipt before repair.
                if (conflict.EntryId is not null && !history.Any(e => e.EntryId == conflict.EntryId && e.Seq == conflict.Sequence))
                    throw conflict;
                if (client.DestinationKey != link.DestinationKey)
                    throw new BoardValidationException("The account changed during recovery; entries remain queued.");
                var remote = await client.DescribeAsync(link.RemoteBoardId, ct, link.DestinationKey);
                if (remote is not null) await RequireRebuildOwnerAsync(link, remote);
                var current = await store.GetSyncLinkAsync(link.ProjectPath, link.BoardId, ct) ?? throw conflict;
                var repaired = await store.ReconcileOwnedSyncHistoryAsync(current, history, boundary.Value, ct)
                    ?? throw conflict;
                featureLog.Write(FeatureName, "recover", "Reconciled restored hosted history; queued current local values as authoritative.",
                    link.BoardId, link.RemoteBoardId, "ok", LogLevel.Warning);
                // Servers predating owner descriptors retain the existing in-place repair;
                // deletion requires explicit confirmation of the exact remote board's owner.
                if (remote is null) return repaired;
                var rebuild = await store.BeginSyncRebuildAsync(repaired, ct)
                    ?? throw new BoardValidationException("The board changed during recovery; local work is retained.");
                return await ContinueOwnedRebuildAsync(repaired, rebuild, ct);
            }
        }
        throw new BoardValidationException("Hosted history exceeds the automatic recovery limit; entries remain queued.");
    }

    private async Task<BoardSyncPullResponse> ReadRecoveryPageAsync(BoardSyncLinkRecord link, long cursor, int pageSize, CancellationToken ct)
    {
        for (var retry = 0; ; retry++)
        {
            try { return await client.PullAsync(link.RemoteBoardId, cursor, pageSize, ct, link.DestinationKey); }
            catch (BoardSyncClientException ex) when (ex.Status == 429 && retry < 4)
            {
                var seconds = Math.Clamp((ex.RetryAfter ?? TimeSpan.FromSeconds(15)).TotalSeconds, 1, 60);
                featureLog.Write(FeatureName, "recover-wait", "Hosted history read is rate limited; waiting before retrying the same page.",
                    link.BoardId, link.RemoteBoardId, "retry");
                await Task.Delay(TimeSpan.FromSeconds(seconds), timeProvider ?? TimeProvider.System, ct);
            }
        }
    }

    private async Task<BoardSyncLinkRecord> PullAsync(BoardSyncLinkRecord link, CancellationToken cancellationToken)
    {
        // Each newer version gets one attempt at the entries an earlier one skipped: the pull goes back to
        // just before the earliest of them. Entries already here are recognised by id and passed again,
        // and a replayed change leaves alone every field a later entry changed (GetFieldsChangedAfterAsync).
        if (await store.RetrySkippedSyncEntriesAsync(link.BoardId, VersionInfo.Version, cancellationToken) is long retryFrom)
        {
            featureLog.Write(FeatureName, "retry", $"Pulling again after sequence {retryFrom}: web entries an earlier version skipped get another attempt.",
                link.BoardId, link.RemoteBoardId, "ok");
            link = link with { Cursor = retryFrom };
        }
        var applied = 0;
        var skipped = 0;
        for (var page = 0; page < MaxPullPagesPerSync; page++)
        {
            var response = await client.PullAsync(link.RemoteBoardId, link.Cursor, PullPageSize, cancellationToken, link.DestinationKey);
            ValidatePullPage(response, link.Cursor);
            ReportCardKeyCompatibility(response);
            // Lanes are read per page: a pulled entry may have just moved or created cards.
            var columns = await store.GetColumnsAsync(link.ProjectPath, cancellationToken, link.BoardId);
            foreach (var entry in response.Entries)
            {
                // Own pushed entries come back too; they, and anything applied by an earlier
                // interrupted pass, already exist under their id.
                if (!await store.HasLogEntryAsync(entry.Id, cancellationToken))
                {
                    try
                    {
                        if (await ApplyAsync(link, columns, entry, cancellationToken))
                            applied++;
                    }
                    catch (BoardValidationException ex)
                    {
                        // Permanent for this version: no retry makes it able to apply the entry, and waiting
                        // on it would hold back everything after it. It is recorded with this version, logged
                        // and counted in the status view; a newer version tries it again. Transient failures
                        // (a busy database) still throw and retry.
                        await store.RecordSkippedSyncEntryAsync(link.BoardId,
                            new BoardSyncSkippedEntry(entry.Id, entry.Seq, entry.CardKey, SkippedKind(entry.Kind), Trim(ex.Message)),
                            VersionInfo.Version, cancellationToken);
                        featureLog.Write(FeatureName, "skip", $"Skipped remote entry {entry.Id} ({SkippedKind(entry.Kind)} on {entry.CardKey}): {Trim(ex.Message)}",
                            link.BoardId, link.RemoteBoardId, "skipped", LogLevel.Warning);
                        skipped++;
                    }
                }
                link = link with { Cursor = entry.Seq };
            }
            link = await store.SaveSyncLinkAsync(link, cancellationToken) ?? link;
            if (!response.HasMore)
                break;
        }
        if (applied > 0)
            featureLog.Write(FeatureName, "pull", $"Applied {applied} web entr{(applied == 1 ? "y" : "ies")}.", link.BoardId, link.RemoteBoardId, "ok");
        if (skipped > 0)
            featureLog.Write(FeatureName, "pull", $"Skipped {skipped} web entr{(skipped == 1 ? "y" : "ies")} this version cannot apply.", link.BoardId, link.RemoteBoardId, "skipped", LogLevel.Warning);
        return link;
    }

    private static void ValidatePullPage(BoardSyncPullResponse response, long cursor, int pageSize = PullPageSize)
    {
        const string message = "The server returned an invalid sync page.";
        if (response.Entries is null || response.Entries.Count > pageSize || response.LastSeq < cursor
            || (response.HasMore && response.Entries.Count == 0))
            throw new BoardValidationException(message);
        // Check the entire page before applying any of it, including entries already held locally.
        // Sequences only rise. A gap (a sequence the server no longer serves) is passed over: requiring
        // cursor + 1 would stop every later tick on it for good.
        foreach (var entry in response.Entries)
        {
            if (entry is null || entry.Seq <= cursor || entry.Seq > response.LastSeq)
                throw new BoardValidationException(message);
            ValidatePulledEntryShape(entry);
            cursor = entry.Seq;
        }
        // More can follow only a page that stopped short of the advertised end; a final page may stop
        // short of it too, when the newest sequences are gaps.
        if (response.HasMore && cursor >= response.LastSeq)
            throw new BoardValidationException(message);
    }

    /// <summary>A bounded label for an entry kind this version may not know, for the skipped-entry record.</summary>
    private static string SkippedKind(string? kind) =>
        IsOpaqueId(kind) && kind!.Length <= 32 ? kind : "unknown";

    /// <summary>
    /// Applies and retains one unseen entry. A <see cref="BoardValidationException"/> means this
    /// version can never apply it (unsupported kind or value, conflicting identity, a card of another
    /// board or one that never reached this machine): the pull records and passes it, and a newer
    /// version tries it again. Losing field edits are retained by the store without overwriting later
    /// local changes.
    /// </summary>
    private async Task<bool> ApplyAsync(BoardSyncLinkRecord link, IReadOnlyList<BoardColumnRecord> columns, BoardSyncPulledEntryWire entry, CancellationToken cancellationToken)
    {
        ValidatePulledEntryContent(entry, link.Imported);
        // Web assignments can arrive before the first local picker opens. Use the same bounded
        // refresh and last-good catalog before normalizing a speed on creation or reassignment.
        if (modelCatalog is not null && BoardSyncWire.FieldTo(entry.Changes, BoardSyncWire.FieldLaunchOptions)
                is { ValueKind: JsonValueKind.Object } options && options.TryGetProperty("speed", out _))
            await modelCatalog.GetAsync(cancellationToken);
        var author = ToAuthor(entry.Author);
        var stamp = new BoardSyncStamp(entry.Id, entry.Seq, entry.CreatedUtc, entry.Body, entry.Changes?.GetRawText(), link.BoardId);
        bool applied;
            switch (entry.Kind)
            {
                case BoardSyncWire.KindCreated:
                {
                    var draft = NewCardFrom(entry.Changes, columns, link.BoardId);
                    if (BoardSyncWire.FieldTo(entry.Changes, "clonedFrom") is { ValueKind: JsonValueKind.String } source)
                    {
                        var parent = await store.FindCardAsync(link.ProjectPath, source.GetString()!, cancellationToken);
                        // The server only permits a live parent on this same board. A locally deleted
                        // parent stays deleted; importing its child must not resurrect it or fail.
                        if (parent is not null && parent.BoardId == link.BoardId && parent.Id != entry.CardId)
                            draft = draft with { LinkedCardIds = [parent.Id] };
                    }
                    applied = await store.CreateSyncedCardAsync(link.ProjectPath, entry.CardId, entry.CardKey,
                        draft, author, stamp, cancellationToken) is not null;
                    break;
                }

                case BoardSyncWire.KindChange:
                {
                    // The store checks for later local edits inside the same transaction as the
                    // write. The complete remote log entry survives even when no field changes.
                    var patch = await WithRemoteLaunchOptionsAsync(link.ProjectPath, entry.CardId, entry.Changes, PatchFrom(entry.Changes, columns), cancellationToken);
                    applied = await store.UpdateSyncedCardAsync(link.ProjectPath, entry.CardId, patch, author, stamp, cancellationToken) is not null;
                    break;
                }

                case BoardSyncWire.KindDeleted:
                {
                    applied = await store.DeleteSyncedCardAsync(link.ProjectPath, entry.CardId, author, stamp, cancellationToken);
                    break;
                }

                case BoardSyncWire.KindRestored when link.Imported:
                    applied = await store.RestoreSharedCardAsync(link.ProjectPath, entry.CardId, author, stamp, cancellationToken);
                    break;

                case BoardSyncWire.KindComment:
                case BoardSyncWire.KindNote:
                {
                    if (entry.Body.Length > BoardService.MaxCommentLength)
                        throw new BoardValidationException("The remote comment exceeds the local size limit.");
                    applied = await store.AddSyncedCommentAsync(link.ProjectPath, entry.CardId, author, entry.Body, entry.Kind, stamp, cancellationToken) is not null;
                    break;
                }

                default:
                    throw new BoardValidationException("This version cannot apply remote entry kind: " + SkippedKind(entry.Kind));
            }
        // Entries apply in server order, so a card's creation came first: a card still missing now
        // was never created here (its creation was skipped or belongs to another project).
        if (!applied)
            throw new BoardValidationException("The remote entry refers to a card this machine does not have.");
        return true;
    }

    // ------------------------------------------------------------------ mapping

    private async Task<(string Prefix, List<BoardSyncLaneWire> Lanes, string Hash)> ReadLayoutAsync(string projectPath, BoardRecord board, CancellationToken cancellationToken)
    {
        var link = await store.GetSyncLinkAsync(projectPath, board.Id, cancellationToken);
        var prefix = link?.RemoteKeyPrefix ?? await store.EnsureProjectKeyPrefixAsync(projectPath, cancellationToken);
        var lanes = (await store.GetColumnsAsync(projectPath, cancellationToken, board.Id))
            .OrderBy(c => c.Position)
            .Select((c, index) => new BoardSyncLaneWire(c.Id, c.Name, string.IsNullOrWhiteSpace(c.Color) ? null : c.Color, index, c.IsDefaultForNewCards))
            .ToList();
        var hash = BoardLayoutHash.Compute(board.Name, prefix, board.EffectiveDisplayPrefix,
            lanes.Select(l => new BoardRemoteLane(l.Id, l.Name, l.Color, l.Position)),
            lanes.FirstOrDefault(l => l.IsDefaultForNewCards)?.Id);
        return (prefix, lanes, hash);
    }

    internal static BoardSyncEntryWire ToWire(BoardSyncOutboundEntry outbound)
    {
        var entry = outbound.Entry;
        var changes = entry.Kind is BoardSyncWire.KindDeleted or BoardSyncWire.KindRestored ? null : PortableChanges(entry.Changes);
        // Generated summaries may contain machine-local environment ids. The portable fields
        // provide the full values; comments/notes remain the user's verbatim text.
        var body = entry.Kind is BoardSyncWire.KindCreated or BoardSyncWire.KindChange
            ? entry.Kind == BoardSyncWire.KindCreated ? "Created" : "Changed: " + string.Join(", ", changes?.EnumerateObject().Select(p => p.Name) ?? [])
            : entry.Body;
        return new BoardSyncEntryWire(
            entry.Id,
            entry.CardId,
            outbound.CardKey,
            entry.Kind,
            new BoardSyncAuthorWire(entry.Author.Kind, entry.Author.Label, entry.Author.Cli),
            body,
            entry.CreatedUtc,
            changes);
    }

    private static JsonElement? PortableChanges(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var source = JsonNode.Parse(json)?.AsObject() ?? throw new BoardValidationException("A local change entry is invalid.");
        var portable = new JsonObject();
        // "context" is not a card field: it is the agent-context sample a launch records (VB-63,
        // BoardStore.ContextSamples.cs). The hosted contract stores unknown change fields verbatim
        // and never applies them, so the numbers reach viberails.ai without a server change.
        // "research" is a version of the card's research (VIBE-410): its text and one-line summary.
        // Every research change is kept there too, which is the owner's backup requirement.
        foreach (var field in new[] { "displayId", "title", "description", "type", "priority", "points", "assignee", BoardSyncWire.FieldLaunchOptions, "tags", "blocked", "flagged", "lane", "deletedComment", BoardStore.ContextChangeField, BoardAttention.ChangeField, BoardCommentPurpose.ChangeField, BoardResearchText.ChangeField })
        {
            if (source[field] is not JsonObject values) continue;
            var copy = new JsonObject();
            foreach (var name in new[] { "from", "to" })
            {
                if (!values.ContainsKey(name)) continue;
                var value = values[name];
                if (field == "assignee" && value is not null)
                {
                    var text = value.GetValue<string>();
                    copy[name] = BoardSelection.TryParse(text, out var selection) ? "base:" + selection!.Cli : null;
                }
                else if (field == BoardSyncWire.FieldLaunchOptions) copy[name] = PortableLaunchOptions(value);
                else copy[name] = value?.DeepClone();
            }
            portable[field] = copy;
        }
        using var document = JsonDocument.Parse(portable.ToJsonString());
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Only the four portable settings, and only values the hosted contract accepts: an older local
    /// value it would refuse is left out rather than failing the whole push. YOLO never leaves.
    /// </summary>
    private static JsonNode? PortableLaunchOptions(JsonNode? value)
    {
        if (value is not JsonObject source) return null;
        var portable = new JsonObject();
        foreach (var name in new[] { "model", "effort", "mode", "speed" })
        {
            if (source[name] is not JsonValue option || !option.TryGetValue<string>(out var text) || text.Length == 0) continue;
            var accepted = name switch
            {
                "model" => BaseLlmOptionsBuilder.IsValidModelName(text),
                "effort" => text is "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" or "ultra",
                "mode" => text is "plan" or "interactive" or "autopilot" or "accept-edits" or "auto" or "build",
                _ => text is "fast" or "ultrafast"
            };
            if (accepted) portable[name] = text;
        }
        return portable.Count == 0 ? null : portable;
    }

    /// <summary>
    /// Pulled launch settings (VIBE-104) become CLI arguments on this machine, so they are never
    /// trusted as sent. Only model, effort, mode and speed are read; <see cref="BaseLlmOptionsBuilder.Normalize"/>
    /// re-validates them for the card's base CLI; anything it refuses is dropped and the card keeps
    /// its settings. Dropping is not skipping: sync and launches continue. YOLO is never read from
    /// the server; <paramref name="keepYolo"/> carries this machine's own choice forward.
    /// </summary>
    private static (bool Apply, BaseLlmOptions? Options) RemoteLaunchOptions(string? assignee, JsonElement to, bool keepYolo)
    {
        if (!BoardSelection.TryParse(assignee, out var selection) || selection!.IsEnvironment || selection.IsPreset)
            return (to.ValueKind == JsonValueKind.Null, null); // Saved environments and Agents use their own settings.
        if (to.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object)) return (false, null);
        string? Read(string name) => to.ValueKind == JsonValueKind.Object && to.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        try
        {
            return (true, BaseLlmOptionsBuilder.Normalize(selection.Llm,
                new BaseLlmOptions(Read("model"), Read("effort"), Read("mode"), keepYolo, Read("speed"))));
        }
        catch (ArgumentException)
        {
            return (false, null);
        }
    }

    /// <summary>
    /// Adds a pulled change's launch settings to its patch, resolved against the card's resulting
    /// assignee. A new assignee without settings starts from the CLI defaults, as a local change does.
    /// </summary>
    private async Task<BoardCardPatch> WithRemoteLaunchOptionsAsync(string project, string cardId, JsonElement? changes,
        BoardCardPatch patch, CancellationToken cancellationToken)
    {
        var options = BoardSyncWire.FieldTo(changes, BoardSyncWire.FieldLaunchOptions);
        if (options is null && !patch.ClearAssignee && patch.Assignee is null) return patch;
        var card = await store.FindCardAsync(project, cardId, cancellationToken);
        if (card is null) return patch; // The store reports the missing card.
        var assignee = patch.ClearAssignee ? null : patch.Assignee ?? card.Assignee;
        var sameAssignee = string.Equals(assignee, card.Assignee, StringComparison.Ordinal);
        var resolved = options is { } to ? RemoteLaunchOptions(assignee, to, sameAssignee && card.BaseLlmOptions?.Yolo == true) : (Apply: false, Options: null);
        if (resolved.Apply)
            return patch with { BaseLlmOptions = resolved.Options, ClearBaseLlmOptions = resolved.Options is null };
        return sameAssignee ? patch : patch with { ClearBaseLlmOptions = card.BaseLlmOptions is not null };
    }

    private static BoardAuthor ToAuthor(BoardSyncAuthorWire author)
    {
        var kind = author.Kind is BoardAuthor.UserKind or BoardAuthor.AgentKind or BoardAuthor.SystemKind ? author.Kind : BoardAuthor.UserKind;
        var label = string.IsNullOrWhiteSpace(author.Label) ? (kind == BoardAuthor.UserKind ? "Web user" : "viberails.ai") : author.Label.Trim();
        return new BoardAuthor(kind, label, string.IsNullOrWhiteSpace(author.Cli) ? null : author.Cli, null);
    }

    /// <summary>A web-created card from its <c>created</c> entry. A lane this board no longer has falls back to its first lane.</summary>
    private static NewBoardCard NewCardFrom(JsonElement? changes, IReadOnlyList<BoardColumnRecord> columns, string boardId)
    {
        var laneId = BoardSyncWire.FieldTo(changes, BoardSyncWire.FieldLane) is { ValueKind: JsonValueKind.String } lane ? lane.GetString() : null;
        var column = columns.FirstOrDefault(c => string.Equals(c.Id, laneId, StringComparison.Ordinal))
            ?? columns.OrderBy(c => c.Position).FirstOrDefault()
            ?? throw new BoardValidationException("The board has no lanes.");
        var title = TryString(changes, BoardSyncWire.FieldTitle, BoardService.NormalizeTitle)
            ?? throw new BoardValidationException("A remote creation is missing its title.");
        var description = TryString(changes, BoardSyncWire.FieldDescription, BoardService.NormalizeDescription) ?? string.Empty;
        var type = TryString(changes, BoardSyncWire.FieldType, BoardService.NormalizeCardType) ?? BoardCardTypes.Default;
        var priority = TryString(changes, BoardSyncWire.FieldPriority, BoardService.NormalizePriority) ?? "medium";
        var points = BoardSyncWire.FieldTo(changes, BoardSyncWire.FieldPoints) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var value) ? value : (int?)null;
        var assignee = TryString(changes, BoardSyncWire.FieldAssignee, BoardService.NormalizeAssignee);
        var tags = TagsFrom(changes) ?? [];
        var blocked = BoardSyncWire.FieldTo(changes, BoardSyncWire.FieldBlocked) is { ValueKind: JsonValueKind.True };
        var flagged = BoardSyncWire.FieldTo(changes, BoardSyncWire.FieldFlagged) is { ValueKind: JsonValueKind.True };
        var options = BoardSyncWire.FieldTo(changes, BoardSyncWire.FieldLaunchOptions) is { } to ? RemoteLaunchOptions(assignee, to, keepYolo: false).Options : null;
        return new NewBoardCard(column.Id, title, description, assignee, priority, points, tags, blocked, options, type, boardId, flagged, DisplayId: TryString(changes, "displayId", value => BoardDisplayIds.Normalize(value!)));
    }

    /// <summary>
    /// The fields of a <c>change</c> entry as a patch. Fields a later local edit or a retained
    /// rejection owns are removed by the store inside the write transaction, not here.
    /// </summary>
    private static BoardCardPatch PatchFrom(JsonElement? changes, IReadOnlyList<BoardColumnRecord> columns)
    {
        var patch = new BoardCardPatch();
        if (changes is not { ValueKind: JsonValueKind.Object } root)
            return patch;
        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object || !property.Value.TryGetProperty("to", out var to))
                continue;
            switch (property.Name)
            {
                case "displayId":
                    patch = patch with { DisplayId = TryNormalize(to, value => BoardDisplayIds.Normalize(value!)) };
                    break;
                case BoardSyncWire.FieldTitle:
                    patch = patch with { Title = TryNormalize(to, BoardService.NormalizeTitle) };
                    break;
                case BoardSyncWire.FieldDescription:
                    patch = patch with { Description = TryNormalize(to, BoardService.NormalizeDescription) };
                    break;
                case BoardSyncWire.FieldType:
                    patch = patch with { Type = TryNormalize(to, BoardService.NormalizeCardType) };
                    break;
                case BoardSyncWire.FieldPriority:
                    patch = patch with { Priority = TryNormalize(to, BoardService.NormalizePriority) };
                    break;
                case BoardSyncWire.FieldPoints:
                    if (to.ValueKind == JsonValueKind.Null)
                        patch = patch with { ClearPoints = true };
                    else if (to.ValueKind == JsonValueKind.Number && to.TryGetInt32(out var points))
                        patch = patch with { Points = points };
                    break;
                case BoardSyncWire.FieldAssignee:
                    if (to.ValueKind == JsonValueKind.Null)
                        patch = patch with { ClearAssignee = true };
                    else
                        patch = patch with { Assignee = TryNormalize(to, BoardService.NormalizeAssignee) };
                    break;
                case BoardSyncWire.FieldTags:
                    patch = patch with { Tags = TagsFrom(changes) };
                    break;
                case BoardSyncWire.FieldBlocked:
                    if (to.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        patch = patch with { Blocked = to.ValueKind == JsonValueKind.True };
                    break;
                case BoardSyncWire.FieldFlagged:
                    if (to.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        patch = patch with { Flagged = to.ValueKind == JsonValueKind.True };
                    break;
                case BoardSyncWire.FieldLane:
                    // Only a lane of this board: a lane deleted since is dropped, never invented.
                    if (to.ValueKind == JsonValueKind.String && columns.Any(c => string.Equals(c.Id, to.GetString(), StringComparison.Ordinal)))
                        patch = patch with { ColumnId = to.GetString() };
                    break;
            }
        }
        return patch;
    }

    private static IReadOnlyList<string>? TagsFrom(JsonElement? changes)
    {
        if (BoardSyncWire.FieldTo(changes, BoardSyncWire.FieldTags) is not { ValueKind: JsonValueKind.Array } array)
            return null;
        var tags = new List<string>();
        foreach (var tag in array.EnumerateArray())
        {
            if (tag.ValueKind == JsonValueKind.String)
                tags.Add(tag.GetString()!);
        }
        return BoardService.NormalizeTags(tags);
    }

    private static string? TryString(JsonElement? changes, string field, Func<string?, string?> normalize) =>
        BoardSyncWire.FieldTo(changes, field) is { } to ? TryNormalize(to, normalize) : null;

    /// <summary>Content validation has already refused invalid values; the pull counts those entries as skipped, never silently.</summary>
    private static string? TryNormalize(JsonElement to, Func<string?, string?> normalize)
    {
        if (to.ValueKind != JsonValueKind.String)
            return null;
        return normalize(to.GetString());
    }

    /// <summary>
    /// The page-level checks: identity, author and size bounds. A failure here is a malformed server
    /// response, so the whole page is refused and retried rather than any of it applied.
    /// </summary>
    private static void ValidatePulledEntryShape(BoardSyncPulledEntryWire entry)
    {
        if (!IsOpaqueId(entry.Id) || entry.CardId is null
            || entry.CardId.Length != 17 || !entry.CardId.StartsWith("card_", StringComparison.Ordinal)
            || entry.CardId.Skip(5).Any(c => !"0123456789abcdef".Contains(c))
            || !IsWireCardKey(entry.CardKey)
            || entry.Author is null
            || entry.Author.Kind is not (BoardAuthor.UserKind or BoardAuthor.AgentKind or BoardAuthor.SystemKind)
            || entry.Author.Label is { Length: > BoardSyncWire.MaxAuthorLabelLength }
            || entry.Author.Cli is { Length: > BoardSyncWire.MaxAuthorCliLength }
            || entry.Body is null || entry.Body.Length > (entry.Kind is BoardSyncWire.KindComment or BoardSyncWire.KindNote
                ? BoardService.MaxCommentLength : BoardSyncWire.MaxOtherBodyLength))
            throw new BoardValidationException("The server returned an invalid entry identity or body.");
        if (entry.Changes is { } raw && Encoding.UTF8.GetByteCount(raw.GetRawText()) > BoardSyncWire.MaxChangesBytes)
            throw new BoardValidationException("The remote field changes exceed the sync size limit.");
    }

    /// <summary>
    /// What this version can apply: a known kind, and field values it accepts. A failure is permanent
    /// for this version (a kind or value added after it), so the pull records the entry and passes it.
    /// </summary>
    private static void ValidatePulledEntryContent(BoardSyncPulledEntryWire entry, bool imported = false)
    {
        if (imported && entry.Kind == BoardSyncWire.KindRestored) return;
        if (entry.Kind is not (BoardSyncWire.KindCreated or BoardSyncWire.KindChange or BoardSyncWire.KindDeleted
            or BoardSyncWire.KindComment or BoardSyncWire.KindNote))
            throw new BoardValidationException("This version cannot apply remote entry kind: " + SkippedKind(entry.Kind));
        // Every kind's changes are read as an object further down (a deletion carries
        // deletedComment). Anything else must be skipped here: it would otherwise fail with a
        // non-validation error on every pull and hold back the entries after it.
        if (entry.Changes is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined) })
            throw new BoardValidationException("A remote entry's changes must be an object.");
        if (entry.Kind is not (BoardSyncWire.KindCreated or BoardSyncWire.KindChange)) return;
        if (entry.Changes is not { ValueKind: JsonValueKind.Object } changes)
            throw new BoardValidationException("A remote field change is missing its values.");
        if (entry.Kind == BoardSyncWire.KindCreated
            && (!changes.TryGetProperty(BoardSyncWire.FieldTitle, out _) || !changes.TryGetProperty(BoardSyncWire.FieldLane, out _)))
            throw new BoardValidationException("A remote creation requires title and lane changes.");
        foreach (var field in changes.EnumerateObject())
        {
            // Like the hosted contract, retain unknown fields verbatim without applying them.
            if (field.Name is not ("displayId" or "title" or "description" or "type" or "priority" or "points"
                or "assignee" or "tags" or "blocked" or "flagged" or "lane" or "clonedFrom")) continue;
            if (field.Value.ValueKind != JsonValueKind.Object || !field.Value.TryGetProperty("to", out var to))
                throw new BoardValidationException("A remote field change is missing its new value.");
            var valid = field.Name switch
            {
                "clonedFrom" => to.ValueKind == JsonValueKind.String && IsOpaqueId(to.GetString()) && to.GetString() != entry.CardId,
                "displayId" => to.ValueKind == JsonValueKind.String && IsWireCardKey(to.GetString()),
                "title" => to.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(to.GetString()) && to.GetString()!.Length <= BoardService.MaxTitleLength,
                "description" => to.ValueKind == JsonValueKind.String && to.GetString()!.Length <= BoardService.MaxDescriptionLength,
                "type" => to.ValueKind == JsonValueKind.String && BoardCardTypes.IsValid(to.GetString()),
                "priority" => to.ValueKind == JsonValueKind.String && BoardPriorities.IsValid(to.GetString()),
                "points" => to.ValueKind == JsonValueKind.Null || (to.ValueKind == JsonValueKind.Number && to.TryGetInt32(out var p) && p is 1 or 2 or 3 or 5 or 8 or 13),
                "assignee" => to.ValueKind == JsonValueKind.Null || (to.ValueKind == JsonValueKind.String
                    // A base CLI only, as pushes write it. A saved environment or a local Agent
                    // (preset:) is this machine's own definition, with its own arguments, and a
                    // remote entry must never select one.
                    && BoardSelection.TryParse(to.GetString(), out var selected) && !selected!.IsEnvironment && !selected.IsPreset && selected.Key == to.GetString()),
                "tags" => to.ValueKind == JsonValueKind.Array && to.GetArrayLength() <= BoardService.MaxTags && to.EnumerateArray().All(t => t.ValueKind == JsonValueKind.String && t.GetString()!.Length <= BoardService.MaxTagLength),
                "blocked" or "flagged" => to.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "lane" => to.ValueKind == JsonValueKind.String && IsOpaqueId(to.GetString()),
                _ => false
            };
            if (!valid) throw new BoardValidationException("The server returned an invalid value for " + field.Name + ".");
        }
    }

    private static bool IsOpaqueId(string? value) => BoardSyncWire.IsOpaqueId(value);

    private static bool IsWireCardKey(string? value)
    {
        if (value is null || value != value.Trim().ToUpperInvariant()
            || (!BoardKeys.TryParseStored(value, out _) && !BoardKeys.TryParse(value, out _, out _))) return false;
        // Input lookup accepts leading zeroes, but the hosted wire requires the stored form.
        return value[value.LastIndexOf('-') + 1] != '0';
    }

    private async Task<BoardSyncStatus> StatusAsync(BoardRecord board, BoardSyncLinkRecord? link, CancellationToken cancellationToken)
    {
        var boardId = board.Id;
        var tracker = await store.DedicatedProviderAsync(board.ProjectPath, boardId, cancellationToken);
        var isTrackerBoard = tracker is not null;
        var shared = link?.Imported == true;
        var enabled = !isTrackerBoard && !shared && (board.SyncEnabled || link is null);
        var unsent = link is null ? 0 : await store.CountUnsentLogEntriesAsync(boardId, cancellationToken);
        var rejected = link is null ? 0 : await store.CountRejectedLogEntriesAsync(boardId, cancellationToken);
        var rejectedEntries = rejected == 0 ? [] : await store.GetRejectedLogEntriesAsync(boardId, 50, cancellationToken);
        var skipped = link is null ? 0 : await store.CountSkippedSyncEntriesAsync(boardId, cancellationToken);
        var skippedEntries = skipped == 0 ? [] : await store.GetSkippedSyncEntriesAsync(boardId, 50, cancellationToken);
        return new BoardSyncStatus(
            boardId,
            Published: link is not null,
            Enabled: enabled,
            link?.RemoteBoardId,
            BoardSyncEndpoint.BoardPage(ParserConfigs.GetFrontendUrl(), link?.RemoteBoardId),
            link?.Cursor ?? 0,
            unsent,
            link?.LastSyncUtc,
            link?.LastError,
            client.IsConfigured,
            rejected,
            rejectedEntries,
            skipped,
            skippedEntries,
            ActivityEnabled: enabled && client.IsConfigured,
            IsJiraBoard: tracker == TrackerProviders.Jira,
            RemoteProvider: tracker,
            Shared: shared,
            PausedCode: BoardSyncProPause.PayerOf(link?.LastError) is null ? null : ProDenial.Code,
            PausedPayer: BoardSyncProPause.PayerOf(link?.LastError));
    }

    private static BoardValidationException TrackerBoardRefused(string tracker) =>
        new($"{TrackerBoards.DisplayName(tracker)} boards use {TrackerBoards.DisplayName(tracker)} for remote access and cannot sync with viberails.ai.");

    private static string Trim(string value) => value.Length <= MaxErrorLength ? value : value[..MaxErrorLength];

    private static string SourceRepository(string projectPath) => RemoteSourceNames.Repository(projectPath);

    private static string SourceComputer() => RemoteSourceNames.Computer();

}
