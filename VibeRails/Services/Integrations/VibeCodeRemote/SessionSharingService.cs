using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VibeRails.DB;
using VibeRails.Utils;

namespace VibeRails.Services.Integrations.VibeCodeRemote;

/// <summary>Access is "public" (default) or "email"; Emails lists who may open an email-restricted link.</summary>
public sealed record CreateSessionShareRequest(string DisplayName, string? Access = null, IReadOnlyList<string>? Emails = null);
/// <summary>Status "pro_required" carries Feature "session_sharing": the plan, not the account key, refused the link.</summary>
public sealed record SessionShareResponse(bool Success, string Status, string Message,
    string? Url = null, string? DisplayName = null, DateTimeOffset? ExpiresUtc = null,
    int? HttpStatus = null, string? Access = null, IReadOnlyList<string>? Recipients = null, string? Feature = null);
internal sealed record RemoteSessionShareRequest(Guid SessionId, string DisplayName, string? Access = null, IReadOnlyList<string>? Emails = null);
internal sealed record RemoteSessionShareResponse(Guid SessionId, string Key, string SharePath,
    DateTimeOffset ExpiresUtc, bool? UploadRequired, string? Access = null, IReadOnlyList<string>? Recipients = null);
internal sealed record RemoteSessionShareError(string? Code, string? Feature = null, string? Payer = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CreateSessionShareRequest))]
[JsonSerializable(typeof(SessionShareResponse))]
[JsonSerializable(typeof(RemoteSessionShareRequest))]
[JsonSerializable(typeof(RemoteSessionShareResponse))]
[JsonSerializable(typeof(RemoteSessionShareError))]
[JsonSerializable(typeof(ShareCapabilitiesResponse))]
internal partial class SessionSharingJsonContext : JsonSerializerContext;

/// <summary>Creates sharing capabilities at the pinned export origin and persists their upload intent.</summary>
public sealed class SessionSharingService(HttpClient client, ISessionStore sessions, ISessionArchiveReader archives,
    IAccountEntitlements? entitlements = null, HostedAccountKeys? accounts = null)
{
    public const string ProRequiredMessage = "Session sharing needs Vibe Rails Pro. Upgrade to create links; existing links work again once Pro is active.";
    /// <summary>Where the plan is changed for this feature; built from the pinned sharing origin, never from a response.</summary>
    public static string UpgradeUrl => Endpoint.GetLeftPart(UriPartial.Authority) + AccountEntitlementsClient.BillingPath + "?feature=session-sharing";
    private static readonly SemaphoreSlim CreationGate = new(1, 1);
    internal static readonly Uri Endpoint = new(DataExportEndpointConfiguration.ExportUri, "/api/v1/session-sharing-links");
    internal static readonly Uri CapabilitiesEndpoint = new(DataExportEndpointConfiguration.ExportUri, "/api/v1/session-sharing-links/capabilities");
    private const string NoListedPeopleSupport = "The sharing server does not support links for listed people yet, so no link was created. Ask the server administrator to deploy the sharing update, or share with anyone who has the link.";
    internal static HttpMessageHandler CreateHandler() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };

    internal static string KeyFingerprint(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public Task<SessionShareResponse> CreateAsync(Guid sessionId, string? displayName, CancellationToken ct)
        => CreateAsync(sessionId, displayName, null, null, ct);

    public async Task<SessionShareResponse> CreateAsync(Guid sessionId, string? displayName, string? access, IReadOnlyList<string>? emails, CancellationToken ct)
    {
        var name = displayName?.Trim();
        if (sessionId == Guid.Empty || string.IsNullOrEmpty(name) || name.Length > 160)
            return Failure("invalid_request", "Enter a link name of 1 to 160 characters.");
        if (!ShareAudience.TryNormalize(access, emails, out var mode, out var addresses, out var audienceError))
            return Failure("invalid_request", audienceError);
        var session = await sessions.GetSessionByIdAsync(sessionId.ToString("D"), ct);
        if (session is null) return Failure("not_found", "This session recording was not found.");
        var apiKey = ParserConfigs.GetApiKey();
        if (string.IsNullOrWhiteSpace(apiKey)) return Failure("no_api_key", "Sign in to your VibeRails account before sharing.");
        if (!await CreationGate.WaitAsync(0, ct)) return Failure("busy", "Another sharing link is being created. Try again shortly.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            // Ask the server whether it can restrict links before creating one. A server without the
            // sharing update ignores unknown request fields and would create a public link, which can
            // expose an already uploaded recording to anyone. Asked first, it creates nothing.
            if (mode == ShareAudience.Email && await UnsupportedAsync(apiKey, deadline.Token) is { } unsupported)
                return unsupported;
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
            request.Headers.Add("X-Api-Key", apiKey);
            var listed = mode == ShareAudience.Email ? addresses : null;
            request.Content = JsonContent.Create(new RemoteSessionShareRequest(sessionId, name, mode, listed),
                SessionSharingJsonContext.Default.RemoteSessionShareRequest);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode != HttpStatusCode.Created)
                return await ServerFailureAsync(response, deadline.Token);
            var bytes = await ReadBoundedAsync(await response.Content.ReadAsStreamAsync(deadline.Token), 16 * 1024, deadline.Token);
            var remote = JsonSerializer.Deserialize(bytes, SessionSharingJsonContext.Default.RemoteSessionShareResponse);
            if (remote is null || remote.SessionId != sessionId || remote.Key is not { Length: 64 }
                || remote.Key.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                || remote.SharePath != "/shared/session?key=" + remote.Key || remote.UploadRequired is null
                || remote.ExpiresUtc <= DateTimeOffset.UtcNow || remote.ExpiresUtc > DateTimeOffset.UtcNow.AddDays(32))
                return Failure("invalid_response", "The sharing server returned an invalid response.");
            // The server confirmed listed-people support above, so a link that does not carry the
            // requested audience is an invalid answer. It exists; never present it as restricted,
            // and never upload the recording for it.
            if (!ShareAudience.Confirms(mode, remote.Access) || (mode == ShareAudience.Email && !ShareAudience.SamePeople(addresses, remote.Recipients)))
                return Failure("invalid_response", $"The sharing server did not confirm the listed people for this link, so it was not confirmed and nothing was queued for it. Check Sharing links on viberails.ai, revoke the link named \"{name}\", and contact the server administrator.");

            // Capture the key actually used for creation. A later settings/account change must
            // not retarget this request, including while this HTTP response is in flight.
            if (remote.UploadRequired.Value && !await archives.QueueSessionShareUploadAsync(
                session.Id, KeyFingerprint(apiKey), DateTime.UtcNow, ct))
                return Failure("not_found", "This session recording was removed before its upload could be queued.");
            // The same account linked again meanwhile uploads the session (the request follows the
            // account, VIBE-377); only a switch to another account leaves it waiting.
            var current = ParserConfigs.GetApiKey();
            var changed = !string.Equals(apiKey, current, StringComparison.Ordinal)
                && !(accounts is not null && !string.IsNullOrWhiteSpace(current)
                    && accounts.SameAccount(KeyFingerprint(apiKey), KeyFingerprint(current)));
            var status = !remote.UploadRequired.Value ? "ready" : changed ? "account_changed" : "pending_upload";
            var message = status switch
            {
                "ready" => "Your replay is ready to share.",
                "account_changed" => "Link created. Switch back to the account used to create it so the session can upload.",
                _ when session.EndedUTC is not null => "Your session is at the front of the upload queue. Keep VibeRails open until it uploads.",
                _ => "Available after the session ends and uploads. Keep VibeRails open to finish the upload."
            };
            return new(true, status, message, Endpoint.GetLeftPart(UriPartial.Authority) + remote.SharePath, name, remote.ExpiresUtc,
                null, mode, listed);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return Failure("timeout", "viberails.ai did not respond in time. Check Sharing links before trying again; the link may already have been created."); }
        catch (HttpRequestException ex)
        {
            return Failure("network_error", ex.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "Could not find viberails.ai. Check your internet connection and DNS settings.",
                HttpRequestError.SecureConnectionError => "Could not establish a secure connection to viberails.ai. Check your device clock and network, or contact the server administrator.",
                _ => "Could not connect to viberails.ai. Check your internet connection and try again."
            });
        }
        catch (InvalidDataException)
        { return Failure("invalid_response", "The sharing server returned a response larger than expected. Contact the server administrator."); }
        catch (JsonException)
        { return Failure("invalid_response", "The sharing server returned an unreadable response. Check that the server and client are up to date."); }
        catch (IOException)
        { return Failure("network_error", "The connection to viberails.ai was interrupted. Check Sharing links before trying again; the link may already have been created."); }
        finally { CreationGate.Release(); }
    }

    /// <summary>The failure to report when the server cannot restrict links to listed people, or null when it can.</summary>
    private async Task<SessionShareResponse?> UnsupportedAsync(string apiKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CapabilitiesEndpoint);
        request.Headers.Add("X-Api-Key", apiKey);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
            return Failure("server_update_required", NoListedPeopleSupport, (int)response.StatusCode);
        if (response.StatusCode != HttpStatusCode.OK) return await ServerFailureAsync(response, ct);
        var bytes = await ReadBoundedAsync(await response.Content.ReadAsStreamAsync(ct), 16 * 1024, ct);
        var capabilities = JsonSerializer.Deserialize(bytes, SessionSharingJsonContext.Default.ShareCapabilitiesResponse);
        return ShareAudience.Supports(capabilities) ? null : Failure("server_update_required", NoListedPeopleSupport);
    }

    private async Task<SessionShareResponse> ServerFailureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        RemoteSessionShareError? error = null;
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
            || mediaType?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                var bytes = await ReadBoundedAsync(await response.Content.ReadAsStreamAsync(ct), 16 * 1024, ct);
                error = JsonSerializer.Deserialize(bytes, SessionSharingJsonContext.Default.RemoteSessionShareError);
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException)
            {
                // Keep the HTTP status useful even when an error page is malformed or too large.
            }
        }

        // Only known codes select our own messages. Never display remote error prose, SQL,
        // redirect locations, response headers, or exception messages that might contain keys.
        var code = error?.Code;
        if (status >= 500 && code == "schema_update_required")
            return Failure("schema_update_required", "The sharing server needs a database update. Ask the server administrator to apply the pending migrations.", status);
        // The plan's typed denial (header and/or body code) is not a key problem: say so, and let
        // background sharing work stop at once when this account is the one that pays.
        if (response.StatusCode == HttpStatusCode.Forbidden
            && ProDenial.From(ProDenial.HasHeader(response), code, error?.Feature, error?.Payer, ProFeatures.SessionSharing) is { } denial)
        {
            if (denial.AccountPays) entitlements?.NoteDenied(denial.Feature, ProDenial.RequestKey(response));
            return new(false, ProDenial.Code, ProRequiredMessage, HttpStatus: status, Feature: ProFeatures.SessionSharing);
        }
        return response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => Failure("invalid_api_key", code switch
            {
                "api_key_expired" => "Your VibeRails account key has expired. Sign in again before sharing.",
                "api_key_revoked" => "Your VibeRails account key has been revoked. Sign in again before sharing.",
                _ => "viberails.ai rejected your account key. Sign in again before sharing."
            }, status),
            HttpStatusCode.Forbidden => Failure("permission_denied", "Your account key does not allow session sharing. Sign in with a key that includes Sessions access.", status),
            HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented =>
                Failure("server_update_required", $"Session sharing is not available on the deployed server (HTTP {status}). Ask the server administrator to deploy the sharing update.", status),
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity =>
                Failure("invalid_request", $"The sharing server rejected the session, link name or listed people (HTTP {status}). Up to {ShareAudience.RecipientLimit} people can be listed per session across its links. Refresh the terminal and try again.", status),
            HttpStatusCode.TooManyRequests => Failure("rate_limited", "Too many sharing requests. Try again in a minute.", status),
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout =>
                Failure("server_unavailable", $"viberails.ai is temporarily unavailable (HTTP {status}). Try again shortly, or contact the server administrator if it continues.", status),
            _ when status is >= 300 and < 400 => Failure("unexpected_redirect", $"The sharing server returned an unexpected redirect (HTTP {status}). Ask the server administrator to check the deployment.", status),
            _ => Failure("server_error", $"viberails.ai could not create the sharing link (HTTP {status}). Ask the server administrator to check the server logs and pending database migrations.", status)
        };
    }

    // Bounds decoded bytes even for a chunked response; never read or echo remote error prose.
    internal static async Task<byte[]> ReadBoundedAsync(Stream stream, int limit, CancellationToken ct)
    {
        using var result = new MemoryStream();
        var buffer = new byte[Math.Min(limit + 1, 4096)];
        while (true)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, limit + 1 - (int)result.Length)), ct);
            if (count == 0) return result.ToArray();
            result.Write(buffer, 0, count);
            if (result.Length > limit) throw new InvalidDataException("Sharing payload exceeds its limit.");
        }
    }

    private static SessionShareResponse Failure(string status, string message, int? httpStatus = null)
        => new(false, status, message, HttpStatus: httpStatus);
}
