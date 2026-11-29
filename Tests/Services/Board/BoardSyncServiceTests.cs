using System.Text.Json;
using VibeRails.DTOs;
using VibeRails.Services.Board;
using VibeRails.Services.Board.Sync;
using VibeRails.Services.Diagnostics;
using Xunit;

namespace Tests.Services.Board;

public sealed partial class BoardSyncServiceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "board-sync-service-" + Guid.NewGuid().ToString("N"));
    private readonly BoardStore store;
    private readonly BoardSyncActivityCache activityCache = new();
    private readonly FakeClient client = new();
    private readonly BoardSyncService service;
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string cs;

    public BoardSyncServiceTests()
    {
        Directory.CreateDirectory(root);
        cs = $"Data Source={Path.Combine(root, "board.db")};Pooling=False";
        store = new BoardStore(cs, cs);
        service = new(store, client, new BoardSyncLock(Path.Combine(root, "sync.lock")), NullFeatureLog.Instance, activityCache);
    }

    private async Task<BoardCardRecord> Card()
    {
        await store.EnsureDefaultColumnsAsync(root, Ct);
        return await store.CreateCardAsync(root, new(null, "Local", "description @src/file.cs", "env:7:codex", "medium", null, [], false), Ct);
    }

    [Fact]
    public async Task LocalBoardsPublishAutomaticallyWhenConfigured_AndPausedCopiesWaitForSyncNow()
    {
        var card = await Card();
        client.IsConfigured = false;
        await service.SyncDueAsync(Ct);
        Assert.Equal(0, client.Calls);
        var local = (await service.GetStatusAsync(root, card.BoardId, Ct))!;
        Assert.True(local.Enabled);
        Assert.False(local.Published);
        Assert.False((await store.GetBoardAsync(root, card.BoardId, Ct))!.SyncEnabled);
        client.IsConfigured = true;
        await service.SyncDueAsync(Ct);
        var status = (await service.GetStatusAsync(root, card.BoardId, Ct))!;
        Assert.True(status.Enabled);
        Assert.True(status.ActivityEnabled);
        Assert.Null(status.LastError);
        Assert.Equal(0, status.Unsent);
        var created = Assert.Single(client.Entries);
        Assert.Equal("base:codex", created.Changes!.Value.GetProperty("assignee").GetProperty("to").GetString());
        Assert.Equal("env:7:codex", (await store.FindCardAsync(root, card.Id, Ct))!.Assignee);
        await service.SetPublishedAsync(root, card.BoardId, false, Ct);
        Assert.False((await service.GetStatusAsync(root, card.BoardId, Ct))!.Enabled);
        await store.UpdateCardAsync(root, card.Id, new(Title: "Still syncing"), Ct);
        await service.SyncDueAsync(Ct);
        Assert.Single(client.Entries);
        await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Equal(2, client.Entries.Count);
    }

    [Fact]
    public async Task AutomaticPublicationEnumeratesOtherProjects_AndContinuesAfterFailure()
    {
        var first = await Card();
        var otherProject = Path.Combine(root, "other-project");
        await store.EnsureDefaultColumnsAsync(otherProject, Ct);
        var other = await store.CreateCardAsync(otherProject, new(null, "Another project", "", null, "medium", null, [], false), Ct);
        await store.SetBoardSyncEnabledAsync(root, first.BoardId, true, Ct);
        await store.SetBoardSyncEnabledAsync(otherProject, other.BoardId, true, Ct);
        Assert.Equal(2, (await store.GetBoardsForSyncAsync(Ct)).Count);
        client.BeforePublish = () =>
        {
            if (client.Publications == 1) throw new BoardSyncClientException("Temporary outage", "network");
        };

        await service.SyncDueAsync(Ct);

        Assert.Equal(2, client.Publications);
        Assert.Null(await store.GetSyncLinkAsync(root, first.BoardId, Ct));
        var synced = (await service.GetStatusAsync(otherProject, other.BoardId, Ct))!;
        Assert.True(synced.Published);
        Assert.Null(synced.LastError);
        Assert.Equal(other.Id, Assert.Single(client.Entries).CardId);
    }

    [Theory]
    [InlineData(true, BoardJiraAuthStatus.Saved)]
    [InlineData(false, BoardJiraAuthStatus.Expired)]
    public async Task DedicatedJiraBoardsCannotEnableOrRunHostedSync(bool enabled, string authStatus)
    {
        var card = await Card();
        await store.SaveJiraConnectionAsync(new("jira_test", root, card.BoardId,
            "https://example.atlassian.net", "user@example.com", true, authStatus,
            null, "project = TEST", enabled, null, null, null, null, null, DedicatedBoard: true), Ct);

        await Assert.ThrowsAsync<BoardValidationException>(() => service.SetPublishedAsync(root, card.BoardId, true, Ct));
        await Assert.ThrowsAsync<BoardValidationException>(() => service.SyncNowAsync(root, card.BoardId, Ct));

        var status = (await service.GetStatusAsync(root, card.BoardId, Ct))!;
        Assert.True(status.IsJiraBoard);
        Assert.False(status.Enabled);
        Assert.False(status.ActivityEnabled);
        Assert.False((await store.GetBoardAsync(root, card.BoardId, Ct))!.SyncEnabled);
        Assert.Null(await store.GetSyncLinkAsync(root, card.BoardId, Ct));
        Assert.Equal(0, client.Calls);
    }

    /// <summary>
    /// A dedicated Azure DevOps board never uploads to viberails.ai (VIBE-168): it cannot be
    /// published or synced, and a board already published before it was linked stops syncing
    /// without its saved state being deleted.
    /// </summary>
    [Fact]
    public async Task DedicatedAzureDevOpsBoardsCannotEnableOrRunHostedSync()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        var link = await store.GetSyncLinkAsync(root, card.BoardId, Ct);
        await store.SaveAdoConnectionAsync(new("ado_synctest0000", root, card.BoardId, "contoso", "Web", "Web Team", "Stories", null,
            "https://dev.azure.com/contoso/Web/_boards/board/t/Web%20Team/Stories", "Stories", null, null, null, null,
            true, BoardAdoAuthStatus.Saved, true, null, null, DedicatedBoard: true, null, null, null), Ct);
        await store.UpdateCardAsync(root, card.Id, new(Title: "Retained local change"), Ct);
        var calls = client.Calls;

        var refused = await Assert.ThrowsAsync<BoardValidationException>(() => service.SetPublishedAsync(root, card.BoardId, true, Ct));
        Assert.Contains("Azure DevOps boards use Azure DevOps", refused.Message);
        await Assert.ThrowsAsync<BoardValidationException>(() => service.SyncNowAsync(root, card.BoardId, Ct));
        await service.SyncDueAsync(Ct);

        var status = (await service.GetStatusAsync(root, card.BoardId, Ct))!;
        Assert.Equal("ado", status.RemoteProvider);
        Assert.False(status.IsJiraBoard);
        Assert.False(status.Enabled);
        Assert.False(status.ActivityEnabled);
        Assert.Equal(calls, client.Calls);
        Assert.Equal(link, await store.GetSyncLinkAsync(root, card.BoardId, Ct));
        Assert.True((await store.GetBoardAsync(root, card.BoardId, Ct))!.SyncEnabled);
    }

    [Fact]
    public async Task ANotYetDedicatedAzureDevOpsConnectionLeavesItsSourceBoardLocal()
    {
        var card = await Card();
        await store.SaveAdoConnectionAsync(new("ado_synctest0001", root, card.BoardId, "contoso", "Web", "Web Team", "Stories", null,
            "https://dev.azure.com/contoso/Web/_boards/board/t/Web%20Team/Stories", "Stories", null, null, null, null,
            true, BoardAdoAuthStatus.Saved, true, null, null, false, null, null, null), Ct);
        var status = (await service.GetStatusAsync(root, card.BoardId, Ct))!;
        Assert.Null(status.RemoteProvider);
        Assert.True((await service.SetPublishedAsync(root, card.BoardId, true, Ct))!.Enabled);
    }

    [Fact]
    public async Task LegacyJiraConnectionKeepsSourceLocalAndSyncingBeforeAndAfterSeparation()
    {
        var card = await Card();
        await store.SaveJiraConnectionAsync(new("jira_legacy", root, card.BoardId,
            "https://example.atlassian.net", "user@example.com", true, BoardJiraAuthStatus.Saved,
            null, "project = TEST", true, null, null, null, null, null), Ct);
        Assert.False((await service.GetStatusAsync(root, card.BoardId, Ct))!.IsJiraBoard);

        var published = (await service.SetPublishedAsync(root, card.BoardId, true, Ct))!;
        Assert.True(published.Enabled);
        Assert.True(published.Published);
        Assert.True(published.ActivityEnabled);
        await store.UpdateCardAsync(root, card.Id, new(Title: "Manual sync with legacy connection"), Ct);
        Assert.Null((await service.SyncNowAsync(root, card.BoardId, Ct))!.LastError);
        Assert.Equal(2, client.Entries.Count);
        await store.UpdateCardAsync(root, card.Id, new(Title: "Automatic sync with legacy connection"), Ct);
        await service.SyncDueAsync(Ct);
        Assert.Equal(3, client.Entries.Count);

        var dedicated = await store.EnsureDedicatedJiraBoardAsync(root, "jira_legacy", Ct);
        Assert.NotEqual(card.BoardId, dedicated.BoardId);
        Assert.True((await service.GetStatusAsync(root, card.BoardId, Ct))!.ActivityEnabled);
        Assert.True((await service.GetStatusAsync(root, dedicated.BoardId, Ct))!.IsJiraBoard);
        Assert.False((await service.GetStatusAsync(root, dedicated.BoardId, Ct))!.ActivityEnabled);
        await Assert.ThrowsAsync<BoardValidationException>(() => service.SetPublishedAsync(root, dedicated.BoardId, true, Ct));
        Assert.Equal(card.BoardId, (await store.FindCardAsync(root, card.Id, Ct))!.BoardId);
    }

    [Fact]
    public async Task PreviouslyPublishedJiraBoardStopsSyncingWithoutDeletingSavedState()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        var link = await store.GetSyncLinkAsync(root, card.BoardId, Ct);
        await store.SaveJiraConnectionAsync(new("jira_test", root, card.BoardId,
            "https://example.atlassian.net", "user@example.com", false, BoardJiraAuthStatus.Expired,
            null, "project = TEST", false, "Token expired", null, null, null, null, DedicatedBoard: true), Ct);
        await store.UpdateCardAsync(root, card.Id, new(Title: "Retained local change"), Ct);
        var calls = client.Calls;

        await service.SyncDueAsync(Ct);
        await Assert.ThrowsAsync<BoardValidationException>(() => service.SyncNowAsync(root, card.BoardId, Ct));

        var status = (await service.GetStatusAsync(root, card.BoardId, Ct))!;
        Assert.True(status.IsJiraBoard);
        Assert.True(status.Published);
        Assert.False(status.Enabled);
        Assert.False(status.ActivityEnabled);
        Assert.Equal(calls, client.Calls);
        Assert.Equal(link, await store.GetSyncLinkAsync(root, card.BoardId, Ct));
        Assert.True((await store.GetBoardAsync(root, card.BoardId, Ct))!.SyncEnabled);
        Assert.Equal("Retained local change", (await store.FindCardAsync(root, card.Id, Ct))!.Title);
    }

    [Fact]
    public async Task LostAcknowledgementRetriesSameEntryWithoutDuplicatingIt()
    {
        var card = await Card();
        client.LoseNextAck = true;
        var first = await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        Assert.NotNull(first!.LastError);
        Assert.Equal(1, first.Unsent);
        var second = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(second!.LastError);
        Assert.Equal(0, second.Unsent);
        Assert.Single(client.Entries);
    }

    [Fact]
    public async Task ActivityIncludesSavedCodeSessionsAttachmentsAndLinks_AndReflectsRemoval()
    {
        var card = await Card();
        var other = await Card();
        var sessionId = Guid.NewGuid().ToString("D");
        await store.LinkSessionAsync(root, card.Id, sessionId, "private-tab", "env:7:codex", "codex", "Implementation", "launch", Ct);
        var attachment = (await store.AddAttachmentContentAsync(root, card.Id, "readme.txt", "text/plain", "saved bytes"u8.ToArray(), Ct))!;
        await store.AddCommitAsync(root, card.Id, new string('a', 40), "Author", "Saved change", DateTime.UtcNow,
            new([new("src/file.cs", "csharp", "before", "after")], 1), Ct);
        await store.LinkCardAsync(root, card.Id, other.Id, Ct);
        Assert.Null((await service.SetPublishedAsync(root, card.BoardId, true, Ct, includeActivity: true))!.LastError);
        var snapshot = Assert.Single(client.Activity, a => a.CardId == card.Id).Snapshot;
        Assert.Equal(sessionId, Assert.Single(snapshot.Sessions).Id);
        var commitContent = Assert.Single(snapshot.Commits).Content!;
        var savedCommit = JsonSerializer.Deserialize(commitContent.Parts.SelectMany(p => client.ContentParts[p.Sha256]).ToArray(), BoardSyncJsonContext.Default.SandboxDiffResponse)!;
        Assert.Equal("before", Assert.Single(savedCommit.Files).OriginalContent);
        var attachmentContent = Assert.Single(snapshot.Attachments).Content!;
        Assert.Equal("saved bytes", System.Text.Encoding.UTF8.GetString(attachmentContent.Parts.SelectMany(p => client.ContentParts[p.Sha256]).ToArray()));
        Assert.Equal(other.Key, Assert.Single(snapshot.LinkedCards).Key);
        var wire = JsonSerializer.Serialize(snapshot, BoardSyncJsonContext.Default.BoardSyncActivityWire);
        Assert.DoesNotContain("env:7", wire);
        Assert.DoesNotContain("private-tab", wire);
        Assert.DoesNotContain(root, wire);
        await store.UnlinkSessionAsync(root, card.Id, sessionId, Ct);
        await store.RemoveCommitAsync(root, card.Id, new string('a', 40), Ct);
        await store.DeleteAttachmentAsync(root, card.Id, attachment.Id, Ct);
        await store.UnlinkCardAsync(root, card.Id, other.Id, Ct);
        Assert.Null((await service.SyncNowAsync(root, card.BoardId, Ct))!.LastError);
        var cleared = client.Activity.Last(a => a.CardId == card.Id).Snapshot;
        Assert.Empty(cleared.Sessions);
        Assert.Empty(cleared.Commits);
        Assert.Empty(cleared.Attachments);
        Assert.Empty(cleared.LinkedCards);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOrUnrecognizedActivityAcknowledgementRetriesWithoutLosingCardLogProgress(bool wrongAck)
    {
        var card = await Card();
        client.FailActivity = !wrongAck;
        client.WrongActivityAck = wrongAck;
        var first = (await service.SetPublishedAsync(root, card.BoardId, true, Ct, includeActivity: true))!;
        Assert.NotNull(first.LastError);
        Assert.Equal(0, first.Unsent);
        Assert.Equal(1, first.Cursor);
        client.FailActivity = client.WrongActivityAck = false;
        Assert.Null((await service.SyncNowAsync(root, card.BoardId, Ct))!.LastError);
        Assert.Single(client.Entries);
        Assert.Equal(wrongAck ? 2 : 1, client.Activity.Count);
    }

    [Fact]
    public async Task ActivityRefreshRotatesAcrossScopedServiceInstances_AndPreservesOversizedAttachmentContent()
    {
        var cards = new List<BoardCardRecord>();
        for (var i = 0; i < 12; i++) cards.Add(await Card());
        var oversized = (await store.AddAttachmentContentAsync(root, cards[0].Id, "big.txt", "text/plain", new byte[1024 * 1024 + 1], Ct))!;
        await service.SetPublishedAsync(root, cards[0].BoardId, true, Ct, includeActivity: true);
        Assert.Equal(10, client.Activity.Count);
        var nextScope = new BoardSyncService(store, client, new BoardSyncLock(Path.Combine(root, "sync.lock")), NullFeatureLog.Instance, activityCache);
        Assert.Null((await nextScope.SyncNowAsync(root, cards[0].BoardId, Ct))!.LastError);
        Assert.Equal(12, client.Activity.Select(a => a.CardId).Distinct().Count());
        var file = Assert.Single(client.Activity.First(a => a.CardId == cards[0].Id).Snapshot.Attachments);
        Assert.Equal(oversized.Bytes, file.Bytes);
        Assert.Null(file.ContentBase64);
        Assert.Null(file.UnavailableReason);
        Assert.NotNull(file.Content);
        Assert.Equal(oversized.Bytes, file.Content.Bytes);
        Assert.Null(await store.GetSyncActivityAsync(root + "-other", cards[0].BoardId, cards[0].Id, Ct));
        Assert.Null(await store.GetSyncActivityAsync(root, "other-board", cards[0].Id, Ct));
    }

    [Fact]
    public async Task ExistingPausedTextOnlyPublicationAutomaticallyIncludesActivity()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        var old = (await store.GetSyncLinkAsync(root, card.BoardId, Ct))!;
        await store.SaveSyncLinkAsync(old with { Enabled = false, ActivitySchema = 0 }, Ct);
        client.Activity.Clear();
        var resumedClient = new FakeClient();
        var resumed = new BoardSyncService(store, resumedClient, new BoardSyncLock(Path.Combine(root, "sync.lock")), NullFeatureLog.Instance, activityCache);
        await resumed.SyncDueAsync(Ct);
        var status = (await resumed.GetStatusAsync(root, card.BoardId, Ct))!;
        Assert.True(status.ActivityEnabled);
        Assert.True(status.Enabled);
        Assert.Single(resumedClient.Activity);
        Assert.Equal(1, (await store.GetSyncLinkAsync(root, card.BoardId, Ct))!.ActivitySchema);
    }

    [Fact]
    public async Task FailedCardDoesNotStarveRotation_AndNewProcessResumesTheDurableCursor()
    {
        var cards = new List<BoardCardRecord>();
        for (var i = 0; i < 12; i++) cards.Add(await Card());
        client.FailActivityCardId = cards.MinBy(c => c.Id, StringComparer.Ordinal)!.Id;
        Assert.NotNull((await service.SetPublishedAsync(root, cards[0].BoardId, true, Ct, includeActivity: true))!.LastError);
        Assert.Equal(9, client.Activity.Count);
        var persisted = (await store.GetSyncLinkAsync(root, cards[0].BoardId, Ct))!.ActivityAfter;
        Assert.NotNull(persisted);
        var nextClient = new FakeClient();
        nextClient.Entries.AddRange(client.Entries);
        var otherProcess = new BoardSyncService(new BoardStore(cs, cs), nextClient,
            new BoardSyncLock(Path.Combine(root, "sync.lock")), NullFeatureLog.Instance, activityCache);
        Assert.Null((await otherProcess.SyncNowAsync(root, cards[0].BoardId, Ct))!.LastError);
        Assert.Equal(2, nextClient.Activity.Count);
        Assert.All(nextClient.Activity, a => Assert.True(StringComparer.Ordinal.Compare(a.CardId, persisted) > 0));
        Assert.Null((await otherProcess.SyncNowAsync(root, cards[0].BoardId, Ct))!.LastError);
        Assert.Contains(nextClient.Activity, a => a.CardId == client.FailActivityCardId);
    }

    [Fact]
    public async Task ContentReadsRejectCorruptAttachments_AndPreserveCompleteCode()
    {
        var card = await Card();
        var file = (await store.AddAttachmentContentAsync(root, card.Id, "big.txt", "text/plain", new byte[1024 * 1024 + 1], Ct))!;
        await ExecuteAsync("UPDATE BoardAttachments SET Bytes=1;"); // corrupt legacy size metadata
        Assert.Null(await store.GetSyncAttachmentContentAsync(root, card.Id, file.Id, 1024 * 1024, Ct));
        var sha = new string('b', 40);
        var large = new string('x', 300000);
        await store.AddCommitAsync(root, card.Id, sha, "Fixture", "Large saved file", DateTime.UtcNow,
            new([new("large.cs", "csharp", large, large)], 1), Ct);
        Assert.Null(await store.GetSyncCommitSnapshotAsync(root, card.Id, sha, 100, Ct));
        Assert.Null(await store.GetSyncCommitSnapshotAsync(root + "-other", card.Id, sha, 8 * 1024 * 1024, Ct));
        Assert.NotNull((await service.SetPublishedAsync(root, card.BoardId, true, Ct, includeActivity: true))!.LastError);
        Assert.Empty(client.Activity); // Corrupt bytes must never become a successful backup receipt.
        await ExecuteAsync("UPDATE BoardAttachments SET Bytes=" + file.Bytes + ";");
        Assert.Null((await service.SyncNowAsync(root, card.BoardId, Ct))!.LastError);
        var snapshot = Assert.Single(client.Activity).Snapshot;
        var content = Assert.Single(snapshot.Commits).Content!;
        var recovered = JsonSerializer.Deserialize(content.Parts.SelectMany(p => client.ContentParts[p.Sha256]).ToArray(), BoardSyncJsonContext.Default.SandboxDiffResponse)!;
        var code = Assert.Single(recovered.Files);
        Assert.Equal(large, code.OriginalContent);
        Assert.Equal(large, code.ModifiedContent);
        Assert.NotNull(Assert.Single(snapshot.Attachments).Content);
        Assert.Equal(large, Assert.Single((await store.GetCommitSnapshotAsync(root, card.Id, sha, Ct))!.Files).OriginalContent);
    }

    [Fact]
    public async Task OutcomeBatchHandlesMissingLegacyAndPartialStateSchemas()
    {
        Assert.Empty(await store.GetSyncSessionOutcomesAsync([], Ct));
        Assert.Empty(await store.GetSyncSessionOutcomesAsync(["first"], Ct));
        await ExecuteAsync("CREATE TABLE Sessions(Id TEXT PRIMARY KEY);");
        Assert.Empty(await store.GetSyncSessionOutcomesAsync(["first"], Ct));
        await ExecuteAsync("""
            ALTER TABLE Sessions ADD COLUMN EndedUTC TEXT;
            ALTER TABLE Sessions ADD COLUMN ExitCode INTEGER;
            INSERT INTO Sessions VALUES('first','2026-09-29T12:00:00Z',0),('not-requested',NULL,NULL);
            """);
        var withoutSummary = await store.GetSyncSessionOutcomesAsync(["first", "first", "missing"], Ct);
        var outcome = Assert.Single(withoutSummary).Value;
        Assert.Equal("first", outcome.SessionId);
        Assert.Equal(0, outcome.ExitCode);
        Assert.NotNull(outcome.EndedUtc);
        Assert.Null(outcome.Summary);
        await ExecuteAsync("CREATE TABLE ChatSummary(SessionId TEXT PRIMARY KEY, SummaryText TEXT); INSERT INTO ChatSummary VALUES('first','Finished');");
        Assert.Equal("Finished", (await store.GetSyncSessionOutcomesAsync(["first"], Ct))["first"].Summary);
    }

    [Fact]
    public async Task OutcomeBatchBoundsTwoHundredUnicodeSummariesAndRejectsLargerRequests()
    {
        await ExecuteAsync("""
            CREATE TABLE Sessions(Id TEXT PRIMARY KEY, EndedUTC TEXT, ExitCode INTEGER);
            CREATE TABLE ChatSummary(SessionId TEXT PRIMARY KEY, SummaryText TEXT);
            WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<200)
            INSERT INTO Sessions SELECT 'session_'||x,NULL,NULL FROM n;
            INSERT INTO ChatSummary SELECT Id,replace(hex(zeroblob(10000)),'0','🙂') FROM Sessions;
            """);
        var ids = Enumerable.Range(1, 200).Select(i => "session_" + i).ToArray();
        var outcomes = await store.GetSyncSessionOutcomesAsync(ids, Ct);
        Assert.Equal(200, outcomes.Count);
        Assert.All(outcomes.Values, o => Assert.Equal(16000, o.Summary!.Length));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.GetSyncSessionOutcomesAsync([.. ids, "one-too-many"], Ct));
    }

    [Fact]
    public async Task ActivityMetadataQueryBoundsLongSessionHistoriesBeforeProjection()
    {
        var card = await Card();
        await ExecuteAsync("""
            WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<250)
            INSERT INTO BoardCardSessions(SessionId,CardId,TabId,Selection,Cli,DisplayName,Origin,CreatedUTC)
            SELECT 'session_'||x,c.Id,NULL,'base:codex','codex','Session '||x,'manual',c.CreatedUTC
            FROM n CROSS JOIN BoardCards c;
            """);
        var metadata = (await store.GetSyncActivityAsync(root, card.BoardId, card.Id, Ct))!;
        Assert.Equal(201, metadata.Sessions.Count);
        Assert.Null((await service.SetPublishedAsync(root, card.BoardId, true, Ct, includeActivity: true))!.LastError);
        var snapshot = Assert.Single(client.Activity).Snapshot;
        Assert.Equal(200, snapshot.Sessions.Count);
        Assert.Contains(snapshot.Warnings, w => w.Contains("200 linked sessions"));
        Assert.Equal(250, (await store.GetCardDetailAsync(root, card.Id, Ct))!.Sessions.Count);
    }

    [Fact]
    public async Task ServerArrivalWinsPerField_AndHistoryRetainsTheLosingEdit()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        client.Web(card, "change", "Web changed title and description", """{"title":{"to":"Web"},"description":{"to":"Web description"}}""");
        await store.UpdateCardAsync(root, card.Id, new(Title: "Offline local title"), Ct);
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(status!.LastError);
        var current = await store.FindCardAsync(root, card.Id, Ct);
        Assert.Equal("Offline local title", current!.Title);
        Assert.Equal("Web description", current.Description);
        var history = await store.GetHistoryAsync(root, card.BoardId, card.Id, 0, Ct);
        Assert.Contains(history!, e => e.Body == "Web changed title and description" && e.Changes!.Contains("Web"));
        Assert.Equal(0, status.Unsent);
        Assert.Equal(3, status.Cursor);
    }

    [Fact]
    public async Task EditsWhilePullingRemainQueuedAndWinOnTheNextPush()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        client.Web(card, "change", "Web", """{"title":{"to":"Web"}}""");
        client.BeforePull = async () => { await store.UpdateCardAsync(root, card.Id, new(Title: "During exchange"), Ct); };
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Equal("During exchange", (await store.FindCardAsync(root, card.Id, Ct))!.Title);
        Assert.Equal(1, status!.Unsent);
        Assert.Null((await service.SyncNowAsync(root, card.BoardId, Ct))!.LastError);
        Assert.Equal(0, await store.CountUnsentLogEntriesAsync(card.BoardId, Ct));
    }

    [Fact]
    public async Task RejectedOrInvalidAcknowledgementsNeverDiscardQueuedWrites()
    {
        var card = await Card();
        client.BadAck = true;
        var first = await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        Assert.NotNull(first!.LastError);
        Assert.Equal(1, first.Unsent);
        client.BadAck = false;
        client.Reject = true;
        Assert.NotNull((await service.SyncNowAsync(root, card.BoardId, Ct))!.LastError);
        Assert.Equal(1, await store.CountUnsentLogEntriesAsync(card.BoardId, Ct));
        client.Reject = false;
        Assert.Null((await service.SyncNowAsync(root, card.BoardId, Ct))!.LastError);
    }

    [Fact]
    public async Task RejectedChangeIsRetainedAndProtectedWhileLaterWritesContinue_ThenCorrectionReleasesItsFields()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        await store.UpdateCardAsync(root, card.Id, new(Title: "Rejected title", Description: "Rejected description"), Ct);
        var rejected = Assert.Single(await store.GetUnsentLogEntriesAsync(card.BoardId, 20, Ct));
        client.RejectEntryId = rejected.Entry.Id;
        await store.AddCommentAsync(root, card.Id, BoardAuthor.User(), "Later valid comment", Ct);
        client.Web(card, "change", "Concurrent web change", """{"title":{"to":"Web title"},"description":{"to":"Web description"}}""");
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(status!.LastError);
        Assert.Equal(0, status.Unsent);
        Assert.Equal(1, status.Rejected);
        Assert.Equal(rejected.Entry.Id, Assert.Single(status.RejectedEntries!).EntryId);
        Assert.Contains(client.Entries, e => e.Body == "Later valid comment");
        Assert.Equal("Rejected title", (await store.FindCardAsync(root, card.Id, Ct))!.Title);
        Assert.True(await store.HasLogEntryAsync(rejected.Entry.Id, Ct));

        await store.UpdateCardAsync(root, card.Id, new(Title: "Local correction"), Ct);
        await service.SyncNowAsync(root, card.BoardId, Ct);
        client.Web(card, "change", "After correction", """{"title":{"to":"New web title"},"description":{"to":"New web description"}}""");
        await service.SyncNowAsync(root, card.BoardId, Ct);
        var current = await store.FindCardAsync(root, card.Id, Ct);
        Assert.Equal("New web title", current!.Title);
        Assert.Equal("Rejected description", current.Description);
        Assert.Equal(1, (await service.GetStatusAsync(root, card.BoardId, Ct))!.Rejected);
    }

    [Fact]
    public async Task RejectedCreationKeepsDependentEditsLocalWithoutBlockingOtherCards()
    {
        var card = await Card();
        var creation = Assert.Single(await store.GetUnsentLogEntriesAsync(card.BoardId, 20, Ct));
        client.RejectEntryId = creation.Entry.Id;
        await store.AddCommentAsync(root, card.Id, BoardAuthor.User(), "Must stay local", Ct);
        var other = await Card();
        var status = await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        Assert.Null(status!.LastError);
        Assert.Equal(1, status.Rejected);
        Assert.Equal(other.Id, Assert.Single(client.Entries).CardId);
        await store.UpdateCardAsync(root, card.Id, new(Title: "Still local"), Ct);
        await store.AddCommentAsync(root, other.Id, BoardAuthor.User(), "New valid comment", Ct);
        await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.DoesNotContain(client.Entries, e => e.CardId == card.Id);
        Assert.Contains(client.Entries, e => e.Body == "New valid comment");
        Assert.Equal("Must stay local", Assert.Single((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments).Body);
    }

    [Fact]
    public async Task RejectionsTheHostedBoardStoresAreConfirmed_ReleasingHeldEditsAndRemoteStartWork()
    {
        // VIBE-175: a host before 2026-10-25 stored an entry, lost the acknowledgement, then answered the
        // retry as "different content". The desktop kept the stored creation as rejected, so every later
        // edit of the card stayed local and remote Start work always found the card unsynced.
        var stored = await Card();
        var never = await Card();
        var storedCreation = (await store.GetUnsentLogEntriesAsync(stored.BoardId, 20, Ct)).Single(e => e.Entry.CardId == stored.Id).Entry.Id;
        var neverCreation = (await store.GetUnsentLogEntriesAsync(stored.BoardId, 20, Ct)).Single(e => e.Entry.CardId == never.Id).Entry.Id;
        client.RejectEntryId = neverCreation; // a genuine rejection: the host never stored it
        client.LoseNextAck = true;
        Assert.NotNull((await service.SetPublishedAsync(root, stored.BoardId, true, Ct))!.LastError);
        Assert.Contains(client.Entries, e => e.Id == storedCreation);
        client.RejectEntryId = storedCreation; // the old host's false rejection of the retry
        Assert.Null((await service.SyncNowAsync(root, stored.BoardId, Ct))!.LastError);
        await store.UpdateCardAsync(root, stored.Id, new(Title: "Edited after the rejection"), Ct);
        await store.AddCommentAsync(root, stored.Id, BoardAuthor.User(), "Held back", Ct);
        client.RejectEntryId = null;

        // A host without the lookup changes nothing and fails nothing.
        var held = (await service.SyncNowAsync(root, stored.BoardId, Ct))!;
        Assert.Null(held.LastError);
        Assert.Equal(2, held.Rejected);
        Assert.DoesNotContain(client.Entries, e => e.Body == "Held back");
        Assert.False(await store.IsCardSyncAppliedAsync(root, stored.BoardId, stored.Id, held.Cursor, Ct));

        client.SupportsReceipts = true;
        var repaired = (await service.SyncNowAsync(root, stored.BoardId, Ct))!;
        Assert.Null(repaired.LastError);
        Assert.Equal(neverCreation, Assert.Single(repaired.RejectedEntries!).EntryId);
        Assert.Equal(0, repaired.Unsent);
        Assert.Single(client.Entries, e => e.Id == storedCreation); // confirmed, never sent again
        Assert.Contains(client.Entries, e => e.Body == "Held back");
        Assert.Contains(client.Entries, e => e.CardId == stored.Id && e.Changes?.TryGetProperty("title", out _) == true);
        Assert.DoesNotContain(client.Entries, e => e.CardId == never.Id);
        Assert.True(await store.IsCardSyncAppliedAsync(root, stored.BoardId, stored.Id, repaired.Cursor, Ct));
        Assert.False(await store.IsCardSyncAppliedAsync(root, stored.BoardId, never.Id, repaired.Cursor, Ct));

        // The remaining genuine rejection is not looked up again until the retained set changes.
        var lookups = client.ReceiptLookups;
        await service.SyncNowAsync(root, stored.BoardId, Ct);
        Assert.Equal(lookups, client.ReceiptLookups);
    }

    [Fact]
    public async Task ReceiptsCannotReleaseAnotherCardsEntryOrReuseAHeldSequence()
    {
        var card = await Card();
        var creation = Assert.Single(await store.GetUnsentLogEntriesAsync(card.BoardId, 20, Ct)).Entry.Id;
        var other = await Card();
        client.RejectEntryId = creation;
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        var otherSeq = Assert.Single(client.Entries, e => e.CardId == other.Id).Seq;
        Assert.Equal(0, await store.ConfirmRejectedLogEntriesAsync(card.BoardId, [new(creation, other.Id, "created", 99)], Ct));
        Assert.Equal(0, await store.ConfirmRejectedLogEntriesAsync(card.BoardId, [new(creation, card.Id, "change", 99)], Ct));
        Assert.Equal(0, await store.ConfirmRejectedLogEntriesAsync(card.BoardId, [new(creation, card.Id, "created", otherSeq)], Ct));
        Assert.Equal(0, await store.ConfirmRejectedLogEntriesAsync(card.BoardId, [new(creation, card.Id, "created", 0)], Ct));
        Assert.Equal(0, await store.ConfirmRejectedLogEntriesAsync("brd_elsewhere", [new(creation, card.Id, "created", 99)], Ct));
        Assert.Equal([creation], await store.GetRejectedLogEntryIdsAsync(card.BoardId, Ct));
        Assert.Equal(1, await store.ConfirmRejectedLogEntriesAsync(card.BoardId, [new(creation, card.Id, "created", 99)], Ct));
        Assert.Empty(await store.GetRejectedLogEntryIdsAsync(card.BoardId, Ct));
        Assert.Equal(0, await store.ConfirmRejectedLogEntriesAsync(card.BoardId, [new(creation, card.Id, "created", 99)], Ct));
    }

    [Fact]
    public async Task RejectionCannotNameAnEntryOutsideTheAttemptedBatch()
    {
        var card = await Card();
        client.RejectUnknownEntry = true;
        var status = await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        Assert.NotNull(status!.LastError);
        Assert.Equal(1, status.Unsent);
        Assert.Equal(0, status.Rejected);
        Assert.Single(await store.GetUnsentLogEntriesAsync(card.BoardId, 20, Ct));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("zero")]
    [InlineData("above_last")]
    [InlineData("last_behind_cursor")]
    [InlineData("sequence_order")]
    [InlineData("id_order")]
    public async Task InvalidSequenceAcknowledgementsLeaveTheWholeBatchQueued(string invalid)
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        await store.UpdateCardAsync(root, card.Id, new(Title: "First"), Ct);
        await store.UpdateCardAsync(root, card.Id, new(Title: "Second"), Ct);
        client.TransformAck = response => invalid switch
        {
            "duplicate" => response with { Accepted = [response.Accepted[0], response.Accepted[1] with { Seq = response.Accepted[0].Seq }] },
            "zero" => response with { Accepted = [response.Accepted[0] with { Seq = 0 }, response.Accepted[1]] },
            "above_last" => response with { Accepted = [response.Accepted[0], response.Accepted[1] with { Seq = response.LastSeq + 1 }] },
            "last_behind_cursor" => response with { LastSeq = 0 },
            "sequence_order" => response with { Accepted = [response.Accepted[0] with { Seq = response.Accepted[1].Seq }, response.Accepted[1] with { Seq = response.Accepted[0].Seq }] },
            "id_order" => response with { Accepted = response.Accepted.AsEnumerable().Reverse().ToList() },
            _ => response
        };
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Contains("invalid sync acknowledgement", status!.LastError);
        Assert.Equal(2, status.Unsent);
        Assert.Equal(1, status.Cursor);
        client.TransformAck = null;
        Assert.Null((await service.SyncNowAsync(root, card.BoardId, Ct))!.LastError);
    }

    [Fact]
    public async Task RestoredRemoteHistoryRecoversWithLocalValuesAndPreservesEntries()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        await store.UpdateCardAsync(root, card.Id, new(Title: "Acknowledged local edit"), Ct);
        await service.SyncNowAsync(root, card.BoardId, Ct);
        var acknowledged = client.Entries[1];

        // A restored server loses an acknowledged entry and reuses its sequence for the next push.
        client.Entries.RemoveAt(1);
        await store.AddCommentAsync(root, card.Id, BoardAuthor.User(), "Queued after the restore", Ct);
        var queued = Assert.Single(await store.GetUnsentLogEntriesAsync(card.BoardId, 20, Ct));
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);

        Assert.Null(status!.LastError);
        Assert.Equal(0, status.Unsent);
        Assert.Equal(client.Entries.Count, status.Cursor);
        Assert.True(await store.HasLogEntryAsync(acknowledged.Id, Ct));
        Assert.Single(client.Entries, e => e.Id == queued.Entry.Id);
        Assert.Single(client.Entries, e => e.Id == acknowledged.Id);
        Assert.Equal("Acknowledged local edit", client.Entries.Last(e => e.Kind == "change").Changes!.Value.GetProperty("title").GetProperty("to").GetString());
        var detail = (await store.GetCardDetailAsync(root, card.Id, Ct))!;
        Assert.Equal("Acknowledged local edit", detail.Card.Title);
        Assert.Equal("Queued after the restore", Assert.Single(detail.Comments).Body);
    }

    [Fact]
    public async Task RetryAllowsNewCreationBeforeOlderAcknowledgedChanges()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        await store.UpdateCardAsync(root, card.Id, new(Title: "Accepted before disconnect"), Ct);
        client.LoseNextAck = true;
        Assert.NotNull((await service.SyncNowAsync(root, card.BoardId, Ct))!.LastError);
        var other = await Card();
        await store.AddCommentAsync(root, card.Id, BoardAuthor.User(), "After disconnect", Ct);
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(status!.LastError);
        Assert.Equal(0, status.Unsent);
        Assert.Equal(3, client.Entries.Single(e => e.CardId == other.Id).Seq);
        Assert.Equal(4, client.Entries.Count);
    }

    [Fact]
    public async Task ReplayAcknowledgementsMayPrecedeCursorAndAdvertisedLastSequence()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        await store.ResetSentMarksAsync(card.BoardId, Ct);
        client.TransformAck = response => response with { LastSeq = response.LastSeq + 10 };
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(status!.LastError);
        Assert.Equal(0, status.Unsent);
        Assert.Equal(1, status.Cursor);
        Assert.Single(client.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterBatchCannotReuseAnEarlierAcknowledgementOrRegressItsHighWater(bool regressHighWater)
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        for (var index = 0; index < 21; index++)
            await store.UpdateCardAsync(root, card.Id, new(Title: "Edit " + index), Ct);
        var batch = 0;
        client.TransformAck = response => ++batch == 1
            ? response with { LastSeq = regressHighWater ? 100 : response.LastSeq }
            : regressHighWater ? response : response with { Accepted = [response.Accepted[0] with { Seq = 2 }] };
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Contains("invalid sync acknowledgement", status!.LastError);
        Assert.Equal(1, status.Unsent);
        Assert.Equal(1, status.Cursor);
        Assert.Equal(21, await store.GetMaxAcknowledgedSequenceAsync(card.BoardId, Ct));
        // Even after the failed pass, persisted ACKs still protect the next attempt against
        // sequence reuse and a LastSeq below the previous successful batch's records.
        client.TransformAck = response => response with
        {
            Accepted = [response.Accepted[0] with { Seq = 2 }],
            LastSeq = regressHighWater ? 2 : response.LastSeq
        };
        var retried = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Contains("invalid sync acknowledgement", retried!.LastError);
        Assert.Equal(1, retried.Unsent);
        client.TransformAck = null;
        Assert.Null((await service.SyncNowAsync(root, card.BoardId, Ct))!.LastError);
    }

    [Fact]
    public async Task EmptyPageDoesNotSkipToTheAdvertisedSequence_AndUnknownKindsArePassedOverAndCounted()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        client.AdvertisedLastSeq = 99;
        var empty = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(empty!.LastError);
        Assert.Equal(1, empty.Cursor);
        client.AdvertisedLastSeq = null;
        client.Web(card, "restored", "Declared but not applied by this version", null);
        client.Web(card, "future_kind", "Unsupported", null);
        client.Web(card, "comment", "After the unsupported entries", null);
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(status!.LastError);
        Assert.Equal(4, status.Cursor);
        Assert.Equal("After the unsupported entries", Assert.Single((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments).Body);
        Assert.Equal(2, status.Skipped);
        Assert.Equal(["future_kind", "restored"], status.SkippedEntries!.Select(e => e.Kind));
        Assert.All(status.SkippedEntries!, e => Assert.Contains("cannot apply remote entry kind", e.Reason));
        Assert.Equal(client.Entries[2].Id, status.SkippedEntries![0].EntryId);
        Assert.Equal(card.Key, status.SkippedEntries![0].CardKey);

        // The version that skipped an entry does not try it again: the next sync pulls from the cursor.
        var calls = client.PullAfters.Count;
        var again = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Equal(4, Assert.Single(client.PullAfters.Skip(calls)));
        Assert.Equal(2, again!.Skipped);
    }

    [Theory]
    [InlineData("first-gap")]
    [InlineData("later-gap")]
    [InlineData("missing-tail")]
    public async Task SequenceGapsArePassedOverInsteadOfStoppingEveryLaterTick(string gap)
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        client.Web(card, "change", "First", """{"title":{"to":"First"}}""");
        client.Web(card, "change", "Second", """{"title":{"to":"Second"}}""");
        client.Web(card, "change", "Third", """{"title":{"to":"Third"}}""");
        // The server no longer serves one sequence: the first after the cursor, one in the middle, or the newest.
        var missing = gap switch { "first-gap" => 2, "later-gap" => 3, "missing-tail" => 4, _ => throw new InvalidOperationException() };
        client.Entries.RemoveAll(e => e.Seq == missing);
        client.AdvertisedLastSeq = 4;
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(status!.LastError);
        Assert.Equal(missing == 4 ? 3 : 4, status.Cursor);
        Assert.Equal(missing == 4 ? "Second" : "Third", (await store.FindCardAsync(root, card.Id, Ct))!.Title);
        Assert.Equal(0, status.Skipped);
        var again = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(again!.LastError);
        Assert.Equal(status.Cursor, again.Cursor);
    }

    [Theory]
    [InlineData("beyond-snapshot")]
    [InlineData("gap-beyond-snapshot")]
    [InlineData("duplicate")]
    [InlineData("out-of-order")]
    [InlineData("regressed-snapshot")]
    [InlineData("false-has-more")]
    [InlineData("empty-has-more")]
    [InlineData("null-entry")]
    public async Task MalformedPullPagesDoNotApplyAnyEntriesOrAdvanceTheCursor(string invalid)
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        client.Web(card, "change", "First", """{"title":{"to":"First"}}""");
        client.Web(card, "change", "Second", """{"title":{"to":"Second"}}""");
        client.TransformPull = response => invalid switch
        {
            "beyond-snapshot" => response with { LastSeq = 2 },
            "gap-beyond-snapshot" => response with { Entries = [response.Entries[0] with { Seq = 100 }], LastSeq = 2 },
            "duplicate" => response with { Entries = [response.Entries[0], response.Entries[1] with { Seq = 2 }] },
            "out-of-order" => response with { Entries = [response.Entries[1], response.Entries[0]] },
            "regressed-snapshot" => response with { Entries = [], LastSeq = 0 },
            "false-has-more" => response with { HasMore = true },
            "empty-has-more" => response with { Entries = [], HasMore = true },
            "null-entry" => response with { Entries = [null!] },
            _ => throw new InvalidOperationException()
        };
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Contains("invalid sync page", status!.LastError);
        Assert.Equal(1, status.Cursor);
        Assert.Equal(1, (await store.GetSyncLinkAsync(root, card.BoardId, Ct))!.Cursor);
        Assert.Equal("Local", (await store.FindCardAsync(root, card.Id, Ct))!.Title);
        foreach (var entry in client.Entries.Skip(1)) Assert.False(await store.HasLogEntryAsync(entry.Id, Ct));
        client.TransformPull = null;
        var retried = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(retried!.LastError);
        Assert.Equal(3, retried.Cursor);
        Assert.Equal("Second", (await store.FindCardAsync(root, card.Id, Ct))!.Title);
    }

    [Fact]
    public async Task PullFailureOnALaterPageKeepsTheCursorOfPagesAlreadyApplied()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        for (var index = 0; index < 20; index++)
            client.Web(card, "comment", "Web " + index, null);
        client.Web(card, "comment", "Malformed", null);
        client.Entries[^1] = client.Entries[^1] with { Author = client.Entries[^1].Author with { Kind = "unknown" } };
        client.Web(card, "comment", "After the malformed entry", null);

        // Page one (sequences 2..21) applies and persists its cursor; page two fails validation.
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.NotNull(status!.LastError);
        Assert.Equal(21, status.Cursor);
        Assert.Equal(21, (await store.GetSyncLinkAsync(root, card.BoardId, Ct))!.Cursor);
        Assert.Equal(20, (await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments.Count);

        // The next tick resumes after page one instead of re-fetching it.
        client.PullAfters.Clear();
        Assert.NotNull((await service.SyncNowAsync(root, card.BoardId, Ct))!.LastError);
        Assert.Equal(21, Assert.Single(client.PullAfters));
        Assert.Equal(20, (await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments.Count);
    }

    [Fact]
    public async Task MissingRemoteBoardPausesUntilExplicitlyRepublishedWithHistoryAndActivity()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        await store.UpdateCardAsync(root, card.Id, new(Title: "Edited after the remote copy was deleted"), Ct);
        client.PushError = new BoardSyncClientException(
            "The hosted copy was deleted.",
            BoardSyncWire.CodeBoardNotFound, 404);
        var oldRemoteId = (await service.GetStatusAsync(root, card.BoardId, Ct))!.RemoteBoardId;
        client.BeforePublish = () =>
        {
            client.RemoteId = Guid.NewGuid();
            client.Entries.Clear();
            client.Activity.Clear();
            client.PushError = null;
        };
        await service.SyncDueAsync(Ct);
        var paused = (await service.GetStatusAsync(root, card.BoardId, Ct))!;
        Assert.False(paused.Enabled);
        Assert.Contains("Sync is paused", paused.LastError);
        Assert.Equal(oldRemoteId, paused.RemoteBoardId);
        Assert.Equal(1, client.Publications);
        Assert.Equal(1, paused.Unsent);
        await service.SyncDueAsync(Ct);
        Assert.Equal(1, client.Publications);
        Assert.NotNull(await store.FindCardAsync(root, card.Id, Ct));

        var republished = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(republished!.LastError);
        Assert.NotEqual(oldRemoteId, republished.RemoteBoardId);
        Assert.Equal(2, client.Publications);
        Assert.Equal(0, republished.Unsent);
        Assert.Equal(2, client.Entries.Count);
        Assert.Single(client.Activity);
    }

    [Fact]
    public async Task MissingRemoteBoardOnManualSyncReturnsPausedStatusAndKeepsUnsentEdits()
    {
        var card = await Card();
        await store.SetBoardSyncEnabledAsync(root, card.BoardId, true, Ct);
        await service.SyncDueAsync(Ct);
        await store.UpdateCardAsync(root, card.Id, new(Title: "Pending edit"), Ct);
        client.PushError = new BoardSyncClientException("Still missing", BoardSyncWire.CodeBoardNotFound, 404);
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Contains("Sync is paused", status!.LastError);
        Assert.False(status.Enabled);
        Assert.Equal(1, client.Publications);
        Assert.Equal(1, status.Unsent);
    }

    [Fact]
    public async Task ShortContiguousPagesCanContinueToANewerSnapshot()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        client.Web(card, "comment", "First", null);
        client.Web(card, "comment", "Second", null);
        var pages = 0;
        client.TransformPull = response =>
        {
            if (++pages == 1) client.Web(card, "comment", "Arrived after snapshot", null);
            return response with { Entries = response.Entries.Take(1).ToList(), HasMore = response.Entries.Count > 1 };
        };
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(status!.LastError);
        Assert.Equal(4, status.Cursor);
        Assert.Equal(3, pages);
        Assert.Equal(3, (await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments.Count);
        Assert.Null((await service.SyncNowAsync(root, card.BoardId, Ct))!.LastError);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"title\":{\"to\":\"Remote\"}}")]
    [InlineData("{\"lane\":{\"to\":\"col_missing\"}}")]
    public async Task RemoteCreationRequiresTitleAndLane(string changes)
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        client.Web(card, "created", "Created", changes);
        var entry = client.Entries[^1] with { CardId = "card_000000000099", CardKey = "VB-ABCDE-99" };
        client.Entries[^1] = entry;
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(status!.LastError);
        Assert.Equal(2, status.Cursor);
        Assert.Contains("requires title and lane", Assert.Single(status.SkippedEntries!).Reason);
        Assert.Null(await store.FindCardAsync(root, entry.CardId, Ct));
        Assert.False(await store.HasLogEntryAsync(entry.Id, Ct));
    }

    public static IEnumerable<object[]> InvalidFieldChanges()
    {
        string[] fields =
        [
            "\"type\":{\"to\":\"\"}", "\"type\":{\"to\":\"spike\"}", "\"type\":{\"to\":\"TASK\"}",
            "\"priority\":{\"to\":\" \"}", "\"priority\":{\"to\":\"urgent\"}", "\"priority\":{\"to\":\"HIGH\"}",
            "\"lane\":{\"to\":\"bad lane\"}", "\"lane\":{\"to\":\"_lane\"}",
            "\"lane\":{\"to\":\"" + new string('x', 65) + "\"}",
            "\"assignee\":{\"to\":\"env:7:codex\"}", "\"assignee\":{\"to\":\"base:CODEX\"}",
            // A local Agent (VIBE-310): pushes only ever write base:<cli>, so a remote entry must not pick one.
            "\"assignee\":{\"to\":\"preset:preset_0123456789abcdef0123456789abcdef:claude\"}",
            "\"assignee\":{\"to\":\" base:codex \"}", "\"points\":{\"to\":4}",
            "\"blocked\":{\"to\":\"true\"}", "\"flagged\":{\"to\":1}",
            "\"tags\":{\"to\":[\"" + new string('x', 41) + "\"]}", "\"description\":{}"
        ];
        foreach (var kind in new[] { "created", "change" })
            foreach (var field in fields)
                yield return [kind, "{\"title\":{\"to\":\"Remote\"},\"lane\":{\"to\":\"col_missing\"}," + field + "}"];
    }

    [Theory]
    [MemberData(nameof(InvalidFieldChanges))]
    public async Task InvalidRemoteFieldsNeverBecomeAppliedState(string kind, string changes)
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        client.Web(card, kind, "Remote", changes);
        var entry = client.Entries[^1];
        if (kind == "created") client.Entries[^1] = entry = entry with { CardId = "card_000000000099", CardKey = "VB-ABCDE-99" };
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        // A value this version does not accept is passed over and counted, never applied.
        Assert.Null(status!.LastError);
        Assert.Equal(2, status.Cursor);
        Assert.Equal(entry.Id, Assert.Single(status.SkippedEntries!).EntryId);
        Assert.False(await store.HasLogEntryAsync(entry.Id, Ct));
        Assert.Equal("Local", (await store.FindCardAsync(root, card.Id, Ct))!.Title);
        if (kind == "created") Assert.Null(await store.FindCardAsync(root, entry.CardId, Ct));
    }

    [Theory]
    [InlineData("deleted", "[1]")]
    [InlineData("deleted", "\"x\"")]
    [InlineData("deleted", "5")]
    [InlineData("deleted", "{\"deletedComment\":7}")]
    [InlineData("comment", "[]")]
    [InlineData("note", "true")]
    public async Task ChangesThatAreNotAnObjectAreSkippedInsteadOfStallingThePull(string kind, string changes)
    {
        // VIBE-310: these used to fail with a non-validation error on every pull, which held back
        // every later entry (and remote Start work) for that board on every desktop.
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        client.Web(card, kind, "Remote", changes);
        var entry = client.Entries[^1];
        client.Web(card, "change", "", "{\"title\":{\"to\":\"After\"}}");

        var status = await service.SyncNowAsync(root, card.BoardId, Ct);

        Assert.Null(status!.LastError);
        Assert.Equal(entry.Id, Assert.Single(status.SkippedEntries!).EntryId);
        Assert.False(await store.HasLogEntryAsync(entry.Id, Ct));
        // The entry after it still applies.
        Assert.Equal("After", (await store.FindCardAsync(root, card.Id, Ct))!.Title);
    }

    [Theory]
    [InlineData("entry-id")]
    [InlineData("author-kind")]
    [InlineData("author-label")]
    [InlineData("author-cli")]
    [InlineData("summary")]
    [InlineData("changes-bytes")]
    [InlineData("key-case")]
    [InlineData("key-number")]
    public async Task InvalidWireMetadataStopsBeforeWriting(string invalid)
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        client.Web(card, "change", "Remote", """{"title":{"to":"Remote"}}""");
        var entry = client.Entries[^1];
        client.Entries[^1] = entry = invalid switch
        {
            "entry-id" => entry with { Id = "bad id" },
            "author-kind" => entry with { Author = entry.Author with { Kind = "unknown" } },
            "author-label" => entry with { Author = entry.Author with { Label = new string('x', 201) } },
            "author-cli" => entry with { Author = entry.Author with { Cli = new string('x', 65) } },
            "summary" => entry with { Body = new string('x', 2001) },
            "changes-bytes" => entry with { Changes = JsonDocument.Parse("{\"future\":\"" + new string('é', 524288) + "\"}").RootElement.Clone() },
            "key-case" => entry with { CardKey = card.Key.ToLowerInvariant() },
            "key-number" => entry with { CardKey = "VB-ABCDE-01" },
            _ => throw new InvalidOperationException()
        };
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.NotNull(status!.LastError);
        Assert.Equal(1, status.Cursor);
        Assert.Equal("Local", (await store.FindCardAsync(root, card.Id, Ct))!.Title);
        Assert.False(await store.HasLogEntryAsync(entry.Id, Ct));
    }

    [Fact]
    public async Task MissingRemoteCardRequiresRandomKey_AndValidCreationRetainsUnknownFields()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        client.Web(card, "created", "Created", $$"""{"title":{"to":"Remote"},"lane":{"to":"{{card.ColumnId}}"},"type":{"to":"research-spike"},"priority":{"to":"critical"},"future":[1,2]}""");
        var entry = client.Entries[^1] with { CardId = "card_000000000099", CardKey = "VB-99" };
        client.Entries[^1] = entry;
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        // A legacy wire key the pull admits but a new card may not have: permanent, so passed over.
        Assert.Null(status!.LastError);
        Assert.Equal(2, status.Cursor);
        Assert.Contains("stored random key", Assert.Single(status.SkippedEntries!).Reason);
        Assert.Null(await store.FindCardAsync(root, entry.CardId, Ct));
        Assert.False(await store.HasLogEntryAsync(entry.Id, Ct));
        client.Web(card, "created", "Created", $$"""{"title":{"to":"Remote"},"lane":{"to":"{{card.ColumnId}}"},"type":{"to":"research-spike"},"priority":{"to":"critical"},"future":[1,2]}""");
        entry = client.Entries[^1] with { CardId = "card_000000000098", CardKey = "VB-ABCDE-99" };
        client.Entries[^1] = entry;
        var retried = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(retried!.LastError);
        Assert.Equal(3, retried.Cursor);
        var imported = await store.FindCardAsync(root, entry.CardId, Ct);
        Assert.Equal("Remote", imported!.Title);
        Assert.Equal(card.ColumnId, imported.ColumnId);
        Assert.Equal("research-spike", imported.Type);
        Assert.Equal("critical", imported.Priority);
        Assert.Equal("VB-ABCDE-99", imported.Key);
        Assert.Contains("\"future\":[1,2]", Assert.Single((await store.GetHistoryAsync(root, card.BoardId, imported.Id, 0, Ct))!).Changes);
        Assert.Equal(0, retried.Unsent);
    }

    [Fact]
    public async Task LaunchSettingsPushWithoutYoloAndOnlyHostedValues()
    {
        await store.EnsureDefaultColumnsAsync(root, Ct);
        var card = await store.CreateCardAsync(root, new(null, "Agent", "", "base:claude", "medium", null, [], false,
            new BaseLlmOptions("claude-opus-5-5[1m]", "max", "plan", Yolo: true)), Ct);
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        await service.SyncNowAsync(root, card.BoardId, Ct);
        var created = client.Entries.Single(e => e.CardId == card.Id && e.Kind == "created");
        Assert.Equal("""{"model":"claude-opus-5-5[1m]","effort":"max","mode":"plan"}""",
            created.Changes!.Value.GetProperty("launchOptions").GetProperty("to").GetRawText());
        Assert.DoesNotContain(client.Entries, e => e.Changes?.GetRawText().Contains("yolo", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public async Task PulledLaunchSettingsAreRevalidatedAndNeverTurnOnYolo()
    {
        await store.EnsureDefaultColumnsAsync(root, Ct);
        var card = await store.CreateCardAsync(root, new(null, "Agent", "", "base:claude", "medium", null, [], false,
            new BaseLlmOptions(Yolo: true)), Ct);
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        await service.SyncNowAsync(root, card.BoardId, Ct);
        async Task<BaseLlmOptions?> Pull(string changes)
        {
            client.Web(card, "change", "Changed", changes);
            var status = await service.SyncNowAsync(root, card.BoardId, Ct);
            Assert.Null(status!.LastError);
            Assert.Empty(status.SkippedEntries ?? []); // Refused settings are dropped, never a stuck entry.
            return (await store.FindCardAsync(root, card.Id, Ct))!.BaseLlmOptions;
        }

        // Web settings apply; this machine's own YOLO choice stays as it was.
        Assert.Equal(new BaseLlmOptions("claude-opus-5-5[1m]", "max", "plan", Yolo: true, ""),
            await Pull("""{"launchOptions":{"to":{"model":"claude-opus-5-5[1m]","effort":"max","mode":"plan"}}}"""));
        // A value the desktop would not pass as an argument is refused; the card keeps its settings.
        foreach (var refused in new[]
        {
            """{"launchOptions":{"to":{"model":"--dangerously-skip-permissions"}}}""",
            """{"launchOptions":{"to":{"model":"opus; rm -rf ~"}}}""",
            """{"launchOptions":{"to":{"effort":"ultra"}}}""",
            """{"launchOptions":{"to":{"speed":"fast"}}}""",
            """{"launchOptions":{"to":"gpt-6-astra"}}""",
        })
            Assert.Equal(new BaseLlmOptions("claude-opus-5-5[1m]", "max", "plan", Yolo: true, ""), await Pull(refused));
        // Unknown keys such as yolo are never read.
        Assert.Equal(new BaseLlmOptions("", "low", "", Yolo: true, ""),
            await Pull("""{"launchOptions":{"to":{"effort":"low","yolo":false,"permissionMode":"bypass"}}}"""));

        // A new assignee starts from its CLI defaults (and without the old YOLO), unless settings came with it.
        Assert.Null(await Pull("""{"assignee":{"from":"base:claude","to":"base:codex"}}"""));
        Assert.Equal(new BaseLlmOptions("gpt-6-luna", "max", "", Yolo: false, ""),
            await Pull("""{"assignee":{"from":"base:codex","to":"base:copilot"},"launchOptions":{"to":{"model":"gpt-6-luna","effort":"max"}}}"""));
        Assert.Equal(new BaseLlmOptions("gpt-6-luna", "max", "", Yolo: false, ""),
            await Pull("""{"launchOptions":{"to":{"model":"gpt-6-luna","effort":"ultra","yolo":true}}}"""));
        Assert.Null(await Pull("""{"launchOptions":{"to":null}}"""));

        // A web-created card takes resolved settings for its own assignee, never YOLO.
        client.Web(card, "created", "Created", $$$$"""{"title":{"to":"Remote"},"lane":{"to":"{{{{card.ColumnId}}}}"},"assignee":{"to":"base:codex"},"launchOptions":{"to":{"model":"gpt-6-luna","effort":"ultra","speed":"fast","yolo":true}}}""");
        var entry = client.Entries[^1] with { CardId = "card_000000000097", CardKey = "VB-ABCDE-97" };
        client.Entries[^1] = entry;
        Assert.Null((await service.SyncNowAsync(root, card.BoardId, Ct))!.LastError);
        Assert.Equal(new BaseLlmOptions("gpt-6-luna", "max", "", Yolo: false, "fast"), (await store.FindCardAsync(root, entry.CardId, Ct))!.BaseLlmOptions);
    }

    [Fact]
    public async Task EntriesThatCanNeverApplyArePassedOverAndCounted_WhileLaterEntriesStillApply()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        var sprint = await store.CreateBoardAsync(root, "Sprint", Ct);
        var elsewhere = await store.CreateCardAsync(root, new(null, "Other board", "", null, "medium", null, [], false, BoardId: sprint.Id), Ct);

        // A comment on a card this machine never received.
        client.Web(card, "comment", "On a missing card", null);
        client.Entries[^1] = client.Entries[^1] with { CardId = "card_00000000beef", CardKey = "VB-ZZZZZ-77" };
        // A creation under a key a local card already holds.
        client.Web(card, "created", "Created", $$$"""{"title":{"to":"Clash"},"lane":{"to":"{{{card.ColumnId}}}"}}""");
        client.Entries[^1] = client.Entries[^1] with { CardId = "card_00000000cafe" };
        // A change aimed at a card of another local board.
        client.Web(elsewhere, "change", "Wrong board", """{"title":{"to":"Moved in from the web"}}""");
        client.Web(card, "comment", "Still applies", null);

        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(status!.LastError);
        Assert.Equal(5, status.Cursor);
        Assert.Equal("Still applies", Assert.Single((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments).Body);
        Assert.Equal("Other board", (await store.FindCardAsync(root, elsewhere.Id, Ct))!.Title);
        Assert.Null(await store.FindCardAsync(root, "card_00000000cafe", Ct));
        Assert.Equal(3, status.Skipped);
        var reasons = status.SkippedEntries!.ToDictionary(e => e.Seq, e => e.Reason);
        Assert.Contains("card this machine does not have", reasons[2]);
        Assert.Contains("conflicts with a local card", reasons[3]);
        Assert.Contains("different local board", reasons[4]);
        Assert.Equal(3, (await service.GetStatusAsync(root, card.BoardId, Ct))!.Skipped);
    }

    [Fact]
    public async Task ANewerVersionAppliesWhatAnEarlierOneSkipped_WithoutUndoingALaterEdit()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        client.Web(card, "change", "Changed: title, priority", """{"title":{"to":"Older"},"priority":{"to":"high"}}""");
        client.Web(card, "comment", "Missed by the earlier version", null);
        client.Web(card, "change", "Changed: title", """{"title":{"to":"Newer"}}""");
        // An earlier version could not apply the first two web entries: it passed them over and recorded that it tried.
        var unknown = client.Entries.Skip(1).Take(2).Select(e => e.Id).ToHashSet();
        client.TransformPull = page => page with { Entries = page.Entries.Select(e => unknown.Contains(e.Id) ? e with { Kind = "future_kind" } : e).ToList() };
        Assert.Equal(2, (await service.SyncNowAsync(root, card.BoardId, Ct))!.Skipped);
        Assert.False(await store.IsCardSyncAppliedAsync(root, card.BoardId, card.Id, 4, Ct));
        await ExecuteAsync("UPDATE BoardSyncSkippedEntries SET Version = '1.0.0';");
        client.TransformPull = null;

        var calls = client.PullAfters.Count;
        var retried = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(retried!.LastError);
        Assert.Equal(1, client.PullAfters[calls]);
        Assert.Equal(4, retried.Cursor);
        Assert.Equal(0, retried.Skipped);
        Assert.True(await store.IsCardSyncAppliedAsync(root, card.BoardId, card.Id, retried.Cursor, Ct));
        // The replayed change is older than the title edit after it: it sets the priority, not the title.
        var current = (await store.FindCardAsync(root, card.Id, Ct))!;
        Assert.Equal("Newer", current.Title);
        Assert.Equal("high", current.Priority);
        Assert.Equal("Missed by the earlier version", Assert.Single((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments).Body);

        // Once: the next sync pulls from the cursor again.
        calls = client.PullAfters.Count;
        await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Equal(4, Assert.Single(client.PullAfters.Skip(calls)));
    }

    [Fact]
    public async Task AnEntryThisVersionStillCannotApplyIsTriedOnce_AndANewerVersionsRecordIsLeftAlone()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        client.Web(card, "restored", "Declared but not applied by this version", null);
        Assert.Equal(1, (await service.SyncNowAsync(root, card.BoardId, Ct))!.Skipped);
        Assert.Equal(VibeRails.VersionInfo.Version, await SkippedVersionAsync());

        // Last tried by an earlier version: tried again, still skipped, and recorded under this version and reason.
        await ExecuteAsync("UPDATE BoardSyncSkippedEntries SET Version = '1.0.0', Reason = 'Earlier wording';");
        var calls = client.PullAfters.Count;
        var retried = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Equal(1, client.PullAfters[calls]);
        Assert.Equal(2, retried!.Cursor);
        Assert.Contains("cannot apply remote entry kind", Assert.Single(retried.SkippedEntries!).Reason);
        Assert.Equal(VibeRails.VersionInfo.Version, await SkippedVersionAsync());
        calls = client.PullAfters.Count;
        await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Equal(2, Assert.Single(client.PullAfters.Skip(calls)));

        // Last tried by a newer version: this one cannot do better, so it neither rewinds nor rewrites the record.
        await ExecuteAsync("UPDATE BoardSyncSkippedEntries SET Version = '999.0.0';");
        calls = client.PullAfters.Count;
        await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Equal(2, Assert.Single(client.PullAfters.Skip(calls)));
        Assert.Equal("999.0.0", await SkippedVersionAsync());
    }

    [Fact]
    public async Task CardsAnOlderBinaryCreatesAfterPublishingGetABaseline_SoTheyAndTheirCommentsAreSent()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        // An older binary writes the card and its comment and no Card Log entry at all.
        await using (var db = new Microsoft.Data.Sqlite.SqliteConnection(cs))
        {
            await db.OpenAsync(Ct);
            var sql = db.CreateCommand();
            sql.CommandText = """
                INSERT INTO BoardCards (Id, ProjectPath, Number, ColumnId, Position, Title, Description, Priority, Tags, Blocked, CreatedUTC, UpdatedUTC)
                SELECT 'card_0123456789ab', ProjectPath, 900, ColumnId, 0, 'Older writer', '', 'medium', '[]', 0, CreatedUTC, UpdatedUTC FROM BoardCards WHERE Id = $id;
                INSERT INTO BoardComments (Id, CardId, AuthorKind, AuthorLabel, Body, CreatedUTC)
                VALUES ('cm_olderwriter', 'card_0123456789ab', 'user', 'You', 'Written by an older binary', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'));
                """;
            sql.Parameters.AddWithValue("$id", card.Id);
            await sql.ExecuteNonQueryAsync(Ct);
        }

        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(status!.LastError);
        Assert.Equal(0, status.Unsent);
        var created = Assert.Single(client.Entries, e => e.CardId == "card_0123456789ab" && e.Kind == "created");
        Assert.Equal("Older writer", created.Changes!.Value.GetProperty("title").GetProperty("to").GetString());
        var comment = Assert.Single(client.Entries, e => e.Id == "cm_olderwriter");
        Assert.True(created.Seq < comment.Seq);
        // Nothing left to baseline: the next push only reads.
        Assert.Equal(0, await store.WriteSyncBaselineAsync(root, card.BoardId, Ct));
    }

    [Fact]
    public async Task UnsentPublicationBaselineLocksNoField_WhileAFreshLocalCreationStillDoes()
    {
        var card = await Card();
        await using (var db = new Microsoft.Data.Sqlite.SqliteConnection(cs))
        {
            // A card from before board/14: no created entry until Publish writes the baseline.
            await db.OpenAsync(Ct);
            var sql = db.CreateCommand();
            sql.CommandText = "DELETE FROM BoardComments WHERE CardId = $id;";
            sql.Parameters.AddWithValue("$id", card.Id);
            await sql.ExecuteNonQueryAsync(Ct);
        }
        Assert.Equal(1, await store.WriteSyncBaselineAsync(root, card.BoardId, Ct));
        Assert.Empty(await store.GetFieldsChangedAfterAsync(card.Id, 0, Ct));

        var fresh = await Card();
        Assert.Contains("title", await store.GetFieldsChangedAfterAsync(fresh.Id, 0, Ct));

        // A web edit pulled while the baseline is still queued applies to the card.
        var applied = await store.UpdateSyncedCardAsync(root, card.Id, new(Title: "Colleague's title"), BoardAuthor.User(),
            new("log_web_title", 7, DateTime.UtcNow, "Changed: title", """{"title":{"to":"Colleague's title"}}""", card.BoardId), Ct);
        Assert.Equal("Colleague's title", applied!.Title);
    }

    [Fact]
    public async Task ConfiguredAccountChangesAutomaticallyRepublishBeforeSync()
    {
        var card = await Card();
        await service.SetPublishedAsync(root, card.BoardId, true, Ct);
        client.DestinationKey = "other-server-or-account";
        var calls = client.Calls;
        var status = await service.SyncNowAsync(root, card.BoardId, Ct);
        Assert.Null(status!.LastError);
        Assert.True(client.Calls > calls);
        Assert.Equal(client.DestinationKey, (await store.GetSyncLinkAsync(root, card.BoardId, Ct))!.DestinationKey);
    }

    [Fact]
    public async Task ManualOperationsRespectTheCrossProcessLock()
    {
        var card = await Card();
        using var held = new BoardSyncLock(Path.Combine(root, "sync.lock")).TryAcquire();
        Assert.NotNull(held);
        await Assert.ThrowsAsync<BoardValidationException>(() => service.SetPublishedAsync(root, card.BoardId, true, Ct));
        await Assert.ThrowsAsync<BoardValidationException>(() => service.SyncNowAsync(root, card.BoardId, Ct));
        await service.SyncDueAsync(Ct);
        Assert.Equal(0, client.Calls);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var db = new Microsoft.Data.Sqlite.SqliteConnection(cs);
        await db.OpenAsync(Ct);
        await using var command = db.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<string?> SkippedVersionAsync()
    {
        await using var db = new Microsoft.Data.Sqlite.SqliteConnection(cs);
        await db.OpenAsync(Ct);
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT Version FROM BoardSyncSkippedEntries;";
        return await command.ExecuteScalarAsync(Ct) as string;
    }

    private sealed class FakeClient : IBoardSyncClient
    {
        public bool IsConfigured { get; set; } = true;
        public string? DestinationKey { get; set; } = "server-and-account";
        public int Calls;
        public bool LoseNextAck, BadAck, Reject, RejectUnknownEntry;
        public bool SupportsOwnedRebuild, RemoteIsOwner = true, RemoteExists = true;
        /// <summary>VIBE-88: the configured key is another account's, which cannot see this hosted board; its publish makes that account's own.</summary>
        public bool HiddenFromCurrentKey;
        public string? DescribedRemoteId;
        public bool LoseDeleteAck, LosePublishAck, PushConflictUntilDelete;
        public int RemoteDeletes;
        public BoardSyncPublishRequest? PublishedLayout;
        public string? RejectEntryId;
        public BoardSyncClientException? PushError;
        public Action<BoardSyncPushRequest>? BeforePush;
        public Func<BoardSyncPushResponse, BoardSyncPushResponse>? TransformAck;
        public Func<BoardSyncPullResponse, BoardSyncPullResponse>? TransformPull;
        public long? AdvertisedLastSeq;
        public Func<Task>? BeforePull;
        public int RateLimitedRecoveryPulls;
        public List<long> PullAfters { get; } = [];
        public List<BoardSyncPulledEntryWire> Entries { get; } = [];
        public List<(string CardId, BoardSyncActivityWire Snapshot)> Activity { get; } = [];
        public bool FailActivity;
        public bool WrongActivityAck;
        public string? FailActivityCardId;
        public BoardSyncClientException? ActivityError;
        public int ActivityAttempts;
        public Task<BoardSyncActivityAck> PutActivityAsync(string boardId, string cardId, BoardSyncActivityWire activity, CancellationToken ct, string? expectedDestination = null)
        {
            Calls++;
            ActivityAttempts++;
            Assert.Equal(DestinationKey, expectedDestination);
            if (ActivityError is { } activityError) throw activityError;
            if (FailActivity || FailActivityCardId == cardId) throw new BoardSyncClientException("Activity upload failed", "network");
            Activity.Add((cardId, activity));
            return Task.FromResult(new BoardSyncActivityAck(WrongActivityAck ? 0 : activity.Schema, cardId));
        }
        public Dictionary<string, byte[]> ContentParts { get; } = [];
        public Task PutContentPartAsync(BoardSyncContentPartWire part, ReadOnlyMemory<byte> bytes, CancellationToken ct, string? destination = null)
        {
            Assert.Equal(DestinationKey, destination);
            Assert.Equal(part.Bytes, bytes.Length);
            ContentParts[part.Sha256] = bytes.ToArray();
            Assert.Equal(part.Sha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes.Span)));
            return Task.CompletedTask;
        }
        public Guid RemoteId = Guid.NewGuid();
        public int Publications;
        public Action? BeforePublish;
        public Task<BoardSyncPublishResponse> PublishAsync(BoardSyncPublishRequest request, CancellationToken ct, string? expectedDestination = null)
        {
            Calls++;
            Publications++;
            BeforePublish?.Invoke();
            if (HiddenFromCurrentKey)
            {
                // Publish is keyed by account and local board: the other account gets a board of its own.
                RemoteId = Guid.NewGuid();
                RemoteExists = true;
                HiddenFromCurrentKey = false;
                Entries.Clear();
                Activity.Clear();
            }
            if (SupportsOwnedRebuild && !RemoteExists)
            {
                RemoteId = Guid.NewGuid();
                RemoteExists = true;
            }
            PublishedLayout = request;
            if (LosePublishAck)
            {
                LosePublishAck = false;
                throw new BoardSyncClientException("Lost publish acknowledgement", "network");
            }
            return Task.FromResult(new BoardSyncPublishResponse(RemoteId, request.Name, Entries.Count));
        }
        public Task<BoardRemoteDescriptor?> DescribeAsync(string boardId, CancellationToken ct, string? destination = null)
        {
            if (!SupportsOwnedRebuild) return Task.FromResult<BoardRemoteDescriptor?>(null);
            Assert.Equal(DestinationKey, destination);
            if (!RemoteExists || HiddenFromCurrentKey || boardId != RemoteId.ToString("D"))
                throw new BoardSyncClientException("Missing", BoardSyncWire.CodeBoardNotFound, 404);
            var layout = PublishedLayout!;
            return Task.FromResult<BoardRemoteDescriptor?>(new(DescribedRemoteId ?? boardId, layout.Name, layout.KeyPrefix, layout.DisplayPrefix,
                layout.Lanes.Select(l => new BoardRemoteLane(l.Id, l.Name, l.Color, l.Position)).ToList(), RemoteIsOwner,
                AdvertisedLastSeq ?? Entries.Count));
        }
        public Task DeleteRemoteBoardAsync(string boardId, CancellationToken ct, string destination)
        {
            Assert.Equal(DestinationKey, destination);
            Assert.True(RemoteIsOwner);
            Assert.False(HiddenFromCurrentKey);
            Assert.Equal(RemoteId.ToString("D"), boardId);
            RemoteDeletes++;
            RemoteExists = false;
            PushConflictUntilDelete = false;
            Entries.Clear();
            Activity.Clear();
            if (LoseDeleteAck)
            {
                LoseDeleteAck = false;
                throw new BoardSyncClientException("Lost delete acknowledgement", "network");
            }
            return Task.CompletedTask;
        }
        public Task<BoardSyncPushResponse> PushAsync(string boardId, BoardSyncPushRequest request, CancellationToken ct, string? expectedDestination = null)
        {
            Calls++;
            BeforePush?.Invoke(request);
            if (PushConflictUntilDelete)
                throw new BoardSyncClientException("Write conflict", BoardSyncWire.CodeWriteConflict, 409);
            if (PushError is { } pushError) throw pushError;
            if (Reject) throw new BoardSyncClientException("Rejected", "invalid_entry");
            if (RejectUnknownEntry) throw new BoardSyncClientException("Rejected", "invalid_entry", 400, "log_other_board");
            if (RejectEntryId is { } rejected && request.Entries.Any(e => e.Id == rejected))
                throw new BoardSyncClientException("Rejected", "invalid_entry", 400, rejected);
            var accepted = new List<BoardSyncAcceptedWire>();
            foreach (var entry in request.Entries)
            {
                var stored = Entries.FirstOrDefault(e => e.Id == entry.Id);
                if (stored is null)
                {
                    stored = new(entry.Id, entry.CardId, entry.CardKey, entry.Kind, entry.Author, entry.Body, entry.Changes, entry.CreatedUtc, Entries.Count + 1, "desktop");
                    Entries.Add(stored);
                }
                accepted.Add(new(entry.Id, stored.Seq));
            }
            if (LoseNextAck) { LoseNextAck = false; throw new BoardSyncClientException("Connection lost", "network"); }
            // The host returns its sequence high-water mark, including entries no longer served.
            var lastSeq = Math.Max(AdvertisedLastSeq ?? 0, Entries.Count == 0 ? 0 : Entries.Max(e => e.Seq));
            var response = new BoardSyncPushResponse(BadAck ? [new("unexpected", 5)] : accepted, lastSeq);
            return Task.FromResult(TransformAck?.Invoke(response) ?? response);
        }
        public async Task<BoardSyncPullResponse> PullAsync(string boardId, long after, int limit, CancellationToken ct, string? expectedDestination = null)
        {
            Calls++;
            if (SupportsOwnedRebuild && (!RemoteExists || HiddenFromCurrentKey || boardId != RemoteId.ToString("D")))
                throw new BoardSyncClientException("Missing", BoardSyncWire.CodeBoardNotFound, 404);
            if (limit == 200 && RateLimitedRecoveryPulls > 0)
            {
                RateLimitedRecoveryPulls--;
                throw new BoardSyncClientException("Rate limited", "http_429", 429, retryAfter: TimeSpan.FromSeconds(2));
            }
            PullAfters.Add(after);
            if (BeforePull is { } action) { BeforePull = null; await action(); }
            var response = new BoardSyncPullResponse(Entries.Where(e => e.Seq > after).Take(limit).ToList(), AdvertisedLastSeq ?? Entries.Count, Entries.Count - after > limit);
            return TransformPull?.Invoke(response) ?? response;
        }
        public bool SupportsReceipts;
        public int ReceiptLookups;
        public Task<BoardSyncReceiptsResponse> GetReceiptsAsync(string boardId, IReadOnlyList<string> entryIds, CancellationToken ct, string? destination = null)
        {
            Calls++;
            Assert.Equal(DestinationKey, destination);
            Assert.InRange(entryIds.Count, 1, BoardSyncHttpClient.MaxReceiptIds);
            if (!SupportsReceipts) throw new BoardSyncClientException("Board sync returned HTTP 404; entries remain queued.", "http_404", 404);
            ReceiptLookups++;
            return Task.FromResult(new BoardSyncReceiptsResponse(
                [.. Entries.Where(e => entryIds.Contains(e.Id)).Select(e => new BoardSyncReceiptWire(e.Id, e.CardId, e.Kind, e.Seq))]));
        }
        public void Web(BoardCardRecord card, string kind, string body, string? changes) => Entries.Add(new(
            "log_" + Guid.NewGuid().ToString("N"), card.Id, card.Key, kind, new("user", "Web", null), body,
            changes is null ? null : JsonDocument.Parse(changes).RootElement.Clone(), DateTime.UtcNow, Entries.Count + 1, "web"));
    }

    public void Dispose() { activityCache.Dispose(); Directory.Delete(root, true); }
}
