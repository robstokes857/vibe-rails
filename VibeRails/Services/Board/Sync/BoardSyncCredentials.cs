namespace VibeRails.Services.Board.Sync;

/// <summary>
/// VIBE-88: the hosted denials that mean the saved key itself is finished, or may not sync Boards,
/// in the desktop's own words. Every "Link account" mints a new key and keys expire (90 days by
/// default), so these are routine: they say to link the account again rather than to check the key.
/// An expired or revoked key never works again, so a board whose stored reason is one of those
/// stops asking every minute until the configured key changes or Sync now is used.
/// </summary>
public static class BoardSyncCredentials
{
    public const string CodeKeyExpired = "api_key_expired";
    public const string CodeKeyRevoked = "api_key_revoked";
    public const string CodeCapabilityRequired = "capability_required";

    public const string ExpiredMessage =
        "Your viberails.ai sign-in has expired. Link your account again in Settings to resume syncing; nothing has been deleted.";
    public const string RevokedMessage =
        "Your viberails.ai API key was revoked. Link your account again in Settings to resume syncing; nothing has been deleted.";
    public const string CapabilityMessage =
        "This viberails.ai API key cannot sync boards. Link your account again in Settings, or use a key with Hosted boards access; nothing has been deleted.";

    /// <summary>True for a code this class has its own wording for.</summary>
    public static bool IsKnown(string? code) => code is CodeKeyExpired or CodeKeyRevoked or CodeCapabilityRequired;

    /// <summary>True when a link's stored reason says its key will never be accepted again.</summary>
    public static bool IsDeadKeyReason(string? lastError) => lastError is ExpiredMessage or RevokedMessage;

    /// <summary>The typed failure for a recognised status and code, or null for anything else.</summary>
    public static BoardSyncClientException? Failure(int status, string? code) => (status, code) switch
    {
        (401, CodeKeyExpired) => new(ExpiredMessage, CodeKeyExpired, 401),
        (401, CodeKeyRevoked) => new(RevokedMessage, CodeKeyRevoked, 401),
        (403, CodeCapabilityRequired) => new(CapabilityMessage, CodeCapabilityRequired, 403),
        _ => null
    };
}
