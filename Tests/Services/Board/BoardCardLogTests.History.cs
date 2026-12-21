using Microsoft.Data.Sqlite;
using VibeRails.Services.Board;
using Xunit;

namespace Tests.Services.Board;

public sealed partial class BoardCardLogTests
{
    [Fact]
    public async Task LayoutRetention_BoundedStableAcrossReopenAndDoesNotInvalidateBoardPolls()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var board = Assert.Single(await _store.GetBoardsAsync(_project, Ct));
        var quiet = await _store.CreateBoardAsync(_project, "Quiet", Ct);
        var other = await _store.CreateBoardAsync(_project + "-other", "Other project", Ct);
        var gone = await _store.CreateBoardAsync(_project, "Gone", Ct);
        await _store.DeleteBoardAsync(_project, gone.Id, Ct);
        var quietHistory = await _store.GetHistoryAsync(_project, quiet.Id, null, 0, Ct);
        var otherHistory = await _store.GetHistoryAsync(other.ProjectPath, other.Id, null, 0, Ct);
        await ExecuteAsync("""
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i < 400)
            INSERT INTO BoardHistory
            SELECT 'h' || i, b.Id, b.ProjectPath, 'change', 'layout ' || i, '2099-01-01T00:00:00.000Z'
            FROM n, Boards b WHERE b.Id = $id;
            """, board.Id);

        var before = await _store.GetHistoryAsync(_project, board.Id, null, 0, Ct);
        Assert.Equal(100, before!.Count);
        Assert.Equal("h400", before[0].Id);
        Assert.Equal("h301", before[^1].Id);
        var stamp = await _store.GetChangeStampAsync(Ct);
        Assert.InRange((await _store.PruneHistoryAsync(default, Ct)).Layouts, 1, 128);
        var reopened = new BoardStore(_connectionString, _connectionString);
        var cursor = default(BoardHistoryCursor);
        for (var i = 0; i < 10; i++)
        {
            var pass = await reopened.PruneHistoryAsync(cursor, Ct);
            Assert.InRange(pass.Layouts, 0, 128);
            cursor = pass.Next;
            if (cursor == default) break;
        }
        Assert.Equal(default, cursor);
        Assert.Equal(stamp, await reopened.GetChangeStampAsync(Ct));
        Assert.Equal("100", await ScalarAsync("SELECT CAST(COUNT(*) AS TEXT) FROM BoardHistory WHERE BoardId=$id", board.Id));
        Assert.Null(await ScalarAsync("SELECT Id FROM BoardHistory WHERE BoardId=$id", gone.Id));
        Assert.Equal(before, await reopened.GetHistoryAsync(_project, board.Id, null, 0, Ct));
        Assert.Equal(quietHistory, await reopened.GetHistoryAsync(_project, quiet.Id, null, 0, Ct));
        Assert.Equal(otherHistory, await reopened.GetHistoryAsync(other.ProjectPath, other.Id, null, 0, Ct));
        Assert.Equal(default, await reopened.PruneHistoryAsync(default, Ct));
    }

    private async Task<BoardCardRecord> BusyCardAsync(int count, long cursor)
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var card = await _store.CreateCardAsync(_project, NewCard("Current"), Ct);
        await _store.SaveSyncLinkAsync(new(card.BoardId, "remote", cursor, true, null, null, null,
            default, default, DestinationKey: "test"), Ct);
        await ExecuteAsync($$"""
            UPDATE BoardComments SET RemoteSeq=1 WHERE CardId=$id AND Kind='created';
            WITH RECURSIVE n(i) AS (VALUES(2) UNION ALL SELECT i+1 FROM n WHERE i < {{count + 1}})
            INSERT INTO BoardComments(Id, CardId, AuthorKind, AuthorLabel, Body, CreatedUTC, Kind, Changes, RemoteSeq)
            SELECT 'edit_' || i, $id, 'user', 'Test', 'Version ' || i, '2025-01-01T00:00:00Z',
                   'change', json_object('description', json_object('to', 'version ' || i)), i FROM n;
            """, card.Id);
        return card;
    }

    [Fact]
    public async Task Compaction_RemovesSupersededText_KeepsReceiptAndLatestHundred_AndSurvivesRestart()
    {
        var card = await BusyCardAsync(320, 321);
        var page = await _store.GetHistoryAsync(_project, card.BoardId, card.Id, 0, Ct);
        Assert.Equal(100, page!.Count);
        Assert.Equal("edit_321", page[0].Id);
        Assert.Equal("edit_222", page[^1].Id);
        Assert.Equal(page.Skip(97), await _store.GetHistoryAsync(_project, card.BoardId, card.Id, 97, Ct));
        Assert.Empty((await _store.GetHistoryAsync(_project, card.BoardId, null, 100, Ct))!);
        var first = await _store.PruneHistoryAsync(default, Ct);
        Assert.Equal(64, first.Changes);
        Assert.Null(await ScalarAsync("SELECT Changes FROM BoardComments WHERE Id=$id", "edit_2"));
        Assert.Null(await ScalarAsync("SELECT EntryId FROM BoardSyncEntryOrder WHERE EntryId=$id", "edit_2"));

        var reopened = new BoardStore(_connectionString, _connectionString);
        Assert.True(await reopened.HasLogEntryAsync("edit_2", Ct));
        var pass = await reopened.PruneHistoryAsync(default, Ct);
        for (var i = 0; i < 8 && pass.Next != default; i++)
            pass = await reopened.PruneHistoryAsync(pass.Next, Ct);
        Assert.Equal(default, pass.Next);
        Assert.Equal(101, (await reopened.GetCardHistoryAsync(_project, card.Id, Ct)).Count); // creation + edits
        Assert.Equal(page, await reopened.GetHistoryAsync(_project, card.BoardId, card.Id, 0, Ct));
        Assert.Contains("description", await reopened.GetFieldsChangedAfterAsync(card.Id, 200, Ct));
        var replay = await reopened.UpdateSyncedCardAsync(_project, card.Id, new(Title: "Replay"),
            BoardAuthor.User(), new("edit_2", 2, DateTime.UtcNow, BoardId: card.BoardId), Ct);
        Assert.Equal("Current", replay!.Title);
        var comment = await reopened.AddCommentAsync(_project, card.Id, BoardAuthor.User(), "Keep this", Ct);
        await Assert.ThrowsAsync<BoardSyncHistoryConflictException>(() =>
            reopened.MarkLogEntriesSentAsync([new(comment!.Id, 2)], Ct));
        Assert.Equal(1, await reopened.CountUnsentLogEntriesAsync(card.BoardId, Ct));
        await reopened.ResetSentMarksAsync(card.BoardId, Ct);
        Assert.Equal(0, await reopened.GetMaxAcknowledgedSequenceAsync(card.BoardId, Ct));
        Assert.Equal(1, await reopened.AdoptHostedLogEntriesAsync(card.BoardId, [new("edit_2", card.Id, "change", 7)], Ct));
        Assert.Equal(7, await reopened.GetMaxAcknowledgedSequenceAsync(card.BoardId, Ct));
        Assert.True(await reopened.DeleteCardAsync(_project, card.Id, Ct));
        Assert.False(await reopened.HasLogEntryAsync("edit_2", Ct));
    }

    [Fact]
    public async Task Compaction_RequiresSettledSupersession_ProtectsResearchTransfersAndDiscussion()
    {
        var card = await BusyCardAsync(125, 101);
        Assert.Equal(0, (await _store.PruneHistoryAsync(default, Ct)).Changes);
        await ExecuteAsync("""
            UPDATE BoardComments SET RemoteSeq = NULL WHERE Id = 'edit_2';
            UPDATE BoardComments SET RemoteSeq = -1 WHERE Id = 'edit_3';
            UPDATE BoardComments SET RemoteSeq = 0 WHERE Id = 'edit_4';
            UPDATE BoardComments SET SyncBoardId = 'source', TransferRemoteSeq = 5 WHERE Id = 'edit_5';
            UPDATE BoardComments SET Changes = '{"research":{"to":{"text":"keep"}}}' WHERE Id = 'edit_6';
            UPDATE BoardComments SET Changes = '{"deletedComment":{"to":"old"}}' WHERE Id = 'edit_7';
            UPDATE BoardComments SET Changes = '{"title":{"to":"only title"}}' WHERE Id = 'edit_8';
            UPDATE BoardComments SET Changes = '{"future":{"to":1}}' WHERE Id = 'edit_9';
            UPDATE BoardComments SET Changes = 'bad json' WHERE Id = 'edit_10';
            UPDATE BoardComments SET Changes = '{"lane":{"to":"x"},"description":{"to":"x"}}' WHERE Id = 'edit_11';
            UPDATE BoardComments SET Kind = 'comment' WHERE Id = 'edit_12';
            UPDATE BoardComments SET Kind = 'deleted' WHERE Id = 'edit_13';
            UPDATE BoardSyncLinks SET Cursor = 126 WHERE BoardId = $id;
            """, card.BoardId);
        var pending = await _store.CountUnsentLogEntriesAsync(card.BoardId, Ct);
        Assert.Equal(13, (await _store.PruneHistoryAsync(default, Ct)).Changes);
        foreach (var i in Enumerable.Range(2, 12))
            Assert.NotNull(await ScalarAsync("SELECT Id FROM BoardComments WHERE Id=$id", $"edit_{i}"));
        Assert.Equal(pending, await _store.CountUnsentLogEntriesAsync(card.BoardId, Ct));
        Assert.Equal(1, await _store.CountRejectedLogEntriesAsync(card.BoardId, Ct));
        Assert.Null(await ScalarAsync("SELECT Id FROM BoardComments WHERE Id=$id", "edit_14"));
        Assert.NotNull(await ScalarAsync("SELECT Id FROM BoardComments WHERE Id=$id", "edit_27"));
    }

    [Fact]
    public async Task Compaction_CountsEachCardSeparatelyAndSkipsRebuildsAndSharedCopies()
    {
        var busy = await BusyCardAsync(150, 151);
        var quiet = await _store.CreateCardAsync(_project, NewCard("Quiet"), Ct);
        // A single window contains 101 edits on one card and 49 on its neighbour.
        await ExecuteAsync("UPDATE BoardComments SET CardId=$id WHERE Kind='change' AND RemoteSeq>102", quiet.Id);
        await ExecuteAsync("""
            INSERT INTO BoardSharedOrigins (BoardId, RemoteBoardId, DestinationKey, KeyPrefix)
            VALUES ($id, 'remote', 'test', 'SH');
            """, busy.BoardId);
        Assert.Equal(0, (await _store.PruneHistoryAsync(default, Ct)).Changes);
        await ExecuteAsync("""
            DELETE FROM BoardSharedOrigins WHERE BoardId=$id;
            INSERT INTO BoardSyncRebuilds (Id, BoardId, RemoteBoardId, DestinationKey, Phase, CreatedUTC, UpdatedUTC)
            VALUES ('pending', $id, 'remote', 'test', 'upload', '2026-01-01', '2026-01-01');
            """, busy.BoardId);
        Assert.Equal(0, (await _store.PruneHistoryAsync(default, Ct)).Changes);
        await ExecuteAsync("UPDATE BoardSyncRebuilds SET CompletedUTC='2026-01-02' WHERE BoardId=$id", busy.BoardId);
        Assert.Equal(1, (await _store.PruneHistoryAsync(default, Ct)).Changes);
        Assert.Equal("edit_2", await ScalarAsync("SELECT Id FROM BoardPrunedChanges WHERE CardId=$id", busy.Id));
        Assert.Null(await ScalarAsync("SELECT Id FROM BoardPrunedChanges WHERE CardId=$id", quiet.Id));
    }

    [Fact]
    public async Task Compaction_RespectsDurableReplayOrderAfterRestore()
    {
        var card = await BusyCardAsync(102, 103);
        // A restored row can precede its replacement by rowid but follow it in outbox order.
        await ExecuteAsync("UPDATE BoardSyncEntryOrder SET Sequence = 999 WHERE EntryId = $id", "edit_2");
        Assert.Equal(1, (await _store.PruneHistoryAsync(default, Ct)).Changes);
        Assert.NotNull(await ScalarAsync("SELECT Changes FROM BoardComments WHERE Id=$id", "edit_2"));
        Assert.Null(await ScalarAsync("SELECT Changes FROM BoardComments WHERE Id=$id", "edit_3"));
        await _store.ResetSentMarksAsync(card.BoardId, Ct);
        Assert.Equal("edit_2", (await _store.GetUnsentLogEntriesAsync(card.BoardId, 200, Ct))[^1].Entry.Id);
    }

    [Fact]
    public async Task HistoryUpgrade_IsAdditiveAndNoWorkPassNeverNeedsTheWriter()
    {
        var card = await BusyCardAsync(100, 101);
        var before = await _store.GetHistoryAsync(_project, card.BoardId, card.Id, 0, Ct);
        await ExecuteAsync("""
            DROP INDEX IX_BoardComments_History;
            DROP INDEX IX_BoardComments_SettledChanges;
            DROP TABLE BoardPrunedChanges;
            DELETE FROM SchemaMigrations WHERE Component='board-history';
            """, card.Id);
        var upgraded = new BoardStore(_connectionString, _connectionString);
        Assert.Equal(before, await upgraded.GetHistoryAsync(_project, card.BoardId, card.Id, 0, Ct));
        await using var other = new SqliteConnection(_connectionString);
        await other.OpenAsync(Ct);
        await using var writer = other.BeginTransaction(deferred: false);
        Assert.Equal(default, await upgraded.PruneHistoryAsync(default, Ct));
        Assert.Equal(before, await upgraded.GetHistoryAsync(_project, card.BoardId, card.Id, 0, Ct));
    }

    [Fact]
    public async Task Compaction_YieldsToActiveWriterAndDoesNotInvalidateBoardPolls()
    {
        var card = await BusyCardAsync(101, 102);
        var cursor = new BoardHistoryCursor(null, card.Id, 1);
        await using var other = new SqliteConnection(_connectionString);
        await other.OpenAsync(Ct);
        await using (var writer = other.BeginTransaction(deferred: false))
        {
            var deferred = await _store.PruneHistoryAsync(cursor, Ct);
            Assert.Equal(new BoardHistoryPruneResult(cursor, 0, 0), deferred);
            await writer.CommitAsync(Ct);
        }
        var stamp = await _store.GetChangeStampAsync(Ct);
        Assert.Equal(1, (await _store.PruneHistoryAsync(cursor, Ct)).Changes);
        Assert.Equal(stamp, await _store.GetChangeStampAsync(Ct));
        await _store.AddCommentAsync(_project, card.Id, BoardAuthor.User(), "Visible change", Ct);
        Assert.NotEqual(stamp, await _store.GetChangeStampAsync(Ct));
    }

    [Fact]
    public async Task Compaction_ReceiptAndPayloadAreAtomicAndRetryable()
    {
        var card = await BusyCardAsync(101, 102);
        await ExecuteAsync("""
            CREATE TRIGGER fail_prune BEFORE DELETE ON BoardComments WHEN OLD.Id = 'edit_2'
            BEGIN SELECT RAISE(ABORT, 'interrupted'); END;
            """, card.Id);
        await Assert.ThrowsAsync<SqliteException>(() => _store.PruneHistoryAsync(default, Ct));
        Assert.NotNull(await ScalarAsync("SELECT Changes FROM BoardComments WHERE Id=$id", "edit_2"));
        Assert.Null(await ScalarAsync("SELECT Id FROM BoardPrunedChanges WHERE Id=$id", "edit_2"));
        await ExecuteAsync("DROP TRIGGER fail_prune;", card.Id);
        Assert.Equal(1, (await _store.PruneHistoryAsync(default, Ct)).Changes);
        Assert.NotNull(await ScalarAsync("SELECT Id FROM BoardPrunedChanges WHERE Id=$id", "edit_2"));
    }

    [Fact]
    public async Task History_UsesServerOrderDespiteAuthoredClockSkew_AndKeepsLocalEntriesFirst()
    {
        await _store.EnsureDefaultColumnsAsync(_project, Ct);
        var card = await _store.CreateCardAsync(_project, NewCard("Initial"), Ct);
        await _store.UpdateCardAsync(_project, card.Id, new(Title: "First arrival"), Ct);
        await _store.UpdateCardAsync(_project, card.Id, new(Title: "Later arrival"), Ct);
        await _store.UpdateCardAsync(_project, card.Id, new(Title: "Offline draft"), Ct);
        var entries = await _store.GetCardHistoryAsync(_project, card.Id, Ct);

        await ExecuteAsync("UPDATE BoardComments SET RemoteSeq = 1, CreatedUTC = '2030-01-01T00:00:00Z' WHERE Id = $id", entries[0].Id);
        await ExecuteAsync("UPDATE BoardComments SET RemoteSeq = 2, CreatedUTC = '2040-01-01T00:00:00Z' WHERE Id = $id", entries[1].Id);
        await ExecuteAsync("UPDATE BoardComments SET RemoteSeq = 3, CreatedUTC = '2020-01-01T00:00:00Z' WHERE Id = $id", entries[2].Id);
        await ExecuteAsync("UPDATE BoardComments SET CreatedUTC = '2010-01-01T00:00:00Z' WHERE Id = $id", entries[3].Id);

        var page = await _store.GetHistoryAsync(_project, card.BoardId!, card.Id, 0, Ct);
        Assert.Equal(new[] { entries[3].Id, entries[2].Id, entries[1].Id, entries[0].Id }, page!.Select(x => x.Id));
        var nextPage = await _store.GetHistoryAsync(_project, card.BoardId!, card.Id, 2, Ct);
        Assert.Equal(new[] { entries[1].Id, entries[0].Id }, nextPage!.Select(x => x.Id));
        var boardHistory = await _store.GetHistoryAsync(_project, card.BoardId!, null, 0, Ct);
        Assert.Equal(page!.Select(x => x.Id), boardHistory!.Where(x => x.CardKey == card.Key).Select(x => x.Id));
        Assert.Equal(entries.Select(x => x.Id), (await _store.GetCardHistoryAsync(_project, card.Id, Ct)).Select(x => x.Id));
    }
}
