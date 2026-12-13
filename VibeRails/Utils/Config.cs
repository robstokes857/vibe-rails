using System.Text.Json;
using System.Text.Json.Serialization;

namespace VibeRails.Utils;

[JsonSerializable(typeof(Settings))]
internal partial class ConfigJsonContext : JsonSerializerContext
{
}

public class Settings : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>Preserves fields written by newer versions sharing this settings file.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalSettings { get; set; }

    void IJsonOnDeserialized.OnDeserialized() => RemoveRetiredSettings();
    void IJsonOnSerializing.OnSerializing() => RemoveRetiredSettings();

    private void RemoveRetiredSettings()
    {
        AdditionalSettings?.Remove("TokenSaverStages");
        AdditionalSettings?.Remove("TokenSaverCaptureEnabled");
    }

    public string InstallDirName { get; set; } = PathConstants.DEFAULT_INSTALL_DIR_NAME;
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>Display email from account approval, valid only for the fingerprinted key.</summary>
    public string? RemoteAccountEmail { get; set; }
    /// <summary>Binds the display email to the saved credential, including across older writers.</summary>
    public string? RemoteAccountKeyFingerprint { get; set; }
    // Session sharing is always on. The property stays so older settings.json files still
    // deserialize; readers and the settings route ignore a stored false.
    public bool DataExportOptIn { get; set; } = true;
    // Local retention is always on. The property stays so older settings.json files still
    // deserialize; startup and settings saves overwrite a stored false.
    public bool DataRetentionEnabled { get; set; } = true;
    public bool RemoteAccess { get; set; } = false;
    // Proof-of-concept HTTP proxy. Off by default; the settings route also forces it off when
    // there is no saved cloud API key.
    public bool RouteThroughVibeRailsAi { get; set; } = false;
    public bool UseVsCodeTheme { get; set; } = false;
    /// <summary>Opt-in offline Board spelling, including the VS Code webview. Off for new and older settings files.</summary>
    public bool VsCodeSpellCheck { get; set; } = false;
    /// <summary>
    /// The retired opt-in for the bundled console host (VIBE-354). This version does not read it:
    /// the bundled host is the default and <see cref="BuiltInConsoleHost"/> is the way back. The
    /// property stays so that a save here keeps the value for an older version on the same
    /// computer, which still reads it.
    /// </summary>
    public bool ModernConsoleHost { get; set; } = false;
    /// <summary>
    /// Host new Windows terminal tabs with the ConPTY built into Windows instead of the bundled
    /// conpty.dll and OpenConsole.exe, which are the default (VIBE-372). Off for new and older
    /// settings files. Read when a terminal starts, so it applies to terminals opened after the
    /// change. Without it, a build that lacks the two files, or a host that will not load, still
    /// uses the built-in host and logs why.
    /// </summary>
    public bool BuiltInConsoleHost { get; set; } = false;
    /// <summary>
    /// Offer a CLI's own update in a popup: a new terminal tab watches the CLI's first two minutes
    /// for its "update available" notice (Codex, Claude Code; <c>Services/Terminal/Updates</c>).
    /// Off for new and older settings files (owner decision, 2026-12-04). Read when a terminal
    /// starts, so it applies to terminals opened after the change.
    /// </summary>
    public bool AutoUpdateHarness { get; set; } = false;
    /// <summary>
    /// Plant decoy credential files beside each new LLM terminal whose traffic goes through the local
    /// proxy, and alert when their contents reach a model request (VIBE-399). Off for new and older
    /// settings files. Read when a terminal starts, so it applies to terminals opened after the change.
    /// </summary>
    public bool DecoyCredentials { get; set; } = false;
    /// <summary>Suggest optional Vibe Board tracking for built-in LLM launches and Agent presets.</summary>
    public bool CreateVibeStoryTracking { get; set; } = true;
    /// <summary>Retired legacy environment nudge setting, preserved in the file for older versions.</summary>
    public bool CreateVibeStoryTrackingCustomEnvs { get; set; }
    // Retired setting, retained for older settings.json files and writers. Vibe AI navigation is
    // always shown; neither the frontend nor the settings API reads this value.
    public bool ShowVibeAiUi { get; set; } = false;
    // Retained for settings.json/API compatibility. MCP registration is always on.
    public bool McpEnabled { get; set; } = true;
    public string ComputerName { get; set; } = string.Empty;
    // Retired proxy switches are preserved for older writers. Runtime routing is always on.
    public bool CodexLlmProxyEnabled { get; set; } = true;
    public string CodexLlmProxyMode { get; set; } = "subscription";
    public bool ClaudeLlmProxyEnabled { get; set; } = true;
    // OpenCode (zai/Z.AI GLM + xai/Grok) LLM proxy. Routes OpenCode's zai and xai provider
    // traffic through the local token-saver proxy via the OPENCODE_CONFIG_CONTENT env var
    // (see LlmProxyZaiConfig / LlmProxyXaiConfig). Always on at runtime; no opencode.json is written.
    public bool OpenCodeLlmProxyEnabled { get; set; } = true;
    public bool GrokLlmProxyEnabled { get; set; } = true;
    public string GrokLlmProxyMode { get; set; } = "subscription";
    /// <summary>Optional enterprise API base URL for Codex; blank uses the provider default.</summary>
    public string CodexEnterpriseNetworkProxy { get; set; } = string.Empty;
    /// <summary>Optional enterprise API base URL for Claude, including its API path.</summary>
    public string ClaudeEnterpriseNetworkProxy { get; set; } = string.Empty;
    /// <summary>
    /// Keep Claude Code's MCP tool search on behind a Claude gateway (ENABLE_TOOL_SEARCH=true).
    /// Off by default because a translating gateway may reject tool_reference blocks, which fails
    /// every request; api.anthropic.com keeps tool search regardless. See LlmProxyClaudeConfig.
    /// </summary>
    public bool ClaudeGatewaySupportsToolSearch { get; set; }
    /// <summary>Optional bearer credential used only for the saved Codex gateway.</summary>
    public string CodexGatewayBearerToken { get; set; } = string.Empty;
    /// <summary>Optional bearer credential used only for the saved Claude gateway.</summary>
    public string ClaudeGatewayBearerToken { get; set; } = string.Empty;
    /// <summary>Gateway credential format: bearer or api-key. Existing settings default to bearer.</summary>
    public string CodexGatewayAuthMode { get; set; } = "bearer";
    /// <summary>HTTP header receiving the raw Codex gateway API key.</summary>
    public string CodexGatewayApiKeyHeader { get; set; } = "api-key";
    /// <summary>Gateway credential format: bearer or api-key.</summary>
    public string ClaudeGatewayAuthMode { get; set; } = "bearer";
    /// <summary>HTTP header receiving the raw Claude gateway API key.</summary>
    public string ClaudeGatewayApiKeyHeader { get; set; } = "api-key";
    /// <summary>Optional enterprise API base URL for OpenCode's Z.AI and xAI providers.</summary>
    public string OpenCodeEnterpriseNetworkProxy { get; set; } = string.Empty;
    /// <summary>Optional enterprise API base URL for native Grok.</summary>
    public string GrokEnterpriseNetworkProxy { get; set; } = string.Empty;
    /// <summary>Optional Gemini API key used when launching Antigravity (agy).</summary>
    public string AntigravityApiKey { get; set; } = string.Empty;
    // ---- Token saver: on/off per LLM is the whole user-facing surface (2026-07-18). ----
    // When a provider's saver is on (and that provider's proxy is on), the pipeline runs
    // CompressionCatalog.DefaultSelection — the curated safe set. The per-stage picker is gone.
    //
    // ClaudeTokenSaverEnabled keeps its legacy name because it is settings.json wire format: it
    // used to be the master kill switch for every provider. It is now the Claude toggle AND the
    // inherited default for the two nullable per-provider toggles below, so a pre-split file whose
    // owner had turned the master off stays entirely off until they choose otherwise. null on the
    // other two = key absent (pre-split file) → inherit; the settings route writes explicit
    // values, which severs the inheritance from then on.
    public bool ClaudeTokenSaverEnabled { get; set; } = true;
    public bool? CodexTokenSaverEnabled { get; set; }
    public bool? OpenCodeTokenSaverEnabled { get; set; }
    public bool? GrokTokenSaverEnabled { get; set; }

    // Retired setting, retained for older settings.json files and writers. Git Guard always
    // removes attribution trailers; neither the hook nor the settings API reads this value.
    public bool RemoveCoAuthorTrailers { get; set; } = true;

    // Hand-edit escape hatch, deliberately not exposed in any UI: a non-null list of stage/scope
    // ids from CompressionCatalog replaces the curated set wholesale, so a misbehaving stage can
    // be bisected on live traffic without turning the whole saver off. null (the only value the
    // product itself writes) = curated defaults; [] = saver on but a no-op. Unknown ids are
    // ignored. Changing it mid-session busts the provider prompt cache once, by design.
    //
    // Deliberately NOT the old TokenSaverStages key: the retired stage picker persisted that key
    // on every save, and honoring it would freeze early adopters on whatever selection the picker
    // last wrote — silently exempting them from the curated set. The rename is the one-time
    // reset. The old key is ignored on read and dropped on the next save. Other unknown keys
    // are retained as extension data so this version cannot discard future settings.
    public List<string>? TokenSaverStageOverride { get; set; }

    // TokenSaverCaptureEnabled (2026-07-15 → 2026-09-17) is gone: the per-tool_result capture
    // table was retired, and the always-on exchange log (proxy_exchanges.db) holds the same
    // bytes. A settings.json that still carries the key is read fine; it is dropped on next save.
    public string PinHash { get; set; } = string.Empty;
    public string PinSalt { get; set; } = string.Empty;
}

public static class Config
{
    // Production always uses the normal application settings file. The internal file component
    // accepts a path so automated tests can exercise the same transaction with disposable files;
    // it does not add a runtime flag or alternate application data directory.
    internal static SettingsFile Store { get; } = new(
        Path.Combine(PathConstants.GetInstallDirPath(), PathConstants.SETTINGS_FILENAME));

    public static string SettingsDirectory => Store.DirectoryPath;

    public static Settings Load() => Store.Load();

    /// <summary>
    /// Saves a complete settings snapshot. Application read/modify/write operations must hold
    /// AcquireWriteLock from before LoadFresh through this save to preserve other roots' edits.
    /// </summary>
    public static void Save(Settings settings) => Store.Save(settings);

    public static void Reload() => Store.LoadFresh();

    /// <summary>Re-reads the shared settings file instead of the process's cached snapshot.</summary>
    public static Settings LoadFresh() => Store.LoadFresh();

    // Synchronous, thread-affine and reentrant. All writers use the same in-process then OS
    // lock order; never await while holding this lease.
    internal static IDisposable AcquireWriteLock() => Store.AcquireWriteLock();
}
