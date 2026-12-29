namespace VibeRails.Services.Board;

/// <summary>What a lane's name says about the cards in it. Lanes have no stored state, only a name.</summary>
public static class BoardLaneNames
{
    // Compared after lower-casing and dropping everything but letters, so "Won't Do", "WONT-DO"
    // and "Not doing" all match. board-epics.js repeats this list.
    private static readonly string[] NotDoingWords =
    [
        "cancel", "notdoing", "wontdo", "willnotdo", "wontfix", "willnotfix", "notplanned",
        "abandon", "reject", "decline", "dropped", "discard", "obsolete", "duplicate"
    ];

    /// <summary>True for a lane or board name that means the work was deliberately not done.</summary>
    public static bool IsNotDoing(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var letters = new string(name.Where(char.IsLetter).Select(char.ToLowerInvariant).ToArray());
        return NotDoingWords.Any(word => letters.Contains(word, StringComparison.Ordinal));
    }

    private static readonly HashSet<string> FinishedWords = ["done", "complete", "completed", "ship", "shipped"];
    private static readonly HashSet<string> NotYetWords =
        ["not", "never", "isn", "almost", "nearly", "partly", "partially", "half", "ready", "to", "before", "until", "waiting", "awaiting", "pending", "need", "needs"];

    /// <summary>
    /// True when the lane says its cards are finished, for an epic's progress (VIBE-443): "Done" and
    /// "Shipped to users", but not "Not done", "Incomplete" or "Ready to ship". Stricter than
    /// <see cref="IsCompleted"/>, because a wrong yes tells people the next card can start.
    /// board-epics.js has the same words.
    /// </summary>
    public static bool IsFinished(string? name)
    {
        var words = Words(name);
        var at = words.FindIndex(FinishedWords.Contains);
        return at >= 0 && !words.Take(at).Any(NotYetWords.Contains);
    }

    private static List<string> Words(string? name) =>
        new string((name ?? "").Select(letter => char.IsLetter(letter) ? char.ToLowerInvariant(letter) : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();

    /// <summary>
    /// The Board's older, wider rule: the name contains done, complete or ship. It decides which lanes
    /// load in pages and leave the open totals.
    /// </summary>
    public static bool IsCompleted(string? name) =>
        name is not null && (name.Contains("ship", StringComparison.OrdinalIgnoreCase)
            || name.Contains("done", StringComparison.OrdinalIgnoreCase)
            || name.Contains("complete", StringComparison.OrdinalIgnoreCase));
}
