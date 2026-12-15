using Serilog;
using TokenSaver;
using VibeRails.DB;
using VibeRails.Interfaces;

namespace VibeRails.Services.LlmProxy;

/// <summary>
/// Bridges the TokenSaver library's event seam back into the app: activity pings go to the app
/// event bus (→ the UI proxy indicator, with the running tokens-saved total attached), savings
/// reports go to the state.db tally, diagnostics go to Serilog. The library stays free of all
/// three dependencies.
/// </summary>
public sealed class LlmProxyEventSinkAdapter(IAppEventBus eventBus, ITokenSavingsStore savingsStore)
    : ILlmProxyEventSink
{
    public void ProxyActivity(
        string source,
        string? label,
        string? target,
        string? status,
        long? bytesSaved = null) => TransferActivity(source, label, target, status, bytesSaved, 0);

    public void TransferActivity(string source, string? label, string? target, string? status, long? bytesSaved, long imageBytesSaved)
    {
        // The running totals are an in-memory snapshot. Persisted history warms in the background,
        // so the ping never waits on SQLite even during the store's first load or a retry.
        var totals = savingsStore.GetTotals();
        eventBus.PublishProxyActivity(
            source, label, target, status, bytesSaved,
            totals.TokensSaved, totals.SessionTokensSaved, totals.MonthTokensSaved, imageBytesSaved);
    }

    public void SavingsMeasured(LlmProxySavingsReport report)
    {
        savingsStore.Record(report.Provider, report.BytesBefore, report.BytesAfter);

        // The only log line the saver is allowed to emit: counts only, never content. Tool output
        // is the user's file and command data — it goes to captures (opt-in, local) or nowhere.
        Log.Information(
            "Token saver: {Provider} minified {Minified}/{Seen} tool results, {BytesBefore}→{BytesAfter} bytes "
            + "(saved {BytesSaved}; cr={CrChars} crlf={CrLfChars} ansi={AnsiChars} ws={WsChars} "
            + "blank={BlankChars} dedup={DedupRuns} elide={Elisions})",
            report.Provider,
            report.ToolResultsMinified,
            report.ToolResultsSeen,
            report.BytesBefore,
            report.BytesAfter,
            report.BytesSaved,
            report.Transforms.CrRedrawChars,
            report.Transforms.CrLfChars,
            report.Transforms.AnsiChars,
            report.Transforms.TrailingWhitespaceChars,
            report.Transforms.BlankEdgeChars + report.Transforms.BlankRunChars,
            report.Condensed.DedupRunsCollapsed,
            report.Condensed.TruncationsApplied);
    }

    public void Diagnostic(string source, string message, Exception? exception = null)
    {
        Log.Debug(exception, "{ActivitySource} {Message}", source, message);
    }

    // The file sink starts at Information, so Debug diagnostics never reach logs/vb-*.log.
    public void Warning(string source, string message)
    {
        Log.Warning("{ActivitySource} {Message}", source, message);
    }
}
