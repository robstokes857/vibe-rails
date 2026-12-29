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
    private static async Task<IReadOnlyList<BoardEpicRecord>> ReadEpicsListingAsync(SqliteConnection connection,
        BoardCardRecord card, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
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
                if (BoardEpics.Parse(reader.GetString(1)) is not { } epic) continue;
                var project = reader.GetString(2);
                if (!byProject.TryGetValue(project, out var lists)) byProject[project] = lists = [];
                lists.Add((reader.GetString(0), epic.Items));
            }
        }
        var listing = new List<BoardEpicRecord>();
        foreach (var (project, lists) in byProject)
            listing.AddRange((await ResolveEpicsAsync(connection, null, project, lists, cancellationToken))
                .Where(epic => epic.Items.Any(item => item.Card?.Id == card.Id)));
        return listing;
    }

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
            // Two spellings of one card (its key and its display ID) are one row, and a card never lists itself.
            var seen = new HashSet<string>(StringComparer.Ordinal) { cardId };
            epics.Add(new(epicCard, items.Select(item => new BoardEpicItemRecord(item, byKey.GetValueOrDefault(item.Key)))
                .Where(item => item.Card is null || seen.Add(item.Card.Id)).ToList()));
        }
        return epics;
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
            SELECT {column}, c.Id, c.ProjectPath, {CardKeySql}, {CardDisplayIdSql}, c.Title, b.Id, b.Name, k.Id, k.Name, k.Color, c.Blocked, c.Flagged
            FROM BoardCards c {CardPrefixJoinSql} {EpicCardJoinSql}
            WHERE {column} IN (SELECT value FROM json_each($values)) AND c.DeletedUTC IS NULL;
            """;
        command.Parameters.AddWithValue("$values", JsonSerializer.Serialize(wanted, StorageJsonSerializerContext.Default.ListString));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            cards[reader.GetString(0)] = new(reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.GetString(6), reader.GetString(7), reader.GetString(8), reader.GetString(9), reader.GetString(10),
                reader.GetInt32(11) != 0, reader.GetInt32(12) != 0);
        return cards;
    }

    /// <summary>
    /// The description with its list changed, inside the card's write transaction. The new list is
    /// built from the text as it is now, so an agent's edit to the rest of the card is never lost.
    /// </summary>
    private static async Task<string> ApplyEpicEditAsync(SqliteConnection connection, SqliteTransaction transaction,
        BoardCardRecord card, BoardEpicEdit edit, CancellationToken cancellationToken)
    {
        var epic = BoardEpics.Parse(card.Description) ?? new BoardEpicList(card.Description, [], "");
        var wanted = EditedItems(epic.Items, edit);
        var cards = await FindEpicCardsAsync(connection, transaction, card.ProjectPath, wanted.Select(item => item.Key), cancellationToken);
        var labels = epic.Items.ToDictionary(item => item.Key, item => item.Label, StringComparer.Ordinal);
        var listed = labels.Keys.Select(key => cards.GetValueOrDefault(key)?.Id).ToHashSet();
        var items = new List<BoardEpicItem>(wanted.Count);
        foreach (var item in wanted)
        {
            var target = cards.GetValueOrDefault(item.Key);
            var isNew = !labels.ContainsKey(item.Key);
            if (isNew && target is not null && listed.Contains(target.Id)) continue; // Already there under another spelling.
            if (isNew) await RequireListableAsync(connection, transaction, card.Id, item.Key, target, cancellationToken);
            // A description can be shared with other people. Only a card on the same board gets its title
            // written there; one from another board or project is added by its key alone.
            items.Add(item with { Label = target?.BoardId == card.BoardId ? BoardEpics.LabelFor(target.Title) : labels.GetValueOrDefault(item.Key, "") });
        }
        return BoardEpics.Write(epic with { Items = items });
    }

    private static List<BoardEpicItem> EditedItems(IReadOnlyList<BoardEpicItem> current, BoardEpicEdit edit)
    {
        if (edit.Items is not null && !SameList(current, edit.Expected ?? []))
            throw new BoardConflictException("This epic's list changed while you were editing it. Check it and try again.");
        var wanted = (edit.Items ?? [.. current, .. edit.Add ?? []]).DistinctBy(item => item.Key).ToList();
        return wanted.Count <= BoardEpics.MaxCards ? wanted
            : throw new BoardValidationException($"An epic can list up to {BoardEpics.MaxCards} cards.");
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

    private static bool SameList(IReadOnlyList<BoardEpicItem> current, IReadOnlyList<BoardEpicItem> expected) =>
        current.Select(item => (item.Key, item.Ordered)).SequenceEqual(expected.Select(item => (item.Key, item.Ordered)));

    private static async Task<bool> IsEpicCardAsync(SqliteConnection connection, SqliteTransaction? transaction, string cardId, CancellationToken cancellationToken) =>
        BoardEpics.IsEpic(await ScalarStringAsync(connection, transaction, $"SELECT {EpicTextSql} FROM BoardCards c WHERE c.Id = $id;", ("$id", cardId), cancellationToken));
}
