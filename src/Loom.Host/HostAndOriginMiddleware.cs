namespace Loom.Host;

/// <summary>
/// The first rule of every request to the daemon: its <c>Host</c> must
/// name the daemon's own loopback address (<c>127.0.0.1</c>, <c>localhost</c> or <c>[::1]</c>) and, when it carries a port,
/// the daemon's own; a request carrying an <c>Origin</c> must come from a loopback origin on the daemon's own port. Anything
/// else is refused with 403, before any route or credential is looked at, so that no website reaches the daemon through
/// the user's browser: not by DNS rebinding (a foreign <c>Host</c>), not by a request sent from another site's page.
/// </summary>
/// <remarks>
/// The daemon's own port is the one the connection came in on, so the rule holds whatever port the daemon was given,
/// <c>0</c> included. Claude Code and the tray send no <c>Origin</c>.
/// </remarks>
public sealed class HostAndOriginMiddleware(RequestDelegate next)
{
    private static readonly string[] LoopbackNames = ["127.0.0.1", "localhost", "[::1]"];

    public Task InvokeAsync(HttpContext context)
    {
        var ownPort = context.Connection.LocalPort;
        if (!IsOwnHost(context.Request.Host, ownPort) || !IsOwnOrigin(context.Request.Headers.Origin.ToString(), ownPort))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        return next(context);
    }

    private static bool IsOwnHost(HostString host, int ownPort) =>
        host.HasValue
        && LoopbackNames.Contains(host.Host, StringComparer.OrdinalIgnoreCase)
        && (host.Port is null || host.Port == ownPort);

    // No Origin: not sent from a page of another site. "null" (a sandboxed frame, a file) is not an origin of the daemon.
    private static bool IsOwnOrigin(string origin, int ownPort) =>
        origin.Length == 0
        || (Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttp
            && uri.IsLoopback
            && uri.Port == ownPort
            && uri.AbsolutePath == "/");
}
