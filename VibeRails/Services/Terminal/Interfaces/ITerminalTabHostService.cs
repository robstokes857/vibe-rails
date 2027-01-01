using System.Net.WebSockets;
using VibeRails.DTOs;

namespace VibeRails.Services.Terminal;

public interface ITerminalTabHostService
{
    int MaxTabs { get; }
    /// <summary>Closes finished Automation hosts after their recordings have flushed.</summary>
    Task CloseCompletedAutomationTabsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task<IReadOnlyList<TerminalTabStatusResponse>> ListTabsAsync(CancellationToken cancellationToken = default);
    Task<TerminalTabStatusResponse> CreateTabAsync(CancellationToken cancellationToken = default);
    /// <summary>
    /// Creates the tab of an automatic single launch with its Automation identity already attached,
    /// for the Automation menu and safe completed-host reclamation. The identity is never added
    /// afterwards: a tab list read in between showed the host as an ordinary tab (VIBE-386).
    /// </summary>
    Task<TerminalTabStatusResponse> CreateLaunchTabAsync(string runId, string name, CancellationToken cancellationToken = default)
        => CreateTabAsync(cancellationToken);
    /// <summary>
    /// Creates a tab that belongs to one view (the script workbench's agent pane). The tab list
    /// reports <paramref name="owner"/> so the Terminals page leaves the tab out of its strip and
    /// the owning view can find its tab again. A null owner is an ordinary tab.
    /// </summary>
    Task<TerminalTabStatusResponse> CreateTabAsync(string? owner, CancellationToken cancellationToken = default)
        => CreateTabAsync(cancellationToken);
    Task<TerminalTabStatusResponse> CreateAutomationTabAsync(string runId, string automationName, CancellationToken cancellationToken = default);
    /// <summary>
    /// Creates the host of a reviewer an agent started on a base CLI (VIBE-386). It is listed in the
    /// Automation menu under <paramref name="name"/>, never in the tab strip, and is closed once its
    /// session has ended and its recording is flushed. <paramref name="reviewId"/> identifies it there.
    /// </summary>
    Task<TerminalTabStatusResponse> CreateAgentReviewTabAsync(string reviewId, string name, CancellationToken cancellationToken = default)
        => CreateTabAsync(cancellationToken);
    Task<TerminalTabStatusResponse> CreatePythonScriptTabAsync(string name, CancellationToken cancellationToken = default);
    Task<bool> DeleteTabAsync(string tabId, CancellationToken cancellationToken = default);
    /// <summary>Removes only a confirmed unused ordinary host, serialized against session startup.</summary>
    Task<bool> PruneUnusedTabAsync(string tabId, CancellationToken cancellationToken = default) => Task.FromResult(false);
    Task<TerminalStatusResponse?> GetStatusAsync(string tabId, CancellationToken cancellationToken = default);
    Task<TerminalStatusResponse> StartSessionAsync(string tabId, StartTerminalRequest request, CancellationToken cancellationToken = default);
    Task<TerminalStatusResponse> StopSessionAsync(string tabId, CancellationToken cancellationToken = default);
    Task<TerminalInputResponse> SendInputAsync(string tabId, TerminalInputRequest request, CancellationToken cancellationToken = default);
    Task<TerminalSnapshotResponse?> CaptureSnapshotAsync(string tabId, CancellationToken cancellationToken = default);
    Task HandleWebSocketProxyAsync(string tabId, WebSocket browserSocket, int? cols = null, int? rows = null, CancellationToken cancellationToken = default);
    Task StopAllAsync(CancellationToken cancellationToken = default);
    /// <summary>
    /// Admits the replacement of this dashboard by another one, after which this process stops
    /// and every tab with it (VB-0JWK0-467). True when no tab runs a session and none is
    /// starting. From then on no tab is created and no session starts here, so nothing can begin
    /// that the stop would end. False changes nothing. A replacement that does not happen must
    /// call <see cref="CancelReplacement"/>.
    /// </summary>
    Task<bool> TryBeginReplacementAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    /// <summary>Lets tabs and sessions start again after an admitted replacement fell through.</summary>
    void CancelReplacement() { }
    /// <summary>Checks every tab for startup, active and finishing work while Studio holds new starts.</summary>
    Task<bool> AreAllTabsIdleAsync(CancellationToken cancellationToken) => Task.FromResult(false);
}
