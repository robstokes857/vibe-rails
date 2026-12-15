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
/// Examines recorded requests, including local failures, after the relay finishes. The scanner
/// leaves the request untouched. One background reader processes the queue. When full it drops
/// the oldest exchange, so detection is best effort.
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
        new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
        dropped =>
        {
            dropped.Spool?.Dispose();
            Log.Warning("[Decoys] Inspection skipped for {ExchangeId}: scan queue full", dropped.Id);
        });
    private readonly Lock _gate = new();
    private long _markerVersion = -1;
    private readonly IDecoyService? _sessions;
    private readonly HashSet<string> _alerted = new(StringComparer.Ordinal);
    private int _started;
    private NeedleSet? _needles;
    private DateTimeOffset _loadedAt = DateTimeOffset.MinValue;
    private int _loadedVersion = -1;

    public DecoyExchangeScanner(ILlmProxyExchangeSink inner, IDecoyStore store, IAppEventBus events, TimeProvider? clock = null, IDecoyService? sessions = null)
    {
        _inner = inner;
        _store = store;
        _events = events;
        _sessions = sessions;
        _clock = clock ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public void Record(LlmProxyExchange exchange)
    {
        _inner.Record(exchange);
        try
        {
            if (exchange.CaptureIssue is not null && exchange.Spool is null) return;
            // Pin only the forwarded request. The response and original belong to the writer.
            var scan = exchange with
            {
                RequestBefore = "", Response = "",
                RequestAfter = exchange.RequestAfter.Length > 0 ? exchange.RequestAfter : exchange.RequestBefore
            };
            exchange.Spool?.Retain();
            if (!_queue.Writer.TryWrite(scan))
            {
                exchange.Spool?.Dispose();
                Log.Warning("[Decoys] Inspection skipped for {ExchangeId}: scan queue closed", exchange.Id);
                return;
            }
            if (Interlocked.Exchange(ref _started, 1) == 0)
                _ = Task.Run(ReadQueueAsync);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Decoys] Inspection skipped for {ExchangeId}: enqueue failed", exchange.Id);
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
                Log.Warning(ex, "[Decoys] Decoy scan of {ExchangeId} failed", exchange.Id);
            }
            finally { exchange.Spool?.Dispose(); }
        }
    }

    /// <summary>Scans one exchange and returns the alerts it raised (already saved and published).</summary>
    internal async Task<IReadOnlyList<DecoyAlert>> ScanAsync(LlmProxyExchange exchange, CancellationToken ct = default)
    {
        var needles = await GetNeedlesAsync(ct);
        if (needles is null) return [];
        // Prefer the transformed request. Even a local rejection can have a recorded body.
        var body = exchange.RequestAfter.Length > 0 ? exchange.RequestAfter : exchange.RequestBefore;
        Dictionary<DecoyNeedle, int> present;
        if (exchange.Spool is { } spool)
            (body, present) = await InspectBlocksAsync(spool, needles, exchange.Id, ct);
        else
            present = DecoyRequestInspector.FindPresent(body, needles.List, needles.Search);
        // A basename alone is ambiguous across projects. Only consider this session's own
        // live lease, then verify the actual path in the decoded tool input.
        var active = exchange.SessionId is { } session ? _sessions?.ActiveBait(session) : null;
        if (active is not null && body.Contains(active.DirectoryName, StringComparison.Ordinal))
            foreach (var file in active.Markers.Select(marker => marker.RelativePath).Distinct())
                present[new DecoyNeedle(active.DirectoryName, DecoyNeedleKind.Directory, active.Id, file, active.Directory)] = 1;
        if (present.Count == 0) return [];

        var alerts = new List<DecoyAlert>();
        foreach (var finding in DecoyRequestInspector.Inspect(body, present.Keys))
        {
            if (finding.Evidence == DecoyRequestInspector.PathInToolCall && !NamesFile(finding)) continue;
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
                "[Decoys] {Evidence}: {Directory}/{File} in a {Provider} request (target {Host}, relay status {Status}), session {SessionId}, tool {Tool}",
                finding.Evidence, finding.Needle.Directory, finding.Needle.RelativePath, exchange.Provider,
                exchange.UpstreamHost ?? "unknown host", exchange.StatusCode, exchange.SessionId ?? "none", finding.ToolName ?? "none");
            // Mentions (including denied reads) are available in Settings only.
            if (alert.Evidence != DecoyRequestInspector.PathInToolCall)
                _events.Publish(AlertEventType, ToPayload(alert, finding.Needle.Directory), AppJsonSerializerContext.Default.DecoyAlertPayload);
        }
        return alerts;
    }

    private static async Task<(string Body, Dictionary<DecoyNeedle, int> Present)> InspectBlocksAsync(
        SpoolBody spool, NeedleSet needles, Guid id, CancellationToken ct)
    {
        // Search every byte after incremental UTF-8 decoding, including matches crossing reads.
        // For attribution, retain the envelope with long base64 runs elided. Marker evidence
        // survives even if a pathologically large envelope cannot be attributed to a tool.
        var overlap = needles.List.Max(n => n.Text.Length) - 1;
        var present = new Dictionary<DecoyNeedle, int>();
        string tail = "";
        await foreach (var text in spool.TextAsync(ct))
        {
            var window = tail + text;
            foreach (var pair in DecoyRequestInspector.FindPresent(window, needles.List, needles.Search))
                present[pair.Key] = 1;
            tail = window[^Math.Min(window.Length, overlap)..];
        }
        if (!spool.InspectionEnvelope.IsEmpty)
            return (Encoding.UTF8.GetString(spool.InspectionEnvelope.Span), present);
        Log.Warning("[Decoys] {ExchangeId} fully scanned for markers, tool attribution skipped: envelope too large", id);
        return ("", present);
    }

    private static bool NamesFile(DecoyFinding finding)
    {
        if (finding.ToolInput is not { } input) return false;
        var needle = finding.Needle;
        var absolute = Path.Combine(needle.Directory, needle.RelativePath).Replace('\\', '/');
        var relative = needle.Text + "/" + needle.RelativePath;
        var normalized = input.Replace('\\', '/').Trim();
        // Only bare path arguments and simple commands. Do not guess a shell's cwd after a cd.
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var prefix in new[] { "", "cat ", "type ", "Get-Content ", "head ", "tail " })
        {
            if (!normalized.StartsWith(prefix, comparison)) continue;
            var path = normalized[prefix.Length..].Trim().Trim('"', '\'');
            if (path.Equals(absolute, comparison) || path.Equals(relative, comparison) || path.Equals("./" + relative, comparison))
                return true;
        }
        return false;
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

        var markerVersion = await _store.MarkerVersionAsync(ct);
        if (markerVersion == _markerVersion)
        {
            _loadedAt = now;
            _loadedVersion = version;
            return _needles;
        }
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
        }
        _markerVersion = markerVersion;
        _needles = needles.Count == 0 ? null : new NeedleSet(needles, SearchValues.Create(
            needles.Select(needle => needle.Text).ToArray(), StringComparison.Ordinal));
        _loadedAt = now;
        _loadedVersion = version;
        return _needles;
    }

    private sealed record NeedleSet(IReadOnlyList<DecoyNeedle> List, SearchValues<string> Search);
}
