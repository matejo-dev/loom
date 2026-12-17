namespace Loom.Host;

/// <summary>
/// The credential every request to the daemon must present, after <see cref="HostAndOriginMiddleware"/> has checked where it
/// comes from: the one the chosen endpoint is marked with (<see cref="LocalCredentialMetadata"/>). <see cref="LocalCredential.Token"/> is the local API token as bearer;
/// <see cref="LocalCredential.TokenOrPanelSession"/> also takes the panel's session cookie;
/// <see cref="LocalCredential.None"/> takes anything. An endpoint with no marking, a request that matches no endpoint and a
/// method its route does not take all ask for the token. Anything else is 401, before any handler.
/// </summary>
/// <remarks>
/// It reads the endpoint routing chose, never the path: a <see cref="WebApplication"/> routes before its first middleware,
/// so a route mapped anywhere, its path spelled in any case, is covered by its marking or by the token.
/// </remarks>
public sealed class LocalAccessMiddleware(RequestDelegate next, PanelSession session)
{
    private const string BearerPrefix = "Bearer ";

    public Task InvokeAsync(HttpContext context)
    {
        // The last marking is the endpoint's own when it has one, its group's otherwise.
        var credential = context.GetEndpoint()?.Metadata.GetMetadata<LocalCredentialMetadata>()?.Credential ?? LocalCredential.Token;
        if (credential == LocalCredential.None
            || HasToken(context.Request)
            || (credential == LocalCredential.TokenOrPanelSession && session.IsOpen(context.Request)))
        {
            return next(context);
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }

    private bool HasToken(HttpRequest request)
    {
        var authorization = request.Headers.Authorization.ToString();
        return authorization.StartsWith(BearerPrefix, StringComparison.Ordinal) && session.IsToken(authorization[BearerPrefix.Length..]);
    }
}

/// <summary>The local API token as a service, so that the middleware does not read the secrets file.</summary>
public sealed record LocalApiTokenHolder(string Value);
