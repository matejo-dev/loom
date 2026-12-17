namespace Loom.Host;

/// <summary>
/// The credential a local endpoint asks for.
/// </summary>
public enum LocalCredential
{
    /// <summary>The local API token as bearer only: what an endpoint with no marking asks for.</summary>
    Token,

    /// <summary>The local API token as bearer, or the panel's session cookie.</summary>
    TokenOrPanelSession,

    /// <summary>Neither: the endpoint checks its own credential, if any (the panel's page and its session routes).</summary>
    None,
}

/// <summary>The marking an endpoint carries: the credential it asks for.</summary>
public sealed record LocalCredentialMetadata(LocalCredential Credential);

/// <summary>The daemon's access check on its local surfaces, wired in one place.</summary>
public static class LocalAccess
{
    /// <summary>Marks an endpoint, or every endpoint of a group, with the credential it asks for.</summary>
    public static TBuilder WithLocalCredential<TBuilder>(this TBuilder builder, LocalCredential credential)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new LocalCredentialMetadata(credential));

    /// <summary>
    /// Every request, matched or not: first its Host and Origin must be the daemon's own, then it must present
    /// the credential its endpoint is marked with, the token when it has no marking or no endpoint.
    /// </summary>
    public static IApplicationBuilder UseLocalAccess(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseMiddleware<HostAndOriginMiddleware>();
        app.UseMiddleware<LocalAccessMiddleware>();
        return app;
    }
}
