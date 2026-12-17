namespace VibeRails.Services.Board;

/// <summary>
/// Unlinking and connecting the same tracker source again (VIBE-423). Links, tombstones and
/// deliveries belong to a connection id, so a reconnect that minted a new id imported every item
/// again as a duplicate. Unlink now records which source the id pulled; connecting that source
/// again in the project reuses the id, so cards with local work are recognized as already
/// imported, and imports nobody touched are replaced by fresh ones. <c>provider</c> is
/// <c>"jira"</c> or <c>"ado"</c>, as in <c>BoardDeletedTrackerItems</c>.
/// </summary>
public partial interface IBoardStore
{
    /// <summary>
    /// Removes the connection, as <c>DeleteJiraConnectionAsync</c>/<c>DeleteAdoConnectionAsync</c> do,
    /// and in the same transaction records the source it pulled (<paramref name="source"/>, a key
    /// the tracker service builds). Keeps the board, cards, links and tombstones. False when no such
    /// connection is on that board.
    /// </summary>
    Task<bool> RetireTrackerConnectionAsync(string provider, string projectPath, string boardId, string connectionId,
        string source, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    /// <summary>The newest unlinked connection id for this source in this project that no live connection uses, or null.</summary>
    Task<string?> FindRetiredTrackerConnectionAsync(string provider, string projectPath, string source,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    /// <summary>True between a reconnect and the pull that replaces its untouched imports.</summary>
    Task<bool> IsTrackerReconnectPendingAsync(string provider, string connectionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>A Save reused this unlinked id: the next writing pull replaces its untouched imports.</summary>
    Task MarkTrackerReconnectedAsync(string provider, string connectionId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <summary>Ends a pending reconnect: a writing pull went through every page. Later pulls replace nothing.</summary>
    Task CompleteTrackerReconnectAsync(string provider, string connectionId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
