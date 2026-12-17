using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Loom.Host;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Opening the panel signed in: the opener asks <c>POST /tray/panel-code</c> with the
/// token for a code, valid once and for 60 seconds, and opens <c>/panel/login?code=…</c>, which sets the panel's cookie
/// and sends the browser to <c>/</c>. The opener here is the daemon's own executable run with the verb <c>open</c>, with a
/// seam for the browser; the tray's is in <see cref="TrayClientScenarios"/>. The in-memory daemon listens on
/// <c>http://localhost</c>, port 80 (<see cref="InMemoryLocalPort"/>).
/// </summary>
public sealed class PanelLoginScenarios : IDisposable
{
    private const string Cookie = "loom_panel";

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task A_code_given_for_the_token_signs_the_browser_in_once_and_sends_it_to_the_page()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Bearer(daemon);
        var code = await CodeAsync(tray);
        using var browser = Browser(daemon);

        using var first = await LoginAsync(browser, code);
        using var again = await LoginAsync(browser, code);

        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal("/", first.Headers.Location?.OriginalString);
        Assert.True(first.Headers.CacheControl?.NoStore, "the login's answer is not marked no-store");
        var setCookie = Assert.Single(first.Headers.GetValues("Set-Cookie"));
        var attributes = setCookie.Split(';', StringSplitOptions.TrimEntries).Skip(1).Select(a => a.ToLowerInvariant()).ToList();
        Assert.StartsWith(Cookie + "=", setCookie, StringComparison.Ordinal);
        Assert.Contains("httponly", attributes);
        Assert.Contains("samesite=strict", attributes);
        using (var panel = WithCookie(daemon, setCookie.Split(';')[0]))
        using (var flyout = await panel.GetAsync(new Uri("/tray/flyout", UriKind.Relative), TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.NoContent, flyout.StatusCode);
        }

        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.Equal("/", again.Headers.Location?.OriginalString);
        Assert.False(again.Headers.Contains("Set-Cookie"), "a code used once signed in again");
    }

    [Fact]
    public async Task Each_code_is_new_random_and_never_the_token()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Bearer(daemon);

        var codes = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            codes.Add(await CodeAsync(tray));
        }

        Assert.Equal(codes.Count, codes.Distinct(StringComparer.Ordinal).Count());
        Assert.All(codes, c => Assert.True(c.Length >= 32, $"the code {c} is too short to be unguessable"));
        Assert.All(codes, c => Assert.DoesNotContain(daemon.Token, c, StringComparison.Ordinal));
        Assert.All(codes, c => Assert.Equal(Uri.EscapeDataString(c), c));
    }

    [Fact]
    public async Task A_code_is_given_for_the_token_only_never_for_the_panels_cookie_a_wrong_token_or_nothing()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var anonymous = Browser(daemon);
        using var wrongToken = Browser(daemon);
        wrongToken.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-the-token");
        using var panel = await SignedInAsync(daemon);

        foreach (var client in new[] { anonymous, wrongToken, panel })
        {
            using var response = await client.PostAsync(new Uri("/tray/panel-code", UriKind.Relative), null, TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [Fact]
    public async Task A_code_signs_in_within_sixty_seconds_of_being_given_and_not_after()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Bearer(daemon);
        using var browser = Browser(daemon);

        var prompt = await CodeAsync(tray);
        daemon.Time.Advance(TimeSpan.FromSeconds(59));
        using var inTime = await LoginAsync(browser, prompt);

        var late = await CodeAsync(tray);
        daemon.Time.Advance(TimeSpan.FromSeconds(61));
        using var tooLate = await LoginAsync(browser, late);

        Assert.True(inTime.Headers.Contains("Set-Cookie"), "a code used after 59 seconds did not sign in");
        Assert.Equal(HttpStatusCode.Redirect, tooLate.StatusCode);
        Assert.Equal("/", tooLate.Headers.Location?.OriginalString);
        Assert.False(tooLate.Headers.Contains("Set-Cookie"), "a code used after 61 seconds signed in");
    }

    [Theory]
    [InlineData("/panel/login?code=not-a-code-the-daemon-gave")]
    [InlineData("/panel/login?code=")]
    [InlineData("/panel/login")]
    public async Task An_unknown_or_missing_code_sends_the_browser_to_the_page_without_a_cookie(string path)
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var browser = Browser(daemon);

        using var response = await browser.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.OriginalString);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task The_codes_live_in_the_daemons_memory_and_die_with_a_restart()
    {
        string code;
        using (var first = new DaemonFactory(_root.Path))
        using (var tray = Bearer(first))
        {
            code = await CodeAsync(tray);
        }

        using var restarted = new DaemonFactory(_root.Path);
        using var browser = Browser(restarted);
        using var response = await LoginAsync(browser, code);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("http://127.0.0.1:47822")]
    [InlineData("null")]
    public async Task A_code_asked_from_another_origin_is_refused_even_with_the_token(string origin)
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Bearer(daemon);
        tray.DefaultRequestHeaders.Add("Origin", origin);

        using var response = await tray.PostAsync(new Uri("/tray/panel-code", UriKind.Relative), null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task The_code_routes_refuse_a_host_that_is_not_the_daemons_and_a_refused_login_leaves_the_code_unused()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var tray = Bearer(daemon);
        using var browser = Browser(daemon);
        var code = await CodeAsync(tray);

        using var asked = await tray.PostAsync(new Uri("http://rebound.example/tray/panel-code"), null, TestContext.Current.CancellationToken);
        using var rebound = await browser.GetAsync(new Uri($"http://rebound.example/panel/login?code={code}"), TestContext.Current.CancellationToken);
        using var own = await LoginAsync(browser, code);

        Assert.Equal(HttpStatusCode.Forbidden, asked.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, rebound.StatusCode);
        Assert.False(rebound.Headers.Contains("Set-Cookie"));
        Assert.True(own.Headers.Contains("Set-Cookie"), "the code refused on a foreign host was spent");
    }

    [Fact]
    public async Task Loom_open_reads_the_port_and_token_as_the_daemon_does_and_opens_the_login_address_which_signs_in()
    {
        using var daemon = new DaemonFactory(_root.Path);
        _ = daemon.Token;
        using var http = Browser(daemon);
        var opened = new List<Uri>();
        using var error = new StringWriter();

        var exit = await new PanelOpener(http, opened.Add).OpenAsync(
            PanelOpener.Configuration([$"--LOOM_CONFIG_DIR={daemon.ConfigDir}", "--Port=80"]), error, TestContext.Current.CancellationToken);

        Assert.True(exit == 0, $"exit {exit}: {error}");
        var address = Assert.Single(opened);
        Assert.Equal("127.0.0.1", address.Host);
        Assert.Equal("/panel/login", address.AbsolutePath);
        Assert.StartsWith("?code=", address.Query, StringComparison.Ordinal);
        Assert.DoesNotContain(daemon.Token, address.OriginalString, StringComparison.Ordinal);
        using var login = await http.GetAsync(address, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.StartsWith(Cookie + "=", Assert.Single(login.Headers.GetValues("Set-Cookie")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Loom_open_reads_the_port_from_loom_json_as_the_daemon_does()
    {
        using var daemon = new DaemonFactory(_root.Path);
        _ = daemon.Token;
        await File.WriteAllTextAsync(Path.Combine(daemon.ConfigDir, "loom.json"), """{ "Port": 80 }""", Encoding.UTF8, TestContext.Current.CancellationToken);
        using var http = Browser(daemon);
        var opened = new List<Uri>();
        using var error = new StringWriter();

        var exit = await new PanelOpener(http, opened.Add).OpenAsync(
            PanelOpener.Configuration([$"--LOOM_CONFIG_DIR={daemon.ConfigDir}"]), error, TestContext.Current.CancellationToken);

        Assert.True(exit == 0, $"exit {exit}: {error}");
        Assert.Equal(80, Assert.Single(opened).Port);
    }

    [Fact]
    public async Task Loom_open_says_loom_is_not_running_and_exits_1_when_nothing_answers_on_the_daemons_port()
    {
        var configDir = Path.Combine(_root.Path, "config");
        Directory.CreateDirectory(configDir);
        await File.WriteAllTextAsync(
            Path.Combine(configDir, "secrets.json"), """{ "LocalApiToken": "a-token-of-a-daemon-that-is-down" }""", Encoding.UTF8, TestContext.Current.CancellationToken);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var opened = new List<Uri>();
        using var error = new StringWriter();

        var exit = await new PanelOpener(http, opened.Add).OpenAsync(
            PanelOpener.Configuration([$"--LOOM_CONFIG_DIR={configDir}", $"--Port={FreePort()}"]), error, TestContext.Current.CancellationToken);

        Assert.Equal(1, exit);
        Assert.Contains("loom is not running", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("a-token-of-a-daemon-that-is-down", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(opened);
    }

    [Fact]
    public async Task Loom_open_says_loom_is_not_running_and_exits_1_when_the_daemon_never_wrote_its_token()
    {
        var configDir = Path.Combine(_root.Path, "never-started");
        using var http = new HttpClient(new NoCall());
        var opened = new List<Uri>();
        using var error = new StringWriter();

        var exit = await new PanelOpener(http, opened.Add).OpenAsync(
            PanelOpener.Configuration([$"--LOOM_CONFIG_DIR={configDir}"]), error, TestContext.Current.CancellationToken);

        Assert.Equal(1, exit);
        Assert.Contains("loom is not running", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(opened);
        Assert.False(Directory.Exists(configDir), "loom open wrote a configuration folder");
    }

    [Fact]
    public async Task Loom_open_says_so_and_exits_1_when_the_daemon_refuses_the_token_it_read()
    {
        using var daemon = new DaemonFactory(_root.Path);
        _ = daemon.Token;
        var otherConfig = Path.Combine(_root.Path, "other-config");
        Directory.CreateDirectory(otherConfig);
        await File.WriteAllTextAsync(
            Path.Combine(otherConfig, "secrets.json"), """{ "LocalApiToken": "the-token-of-another-folder" }""", Encoding.UTF8, TestContext.Current.CancellationToken);
        using var http = Browser(daemon);
        var opened = new List<Uri>();
        using var error = new StringWriter();

        var exit = await new PanelOpener(http, opened.Add).OpenAsync(
            PanelOpener.Configuration([$"--LOOM_CONFIG_DIR={otherConfig}", "--Port=80"]), error, TestContext.Current.CancellationToken);

        Assert.Equal(1, exit);
        Assert.Contains("refused", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("the-token-of-another-folder", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(opened);
    }

    [Theory]
    [InlineData(new string[0], null)]
    [InlineData(new[] { "--Port=47900" }, null)]
    [InlineData(new[] { "Port=47900" }, null)]
    [InlineData(new[] { "/Port", "47900" }, null)]
    [InlineData(new[] { "open" }, "open")]
    [InlineData(new[] { "open", "--Port=47900" }, "open")]
    [InlineData(new[] { "stop" }, "stop")]
    public void The_first_argument_is_a_verb_when_it_is_a_word_and_otherwise_the_daemons_configuration(string[] args, string? verb)
    {
        Assert.Equal(verb, LoomVerbs.Of(args));
    }

    [Fact]
    public void An_unknown_verb_prints_the_usage_and_exits_2()
    {
        using var error = new StringWriter();

        var exit = LoomVerbs.Unknown("stop", error);

        Assert.Equal(2, exit);
        Assert.Contains("stop", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("open", error.ToString(), StringComparison.Ordinal);
    }

    // A client of the in-memory daemon as a browser before its cookie jar: it follows no redirect and keeps no cookie.
    private static HttpClient Browser(DaemonFactory daemon) =>
        daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

    private static HttpClient Bearer(DaemonFactory daemon)
    {
        var http = Browser(daemon);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        return http;
    }

    private static HttpClient WithCookie(DaemonFactory daemon, string cookie)
    {
        var http = Browser(daemon);
        http.DefaultRequestHeaders.Add("Cookie", cookie);
        return http;
    }

    private static async Task<HttpClient> SignedInAsync(DaemonFactory daemon)
    {
        using var http = Browser(daemon);
        using var opened = await http.PostAsync(
            new Uri("/panel/session", UriKind.Relative), JsonContent.Create(new { token = daemon.Token }), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, opened.StatusCode);
        return WithCookie(daemon, Assert.Single(opened.Headers.GetValues("Set-Cookie")).Split(';')[0]);
    }

    private static async Task<string> CodeAsync(HttpClient tray)
    {
        using var response = await tray.PostAsync(new Uri("/tray/panel-code", UriKind.Relative), null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return json.RootElement.GetProperty("code").GetString()!;
    }

    private static Task<HttpResponseMessage> LoginAsync(HttpClient browser, string code) =>
        browser.GetAsync(new Uri($"/panel/login?code={Uri.EscapeDataString(code)}", UriKind.Relative), TestContext.Current.CancellationToken);

    // A loopback port nothing listens on: bound by the system, then released.
    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // Fails the test if the opener calls the daemon when it should not.
    private sealed class NoCall : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"loom open called {request.RequestUri} without a token.");
    }
}
