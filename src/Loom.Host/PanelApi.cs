using System.Text.Json;
using Microsoft.Net.Http.Headers;

namespace Loom.Host;

/// <summary>
/// The panel: a page of plain HTML and JavaScript embedded in the daemon and
/// served at <c>/</c> and <c>/panel/*</c>, a second client of the tray API, and the two routes of its session. The page
/// carries no data, so it needs no credential; everything it shows comes from the tray API, which does.
/// </summary>
public static class PanelApi
{
    /// <summary>The path the page's files and its session are under.</summary>
    public const string Prefix = "/panel";

    /// <summary>Where an opener sends the browser with its code.</summary>
    public const string LoginPath = Prefix + "/login";

    // The page loads nothing outside the daemon, runs no inline script or style, and is never framed. An image it shows is
    // the daemon's, or one pasted into the box, drawn from the page's own blob before it is sent.
    private const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' blob:; connect-src 'self'; "
        + "object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    // The page's files, each with its content type: nothing else is served from the embedded resources.
    private static readonly Dictionary<string, string> Files = new(StringComparer.Ordinal)
    {
        ["index.html"] = "text/html; charset=utf-8",
        ["panel.js"] = "text/javascript; charset=utf-8",
        ["panel.css"] = "text/css; charset=utf-8",
        ["settings.js"] = "text/javascript; charset=utf-8",
        ["settings.css"] = "text/css; charset=utf-8",
        ["people.js"] = "text/javascript; charset=utf-8",
        ["transcript.js"] = "text/javascript; charset=utf-8",
        ["transcript-file.js"] = "text/javascript; charset=utf-8",
        ["meetings.js"] = "text/javascript; charset=utf-8",
        ["suggestions.js"] = "text/javascript; charset=utf-8",
    };

    /// <summary>
    /// Maps <c>GET /</c> and <c>GET /panel/{file}</c> (the page's files, 404 for any other name);
    /// <c>POST /panel/session</c> with <c>{"token": "..."}</c> (204 and the cookie when it is the local API token, 401
    /// otherwise); <c>DELETE /panel/session</c> (204, the cookie cleared); <c>GET /panel/login?code=…</c> (a redirect to
    /// <c>/</c>, with the cookie when the code is one the daemon gave, unused and not expired).
    /// </summary>
    public static void MapPanel(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // The only endpoints that ask for no credential: the page, and its session's routes,
        // which check their own (the token in the body, the opener's code) or only clear the cookie.
        endpoints.MapGet("/", (HttpContext context) => Serve(context, "index.html")).WithLocalCredential(LocalCredential.None);
        endpoints.MapGet(Prefix + "/{file}", (string file, HttpContext context) => Serve(context, file)).WithLocalCredential(LocalCredential.None);

        endpoints.MapPost(Prefix + "/session", async (HttpContext context, PanelSession session, CancellationToken cancellationToken) =>
        {
            SessionRequest? body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<SessionRequest>(LoomJson.Options, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            if (!session.IsToken(body?.Token))
            {
                return Results.Problem(detail: "This is not loom's local API token.", statusCode: StatusCodes.Status401Unauthorized);
            }

            session.Open(context.Response);
            return Results.NoContent();
        }).WithLocalCredential(LocalCredential.None);

        // The code is the credential here; the page is where the browser goes, signed in or not, and the code is spent.
        endpoints.MapGet(LoginPath, (HttpContext context, PanelCodes codes, PanelSession session) =>
        {
            if (codes.TryRedeem(context.Request.Query["code"].ToString()))
            {
                session.Open(context.Response);
            }

            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            return Results.Redirect("/");
        }).WithLocalCredential(LocalCredential.None);

        endpoints.MapDelete(Prefix + "/session", (HttpContext context) =>
        {
            PanelSession.Close(context.Response);
            return Results.NoContent();
        }).WithLocalCredential(LocalCredential.None);
    }

    private static IResult Serve(HttpContext context, string file)
    {
        if (!Files.TryGetValue(file, out var contentType)
            || typeof(PanelApi).Assembly.GetManifestResourceStream("Loom.Host.Panel." + file) is not { } stream)
        {
            return Results.NotFound();
        }

        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers[HeaderNames.ContentSecurityPolicy] = ContentSecurityPolicy;
        headers[HeaderNames.XContentTypeOptions] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        return Results.Stream(stream, contentType);
    }
}

/// <summary>What the page sends to open a session: the local API token the user entered.</summary>
public sealed record SessionRequest(string? Token);
