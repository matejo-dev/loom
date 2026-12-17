using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The web panel's side of the daemon, on the in-memory daemon: the page's files, the session
/// cookie the page uses instead of the token, the <c>Host</c> and <c>Origin</c> checks of every request, and the routes the
/// page answers through. The page itself runs in Chromium in <c>Loom.Panel.Tests</c>. The in-memory daemon listens on
/// <c>http://localhost</c>, port 80 (<see cref="InMemoryLocalPort"/>).
/// </summary>
public sealed class PanelScenarios : IDisposable
{
    private const string Cookie = "loom_panel";
    private static readonly DateOnly Thursday = new(2026, 11, 5);
    private static readonly DateTimeOffset ThursdayNine = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);

    // Every route of the tray API, the page's included.
    private static readonly (HttpMethod Method, string Path)[] TrayRoutes =
    [
        (HttpMethod.Get, "/tray/flyout"),
        (HttpMethod.Get, "/tray/panel"),
        (HttpMethod.Get, "/tray/about"),
        (HttpMethod.Post, "/tray/flyout/shown"),
        (HttpMethod.Post, "/tray/flyout/later"),
        (HttpMethod.Post, "/tray/flyout/dismissed"),
        (HttpMethod.Post, "/tray/decisions/3f2c9a4e-0d7b-4c1e-9a55-6b1e2f7c8d90/answer"),
        (HttpMethod.Post, "/tray/decisions/3f2c9a4e-0d7b-4c1e-9a55-6b1e2f7c8d90/defer"),
        (HttpMethod.Post, "/tray/candidates/3f2c9a4e-0d7b-4c1e-9a55-6b1e2f7c8d90/answer"),
        (HttpMethod.Post, "/tray/capture/preview"),
        (HttpMethod.Post, "/tray/capture"),
        (HttpMethod.Post, "/tray/steps/3f2c9a4e-0d7b-4c1e-9a55-6b1e2f7c8d90/answer"),
        (HttpMethod.Post, "/tray/panel-code"),
        (HttpMethod.Post, "/tray/shutdown"),
        (HttpMethod.Get, "/tray/settings"),
        (HttpMethod.Put, "/tray/settings"),
        (HttpMethod.Post, "/tray/restart"),
    ];

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task The_page_is_served_at_the_root_and_under_panel_without_credentials_never_cached_and_under_a_policy_of_its_own_origin_only()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = Plain(daemon);

        foreach (var (path, type) in new[] { ("/", "text/html"), ("/panel/index.html", "text/html"), ("/panel/panel.js", "text/javascript"), ("/panel/panel.css", "text/css") })
        {
            using var response = await http.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(type, response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
            Assert.True(response.Headers.CacheControl?.NoStore, $"{path} is not marked no-store");
            var policy = string.Join(";", response.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("default-src 'self'", policy, StringComparison.Ordinal);
            Assert.Contains("frame-ancestors 'none'", policy, StringComparison.Ordinal);
            Assert.DoesNotContain("unsafe-inline", policy, StringComparison.Ordinal);
            Assert.DoesNotContain("unsafe-eval", policy, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)));
        }

        using var unknown = await http.GetAsync(new Uri("/panel/secrets.json", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task The_page_loads_nothing_from_outside_the_daemon()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = Plain(daemon);

        foreach (var path in new[] { "/", "/panel/panel.js", "/panel/panel.css" })
        {
            var text = await http.GetStringAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

            Assert.DoesNotContain("http://", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("https://", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("//cdn", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Every_route_of_the_tray_api_answers_401_without_the_token_or_a_cookie_with_a_wrong_token_and_with_a_forged_cookie()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var anonymous = Plain(daemon);
        var wrongToken = Plain(daemon);
        wrongToken.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-the-token");
        var forged = Plain(daemon);
        forged.DefaultRequestHeaders.Add("Cookie", $"{Cookie}=4102444800.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        var stale = Plain(daemon);
        stale.DefaultRequestHeaders.Add("Cookie", $"{Cookie}=not-a-session");

        foreach (var client in new[] { anonymous, wrongToken, forged, stale })
        {
            using (client)
            {
                foreach (var (method, path) in TrayRoutes)
                {
                    using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
                    if (method == HttpMethod.Post)
                    {
                        request.Content = JsonContent.Create(new { decisions = Array.Empty<string>() });
                    }

                    using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

                    Assert.True(HttpStatusCode.Unauthorized == response.StatusCode, $"{method} {path} answered {response.StatusCode}");
                }
            }
        }
    }

    [Fact]
    public async Task The_token_entered_once_opens_a_session_whose_cookie_scripts_cannot_read_and_other_sites_do_not_send()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = Plain(daemon);

        using var opened = await OpenSessionAsync(http, daemon.Token);

        Assert.Equal(HttpStatusCode.NoContent, opened.StatusCode);
        var setCookie = Assert.Single(opened.Headers.GetValues("Set-Cookie"));
        var attributes = setCookie.Split(';', StringSplitOptions.TrimEntries).Skip(1).Select(a => a.ToLowerInvariant()).ToList();
        Assert.StartsWith(Cookie + "=", setCookie, StringComparison.Ordinal);
        Assert.Contains("httponly", attributes);
        Assert.Contains("samesite=strict", attributes);
        Assert.Contains("path=/", attributes);
        Assert.Contains($"max-age={(int)TimeSpan.FromDays(30).TotalSeconds}", attributes);
        Assert.DoesNotContain(daemon.Token, setCookie, StringComparison.Ordinal);

        using var panel = WithCookie(daemon, CookieOf(opened));
        using var flyout = await panel.GetAsync(new Uri("/tray/flyout", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, flyout.StatusCode);
    }

    [Fact]
    public async Task A_wrong_token_opens_no_session()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = Plain(daemon);

        using var refused = await OpenSessionAsync(http, "not-the-token");
        using var empty = await OpenSessionAsync(http, "");

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, empty.StatusCode);
        Assert.False(refused.Headers.Contains("Set-Cookie"));
        Assert.False(empty.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task The_cookie_is_refused_thirty_days_after_the_session_opened()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = Plain(daemon);
        using var opened = await OpenSessionAsync(http, daemon.Token);
        using var panel = WithCookie(daemon, CookieOf(opened));

        daemon.Time.Advance(TimeSpan.FromDays(30) - TimeSpan.FromMinutes(1));
        using var stillOpen = await panel.GetAsync(new Uri("/tray/flyout", UriKind.Relative), TestContext.Current.CancellationToken);
        daemon.Time.Advance(TimeSpan.FromMinutes(2));
        using var expired = await panel.GetAsync(new Uri("/tray/flyout", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.NotEqual(HttpStatusCode.Unauthorized, stillOpen.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
    }

    [Fact]
    public async Task The_cookie_survives_a_restart_of_the_daemon_and_dies_with_a_new_token()
    {
        string cookie;
        string secretsFile;
        using (var first = new DaemonFactory(_root.Path))
        {
            using var http = Plain(first);
            using var opened = await OpenSessionAsync(http, first.Token);
            cookie = CookieOf(opened);
            secretsFile = Path.Combine(first.ConfigDir, "secrets.json");
        }

        using (var restarted = new DaemonFactory(_root.Path))
        using (var panel = WithCookie(restarted, cookie))
        using (var answer = await panel.GetAsync(new Uri("/tray/flyout", UriKind.Relative), TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
        }

        // A new token: the user removes it from the secrets file and the daemon writes a new one at its next start.
        await File.WriteAllTextAsync(secretsFile, "{}", Encoding.UTF8, TestContext.Current.CancellationToken);
        using var renewed = new DaemonFactory(_root.Path);
        using var again = WithCookie(renewed, cookie);
        using var refused = await again.GetAsync(new Uri("/tray/flyout", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [Fact]
    public async Task Closing_the_session_clears_the_cookie()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = Plain(daemon);

        using var closed = await http.DeleteAsync(new Uri("/panel/session", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NoContent, closed.StatusCode);
        var setCookie = Assert.Single(closed.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith(Cookie + "=;", setCookie, StringComparison.Ordinal);
        Assert.Contains("expires=Thu, 01 Jan 1970", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Mcp_takes_the_token_only_never_the_cookie()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = Plain(daemon);
        using var opened = await OpenSessionAsync(http, daemon.Token);
        using var panel = WithCookie(daemon, CookieOf(opened));

        using var initialize = await panel.SendAsync(McpInitialize(), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, initialize.StatusCode);
    }

    [Theory]
    [InlineData("http://evil.example/")]
    [InlineData("http://evil.example/panel/panel.js")]
    [InlineData("http://evil.example/tray/flyout")]
    [InlineData("http://127.0.0.1.evil.example/")]
    [InlineData("http://localhost:47822/")]
    [InlineData("http://127.0.0.1:8080/tray/flyout")]
    [InlineData("http://192.0.2.10/")]
    public async Task A_request_whose_host_is_not_the_daemons_loopback_address_and_port_is_refused(string url)
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = Plain(daemon);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);

        using var response = await http.GetAsync(new Uri(url), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Mcp_refuses_a_host_that_is_not_the_daemons_even_with_the_token()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = Plain(daemon);
        using var request = McpInitialize(new Uri("http://rebound.example/mcp"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);

        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://localhost/")]
    [InlineData("http://LOCALHOST/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://127.0.0.1:80/")]
    public async Task The_daemons_own_loopback_names_and_port_are_accepted(string url)
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = Plain(daemon);

        using var response = await http.GetAsync(new Uri(url), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("http://localhost:3000")]
    [InlineData("http://127.0.0.1:47822")]
    [InlineData("null")]
    public async Task A_change_sent_from_another_origin_is_refused_even_with_the_token(string origin)
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = Plain(daemon);
        http.DefaultRequestHeaders.Add("Origin", origin);

        using var session = await OpenSessionAsync(http, daemon.Token);
        using var defer = new HttpRequestMessage(HttpMethod.Post, new Uri("/tray/decisions/3f2c9a4e-0d7b-4c1e-9a55-6b1e2f7c8d90/defer", UriKind.Relative));
        defer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        using var deferred = await http.SendAsync(defer, TestContext.Current.CancellationToken);
        using var closed = await http.DeleteAsync(new Uri("/panel/session", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, session.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, deferred.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, closed.StatusCode);
        Assert.False(session.Headers.Contains("Set-Cookie"));
    }

    [Theory]
    [InlineData("http://localhost")]
    [InlineData("http://127.0.0.1")]
    [InlineData("http://127.0.0.1:80")]
    public async Task A_change_sent_from_the_daemons_own_origin_is_accepted(string origin)
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var http = Plain(daemon);
        http.DefaultRequestHeaders.Add("Origin", origin);

        using var session = await OpenSessionAsync(http, daemon.Token);

        Assert.Equal(HttpStatusCode.NoContent, session.StatusCode);
    }

    [Fact]
    public async Task Later_on_the_page_defers_one_decision_which_stays_answerable_and_a_second_later_is_refused()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, steps) = await DecisionDueAsync(daemon, mcp);
        using var panel = await SignedInAsync(daemon);

        using var deferred = await panel.PostAsync(new Uri($"/tray/decisions/{decisionId}/defer", UriKind.Relative), null, TestContext.Current.CancellationToken);
        using var again = await panel.PostAsync(new Uri($"/tray/decisions/{decisionId}/defer", UriKind.Relative), null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, deferred.StatusCode);
        using (var body = JsonDocument.Parse(await deferred.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)))
        {
            Assert.Equal("deferred", body.RootElement.GetProperty("disposition").GetString());
        }

        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("deferred", Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray()).GetProperty("disposition").GetString());
        using var answered = await AnswerAsync(panel, decisionId, steps[0], "done");
        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
    }

    [Fact]
    public async Task Later_on_an_unknown_or_malformed_decision_is_refused()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var panel = await SignedInAsync(daemon);

        using var malformed = await panel.PostAsync(new Uri("/tray/decisions/not-an-id/defer", UriKind.Relative), null, TestContext.Current.CancellationToken);
        using var unknown = await panel.PostAsync(new Uri("/tray/decisions/3f2c9a4e-0d7b-4c1e-9a55-6b1e2f7c8d90/defer", UriKind.Relative), null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, unknown.StatusCode);
    }

    [Fact]
    public async Task An_answer_on_the_page_after_the_flyout_answered_the_same_decision_is_refused_as_already_answered()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, steps) = await DecisionDueAsync(daemon, mcp);
        using var tray = Plain(daemon);
        tray.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        using var panel = await SignedInAsync(daemon);

        using var fromTheFlyout = await AnswerAsync(tray, decisionId, steps[0], "done");
        using var fromThePage = await AnswerAsync(panel, decisionId, steps[0], "drop");

        Assert.Equal(HttpStatusCode.OK, fromTheFlyout.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, fromThePage.StatusCode);
        Assert.Contains("already answered", await fromThePage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answer_in_the_flyout_after_the_page_answered_the_same_decision_is_refused_as_already_answered()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, steps) = await DecisionDueAsync(daemon, mcp);
        using var tray = Plain(daemon);
        tray.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        using var panel = await SignedInAsync(daemon);

        using var fromThePage = await AnswerAsync(panel, decisionId, steps[0], "drop");
        using var fromTheFlyout = await AnswerAsync(tray, decisionId, steps[0], "done");

        Assert.Equal(HttpStatusCode.OK, fromThePage.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, fromTheFlyout.StatusCode);
        Assert.Contains("already answered", await fromTheFlyout.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        var plan = (await mcp.CallAsync("list_plans")).EnumerateArray().Single();
        Assert.Equal("dropped", plan.GetProperty("steps")[0].GetProperty("state").GetString());
    }

    [Fact]
    public async Task The_page_reads_the_version_of_the_loom_that_answers_and_when_it_started()
    {
        using var daemon = new DaemonFactory(_root.Path);
        using var panel = await SignedInAsync(daemon);

        using var response = await panel.GetAsync(new Uri("/tray/about", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var about = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(typeof(Loom.Host.DaemonInfo).Assembly.GetName().Version!.ToString(3), about.RootElement.GetProperty("version").GetString());
        Assert.Equal(JsonValueKind.String, about.RootElement.GetProperty("startedAt").ValueKind);
    }

    [Fact]
    public async Task The_panel_holds_what_the_flyout_would_show_now_built_by_the_core()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, _) = await DecisionDueAsync(daemon, mcp);
        using var panel = await SignedInAsync(daemon);

        var read = await PanelAsync(panel);
        using var flyout = JsonDocument.Parse(await panel.GetStringAsync(new Uri("/tray/flyout", UriKind.Relative), TestContext.Current.CancellationToken));

        Assert.Equal(flyout.RootElement.GetRawText(), read.GetProperty("now").GetRawText());
        Assert.Equal(decisionId, Assert.Single(read.GetProperty("now").GetProperty("decisions").EnumerateArray()).GetProperty("id").GetString());
        Assert.Empty(read.GetProperty("candidates").EnumerateArray());
        Assert.Empty(read.GetProperty("deferred").EnumerateArray());
    }

    [Fact]
    public async Task The_panel_holds_every_candidate_waiting_as_the_digests_card_with_its_five_answers()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var planId = await CandidateAsync(daemon, mcp);
        using var panel = await SignedInAsync(daemon);

        var read = await PanelAsync(panel);

        Assert.Equal(JsonValueKind.Null, read.GetProperty("now").ValueKind);
        var candidate = Assert.Single(read.GetProperty("candidates").EnumerateArray());
        Assert.Equal(planId, candidate.GetProperty("id").GetString());
        Assert.Equal("To review", candidate.GetProperty("title").GetString());
        Assert.StartsWith("pasted text, ", candidate.GetProperty("sourceLine").GetString(), StringComparison.Ordinal);
        var step = Assert.Single(candidate.GetProperty("steps").EnumerateArray());
        Assert.Equal("Send the retention ADR", step.GetProperty("description").GetString());
        Assert.Equal("on Thu 5 Nov, 09:00", step.GetProperty("when").GetString());
        Assert.Equal(
            ["confirm", "already_done", "not_a_commitment", "duplicate", "other"],
            candidate.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("kind").GetString()));
    }

    [Fact]
    public async Task The_panel_holds_every_deferred_decision_with_its_stale_mark()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, _) = await DecisionDueAsync(daemon, mcp);
        using var panel = await SignedInAsync(daemon);
        using (var deferred = await panel.PostAsync(new Uri($"/tray/decisions/{decisionId}/defer", UriKind.Relative), null, TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, deferred.StatusCode);
        }

        var fresh = Assert.Single((await PanelAsync(panel)).GetProperty("deferred").EnumerateArray());
        await Polls.AtAsync(daemon, mcp, ThursdayNine.AddDays(8));
        var stale = Assert.Single((await PanelAsync(panel)).GetProperty("deferred").EnumerateArray());

        Assert.Equal(decisionId, fresh.GetProperty("id").GetString());
        Assert.False(fresh.GetProperty("stale").GetBoolean());
        Assert.Equal("Send the retention ADR", Assert.Single(fresh.GetProperty("steps").EnumerateArray()).GetProperty("description").GetString());
        Assert.Equal(decisionId, stale.GetProperty("id").GetString());
        Assert.True(stale.GetProperty("stale").GetBoolean());
    }

    [Fact]
    public async Task Reading_the_panel_presents_no_decision_since_the_page_is_not_a_flyout()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (decisionId, _) = await DecisionDueAsync(daemon, mcp);
        using var panel = await SignedInAsync(daemon);

        await PanelAsync(panel);
        var read = await PanelAsync(panel);

        Assert.Equal(decisionId, Assert.Single(read.GetProperty("now").GetProperty("decisions").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal("open", Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray()).GetProperty("disposition").GetString());
        var window = (await mcp.CallAsync("get_status")).GetProperty("noise").GetProperty("last7Days");
        Assert.Equal(0, window.GetProperty("flyoutsShown").GetInt32());
    }

    [Fact]
    public async Task Reading_the_panel_presents_each_candidate_it_carries_once()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var planId = await CandidateAsync(daemon, mcp);
        using var panel = await SignedInAsync(daemon);
        Assert.Equal(0, await PresentedAsync(mcp));

        var read = await PanelAsync(panel);
        await PanelAsync(panel);

        Assert.Equal(planId, Assert.Single(read.GetProperty("candidates").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(1, await PresentedAsync(mcp));
    }

    [Fact]
    public async Task A_candidate_answered_on_the_page_then_in_the_flyout_is_refused_the_second_time_as_already_answered()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var planId = await CandidateAsync(daemon, mcp);
        using var tray = Plain(daemon);
        tray.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        using var panel = await SignedInAsync(daemon);
        var route = new Uri($"/tray/candidates/{planId}/answer", UriKind.Relative);

        using var fromThePage = await panel.PostAsync(route, JsonContent.Create(new { option = "not_a_commitment" }), TestContext.Current.CancellationToken);
        using var fromTheFlyout = await tray.PostAsync(route, JsonContent.Create(new { option = "confirm" }), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, fromThePage.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, fromTheFlyout.StatusCode);
        Assert.Contains("already answered", await fromTheFlyout.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Empty((await PanelAsync(panel)).GetProperty("candidates").EnumerateArray());
    }

    // A client of the in-memory daemon that keeps no cookie: each test says what it sends.
    private static HttpClient Plain(DaemonFactory daemon) =>
        daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

    private static HttpClient WithCookie(DaemonFactory daemon, string cookie)
    {
        var http = Plain(daemon);
        http.DefaultRequestHeaders.Add("Cookie", cookie);
        return http;
    }

    private static async Task<HttpClient> SignedInAsync(DaemonFactory daemon)
    {
        using var http = Plain(daemon);
        using var opened = await OpenSessionAsync(http, daemon.Token);
        Assert.Equal(HttpStatusCode.NoContent, opened.StatusCode);
        return WithCookie(daemon, CookieOf(opened));
    }

    private static async Task<JsonElement> PanelAsync(HttpClient http)
    {
        using var response = await http.GetAsync(new Uri("/tray/panel", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return json.RootElement.Clone();
    }

    private static async Task<int> PresentedAsync(LoomMcp mcp) =>
        (await mcp.CallAsync("get_status")).GetProperty("noise").GetProperty("last7Days").GetProperty("presented").GetInt32();

    // One candidate waiting: a step due on Thursday at 09:00, not confirmed and never listed.
    private static async Task<string> CandidateAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Send the retention ADR", Thursday)));
        return (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
    }

    private static Task<HttpResponseMessage> OpenSessionAsync(HttpClient http, string token) =>
        http.PostAsync(new Uri("/panel/session", UriKind.Relative), JsonContent.Create(new { token }), TestContext.Current.CancellationToken);

    // The cookie as a browser sends it back: its name and value, without the attributes.
    private static string CookieOf(HttpResponseMessage response) =>
        Assert.Single(response.Headers.GetValues("Set-Cookie")).Split(';')[0];

    private static Task<HttpResponseMessage> AnswerAsync(HttpClient http, string decisionId, string stepId, string option) =>
        http.PostAsync(
            new Uri($"/tray/decisions/{decisionId}/answer", UriKind.Relative),
            JsonContent.Create(new { answers = new[] { new { stepId, option } } }),
            TestContext.Current.CancellationToken);

    private static HttpRequestMessage McpInitialize(Uri? endpoint = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint ?? new Uri("/mcp", UriKind.Relative))
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""",
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        return request;
    }

    // One step due on Thursday at 09:00: its decision is open after the poll then.
    private static async Task<(string DecisionId, List<string> Steps)> DecisionDueAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Send the retention ADR", Thursday)));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
        var plan = await mcp.CallAsync("confirm_candidate", new { planId });
        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        var decision = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        return (decision.GetProperty("id").GetString()!, [.. plan.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("id").GetString()!)]);
    }
}
