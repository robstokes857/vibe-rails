using VibeRails.Services.Terminal;

namespace VibeRails.Services;

/// <summary>
/// One desktop window owns this root. Its private process pipes stay usable even if the
/// dashboard sign-in expires. Only the desktop owner can take or cancel the close hold.
/// </summary>
public sealed class DesktopClose
{
    private volatile bool _closing;
    internal bool IsClosing => _closing;

    // The single reader orders a cancellation (even after a timeout) before the next check.
    // Echo only the attempt ID and outcome. Unrelated stdout is never a close decision.
    internal async Task WatchAsync(TextReader input, TextWriter output, IServiceScopeFactory scopes, CancellationToken stopping)
    {
        string? attempt = null;
        try
        {
            while (!stopping.IsCancellationRequested && await input.ReadLineAsync(stopping) is { } line)
            {
                if (attempt is not null && line == $"cancel-close {attempt}")
                {
                    _closing = false;
                    attempt = null;
                    continue;
                }
                const string prefix = "prepare-close ";
                if (attempt is not null || !line.StartsWith(prefix, StringComparison.Ordinal)
                    || !Guid.TryParseExact(line.AsSpan(prefix.Length), "D", out var id)) continue;

                // Publish the hold BEFORE checking the gates that every start must pass.
                // A start already past the check holds its gate or has published its work.
                attempt = id.ToString("D");
                _closing = true;
                var idle = await IsIdleAsync(scopes, stopping);
                await output.WriteLineAsync($"studio-close {attempt} {(idle ? "idle" : "busy")}");
                await output.FlushAsync(stopping);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (IOException)
        {
            // DesktopOwner independently watches the owner process for unexpected exit.
            Serilog.Log.Warning("[Lifecycle] Lost the desktop close channel");
        }
        finally
        {
            if (!stopping.IsCancellationRequested) _closing = false;
        }
    }

    private static async Task<bool> IsIdleAsync(IServiceScopeFactory scopes, CancellationToken stopping)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            await using var scope = scopes.CreateAsyncScope();
            var session = scope.ServiceProvider.GetRequiredService<ITerminalSessionService>();
            var tabs = scope.ServiceProvider.GetRequiredService<ITerminalTabHostService>();
            return await tabs.AreAllTabsIdleAsync(deadline.Token) && session.CanReclaim;
        }
        catch (Exception ex) when (!stopping.IsCancellationRequested)
        {
            Serilog.Log.Warning("[Lifecycle] Could not confirm terminal work finished ({ExceptionType})", ex.GetType().Name);
            return false;
        }
    }
}
