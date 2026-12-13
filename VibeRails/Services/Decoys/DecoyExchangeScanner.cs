using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Serilog;
using TokenSaver;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Interfaces;

namespace VibeRails.Services.Decoys;

/// <summary>
/// Watches what the LLM proxy relays for decoy credentials (VIBE-399). It wraps the exchange sink,
/// so it sees every authenticated request every proxy route relays, after the response, with the
/// bytes that went upstream. Nothing on the relay path waits for it and no byte changes: the scan
/// runs on one background reader, and a full queue drops the oldest exchange (the CLI resends its
/// history, so a dropped request's decoy shows up again in the next one).
///
/// The proxy runs in the terminal tab's own process, so the <c>decoy_alert</c> event it publishes
/// reaches the browser through the root's child-event relay, which adds the tab id.
/// </summary>
public sealed class DecoyExchangeScanner : ILlmProxyExchangeSink
{
    public const string AlertEventType = "decoy_alert";

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(15);
    private const int MaxRemembered = 10_000;

    private readonly ILlmProxyExchangeSink _inner;
    private readonly IDecoyStore _store;
    private readonly IAppEventBus _events;
    private readonly TimeProvider _clock;
    private readonly Channel<LlmProxyExchange> _queue = Channel.CreateBounded<LlmProxyExchange>(
        new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Lock _gate = new();
    // Directory mentions in each conversation's last scanned request, so a resend is not parsed again.
    private readonly Dictionary<string, string> _lastSignature = new(StringComparer.Ordinal);
    private readonly HashSet<string> _alerted = new(StringComparer.Ordinal);
    private int _started;
    private NeedleSet? _needles;
    private DateTimeOffset _loadedAt = DateTimeOffset.MinValue;
    private int _loadedVersion = -1;

    public DecoyExchangeScanner(ILlmProxyExchangeSink inner, IDecoyStore store, IAppEventBus events, TimeProvider? clock = null)
    {
        _inner = inner;
        _store = store;
        _events = events;
        _clock = clock ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public void Record(LlmProxyExchange exchange)
    {
        _inner.Record(exchange);
        try
        {
            if (_queue.Writer.TryWrite(exchange) && Interlocked.Exchange(ref _started, 1) == 0)
                _ = Task.Run(ReadQueueAsync);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[Decoys] Could not queue an exchange for the decoy scan");
        }
    }

    private async Task ReadQueueAsync()
    {
        await foreach (var exchange in _queue.Reader.ReadAllAsync())
        {
            try
            {
                await ScanAsync(exchange);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Decoys] Decoy scan of a {Provider} request failed", exchange.Provider);
            }
        }
    }

    /// <summary>Scans one exchange and returns the alerts it raised (already saved and published).</summary>
    internal async Task<IReadOnlyList<DecoyAlert>> ScanAsync(LlmProxyExchange exchange, CancellationToken ct = default)
    {
        var needles = await GetNeedlesAsync(ct);
        if (needles is null) return [];
        // What went upstream: a saver stage could in principle have dropped the lines that held it.
        var body = exchange.RequestAfter.Length > 0 ? exchange.RequestAfter : exchange.RequestBefore;
        if (body.Length == 0) return [];
        var present = DecoyRequestInspector.FindPresent(body, needles.List, needles.Search);
        if (present.Count == 0) return [];

        // A decoy's contents in the request always get a full look: that is the incident this
        // exists for, and the stored dedupe keys keep the resent history from alerting twice. A
        // directory name alone is common (a root listing shows it in every later request), so such
        // a request is parsed only when the mentions changed in this conversation.
        var conversationKey = (exchange.SessionId ?? "") + "\u001f" + ConversationFingerprint(body);
        var signature = string.Join('\n', present
            .Select(pair => pair.Key.Text + "=" + pair.Value.ToString(CultureInfo.InvariantCulture))
            .Order(StringComparer.Ordinal));
        var directoriesOnly = present.Keys.All(needle => needle.Kind == DecoyNeedleKind.Directory);
        lock (_gate)
        {
            if (directoriesOnly && _lastSignature.TryGetValue(conversationKey, out var last) && last == signature) return [];
        }

        var alerts = new List<DecoyAlert>();
        foreach (var finding in DecoyRequestInspector.Inspect(body, present.Keys))
        {
            var key = DedupeKey(exchange.SessionId, finding);
            lock (_gate)
            {
                if (_alerted.Contains(key)) continue;
            }
            var alert = new DecoyAlert(
                Guid.NewGuid().ToString("N"), key, finding.Needle.BaitId, finding.Needle.RelativePath, finding.Evidence,
                exchange.SessionId, exchange.Provider, exchange.UpstreamHost, exchange.StatusCode,
                finding.ToolName, finding.ToolInput, finding.LastUserPrompt, _clock.GetUtcNow().UtcDateTime);
            var isNew = await _store.TryAddAlertAsync(alert, ct);
            lock (_gate)
            {
                if (_alerted.Count >= MaxRemembered) _alerted.Clear();
                _alerted.Add(key);
            }
            if (!isNew) continue;
            alerts.Add(alert);
            Log.Warning(
                "[Decoys] {Evidence}: {Directory}/{File} in a {Provider} request to {Host} (HTTP {Status}), session {SessionId}, tool {Tool}",
                finding.Evidence, finding.Needle.Directory, finding.Needle.RelativePath, exchange.Provider,
                exchange.UpstreamHost ?? "unknown host", exchange.StatusCode, exchange.SessionId ?? "none", finding.ToolName ?? "none");
            _events.Publish(AlertEventType, ToPayload(alert, finding.Needle.Directory), AppJsonSerializerContext.Default.DecoyAlertPayload);
        }
        lock (_gate)
        {
            if (_lastSignature.Count >= MaxRemembered) _lastSignature.Clear();
            _lastSignature[conversationKey] = signature;
        }
        return alerts;
    }

    /// <summary>
    /// Tells conversations in one terminal apart: a Claude Code subagent sends its own history beside
    /// the main one. The opening of the message list differs between them and stays put as each grows.
    /// </summary>
    internal static string ConversationFingerprint(string body)
    {
        var start = body.IndexOf("\"messages\"", StringComparison.Ordinal);
        if (start < 0) start = body.IndexOf("\"input\"", StringComparison.Ordinal);
        if (start < 0) return "";
        var window = body.AsSpan(start, Math.Min(1024, body.Length - start));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(window.ToString())))[..16];
    }

    internal static DecoyAlertPayload ToPayload(DecoyAlert alert, string directory) => new(
        alert.Id, alert.Evidence, directory, alert.RelativePath, alert.Provider, alert.UpstreamHost, alert.StatusCode,
        alert.ToolName, alert.ToolInput, alert.LastUserPrompt, alert.SessionId,
        alert.CreatedUTC.ToString("o", CultureInfo.InvariantCulture));

    // One alert per session, decoy file, kind of evidence and tool call: the CLI resends the same
    // tool call on every later turn.
    private static string DedupeKey(string? sessionId, DecoyFinding finding) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join('\u001f', sessionId ?? "", finding.Evidence, finding.Needle.BaitId,
            finding.Needle.RelativePath, finding.ToolCallId ?? ""))));

    private async Task<NeedleSet?> GetNeedlesAsync(CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var version = DecoyService.PlantedVersion;
        if (now - _loadedAt < RefreshInterval && version == _loadedVersion) return _needles;

        var baits = await _store.ListBaitsAsync(includeRemoved: true, ct);
        var needles = new List<DecoyNeedle>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bait in baits)
        {
            foreach (var marker in bait.Markers)
            {
                // A marker that is too short could occur by chance; those are never generated.
                if (DecoyGenerator.IsMarkerShaped(marker.Marker) && seen.Add(marker.Marker))
                    needles.Add(new DecoyNeedle(marker.Marker, DecoyNeedleKind.Marker, bait.Id, marker.RelativePath, bait.Directory));
            }
            // Only a planted directory's name means anything in a tool call; names repeat across roots.
            if (bait.RemovedUTC is null && seen.Add(bait.DirectoryName))
                needles.Add(new DecoyNeedle(bait.DirectoryName, DecoyNeedleKind.Directory, bait.Id, "", bait.Directory));
        }
        _needles = needles.Count == 0 ? null : new NeedleSet(needles, SearchValues.Create(
            needles.Select(needle => needle.Text).ToArray(), StringComparison.Ordinal));
        _loadedAt = now;
        _loadedVersion = version;
        return _needles;
    }

    private sealed record NeedleSet(IReadOnlyList<DecoyNeedle> List, SearchValues<string> Search);
}
