using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Loom.Host;
using Loom.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The daemon's access check tied to its endpoints, not to the shape of their paths:
/// every endpoint asks for the local API token, or for the token or the panel's cookie,
/// unless it is marked as asking for neither, and a request that matches no endpoint is refused as an endpoint with no
/// marking. The first half runs on the in-memory daemon and walks every endpoint it maps; the second on an application
/// wired with the daemon's access check alone, to which the test adds routes outside <c>/mcp</c> and <c>/tray</c>, as a
/// new surface would be.
/// </summary>
public sealed class LocalAccessScenarios : IDisposable
{
    private const string Token = "the-local-api-token";
    private const string Id = "3f2c9a4e-0d7b-4c1e-9a55-6b1e2f7c8d90";

    // The endpoints that ask for no credential today, by method and route: the panel's page, which carries no data, and its
    // session's routes, which check their own credential (the token in the body, the opener's code) or clear the cookie.
    private static readonly string[] OpenEndpoints =
    [
        "GET /",
        "GET /panel/{file}",
        "POST /panel/session",
        "DELETE /panel/session",
        "GET /panel/login",
    ];

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task Every_endpoint_the_daemon_maps_asks_for_a_credential_unless_it_is_one_of_the_panels_open_endpoints()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var anonymous = daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        List<string> answered = [];

        foreach (var (key, path, method) in EndpointsOf(daemon.Services))
        {
            if (OpenEndpoints.Contains(key, StringComparer.Ordinal))
            {
                continue;
            }

            using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
            if (method is not ("GET" or "HEAD" or "DELETE"))
            {
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            }

            using var response = await anonymous.SendAsync(request, TestContext.Current.CancellationToken);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                answered.Add($"{key} answered {(int)response.StatusCode} without a credential");
            }
        }

        Assert.Empty(answered);
        Assert.Contains(EndpointsOf(daemon.Services), endpoint => endpoint.Key == "POST /mcp");
        Assert.Contains(EndpointsOf(daemon.Services), endpoint => endpoint.Key == "POST /tray/shutdown");
    }

    [Fact]
    public void The_open_endpoints_listed_are_endpoints_the_daemon_maps()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var mapped = EndpointsOf(daemon.Services).Select(e => e.Key).ToHashSet(StringComparer.Ordinal);

        Assert.All(OpenEndpoints, key => Assert.Contains(key, mapped));
    }

    [Fact]
    public async Task A_path_no_endpoint_matches_asks_for_the_token_before_it_is_found_missing()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var anonymous = daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        using var withToken = daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        withToken.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);

        using var refused = await anonymous.GetAsync(new Uri("/no-such-route", UriKind.Relative), TestContext.Current.CancellationToken);
        using var missing = await withToken.GetAsync(new Uri("/no-such-route", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.NotFound), (refused.StatusCode, missing.StatusCode));
    }

    [Fact]
    public async Task A_route_mapped_with_no_marking_asks_for_the_token_wherever_its_path_is()
    {
        await using var app = await StartAppAsync();
        using var anonymous = app.GetTestClient();

        using var response = await anonymous.GetAsync(new Uri("/elsewhere", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_route_mapped_with_no_marking_refuses_the_panels_cookie()
    {
        await using var app = await StartAppAsync();
        using var panel = WithCookie(app);

        using var response = await panel.GetAsync(new Uri("/elsewhere", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_route_mapped_with_no_marking_answers_with_the_token()
    {
        await using var app = await StartAppAsync();
        using var tray = WithToken(app);

        using var response = await tray.GetAsync(new Uri("/elsewhere", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_group_marked_for_the_panels_session_outside_the_tray_asks_for_a_credential_and_takes_the_cookie_or_the_token()
    {
        await using var app = await StartAppAsync();
        using var anonymous = app.GetTestClient();
        using var panel = WithCookie(app);
        using var tray = WithToken(app);

        using var refused = await anonymous.GetAsync(new Uri("/area/read", UriKind.Relative), TestContext.Current.CancellationToken);
        using var byCookie = await panel.GetAsync(new Uri("/area/read", UriKind.Relative), TestContext.Current.CancellationToken);
        using var byToken = await tray.GetAsync(new Uri("/area/read", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(
            (HttpStatusCode.Unauthorized, HttpStatusCode.OK, HttpStatusCode.OK),
            (refused.StatusCode, byCookie.StatusCode, byToken.StatusCode));
    }

    [Fact]
    public async Task An_endpoint_marked_for_the_token_in_a_group_marked_for_the_panels_session_refuses_the_cookie()
    {
        await using var app = await StartAppAsync();
        using var panel = WithCookie(app);
        using var tray = WithToken(app);

        using var byCookie = await panel.PostAsync(new Uri("/area/stop", UriKind.Relative), null, TestContext.Current.CancellationToken);
        using var byToken = await tray.PostAsync(new Uri("/area/stop", UriKind.Relative), null, TestContext.Current.CancellationToken);

        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.OK), (byCookie.StatusCode, byToken.StatusCode));
    }

    [Fact]
    public async Task A_route_marked_as_asking_for_no_credential_answers_without_one()
    {
        await using var app = await StartAppAsync();
        using var anonymous = app.GetTestClient();

        using var response = await anonymous.GetAsync(new Uri("/open", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_foreign_origin_is_refused_on_a_route_outside_the_tray_even_with_the_token_and_on_an_open_route()
    {
        await using var app = await StartAppAsync();
        using var tray = WithToken(app);
        tray.DefaultRequestHeaders.Add("Origin", "https://evil.example");

        using var marked = await tray.GetAsync(new Uri("/elsewhere", UriKind.Relative), TestContext.Current.CancellationToken);
        using var open = await tray.GetAsync(new Uri("/open", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), (marked.StatusCode, open.StatusCode));
    }

    // Every endpoint the daemon maps, once per method: its key ("METHOD /route/{parameter}") and a path that reaches it.
    private static List<(string Key, string Path, string Method)> EndpointsOf(IServiceProvider services)
    {
        var endpoints = services.GetRequiredService<EndpointDataSource>().Endpoints;
        Assert.All(endpoints, endpoint => Assert.IsType<RouteEndpoint>(endpoint));
        List<(string, string, string)> found = [];
        foreach (var endpoint in endpoints.Cast<RouteEndpoint>())
        {
            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } listed ? listed : ["GET"];
            var route = Render(endpoint.RoutePattern, parameter => "{" + parameter.Name + "}");
            var path = Render(endpoint.RoutePattern, _ => Id);
            found.AddRange(methods.Select(method => (string.Create(CultureInfo.InvariantCulture, $"{method} {route}"), path, method)));
        }

        return found;
    }

    private static string Render(RoutePattern pattern, Func<RoutePatternParameterPart, string> parameter) =>
        "/" + string.Join('/', pattern.PathSegments.Select(segment => string.Concat(segment.Parts.Select(part => part switch
        {
            RoutePatternLiteralPart literal => literal.Content,
            RoutePatternSeparatorPart separator => separator.Content,
            RoutePatternParameterPart named => parameter(named),
            _ => throw new InvalidOperationException($"Unknown route part in {pattern.RawText}."),
        }))));

    // An application wired with the daemon's access check alone: a route with no marking outside /mcp and /tray, a group
    // marked for the panel's session with one endpoint marked for the token, and a route marked as asking for nothing.
    private static async Task<WebApplication> StartAppAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new LocalApiTokenHolder(Token));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<PanelSession>();
        var app = builder.Build();
        app.UseLocalAccess();
        app.MapGet("/elsewhere", () => "reached");
        var area = app.MapGroup("/area").WithLocalCredential(LocalCredential.TokenOrPanelSession);
        area.MapGet("/read", () => "reached");
        area.MapPost("/stop", () => "reached").WithLocalCredential(LocalCredential.Token);
        app.MapGet("/open", () => "reached").WithLocalCredential(LocalCredential.None);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static HttpClient WithToken(WebApplication app)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    // The cookie the daemon would set on POST /panel/session, signed with the application's token.
    private static HttpClient WithCookie(WebApplication app)
    {
        var context = new DefaultHttpContext();
        app.Services.GetRequiredService<PanelSession>().Open(context.Response);
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("Cookie", context.Response.Headers.SetCookie.ToString().Split(';')[0]);
        return client;
    }
}
