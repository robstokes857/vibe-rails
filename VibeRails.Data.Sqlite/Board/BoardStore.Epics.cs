using System.Text.Json;
using Microsoft.Data.Sqlite;
using VibeRails.DTOs;

namespace VibeRails.Services.Board;

/// <summary>
/// Epic cards (VIBE-443). Nothing is stored for them: an epic's list is text in its description
/// (<see cref="BoardEpics"/>), and these reads resolve the listed keys to cards and their lanes.
/// </summary>
public sealed partial class BoardStore
{
    private const string EpicCardJoinSql = "JOIN BoardColumns k ON k.Id = c.ColumnId JOIN Boards b ON b.Id = k.BoardId";
    private const string MentionsEpicSql = $"c.Description LIKE '{BoardEpics.DescriptionLikePattern}'";

    /// <summary>The description of a card that may be an epic, NULL for every other card, so a list read never loads the rest.</summary>
    private const string EpicTextSql = $"CASE WHEN {MentionsEpicSql} THEN c.Description END";

    /// <summary>Every epic on one board, whatever the page's filters are.</summary>
    private static async Task<IReadOnlyList<BoardEpicRecord>> ReadBoardEpicsAsync(SqliteConnection connection, SqliteTransaction? transaction,
        string project, string boardId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT c.Id, c.Description FROM BoardCards c JOIN BoardColumns k ON k.Id = c.ColumnId
            WHERE c.ProjectPath = $project{ProjectPathCollation} AND c.DeletedUTC IS NULL AND k.BoardId = $board AND {MentionsEpicSql}
            ORDER BY c.CreatedUTC, c.Id;
            """;
        command.Parameters.AddWithValue("$project", project);
        command.Parameters.AddWithValue("$board", boardId);
        var lists = await ReadEpicListsAsync(command, cancellationToken);
        return await ResolveEpicsAsync(connection, transaction, project, lists, cancellationToken);
    }

    /// <summary>One card's epic, or null when it is an ordinary card.</summary>
    private static async Task<BoardEpicRecord?> ReadEpicAsync(SqliteConnection connection, SqliteTransaction? transaction,
        BoardCardRecord card, CancellationToken cancellationToken) =>
        BoardEpics.Parse(card.Description) is not { } epic ? null
            : (await ResolveEpicsAsync(connection, transaction, card.ProjectPath, [(card.Id, epic.Items)], cancellationToken)).FirstOrDefault();

    /// <summary>The epics that list this card, on any local board. An epic in another project can only name it by its full key.</summary>
    private static async Task<IReadOnlyList<BoardEpicRecord>> ReadEpicsListingAsync(SqliteConnection connection, SqliteTransaction? transaction,
        BoardCardRecord card, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT c.Id, c.Description, c.ProjectPath FROM BoardCards c
            WHERE c.DeletedUTC IS NULL AND c.Id <> $card AND {MentionsEpicSql}
            ORDER BY c.CreatedUTC, c.Id;
            """;
        command.Parameters.AddWithValue("$card", card.Id);
        var byProject = new Dictionary<string, List<(string CardId, IReadOnlyList<BoardEpicItem> Items)>>(StringComparer.FromComparison(BoardPaths.ProjectPathComparison));
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                // Resolving keys costs queries, so only an epic with a key that could be this card's gets that far.
                if (BoardEpics.Parse(reader.GetString(1)) is not { } epic || !epic.Items.Any(item => MayName(item.Key, card))) continue;
                var project = reader.GetString(2);
                if (!byProject.TryGetValue(project, out var lists)) byProject[project] = lists = [];
                lists.Add((reader.GetString(0), epic.Items));
            }
        }
        var listing = new List<BoardEpicRecord>();
        foreach (var (project, lists) in byProject)
            listing.AddRange((await ResolveEpicsAsync(connection, transaction, project, lists, cancellationToken))
                .Where(epic => epic.Items.Any(item => item.Card?.Id == card.Id)));
        return listing;
    }

    /// <summary>False when a written key can't be this card's: a full key must be its own, a short one or a display ID must end in one of its numbers.</summary>
    private static bool MayName(string key, BoardCardRecord card) =>
        BoardKeys.TryParseStored(key, out _) ? string.Equals(key, card.Key, StringComparison.OrdinalIgnoreCase)
            : NumberIn(key) == NumberIn(card.Key) || NumberIn(key) == NumberIn(card.DisplayId);

    private static string NumberIn(string key) => key[(key.LastIndexOf('-') + 1)..].TrimStart('0');

    private static async Task<List<(string CardId, IReadOnlyList<BoardEpicItem> Items)>> ReadEpicListsAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        var lists = new List<(string, IReadOnlyList<BoardEpicItem>)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            if (BoardEpics.Parse(reader.GetString(1)) is { } epic) lists.Add((reader.GetString(0), epic.Items));
        return lists;
    }

    private static async Task<IReadOnlyList<BoardEpicRecord>> ResolveEpicsAsync(SqliteConnection connection, SqliteTransaction? transaction,
        string project, IReadOnlyList<(string CardId, IReadOnlyList<BoardEpicItem> Items)> lists, CancellationToken cancellationToken)
    {
        if (lists.Count == 0) return [];
        var byKey = await FindEpicCardsAsync(connection, transaction, project, lists.SelectMany(list => list.Items).Select(item => item.Key), cancellationToken);
        var epicCards = await ReadEpicCardsAsync(connection, transaction, "c.Id", lists.Select(list => list.CardId), cancellationToken);
        var epics = new List<BoardEpicRecord>(lists.Count);
        foreach (var (cardId, items) in lists)
        {
            if (!epicCards.TryGetValue(cardId, out var epicCard)) continue;
            epics.Add(new(epicCard, ShownItems(cardId, items, byKey)));
        }
        return epics;
    }

    /// <summary>The rows people see: two spellings of one card (its key and its display ID) are one, and a card never lists itself.</summary>
    private static List<BoardEpicItemRecord> ShownItems(string epicId, IReadOnlyList<BoardEpicItem> items, Dictionary<string, BoardEpicCardRecord> byKey)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { epicId };
        return items.Select(item => new BoardEpicItemRecord(item, byKey.GetValueOrDefault(item.Key)))
            .Where(item => item.Card is null || seen.Add(item.Card.Id)).ToList();
    }

    /// <summary>
    /// The live card behind each written key. A full stored key finds a card in any local project; a
    /// short key or a display ID (what an agent often writes) keeps its meaning in this project.
    /// </summary>
    private static async Task<Dictionary<string, BoardEpicCardRecord>> FindEpicCardsAsync(SqliteConnection connection, SqliteTransaction? transaction,
        string project, IEnumerable<string> keys, CancellationToken cancellationToken)
    {
        var wanted = keys.ToHashSet(StringComparer.Ordinal);
        var stored = wanted.Where(key => BoardKeys.TryParseStored(key, out _)).ToList();
        var found = await ReadEpicCardsAsync(connection, transaction, "c.CardKey", stored, cancellationToken);
        foreach (var key in wanted.Where(key => !found.ContainsKey(key) && !stored.Contains(key)))
        {
            BoardCardRecord? card;
            try { card = await ReadCardAsync(connection, transaction, project, key, cancellationToken); }
            catch (BoardValidationException) { continue; } // A short key two cards answer to names neither.
            if (card is not null && (await ReadEpicCardsAsync(connection, transaction, "c.Id", [card.Id], cancellationToken)).TryGetValue(card.Id, out var resolved))
                found[key] = resolved;
        }
        return found;
    }

    /// <summary>Card summaries keyed by <paramref name="column"/>, which is one of this file's two constants and never input.</summary>
    private static async Task<Dictionary<string, BoardEpicCardRecord>> ReadEpicCardsAsync(SqliteConnection connection, SqliteTransaction? transaction,
        string column, IEnumerable<string> values, CancellationToken cancellationToken)
    {
        var cards = new Dictionary<string, BoardEpicCardRecord>(StringComparer.Ordinal);
        var wanted = values.ToList();
        if (wanted.Count == 0) return cards;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT {column}, c.Id, c.ProjectPath, {CardKeySql}, {CardDisplayIdSql}, c.Title, b.Id, b.Name, k.Id, k.Name, k.Color, c.Blocked, c.Flagged, c.Assignee, COALESCE(c.WorkflowMode, 'manual')
            FROM BoardCards c {CardPrefixJoinSql} {EpicCardJoinSql}
            WHERE {column} IN (SELECT value FROM json_each($values)) AND c.DeletedUTC IS NULL;
            """;
        command.Parameters.AddWithValue("$values", JsonSerializer.Serialize(wanted, StorageJsonSerializerContext.Default.ListString));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            cards[reader.GetString(0)] = new(reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.GetString(6), reader.GetString(7), reader.GetString(8), reader.GetString(9), reader.GetString(10),
                reader.GetInt32(11) != 0, reader.GetInt32(12) != 0, reader.IsDBNull(13) ? null : reader.GetString(13), reader.GetString(14));
        return cards;
    }

    /// <summary>
    /// The description with its list changed, inside the card's write transaction. The new list is
    /// built from the text as it is now, so an agent's edit to the rest of the card is never lost.
    /// </summary>
    private static async Task<string> ApplyEpicEditAsync(SqliteConnection connection, SqliteTransaction transaction,
        EpicTarget card, BoardEpicEdit edit, CancellationToken cancellationToken)
    {
        var epic = BoardEpics.Parse(card.Description) ?? new BoardEpicList(card.Description, [], "");
        var known = epic.Items.ToDictionary(item => item.Key, StringComparer.Ordinal);
        var cards = await FindEpicCardsAsync(connection, transaction, card.ProjectPath, known.Keys, cancellationToken);
        // People change the rows they are shown, so those are what is compared and what an addition goes under.
        var shown = ShownItems(card.Id, epic.Items, cards).Select(row => row.Item).ToList();
        if (edit.Items is not null && !SameList(shown, edit.Expected ?? []))
            throw new BoardConflictException("This epic's list changed while you were editing it. Check it and try again.");
        var wanted = WantedItems(known, shown, edit);
        var added = await FindEpicCardsAsync(connection, transaction, card.ProjectPath, wanted.Select(item => item.Key).Where(key => !known.ContainsKey(key)), cancellationToken);
        foreach (var picked in (edit.Items ?? edit.Add ?? []).Where(item => item.PickedCardId is not null))
            await RequirePickedAsync(connection, transaction, picked, known.ContainsKey(picked.Key) ? cards.GetValueOrDefault(picked.Key) : added.GetValueOrDefault(NewItemKey(picked.Key)), cancellationToken);
        var items = new List<BoardEpicItem>(wanted.Count);
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in wanted)
        {
            var isNew = !known.TryGetValue(item.Key, out var written);
            var target = (isNew ? added : cards).GetValueOrDefault(item.Key);
            // One row per card, under the first name it has here, and never one for the epic itself.
            if (target is not null && (!listed.Add(target.Id) || (!isNew && target.Id == card.Id))) continue;
            if (isNew) await RequireListableAsync(connection, transaction, card.Id, item.Key, target, cancellationToken);
            // A description can be shared with other people. Only a card on the same board gets its title
            // written there; one from another board or project is added by its key alone.
            items.Add(item with { Label = target?.BoardId == card.BoardId ? BoardEpics.LabelFor(target.Title) : written?.Label ?? "" });
        }
        return WriteList(epic with { Items = items });
    }

    /// <summary>
    /// The text is the only place a list is kept, so every row has to read back from it. A key the reader
    /// doesn't take is refused here; saved, it would end the list and hide the rows under it.
    /// </summary>
    private static string WriteList(BoardEpicList epic)
    {
        var text = BoardEpics.Write(epic);
        var read = BoardEpics.Parse(text)?.Items.Select(item => item.Key).ToHashSet(StringComparer.Ordinal) ?? [];
        return epic.Items.FirstOrDefault(item => !read.Contains(item.Key)) is { } lost
            ? throw new BoardValidationException($"An epic can't list {lost.Key}: its number is too long.") : WithinLimit(text);
    }

    /// <summary>
    /// The text can only name a card by its key, and a card from before permanent keys has one that means
    /// another card, or none, in any project but its own. Picking such a card is refused instead of listing the other one.
    /// </summary>
    private static async Task RequirePickedAsync(SqliteConnection connection, SqliteTransaction transaction,
        BoardEpicItem item, BoardEpicCardRecord? found, CancellationToken cancellationToken)
    {
        if (found?.Id == item.PickedCardId) return;
        var picked = (await ReadEpicCardsAsync(connection, transaction, "c.Id", [item.PickedCardId!], cancellationToken)).GetValueOrDefault(item.PickedCardId!);
        throw new BoardValidationException(picked is null ? $"Card not found: {item.Key}" : NoPermanentKey(picked));
    }

    private static string NoPermanentKey(BoardEpicCardRecord card) =>
        $"{card.DisplayId} \"{BoardEpics.LabelFor(card.Title)}\" is an older card without a permanent ID, so only an epic in its own project can list it.";

    /// <summary>
    /// An epic's description for another project. Short keys and display IDs mean other cards there, so each
    /// row gets its card's permanent key. A row that can't have one is for the person moving the epic to take
    /// out: left as it is it could come to life as another card, and dropping it would change the list unasked.
    /// </summary>
    private static async Task<string> PortableEpicAsync(SqliteConnection connection, SqliteTransaction transaction,
        BoardCardRecord card, CancellationToken cancellationToken)
    {
        const string takeOut = " Take it out before you move the epic.";
        if (BoardEpics.Parse(card.Description) is not { } epic || epic.Items.All(item => BoardKeys.TryParseStored(item.Key, out _))) return card.Description;
        var cards = await FindEpicCardsAsync(connection, transaction, card.ProjectPath, epic.Items.Select(item => item.Key), cancellationToken);
        var items = ShownItems(card.Id, epic.Items, cards).Select(row =>
            BoardKeys.TryParseStored(row.Item.Key, out _) ? row.Item
            : row.Card is null ? throw new BoardValidationException($"{row.Item.Key} in this epic doesn't lead to a card." + takeOut)
            : BoardKeys.TryParseStored(row.Card.Key, out var key) ? row.Item with { Key = key }
            : throw new BoardValidationException(NoPermanentKey(row.Card) + takeOut)).ToList();
        return WriteList(epic with { Items = items });
    }

    /// <summary>
    /// A merged description without rows for the two cards themselves: one is being retired, and a card never
    /// lists itself. Left in the text, a row like that makes an epic that shows no cards and skips what epics skip.
    /// </summary>
    private static async Task<string> WithoutMergedCardsAsync(SqliteConnection connection, SqliteTransaction transaction,
        string description, BoardCardRecord source, BoardCardRecord target, CancellationToken cancellationToken)
    {
        if (BoardEpics.Parse(description) is not { } epic) return description;
        var cards = await FindEpicCardsAsync(connection, transaction, target.ProjectPath, epic.Items.Select(item => item.Key), cancellationToken);
        var rows = ShownItems(target.Id, epic.Items, cards).Where(row => row.Card?.Id != source.Id).Select(row => row.Item).ToList();
        return rows.Count == epic.Items.Count ? description : BoardEpics.Write(epic with { Items = rows });
    }

    /// <summary>The card whose list changes: a stored one, or one that is being created in this transaction.</summary>
    private sealed record EpicTarget(string Id, string ProjectPath, string BoardId, string Description);

    // A key already on the list is taken exactly as it is written there, whatever its shape, so any row
    // can be moved or removed. A new one goes into the description, so it must be a real card key.
    private static List<BoardEpicItem> WantedItems(Dictionary<string, BoardEpicItem> known, IReadOnlyList<BoardEpicItem> current, BoardEpicEdit edit)
    {
        var wanted = (edit.Items ?? [.. current, .. edit.Add ?? []])
            .Select(item => known.ContainsKey(item.Key) ? item : item with { Key = NewItemKey(item.Key) }).DistinctBy(item => item.Key).ToList();
        // A longer list written by hand can still be reordered and shortened.
        return wanted.Count <= Math.Max(BoardEpics.MaxCards, current.Count) ? wanted
            : throw new BoardValidationException($"An epic can list up to {BoardEpics.MaxCards} cards.");
    }

    private static string NewItemKey(string key)
    {
        if (BoardKeys.TryParseStored(key, out var stored)) return stored;
        return BoardKeys.TryParse(key, out var prefix, out var number) ? BoardKeys.Format(prefix, number)
            : throw new BoardValidationException("Each card needs its key, such as VB-ABCDE-12.");
    }

    /// <summary>
    /// An epic lists ordinary cards, so a card that is in one can't become one through the app. A list
    /// someone writes into the text by hand is left as it is, and reads as two epics. A merge leaves out
    /// the epic it retires (<paramref name="except"/>).
    /// </summary>
    private static async Task RequireUnlistedAsync(SqliteConnection connection, SqliteTransaction transaction,
        BoardCardRecord card, CancellationToken cancellationToken, string? except = null)
    {
        var listing = await ReadEpicsListingAsync(connection, transaction, card, cancellationToken);
        if (listing.FirstOrDefault(epic => epic.Card.Id != except) is { } epic)
            throw new BoardValidationException($"{card.DisplayId} is in the epic {epic.Card.DisplayId}. Take it out of that one first.");
    }

    private static async Task RequireListableAsync(SqliteConnection connection, SqliteTransaction transaction,
        string epicId, string key, BoardEpicCardRecord? target, CancellationToken cancellationToken)
    {
        if (target is null) throw new BoardValidationException($"Card not found: {key}");
        if (target.Id == epicId) throw new BoardValidationException("An epic can't list itself.");
        if (await IsEpicCardAsync(connection, transaction, target.Id, cancellationToken))
            throw new BoardValidationException($"{target.DisplayId} is an epic. An epic lists ordinary cards.");
    }

    /// <summary>
    /// The lane-entry triggers have just queued the lane's Automations for this card; an epic skips
    /// them in the same transaction, so its tile never says it is waiting for one.
    /// </summary>
    private static async Task SkipEpicLaneEntryAsync(SqliteConnection connection, SqliteTransaction transaction,
        string cardId, string description, CancellationToken cancellationToken)
    {
        if (!BoardEpics.IsEpic(description)) return;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE BoardLaunchEvents SET SkipRequested = 1, Verdict = 'skipped', Summary = $summary WHERE CardId = $card AND Current = 1 AND RunId IS NULL;";
        command.Parameters.AddWithValue("$summary", BoardEpics.AutomationSkipSummary);
        command.Parameters.AddWithValue("$card", cardId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool SameList(IEnumerable<BoardEpicItem> current, IReadOnlyList<BoardEpicItem> expected) =>
        current.Select(item => (item.Key, item.Ordered)).SequenceEqual(expected.Select(item => (item.Key, item.Ordered)));

    private static async Task<bool> IsEpicCardAsync(SqliteConnection connection, SqliteTransaction? transaction, string cardId, CancellationToken cancellationToken) =>
        BoardEpics.IsEpic(await ScalarStringAsync(connection, transaction, $"SELECT {EpicTextSql} FROM BoardCards c WHERE c.Id = $id;", ("$id", cardId), cancellationToken));
}
