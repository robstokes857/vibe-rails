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

    /// <summary>True for a finished lane: its name contains done, complete or ship.</summary>
    public static bool IsCompleted(string? name) =>
        name is not null && (name.Contains("ship", StringComparison.OrdinalIgnoreCase)
            || name.Contains("done", StringComparison.OrdinalIgnoreCase)
            || name.Contains("complete", StringComparison.OrdinalIgnoreCase));
}
