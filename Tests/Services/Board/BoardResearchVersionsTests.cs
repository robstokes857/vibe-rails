using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Moq;
using VibeRails.Services.Board;
using VibeRails.Services.Board.Sync;
using Xunit;

namespace Tests.Services.Board;

/// <summary>
/// Research versions (VIBE-410). The automatic Research comment is the first version; every later save
/// or removal is an appended Card Log entry. Nothing is edited in place and nothing is deleted, so each
/// change is in the Board sync upload and in the Board data backup (owner requirement).
/// </summary>
public sealed class BoardResearchVersionsTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "board-research-versions-" + Guid.NewGuid().ToString("N"));
    private readonly string boardDb;
    private readonly BoardStore store;
    private readonly BoardService service;
    private static readonly BoardAuthor Claude = BoardAuthor.Agent("Claude", "claude", "session-claude");
    private static readonly BoardAuthor Codex = BoardAuthor.Agent("Codex", "codex", "session-codex");
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public BoardResearchVersionsTests()
    {
        Directory.CreateDirectory(root);
        boardDb = $"Data Source={Path.Combine(root, "board.db")};Pooling=False";
        store = new BoardStore(boardDb, $"Data Source={Path.Combine(root, "state.db")};Pooling=False");
        service = new BoardService(store, Mock.Of<IBoardCommitService>(), new NullBoardLiveSessionProbe());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private async Task<List<T>> RowsAsync<T>(string sql, Func<SqliteDataReader, T> read, params (string Key, object Value)[] values)
    {
        await using var db = new SqliteConnection(boardDb);
        await db.OpenAsync(Ct);
        await using var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value);
        var rows = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct)) rows.Add(read(reader));
        return rows;
    }

    private async Task<long> CountAsync(string sql, string cardId) =>
        (await RowsAsync(sql, reader => reader.GetInt64(0), ("$card", cardId))).Single();

    private Task<long> LogRowsAsync(string cardId) => CountAsync("SELECT COUNT(*) FROM BoardComments WHERE CardId = $card", cardId);

    private Task<long> HiddenCommentsAsync(string cardId) => CountAsync(
        "SELECT COUNT(*) FROM BoardDeletedComments d JOIN BoardComments m ON m.Id = d.CommentId WHERE m.CardId = $card", cardId);

    private async Task<BoardCardRecord> CardAsync()
    {
        await store.EnsureDefaultColumnsAsync(root, Ct);
        return await store.CreateCardAsync(root, new(null, "Research me", "Original request with enough detail", null, "medium", null, [], false), Ct);
    }

    /// <summary>A human-made card whose automatic research has just saved <paramref name="brief"/>.</summary>
    private async Task<BoardCardRecord> ResearchedCardAsync(string brief = "Start in src/app.cs.")
    {
        var card = await CardAsync();
        var settled = (DateTime.UtcNow - TimeSpan.FromMinutes(2)).ToString("O", CultureInfo.InvariantCulture);
        await RowsAsync("UPDATE BoardCards SET UpdatedUTC = $at WHERE Id = $id RETURNING 1", reader => reader.GetInt32(0), ("$at", settled), ("$id", card.Id));
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.True(await store.FinishResearchAsync(claim, "complete", brief, [], 10, 2, null, Ct));
        return card;
    }

    private static BoardResearchEdit Whole(string body, string? summary = "Rewrote the findings") => new(body, null, null, summary);

    private static BoardResearchEdit Passage(string find, string replace, string? summary = "Corrected one passage") => new(null, find, replace, summary);

    private async Task<BoardResearchHistory> HistoryAsync(BoardCardRecord card, int limit = 50) =>
        (await store.GetResearchHistoryAsync(root, card.Id, limit, Ct))!;

    [Fact]
    public async Task MovingTheCardToAnotherBoardKeepsItsResearchAsItStands()
    {
        var card = await ResearchedCardAsync("Start in src/app.cs.");
        await service.SaveResearchAsync(root, card.Id, Claude, Passage("src/app.cs", "src/host.cs"), Ct);
        var other = await store.CreateBoardAsync(root, "Other", Ct);
        var lane = (await store.GetColumnsAsync(root, Ct, other.Id))[0];

        // The move republishes the discussion on the new board: the Research comment becomes a new, later row.
        Assert.NotNull(await store.MoveCardAsync(root, card.Id, lane.Id, null, Ct));

        var history = await HistoryAsync(card);
        Assert.Equal(2, history.Total);
        Assert.Equal("Start in src/app.cs.", history.Versions[0].Text);
        Assert.Equal("Start in src/host.cs.", history.Text);
        Assert.Equal("Claude", history.Latest!.Author.Label);
        var response = (await service.GetCardAsync(root, card.Id, Ct))!;
        Assert.Equal("Start in src/host.cs.", response.Research!.Latest.Text);
        Assert.Empty(response.Comments);
    }

    [Fact]
    public async Task MergingACardAddsItsResearchAsItStoodToTheTargets()
    {
        var source = await ResearchedCardAsync("Source findings.");
        // An agent corrected the source's research: the correction is what the merge must carry, not the first findings.
        await service.SaveResearchAsync(root, source.Id, Codex, Whole("Source findings, corrected."), Ct);
        var target = await ResearchedCardAsync("Target findings.");
        var sourceLabel = (await store.FindCardAsync(root, source.Id, Ct))!.DisplayId;

        Assert.NotNull(await store.MergeCardsAsync(root, source.Id, target.Id, Ct));

        // The rule a merge has for descriptions: the target's own text, then the source's under a line naming it.
        var history = await HistoryAsync(target);
        Assert.Equal(["Target findings.", $"Target findings.\n\n## Merged from {sourceLabel}\n\nSource findings, corrected."],
            history.Versions.Select(version => version.Text!).ToArray());
        Assert.Equal(BoardAuthor.UserKind, history.Latest!.Author.Kind);
        Assert.Equal("Merged in the research of " + sourceLabel, history.Latest.Summary);
        // The source's Research comment is not copied into the thread: only the merge's own comment is new.
        var response = (await service.GetCardAsync(root, target.Id, Ct))!;
        Assert.Contains("into this card", Assert.Single(response.Comments).Body);
        Assert.Equal(1, response.CommentCount);
        // The merged version is an ordinary change entry, so it is queued for Board sync like the others.
        Assert.Equal(1, await CountAsync(
            "SELECT COUNT(*) FROM BoardComments WHERE CardId = $card AND Kind = 'change' AND RemoteSeq IS NULL AND instr(Changes, '\"research\"') > 0", target.Id));
    }

    [Theory]
    // With and without research of its own, the destination must end up naming the copied file.
    [InlineData(true)]
    [InlineData(false)]
    public async Task MergedResearchNamesTheAttachmentsAsTheyWereCopiedToTheTarget(bool targetHasResearch)
    {
        var source = await CardAsync();
        var file = (await store.AddAttachmentContentAsync(root, source.Id, "trace.png", "image/png", [1, 2, 3], Ct))!;
        await service.SaveResearchAsync(root, source.Id, Claude, Whole($"The failing request:\n\n![trace](attachment:{file.Id})"), Ct);
        var target = targetHasResearch ? await ResearchedCardAsync("Target findings.") : await CardAsync();

        Assert.NotNull(await store.MergeCardsAsync(root, source.Id, target.Id, Ct));

        // The merge copied the file under a new id. The research must name that one, as the description and comments do.
        var copied = Assert.Single((await store.GetCardDetailAsync(root, target.Id, Ct))!.Attachments);
        Assert.NotEqual(file.Id, copied.Id);
        var research = (await HistoryAsync(target)).Text!;
        Assert.EndsWith($"The failing request:\n\n![trace](attachment:{copied.Id})", research);
        Assert.DoesNotContain(file.Id, research);
        // The dialog reads images through the card's own attachments: the old id is not this card's, the new one is.
        Assert.Null(await store.GetAttachmentContentAsync(root, target.Id, file.Id, Ct));
        Assert.NotNull(await store.GetAttachmentContentAsync(root, target.Id, copied.Id, Ct));
    }

    [Fact]
    public async Task MergingIntoACardWithoutResearchGivesItTheSourcesAndNeverBringsBackRemovedResearch()
    {
        var source = await ResearchedCardAsync("Source findings.");
        var bare = await CardAsync();
        Assert.NotNull(await store.MergeCardsAsync(root, source.Id, bare.Id, Ct));
        var given = await HistoryAsync(bare);
        Assert.Equal("Source findings.", Assert.Single(given.Versions).Text);
        Assert.Equal(BoardAuthor.UserKind, given.Latest!.Author.Kind);

        // An agent removed this card's research. Merging the card must not bring the removed text back.
        var removed = await ResearchedCardAsync("Wrong findings.");
        await service.RemoveResearchAsync(root, removed.Id, Codex, "It described the old design", Ct);
        Assert.NotNull(await store.MergeCardsAsync(root, removed.Id, bare.Id, Ct));
        var after = await HistoryAsync(bare);
        Assert.Equal(1, after.Total);
        Assert.Equal("Source findings.", after.Text);
        Assert.DoesNotContain((await store.GetCardDetailAsync(root, bare.Id, Ct))!.Comments, comment => comment.Body.Contains("Wrong findings."));
    }

    [Theory]
    // The target's research leaves this many characters under the 20,000 limit.
    [InlineData(5_000, true)]
    [InlineData(600, true)]
    [InlineData(150, false)]
    public void AMergeNeverTakesResearchPastItsLimit(int free, bool merged)
    {
        var current = new string('t', BoardResearchText.MaxLength - free);
        var added = string.Join('\n', Enumerable.Range(1, 400).Select(line => $"Source finding {line:000}."));

        var text = BoardResearchText.Merge(current, added, "VIBE-7");

        Assert.True(text.Length <= BoardResearchText.MaxLength, $"{text.Length} characters");
        Assert.StartsWith(current, text);
        Assert.Equal(merged, text.Contains("\n\n## Merged from VIBE-7\n\nSource finding 001.", StringComparison.Ordinal));
        // What did not fit is said, never silently dropped; with no room at all the text is left alone.
        if (merged) Assert.EndsWith("\n\n[cut: this card's research is at its limit]", text);
        else Assert.Equal(current, text);
        Assert.Equal(added, BoardResearchText.Merge(null, added, "VIBE-7"));
        // A card without research is held to the limit too: rewritten attachment ids can make the text longer.
        var tooLong = BoardResearchText.Merge(null, new string('s', BoardResearchText.MaxLength + 40), "VIBE-7");
        Assert.Equal(BoardResearchText.MaxLength, tooLong.Length);
        Assert.EndsWith("\n\n[cut: this card's research is at its limit]", tooLong);
    }

    [Fact]
    public async Task UserRemovalAndAgentEditsInvalidateARefreshBeforeTheWorkerClaimsIt()
    {
        var card = await ResearchedCardAsync();
        var token = (await store.GetResearchStatusAsync(root, card.Id, Ct))!.RequestToken!;
        await store.RequestResearchAsync(root, card.Id, token, Ct);
        await service.SaveResearchAsync(root, card.Id, Claude, Whole("Corrected findings."), Ct);
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
        await Assert.ThrowsAsync<BoardConflictException>(() => store.RequestResearchAsync(root, card.Id, token, Ct));
        Assert.Equal("Corrected findings.", (await HistoryAsync(card)).Text);

        var next = (await store.GetResearchStatusAsync(root, card.Id, Ct))!.RequestToken!;
        await store.RequestResearchAsync(root, card.Id, next, Ct);
        await service.RemoveResearchAsync(root, card.Id, BoardAuthor.User(), null, Ct);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        await Assert.ThrowsAsync<BoardConflictException>(() => store.RequestResearchAsync(root, card.Id, next, Ct));
        Assert.Null((await HistoryAsync(card)).Text);
    }

    [Fact]
    public async Task ASaveIsNeverFiledBeforeTheVersionItReplaces()
    {
        var card = await ResearchedCardAsync("Start in src/app.cs.");
        // The clock was three hours ahead when the findings were written.
        var ahead = DateTime.UtcNow.AddHours(3).ToString("O", CultureInfo.InvariantCulture);
        await RowsAsync("UPDATE BoardComments SET CreatedUTC = $at WHERE CardId = $card AND Kind = 'comment' RETURNING 1",
            reader => reader.GetInt32(0), ("$at", ahead), ("$card", card.Id));

        var second = (await service.SaveResearchAsync(root, card.Id, Claude, Whole("Start in src/host.cs."), Ct))!;
        var third = (await service.SaveResearchAsync(root, card.Id, Codex, Whole("Start in src/main.cs."), Ct))!;

        // Each save is dated strictly after the version it replaces, so stored times alone give the order.
        var history = await HistoryAsync(card);
        Assert.Equal([second.Id, third.Id], history.Versions.Skip(1).Select(version => version.Id).ToArray());
        Assert.Equal("Start in src/main.cs.", history.Text);
        Assert.True(second.CreatedUtc > history.Versions[0].CreatedUtc);
        Assert.True(third.CreatedUtc > second.CreatedUtc);

        var token = (await store.GetResearchStatusAsync(root, card.Id, Ct))!.RequestToken!;
        await store.RequestResearchAsync(root, card.Id, token, Ct);
        var refresh = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.True(await store.FinishResearchAsync(refresh, "complete", "Fresh findings.", [], 1, 2, null, Ct));
        var updated = await HistoryAsync(card);
        Assert.Equal("Fresh findings.", updated.Text);
        Assert.True(updated.Latest!.CreatedUtc > third.CreatedUtc);
    }

    [Fact]
    public async Task ARestoredBackupReadsTheSameResearchInTheSameOrder()
    {
        var card = await ResearchedCardAsync("First findings.");
        // The clock was ahead when the first findings were written, so the saves below get tied or earlier clock readings.
        var ahead = DateTime.UtcNow.AddHours(3).ToString("O", CultureInfo.InvariantCulture);
        await RowsAsync("UPDATE BoardComments SET CreatedUTC = $at WHERE CardId = $card AND Kind = 'comment' RETURNING 1",
            reader => reader.GetInt32(0), ("$at", ahead), ("$card", card.Id));
        await service.SaveResearchAsync(root, card.Id, Claude, Whole("Second findings."), Ct);
        await service.SaveResearchAsync(root, card.Id, Codex, Passage("Second", "Third"), Ct);
        await service.RemoveResearchAsync(root, card.Id, Codex, "Superseded", Ct);
        var before = await HistoryAsync(card);
        Assert.Equal(["First findings.", "Second findings.", "Third findings.", null], before.Versions.Select(version => version.Text).ToArray());

        // A restore writes the exported values into a new file, and nothing promises the order it writes them in.
        // This one writes the Card Log newest first: the opposite of how the rows were first inserted.
        var exported = await BackupRowsAsync("Boards", "BoardColumns", "BoardCards", "BoardComments");
        var log = exported.Where(row => row.Table == "BoardComments").OrderByDescending(row => row.Values.GetProperty("CreatedUTC").GetString(), StringComparer.Ordinal);
        var restoredDb = $"Data Source={Path.Combine(root, "restored-board.db")};Pooling=False";
        var restored = new BoardStore(restoredDb, $"Data Source={Path.Combine(root, "restored-state.db")};Pooling=False");
        Assert.Empty(await restored.GetLocalBoardsAsync(Ct));
        await RestoreAsync(restoredDb, exported.Where(row => row.Table != "BoardComments").Concat(log));

        var after = (await restored.GetResearchHistoryAsync(root, card.Id, 50, Ct))!;
        Assert.Equal(before.Versions, after.Versions);
        Assert.Equal(4, after.Total);
        // The removal is still the last word: the research stays removed.
        Assert.Null(after.Text);
    }

    /// <summary>The values the Board data backup exports for <paramref name="tables"/>, in the order it exports them.</summary>
    private async Task<List<(string Table, JsonElement Values)>> BackupRowsAsync(params string[] tables)
    {
        var rows = new List<(string Table, JsonElement Values)>();
        await store.ReadDataBackupAsync((item, _) =>
        {
            if (item.Json is null) return Task.CompletedTask;
            using var document = JsonDocument.Parse(item.Json);
            var table = document.RootElement.GetProperty("table").GetString()!;
            if (tables.Contains(table)) rows.Add((table, document.RootElement.GetProperty("values").Clone()));
            return Task.CompletedTask;
        }, Ct);
        return rows;
    }

    /// <summary>Writes exported rows into another database, in the order given.</summary>
    private async Task RestoreAsync(string connectionString, IEnumerable<(string Table, JsonElement Values)> rows)
    {
        await using var db = new SqliteConnection(connectionString);
        await db.OpenAsync(Ct);
        await using (var pragma = db.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = OFF;";
            await pragma.ExecuteNonQueryAsync(Ct);
        }
        foreach (var (table, values) in rows)
        {
            var columns = values.EnumerateObject().ToList();
            await using var insert = db.CreateCommand();
            insert.CommandText = $"INSERT INTO \"{table}\" ({string.Join(", ", columns.Select(column => $"\"{column.Name}\""))}) "
                + $"VALUES ({string.Join(", ", columns.Select((_, index) => "$v" + index))});";
            for (var index = 0; index < columns.Count; index++)
                insert.Parameters.AddWithValue("$v" + index, BackupValue(columns[index].Value));
            await insert.ExecuteNonQueryAsync(Ct);
        }
    }

    // Numbers, nulls and texts small enough to be exported inline; anything else fails the test loudly.
    private static object BackupValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => DBNull.Value,
        JsonValueKind.Number => value.TryGetInt64(out var whole) ? whole : value.GetDouble(),
        _ => value.GetString()!
    };

    [Fact]
    public async Task TheAutomaticFindingsAreTheFirstVersionAndLeaveTheDiscussion()
    {
        var card = await ResearchedCardAsync("Start in src/app.cs.");

        var history = await HistoryAsync(card);
        var first = Assert.Single(history.Versions);
        Assert.Equal(1, history.Total);
        // The comment's own "## Research" heading is not part of the findings.
        Assert.Equal("Start in src/app.cs.", first.Text);
        Assert.True(BoardResearchText.IsAutomatic(first.Author));
        Assert.Null(first.Summary);

        var response = (await service.GetCardAsync(root, card.Id, Ct))!;
        Assert.Equal("Start in src/app.cs.", response.Research!.Latest.Text);
        Assert.Equal(1, response.Research.Versions);
        Assert.Empty(response.Comments);
        // Research is not a comment anywhere a count is shown: the lane tile agrees with the dialog.
        Assert.Equal(0, response.CommentCount);
        await store.AddCommentAsync(root, card.Id, BoardAuthor.User(), "A real comment.", Ct);
        Assert.Equal(1, (await store.FindCardAsync(root, card.Id, Ct))!.CommentCount);
        // The comment itself is untouched: older versions and the hosted Board still read it.
        Assert.Contains("## Research", (await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments[0].Body);
    }

    [Fact]
    public async Task ACardWithoutResearchHasNoVersions()
    {
        var card = await CardAsync();
        await store.AddCommentAsync(root, card.Id, Claude, "## Research\n\nAn agent's ordinary comment is not research.", Ct);

        Assert.Same(BoardResearchHistory.Empty, await HistoryAsync(card));
        var response = (await service.GetCardAsync(root, card.Id, Ct))!;
        Assert.Null(response.Research);
        Assert.Single(response.Comments);
        Assert.Null(await store.GetResearchHistoryAsync(root + "-elsewhere", card.Id, 10, Ct));
        Assert.Null(await service.SaveResearchAsync(root, "VB-404", Claude, Whole("Text"), Ct));
    }

    [Fact]
    public async Task AnAgentSaveAppendsAVersionWithItsAuthorAndSummary()
    {
        var card = await ResearchedCardAsync("First findings.");
        var rows = await LogRowsAsync(card.Id);

        var saved = (await service.SaveResearchAsync(root, card.Id, Claude, Whole("Second findings.\r\nWith two lines.", "  Checked\n the store  "), Ct))!;

        Assert.Equal("Second findings.\nWith two lines.", saved.Text);
        Assert.Equal("Checked the store", saved.Summary);
        Assert.Equal(("agent", "Claude", "claude", "session-claude"), (saved.Author.Kind, saved.Author.Label, saved.Author.Cli, saved.Author.SessionId));
        var history = await HistoryAsync(card);
        Assert.Equal(new string?[] { "First findings.", "Second findings.\nWith two lines." }, history.Versions.Select(version => version.Text));
        Assert.Equal(saved, history.Latest);
        // One appended Card Log row, queued for sync like any other change.
        Assert.Equal(rows + 1, await LogRowsAsync(card.Id));
        var (kind, remoteSeqIsNull, body) = Assert.Single(await RowsAsync("SELECT Kind, RemoteSeq IS NULL, Body FROM BoardComments WHERE Id = $id",
            reader => (reader.GetString(0), reader.GetBoolean(1), reader.GetString(2)), ("$id", saved.Id)));
        Assert.Equal(("change", true, "Research updated: Checked the store"), (kind, remoteSeqIsNull, body));
        // A card detail reads only the newest version, however long the history is.
        var detail = (await store.GetCardDetailAsync(root, card.Id, Ct))!.Research;
        Assert.Equal((saved, 2), (Assert.Single(detail.Versions), detail.Total));
    }

    [Fact]
    public async Task ResearchCanBeCreatedOnACardThatHasNone()
    {
        var card = await CardAsync();

        var saved = (await service.SaveResearchAsync(root, card.Id, Codex, Whole("## Research\n\nFound the entry point.", "First findings"), Ct))!;

        Assert.Equal("Found the entry point.", saved.Text);
        Assert.Equal("Research saved: First findings", Assert.Single(await RowsAsync("SELECT Body FROM BoardComments WHERE Id = $id",
            reader => reader.GetString(0), ("$id", saved.Id))));
        Assert.Equal(1, (await HistoryAsync(card)).Total);
    }

    [Fact]
    public async Task FindAndReplaceChangesExactlyOnePassage()
    {
        var card = await ResearchedCardAsync("The store is in a.cs.\nThe tests are in a.cs too.");

        var saved = (await service.SaveResearchAsync(root, card.Id, Claude, Passage("The store is in a.cs.", "The store is in b.cs."), Ct))!;
        Assert.Equal("The store is in b.cs.\nThe tests are in a.cs too.", saved.Text);
        // An empty replacement removes the passage.
        var trimmed = (await service.SaveResearchAsync(root, card.Id, Claude, Passage("\nThe tests are in a.cs too.", ""), Ct))!;
        Assert.Equal("The store is in b.cs.", trimmed.Text);

        async Task<string> RefusedAsync(BoardResearchEdit edit) =>
            (await Assert.ThrowsAsync<BoardValidationException>(() => service.SaveResearchAsync(root, card.Id, Claude, edit, Ct))).Message;
        Assert.Contains("does not match", await RefusedAsync(Passage("not there", "x")));
        Assert.Contains("find is empty", await RefusedAsync(Passage("", "x")));
        Assert.Contains("not both", await RefusedAsync(new("Whole text", "store", "x", "Both")));
        Assert.Contains("not both", await RefusedAsync(new(null, null, null, "Neither")));
        Assert.Contains("research text would be empty", await RefusedAsync(Passage("The store is in b.cs.", "")));
        Assert.Contains("already reads this way", await RefusedAsync(Whole("The store is in b.cs.")));
        Assert.Equal(3, (await HistoryAsync(card)).Total);
    }

    [Fact]
    public async Task MultilineEditsMatchAutomaticFindingsWithWindowsLineEndings()
    {
        var card = await ResearchedCardAsync("First line\r\nSecond line\r\nLast line");
        var saved = await service.SaveResearchAsync(root, card.Id, Claude,
            Passage("First line\nSecond line", "Updated\r\nfindings"), Ct);
        Assert.Equal("Updated\nfindings\nLast line", saved!.Text);
    }

    [Fact]
    public async Task APassageThatOccursTwiceIsRefused()
    {
        var card = await ResearchedCardAsync("a.cs and again a.cs");

        var error = await Assert.ThrowsAsync<BoardValidationException>(() => service.SaveResearchAsync(root, card.Id, Claude, Passage("a.cs", "b.cs"), Ct));

        Assert.Contains("more than one place", error.Message);
        Assert.Equal("a.cs and again a.cs", (await HistoryAsync(card)).Text);
    }

    [Fact]
    public async Task TextAndSummaryHaveLimitsAndAgentsMustSayWhatChanged()
    {
        var card = await CardAsync();
        async Task<string> RefusedAsync(BoardAuthor author, BoardResearchEdit edit) =>
            (await Assert.ThrowsAsync<BoardValidationException>(() => service.SaveResearchAsync(root, card.Id, author, edit, Ct))).Message;

        Assert.Contains("too long", await RefusedAsync(Claude, Whole(new string('x', BoardResearchText.MaxLength + 1))));
        Assert.Contains("summary is required", await RefusedAsync(Claude, Whole("Findings", " ")));
        Assert.Contains("200 characters", await RefusedAsync(Claude, Whole("Findings", new string('s', 201))));
        Assert.Contains("no research yet", await RefusedAsync(Claude, Passage("a", "b")));
        Assert.Contains("summary is required", (await Assert.ThrowsAsync<BoardValidationException>(
            () => service.RemoveResearchAsync(root, card.Id, Claude, null, Ct))).Message);
        Assert.Same(BoardResearchHistory.Empty, await HistoryAsync(card));

        // The limit itself is accepted, and a person needs no summary.
        var saved = (await service.SaveResearchAsync(root, card.Id, BoardAuthor.User(), Whole(new string('x', BoardResearchText.MaxLength), null), Ct))!;
        Assert.Equal(BoardResearchText.MaxLength, saved.Text!.Length);
        Assert.Null(saved.Summary);
    }

    [Fact]
    public async Task AnAgentRemovalIsAVersionAndHidesNoComment()
    {
        var card = await ResearchedCardAsync("First findings.");

        var removed = (await service.RemoveResearchAsync(root, card.Id, Codex, "Superseded by the design note", Ct))!;

        Assert.Null(removed.Text);
        Assert.Equal("Superseded by the design note", removed.Summary);
        var history = await HistoryAsync(card);
        Assert.Equal(new string?[] { "First findings.", null }, history.Versions.Select(version => version.Text));
        Assert.Null(history.Text);
        Assert.Equal(0, await HiddenCommentsAsync(card.Id));
        var response = (await service.GetCardAsync(root, card.Id, Ct))!;
        Assert.Null(response.Research!.Latest.Text);
        Assert.Equal(("Codex", 2), (response.Research.Latest.Author.Label, response.Research.Versions));
        // There is nothing left to remove, and saving again starts from the removal.
        Assert.Contains("no research to remove", (await Assert.ThrowsAsync<BoardValidationException>(
            () => service.RemoveResearchAsync(root, card.Id, Codex, "Again", Ct))).Message);
        var again = (await service.SaveResearchAsync(root, card.Id, Claude, Whole("New findings."), Ct))!;
        Assert.Equal("Research saved: Rewrote the findings", Assert.Single(await RowsAsync("SELECT Body FROM BoardComments WHERE Id = $id",
            reader => reader.GetString(0), ("$id", again.Id))));
        Assert.Equal(3, (await HistoryAsync(card)).Total);
    }

    [Fact]
    public async Task AUserRemovalAlsoHidesTheResearchCommentAndKeepsTheHistory()
    {
        var card = await ResearchedCardAsync("First findings.");
        await service.SaveResearchAsync(root, card.Id, Claude, Whole("Second findings."), Ct);

        var removed = (await service.RemoveResearchAsync(root, card.Id, BoardAuthor.User(), null, Ct))!;

        Assert.Null(removed.Text);
        Assert.Null(removed.Summary);
        Assert.Equal("user", removed.Author.Kind);
        // The Research comment leaves every discussion, as deleting it always did, and that is synced.
        Assert.Equal(1, await HiddenCommentsAsync(card.Id));
        Assert.Empty((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments);
        Assert.Contains(await store.GetUnsentLogEntriesAsync(card.BoardId, 100, Ct), entry => entry.Entry.Changes?.Contains("deletedComment") == true);
        // The history still shows what was removed, and who removed it.
        var history = await HistoryAsync(card);
        Assert.Equal(new string?[] { "First findings.", "Second findings.", null }, history.Versions.Select(version => version.Text));
        Assert.Equal("user", history.Latest!.Author.Kind);
    }

    [Fact]
    public async Task CrossProjectMovePreservesRemovedFindingsInHistoryWithoutRepublishingThem()
    {
        var card = await ResearchedCardAsync("Retained only in history.");
        await service.RemoveResearchAsync(root, card.Id, BoardAuthor.User(), null, Ct);
        var destination = Path.Combine(root, "website");
        await store.EnsureDefaultColumnsAsync(destination, Ct);
        var lane = (await store.GetMoveLanesAsync(null, Ct)).First(x => x.ProjectPath == destination);
        await store.MoveCardAsync(root, card.Id, lane.ColumnId, null, false, Ct, target: new(lane, false));
        var history = (await store.GetResearchHistoryAsync(destination, card.Id, 30, Ct))!;
        Assert.Equal(new string?[] { "Retained only in history.", null }, history.Versions.Select(v => v.Text));
        Assert.Empty((await store.GetCardDetailAsync(destination, card.Id, Ct))!.Comments);
        Assert.DoesNotContain(await store.GetUnsentLogEntriesAsync(lane.BoardId, 100, Ct), e => e.Entry.Kind == "comment");
    }

    [Fact]
    public async Task AResearchCommentDeletedWhileItWasTheNewestIsGoneUntilSomethingFollowsIt()
    {
        var card = await ResearchedCardAsync("Old findings.");
        var comment = Assert.Single((await store.GetCardDetailAsync(root, card.Id, Ct))!.Comments);
        // How research was removed before VIBE-410: the owner deleted its comment.
        Assert.True(await store.DeleteCommentAsync(root, card.Id, comment.Id, BoardAuthor.User(), Ct));

        Assert.Same(BoardResearchHistory.Empty, await HistoryAsync(card));
        Assert.Null((await service.GetCardAsync(root, card.Id, Ct))!.Research);

        // New findings do not bring the deleted text back as the research; it is an earlier step of the history.
        await service.SaveResearchAsync(root, card.Id, Claude, Whole("New findings."), Ct);
        var history = await HistoryAsync(card);
        Assert.Equal(new string?[] { "Old findings.", "New findings." }, history.Versions.Select(version => version.Text));
        Assert.Equal("New findings.", history.Text);
    }

    [Fact]
    public async Task ConcurrentFirstEditsCannotSilentlyReplaceEachOther()
    {
        var card = await CardAsync();
        var stale = new BoardResearchSave(Codex, "Concurrent findings.", "First save");
        await service.SaveResearchAsync(root, card.Id, Claude, Whole("First findings."), Ct);

        await Assert.ThrowsAsync<BoardConflictException>(() => store.SaveResearchVersionAsync(root, card.Id, stale, Ct));

        var history = await HistoryAsync(card);
        Assert.Equal(1, history.Total);
        Assert.Equal("First findings.", history.Text);
    }

    [Fact]
    public async Task AnEditMadeFromAnOlderVersionIsRefused()
    {
        var card = await ResearchedCardAsync("First findings.");
        var first = (await HistoryAsync(card)).Latest!;
        await service.SaveResearchAsync(root, card.Id, Claude, Whole("Second findings."), Ct);

        var conflict = await Assert.ThrowsAsync<BoardConflictException>(() =>
            store.SaveResearchVersionAsync(root, card.Id, new(Codex, "Third findings.", "From a stale read", first.Id), Ct));

        Assert.Contains("changed while you were editing", conflict.Message);
        Assert.Equal("Second findings.", (await HistoryAsync(card)).Text);
    }

    [Fact]
    public async Task NoCreateUpdateOrRemovalEverDeletesOrRewritesARow()
    {
        var card = await ResearchedCardAsync("Version one.");
        var seen = new Dictionary<string, (string Body, string? Changes)>();
        async Task StepAsync(Func<Task> change)
        {
            await change();
            var rows = await RowsAsync("SELECT Id, Body, Changes FROM BoardComments WHERE CardId = $card",
                reader => (Id: reader.GetString(0), Body: reader.GetString(1), Changes: reader.IsDBNull(2) ? null : reader.GetString(2)), ("$card", card.Id));
            // Every row an earlier step saw is still there, byte for byte.
            foreach (var (id, row) in seen) Assert.Equal(row, rows.Where(current => current.Id == id).Select(current => (current.Body, current.Changes)).Single());
            foreach (var row in rows) seen[row.Id] = (row.Body, row.Changes);
        }

        await StepAsync(() => Task.CompletedTask);
        await StepAsync(() => service.SaveResearchAsync(root, card.Id, Claude, Whole("Version two."), Ct));
        await StepAsync(() => service.SaveResearchAsync(root, card.Id, Codex, Passage("two", "three"), Ct));
        await StepAsync(() => service.RemoveResearchAsync(root, card.Id, Codex, "Wrong card", Ct));
        await StepAsync(() => service.SaveResearchAsync(root, card.Id, Claude, Whole("Version four."), Ct));
        await StepAsync(() => service.RemoveResearchAsync(root, card.Id, BoardAuthor.User(), null, Ct));

        Assert.Equal(new string?[] { "Version one.", "Version two.", "Version three.", null, "Version four.", null },
            (await HistoryAsync(card)).Versions.Select(version => version.Text));
        // The feature's store code has no statement that could remove or rewrite a version.
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "VibeRails.Data.Sqlite", "Board", "BoardStore.ResearchVersions.cs"));
        Assert.DoesNotMatch(@"(?i)\b(DELETE\s+FROM|UPDATE\s+\w+\s+SET|DROP\s+TABLE)\b", source);
    }

    [Fact]
    public async Task ALongHistoryReadsItsNewestVersionsAndCountsThemAll()
    {
        var card = await ResearchedCardAsync("Version 0.");
        for (var version = 1; version <= 5; version++)
            await service.SaveResearchAsync(root, card.Id, Claude, Whole($"Version {version}."), Ct);

        var newest = await HistoryAsync(card, limit: 3);

        Assert.Equal(6, newest.Total);
        Assert.Equal(new string?[] { "Version 3.", "Version 4.", "Version 5." }, newest.Versions.Select(version => version.Text));
        Assert.Equal(6, (await service.GetResearchAsync(root, card.Key, BoardService.ResearchHistoryLimit + 1, Ct))!.Versions.Count);
    }

    [Fact]
    public async Task EveryResearchChangeGoesOutWithBoardSyncWithItsTextAndAuthor()
    {
        var card = await ResearchedCardAsync("First findings.");
        await service.SaveResearchAsync(root, card.Id, Claude, Whole("Second findings.", "Checked the store"), Ct);
        await service.RemoveResearchAsync(root, card.Id, Codex, "Superseded by the design note", Ct);

        var wire = (await store.GetUnsentLogEntriesAsync(card.BoardId, 100, Ct)).Select(BoardSyncService.ToWire).ToList();

        // The automatic findings travel as their Research comment, as before.
        Assert.Contains(wire, entry => entry.Kind == "comment" && entry.Body.Contains("First findings."));
        var versions = wire.Where(entry => entry.Kind == "change" && entry.Changes is { } changes && changes.TryGetProperty("research", out _)).ToList();
        Assert.Equal(new[] { "Claude", "Codex" }, versions.Select(entry => entry.Author.Label));
        var saved = versions[0].Changes!.Value.GetProperty("research").GetProperty("to");
        Assert.Equal(("Second findings.", "Checked the store"), (saved.GetProperty("text").GetString(), saved.GetProperty("summary").GetString()));
        var removed = versions[1].Changes!.Value.GetProperty("research").GetProperty("to");
        Assert.Equal(JsonValueKind.Null, removed.GetProperty("text").ValueKind);
        Assert.Equal("Superseded by the design note", removed.GetProperty("summary").GetString());
        Assert.All(versions, entry => Assert.Equal("Changed: research", entry.Body));
    }

    [Fact]
    public async Task EveryResearchChangeIsInTheBoardDataBackup()
    {
        var card = await ResearchedCardAsync("First findings.");
        await service.SaveResearchAsync(root, card.Id, Claude, Whole("Second findings."), Ct);
        await service.RemoveResearchAsync(root, card.Id, Codex, "Superseded", Ct);
        await service.SaveResearchAsync(root, card.Id, Claude, Whole("Third findings."), Ct);
        await service.RemoveResearchAsync(root, card.Id, BoardAuthor.User(), null, Ct);

        var rows = (await BackupRowsAsync("BoardComments")).Select(row => row.Values).ToList();

        static string Field(JsonElement row, string name) =>
            row.GetProperty(name).ValueKind == JsonValueKind.String ? row.GetProperty(name).GetString()! : "";
        Assert.Contains(rows, row => Field(row, "Body").Contains("First findings."));
        Assert.Contains(rows, row => Field(row, "Changes").Contains("Second findings.") && Field(row, "AuthorLabel") == "Claude");
        Assert.Contains(rows, row => Field(row, "Body") == "Research removed: Superseded" && Field(row, "AuthorLabel") == "Codex");
        Assert.Contains(rows, row => Field(row, "Changes").Contains("Third findings."));
        Assert.Contains(rows, row => Field(row, "Body") == "Research removed" && Field(row, "AuthorKind") == "user");
    }

    private static string RepositoryRoot([System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "..", ".."));
}
