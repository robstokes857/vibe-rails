using VibeRails.Auth;
using VibeRails.Utils;

namespace VibeRails.Services;

/// <summary>
/// Single source of truth for whether remote access is fully configured and ready.
/// Also owns PIN set/verify/clear operations.
/// </summary>
public static class RemoteConfig
{
    // Shared with presence proofs. This is a transport/work bound, not a strength policy;
    // setup/change strength is deliberately enforced only by the frontend.
    internal const int MaxCredentialLength = 128;

    internal static bool IsCredentialWithinBounds([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? credential) =>
        credential is { Length: > 0 and <= MaxCredentialLength };

    /// <summary>
    /// A new credential must also contain a non-whitespace character: <see cref="Hasher.Hash"/>
    /// rejects whitespace-only input, so it has to be refused before a presence proof is spent.
    /// Surrounding whitespace is kept and verified exactly; this is not a strength rule.
    /// </summary>
    internal static bool IsSettableCredential([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? credential) =>
        IsCredentialWithinBounds(credential) && !string.IsNullOrWhiteSpace(credential);

    /// <summary>
    /// The one definition of "a password or PIN is set". The status route, the presence challenge
    /// and its verification must agree, or a damaged settings file can lock the user out of both
    /// setting and clearing the credential.
    /// </summary>
    internal static bool HasCredential(Settings settings) =>
        !string.IsNullOrWhiteSpace(settings.PinHash) && !string.IsNullOrWhiteSpace(settings.PinSalt);

    /// <summary>
    /// True when Remote Access is on, an API key is configured and a PIN is set, both in this
    /// process and in the saved settings. Use this everywhere instead of inline checks.
    /// <para>
    /// The saved settings decide: the switch, the key and the PIN are changed in one root backend,
    /// and every terminal tab is its own process, which used to keep sharing its terminal after
    /// Remote Access was turned off (VIBE-316). Turning it off anywhere is seen on the next call.
    /// This process's own switch and key (<c>SavedAccountFollower</c> keeps them on the saved
    /// ones within seconds) are asked first, so a host that never applied the saved settings,
    /// such as a test host, never reads the settings file here. Cheap enough for every remote
    /// frame: the file is parsed again only after it changed.
    /// </para>
    /// </summary>
    public static bool IsEnabled =>
        ParserConfigs.GetRemoteAccess()
        && !string.IsNullOrWhiteSpace(ParserConfigs.GetApiKey())
        && Saved(Config.Store).Enabled;

    // A settings read failure must leave the terminal usable locally and closed to remote viewers.
    internal static bool SafeIsRemoteEnabled(Func<bool> isRemoteEnabled)
    {
        try { return isRemoteEnabled(); }
        catch (Exception ex)
        {
            Serilog.Log.Warning("[Remote] Could not read the Remote Access settings ({ExceptionType})", ex.GetType().Name);
            return false;
        }
    }

    public static bool IsPinConfigured => Saved(Config.Store).HasCredential;

    /// <summary>The definition behind <see cref="IsEnabled"/>, for one settings snapshot.</summary>
    internal static bool IsEnabledFor(Settings settings) => SavedRemoteState.Of(settings).Enabled;

    /// <summary>
    /// Raised when this process finds that the saved settings no longer allow remote terminals:
    /// Remote Access turned off, the API key removed or the PIN cleared, here or in another
    /// VibeRails process (VIBE-316). Relay sockets opened before then close.
    /// </summary>
    public static event Action? RemoteAccessEnded;

    /// <summary>
    /// Makes this process follow the saved Remote Access settings. <c>SavedAccountFollower</c> calls
    /// it in every VibeRails process, tab children included, each time the settings file changed.
    /// </summary>
    internal static void ApplySaved(Settings saved)
    {
        ParserConfigs.SetRemoteAccess(saved.RemoteAccess);
        if (IsEnabledFor(saved))
            return;
        try { RemoteAccessEnded?.Invoke(); }
        catch (Exception ex)
        {
            // Remote access is already off for every new frame; a failing subscriber cannot undo that.
            Serilog.Log.Warning("[Remote] A remote-access subscriber failed ({ExceptionType})", ex.GetType().Name);
        }
    }

    internal readonly record struct SavedRemoteState(bool RemoteAccess, bool HasApiKey, bool HasCredential)
    {
        public bool Enabled => RemoteAccess && HasApiKey && HasCredential;

        public static SavedRemoteState Of(Settings settings) =>
            new(settings.RemoteAccess, !string.IsNullOrWhiteSpace(settings.ApiKey), RemoteConfig.HasCredential(settings));
    }

    private static readonly Lock s_savedGate = new();
    private static SettingsFile? s_savedStore;
    private static (DateTime WriteTimeUtc, long Length)? s_savedStamp;
    private static SavedRemoteState s_saved;

    /// <summary>
    /// The saved remote settings. A file stat per call; the file is read under the settings lock
    /// only when it was replaced since the last read. Every save renames a new file into place.
    /// </summary>
    internal static SavedRemoteState Saved(SettingsFile store)
    {
        // Taken before the read: a save that lands during it changes the stamp, so the next call
        // reads again instead of keeping the older answer.
        var stamp = store.Stamp();
        lock (s_savedGate)
        {
            if (stamp is not null && ReferenceEquals(store, s_savedStore) && stamp == s_savedStamp)
                return s_saved;
        }

        var state = SavedRemoteState.Of(store.LoadFresh());
        lock (s_savedGate)
        {
            s_savedStore = store;
            s_savedStamp = stamp;
            s_saved = state;
        }
        return state;
    }

    public static bool VerifyPin(string input) => VerifyPin(input, Config.Store);

    internal static bool VerifyPin(string input, SettingsFile store)
    {
        if (!IsCredentialWithinBounds(input)) return false;
        var s = store.LoadFresh();
        if (!HasCredential(s))
            return false;

        return Hasher.Verify(input, s.PinSalt, s.PinHash);
    }

    public static void SetPin(string pin) => SetPin(pin, Config.Store);

    internal static void SetPin(string pin, SettingsFile store)
    {
        var (salt, hash) = Hasher.Hash(pin);
        using var lease = store.AcquireWriteLock();
        var s = store.LoadFresh();
        s.PinSalt = salt;
        s.PinHash = hash;
        store.Save(s);
        // Set at the desktop behind its presence check: remote guesses start over (VIBE-316).
        global::VibeRails.Services.Terminal.RemotePinLockout.Shared.Reset();
    }

    public static void ClearPin() => ClearPin(Config.Store);

    internal static void ClearPin(SettingsFile store)
    {
        using var lease = store.AcquireWriteLock();
        var s = store.LoadFresh();
        s.PinHash = string.Empty;
        s.PinSalt = string.Empty;
        store.Save(s);
        global::VibeRails.Services.Terminal.RemotePinLockout.Shared.Reset();
    }
}
