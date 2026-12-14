using System.Text.Json.Nodes;
using System.Threading.Channels;
using Serilog;
using TokenSaver;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Interfaces;
using VibeRails.Services.LlmClis;

namespace VibeRails.Services.Decoys;

/// <summary>
/// A direct OpenCode model has no proxy evidence. Load a local after-tool hook for just this
/// server and wait for it to register before planting. No changes to the user's plugins on disk.
/// </summary>
internal sealed class OpenCodeDecoyMonitor : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly DirectoryInfo _directory;
    private readonly Channel<string> _signals = Channel.CreateBounded<string>(16);
    private readonly FileSystemWatcher _watcher;
    private static readonly string Plugin = LoadPlugin();
    private const string Package = """{"type":"module","main":"./index.js"}""";

    internal static OpenCodeDecoyMonitor? Start(Dictionary<string, string> environment, string sessionId,
        string workDir, string provider, IDecoyService service, IDecoyStore store, IAppEventBus events)
    {
        string? Setting(string key) => environment.GetValueOrDefault(key) ?? Environment.GetEnvironmentVariable(key);
        if (Setting(OpenCodeSessionConfig.PureVariable) is { Length: > 0 }) return null;
        var config = Setting(LlmProxyZaiConfig.ConfigContentVariable);
        var root = string.IsNullOrWhiteSpace(config) ? new JsonObject() : JsonNode.Parse(config) as JsonObject;
        if (root is null || root.ContainsKey("plugin") && root.ContainsKey("plugins")) return null;

        // V2 normalizes the V1 key. Keep an explicitly configured V2 list and all other settings.
        var key = root.ContainsKey("plugins") ? "plugins" : "plugin";
        if (!root.ContainsKey(key)) root[key] = new JsonArray();
        if (root[key] is not JsonArray plugins) return null;
        var monitor = new OpenCodeDecoyMonitor();
        plugins.Add(new Uri(monitor._directory.FullName).AbsoluteUri);
        environment[LlmProxyZaiConfig.ConfigContentVariable] = root.ToJsonString();
        monitor.Completion = monitor.RunAsync(sessionId, workDir, provider, service, store, events);
        return monitor;
    }

    private static string LoadPlugin()
    {
        using var reader = new StreamReader(typeof(OpenCodeDecoyMonitor).Assembly.GetManifestResourceStream("OpenCodeDecoy.mjs")!);
        return reader.ReadToEnd();
    }

    private OpenCodeDecoyMonitor()
    {
        _directory = Directory.CreateTempSubdirectory("vb-decoy-");
        File.WriteAllText(Path.Combine(_directory.FullName, "package.json"), Package);
        File.WriteAllText(Path.Combine(_directory.FullName, "index.js"), Plugin);
        _watcher = new FileSystemWatcher(_directory.FullName) { NotifyFilter = NotifyFilters.FileName };
        _watcher.Created += (_, args) =>
        {
            if (args.Name is { } name) _signals.Writer.TryWrite(name);
        };
        _watcher.Error += (_, _) => _signals.Writer.TryComplete();
        _watcher.EnableRaisingEvents = true;
    }

    internal Task Completion { get; private set; } = Task.CompletedTask;

    private async Task RunAsync(string sessionId, string workDir, string provider, IDecoyService service,
        IDecoyStore store, IAppEventBus events)
    {
        var ct = _stop.Token;
        IDisposable? lease = null;
        try
        {
            await foreach (var name in _signals.Reader.ReadAllAsync(ct))
            {
                if (name == "ready" && lease is null)
                {
                    lease = await service.AcquireAsync(workDir, ct, sessionId);
                    if (lease is null) break;
                    continue;
                }
                if (lease is null || service.ActiveBait(sessionId) is not { } bait) continue;
                var marker = bait.Markers.Single();
                var prefix = $"seen-{marker.Marker}-";
                if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var tool = name[prefix.Length..];
                if (tool is not ("read" or "bash" or "tool")) continue;
                var alert = new DecoyAlert(Guid.NewGuid().ToString("N"), $"local-{sessionId}-{bait.Id}",
                    bait.Id, marker.RelativePath, "local_tool_result", sessionId, provider, null, 0,
                    tool == "tool" ? null : tool, null, null, DateTime.UtcNow);
                if (await store.TryAddAlertAsync(alert, ct))
                    events.Publish(DecoyExchangeScanner.AlertEventType, DecoyExchangeScanner.ToPayload(alert, bait.Directory),
                        AppJsonSerializerContext.Default.DecoyAlertPayload);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Decoys] OpenCode monitoring ended for session {SessionId}", sessionId);
        }
        finally
        {
            lease?.Dispose();
            _watcher.Dispose();
            Cleanup();
        }
    }

    private void Cleanup()
    {
        try
        {
            if ((_directory.Attributes & FileAttributes.ReparsePoint) != 0) return;
            foreach (var file in _directory.EnumerateFiles())
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var expected = file.Name switch
                {
                    "index.js" => Plugin,
                    "package.json" => Package,
                    "ready" => "",
                    _ when file.Name.StartsWith("seen-", StringComparison.Ordinal) => "",
                    _ => null
                };
                if (expected is not null && file.Length == System.Text.Encoding.UTF8.GetByteCount(expected)
                    && File.ReadAllText(file.FullName) == expected) file.Delete();
            }
            if (!_directory.EnumerateFileSystemInfos().Any()) _directory.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "[Decoys] Could not remove the temporary OpenCode plugin");
        }
    }

    public void Dispose() => _stop.Cancel();
}
