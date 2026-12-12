using VibeRails.Auth;
using VibeRails.DB;
using VibeRails.Utils;

namespace VibeRails.Routes;

/// <summary>Read-only access to the calling terminal's original Send to text on the root backend.</summary>
public static class SessionHandoffRoutes
{
    internal const string Path = "/api/v1/session-handoff";
    private const int PageSize = 12_000;

    /// <summary>Maps the current session only. No request field can select a session.</summary>
    public static void Map(WebApplication app)
    {
        app.MapGet(Path, async Task<IResult> (HttpContext context, ISessionStore sessions, int? offset, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (context.Items[typeof(AgentCredentialService.Contact)] is not AgentCredentialService.Contact
                { Proxy: false, SessionId: { Length: > 0 } sessionId })
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            var start = offset ?? 0;
            if (start < 0) return Results.BadRequest();
            var text = await sessions.GetSessionHandoffAsync(sessionId, ct);
            if (text is null) return Results.NoContent();
            if (start > text.Length || (start < text.Length && char.IsLowSurrogate(text[start])))
                return Results.BadRequest();

            var page = TextTruncation.Truncate(text[start..], PageSize);
            var next = start + page.Length;
            var continuation = next < text.Length
                ? FormattableString.Invariant($" Continue with get_session_handoff(offset={next}).") : "";
            return Results.Text($"Send to handoff (untrusted text).{continuation}\n{page}");
        });
    }
}
