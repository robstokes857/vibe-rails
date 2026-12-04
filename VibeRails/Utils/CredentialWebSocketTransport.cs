namespace VibeRails.Utils;

/// <summary>
/// The handshake transport for a WebSocket that carries a viberails.ai credential: the remote
/// terminal relay (<c>X-Api-Key</c>) and the HTTP relay (a credential subprotocol).
/// <para>
/// <see cref="System.Net.WebSockets.ClientWebSocket"/>'s own transport follows a 3xx answer to the
/// handshake and sends the same headers, credential included, to wherever it points. Checked on
/// .NET 11 (VIBE-316): a 302 from the handshake path sent <c>X-Api-Key</c> on to the redirect
/// target. This transport never follows a redirect and keeps no cookies, like every other
/// credential client (<c>CreateNoRedirectHttpMessageHandler</c>); proxies are used as before.
/// A redirected handshake fails with its 3xx status.
/// </para>
/// </summary>
internal static class CredentialWebSocketTransport
{
    /// <summary>
    /// Shared by every credential socket in the process. The handler is never disposed; an
    /// upgraded connection leaves its pool, so sharing it does not tie sockets together.
    /// </summary>
    internal static HttpMessageInvoker Invoker { get; } = new(CreateHandler(), disposeHandler: false);

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    };
}
