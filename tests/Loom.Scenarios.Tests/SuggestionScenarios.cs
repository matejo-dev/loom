using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end: the daemon in memory turns what the stubbed extraction
/// suggests into suggestions that MCP lists, ignores, shows again by type and acts on through <c>capture</c>; the panel's
/// routes <c>GET /tray/suggestions</c>, <c>POST /tray/suggestions/ignore</c>, <c>/show</c> and <c>/shown</c>, the capture
/// route's <c>suggestion</c> and the box's "Undo", with their access rules; the noise counts of <c>get_status</c>. The daemon's zone is UTC; its clock
/// starts on Wednesday 2026-11-04 at 09:30.
/// </summary>
public sealed class SuggestionScenarios : IDisposable
{
    private static readonly string[] NotAnId = ["not-an-id"];

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Two hidden types' worth of ignoring would take sixteen suggestions with the default: two keep the tests short.
    private DaemonFactory Daemon() =>
        new(_root.Path, settings: new Dictionary<string, string?> { ["Suggestions:HideAfterIgnored"] = "2" });

    // Pastes one text that the extraction reads as the suggestions given; answers their ids in that order.
    private static async Task<List<string>> SuggestedAsync(DaemonFactory daemon, LoomMcp mcp, params string[] texts)
    {
        daemon.Extraction.Yields(Extracted.With(suggestions: texts));
        await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") });
        var open = (await mcp.CallAsync("list_suggestions", new { state = "open" })).GetProperty("suggestions").EnumerateArray().ToList();
        return [.. texts.Select(text => open.First(s => s.GetProperty("text").GetString() == text).GetProperty("id").GetString()!)];
    }

    private static IEnumerable<string> Ids(JsonElement listing) =>
        listing.GetProperty("suggestions").EnumerateArray().Select(s => s.GetProperty("id").GetString()!);

    [Fact]
    public async Task List_suggestions_gives_the_default_view_with_each_suggestions_words_and_with_a_state_the_answered_ones()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        var ids = await SuggestedAsync(daemon, mcp, "A retention dashboard", "An index on the ledger");

        var listing = await mcp.CallAsync("list_suggestions");

        Assert.Equal(2, listing.GetProperty("suggestions").GetArrayLength());
        Assert.Empty(listing.GetProperty("hidden").EnumerateArray());
        var first = listing.GetProperty("suggestions")[0];
        Assert.Equal("pasted_text:note", first.GetProperty("type").GetString());
        Assert.Equal("Pasted text · note", first.GetProperty("label").GetString());
        Assert.Equal("pasted text, Wed 4 Nov, 09:30", first.GetProperty("sourceLine").GetString());
        Assert.Equal("open", first.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.String, first.GetProperty("createdAt").ValueKind);
        Assert.Equal(JsonValueKind.String, first.GetProperty("excerpt").ValueKind);

        var after = await mcp.CallAsync("ignore_suggestion", new { suggestionId = ids[0] });

        Assert.Equal([ids[1]], Ids(after));
        var ignored = Assert.Single((await mcp.CallAsync("list_suggestions", new { state = "ignored" })).GetProperty("suggestions").EnumerateArray());
        Assert.Equal((ids[0], "ignored"), (ignored.GetProperty("id").GetString(), ignored.GetProperty("state").GetString()));
        Assert.Contains("already", await mcp.CallFailingAsync("ignore_suggestion", new { suggestionId = ids[0] }), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Capture_with_a_suggestion_acts_on_it_and_one_not_open_is_refused_with_nothing_saved()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        var ids = await SuggestedAsync(daemon, mcp, "A retention dashboard", "An index on the ledger");
        await mcp.CallAsync("ignore_suggestion", new { suggestionId = ids[1] });

        var captured = await mcp.CallAsync("capture", new { text = "A retention dashboard tomorrow", suggestion = ids[0] });
        await mcp.CallFailingAsync("capture", new { text = "An index on the ledger tomorrow", suggestion = ids[1] });
        await mcp.CallFailingAsync("capture", new { text = "Something else", suggestion = "not-an-id" });

        var acted = Assert.Single((await mcp.CallAsync("list_suggestions", new { state = "acted" })).GetProperty("suggestions").EnumerateArray());
        Assert.Equal(captured.GetProperty("plan").GetProperty("id").GetString(), acted.GetProperty("plan").GetString());
        Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray());
    }

    [Fact]
    public async Task A_type_ignored_as_often_as_the_setting_says_is_hidden_and_show_suggestion_type_shows_it_again()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        var ids = await SuggestedAsync(daemon, mcp, "A retention dashboard", "An index on the ledger", "A runbook for the export");
        Assert.Contains("not hidden", await mcp.CallFailingAsync("show_suggestion_type", new { type = "pasted_text:note" }), StringComparison.OrdinalIgnoreCase);

        await mcp.CallAsync("ignore_suggestion", new { suggestionId = ids[0] });
        var hiding = await mcp.CallAsync("ignore_suggestion", new { suggestionId = ids[1] });

        Assert.Empty(hiding.GetProperty("suggestions").EnumerateArray());
        var hidden = Assert.Single(hiding.GetProperty("hidden").EnumerateArray());
        Assert.Equal(("pasted_text:note", "Pasted text · note", 2), (hidden.GetProperty("type").GetString(), hidden.GetProperty("label").GetString(), hidden.GetProperty("ignored").GetInt32()));
        Assert.Equal(1, (await mcp.CallAsync("get_status")).GetProperty("noise").GetProperty("suggestionTypesHidden").GetInt32());

        var shown = await mcp.CallAsync("show_suggestion_type", new { type = "pasted_text:note" });

        Assert.Equal([ids[2]], Ids(shown));
        Assert.Empty(shown.GetProperty("hidden").EnumerateArray());
    }

    [Fact]
    public async Task The_tray_routes_read_ignore_and_show_again_and_the_capture_route_acts_on_a_suggestion()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        var ids = await SuggestedAsync(daemon, mcp, "A retention dashboard", "An index on the ledger", "A runbook for the export", "A cache for the rates");
        using var tray = Bearer(daemon);

        using var read = await tray.GetAsync(new Uri("/tray/suggestions", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(4, (await JsonAsync(read)).GetProperty("suggestions").GetArrayLength());

        using var ignored = await PostAsync(tray, "/tray/suggestions/ignore", new { id = ids[0] });
        Assert.Equal(HttpStatusCode.OK, ignored.StatusCode);
        Assert.Equal([ids[3], ids[2], ids[1]], Ids(await JsonAsync(ignored)));
        using var again = await PostAsync(tray, "/tray/suggestions/ignore", new { id = ids[0] });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        using var badId = await PostAsync(tray, "/tray/suggestions/ignore", new { id = "not-an-id" });
        using var noId = await PostAsync(tray, "/tray/suggestions/ignore", new { });
        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.BadRequest), (badId.StatusCode, noId.StatusCode));

        using var notHidden = await PostAsync(tray, "/tray/suggestions/show", new { type = "pasted_text:note" });
        Assert.Equal(HttpStatusCode.Conflict, notHidden.StatusCode);
        using var hiding = await PostAsync(tray, "/tray/suggestions/ignore", new { id = ids[1] });
        Assert.Equal("Pasted text · note", Assert.Single((await JsonAsync(hiding)).GetProperty("hidden").EnumerateArray()).GetProperty("label").GetString());
        using var shown = await PostAsync(tray, "/tray/suggestions/show", new { type = "pasted_text:note" });
        Assert.Equal(HttpStatusCode.OK, shown.StatusCode);
        Assert.Equal([ids[3], ids[2]], Ids(await JsonAsync(shown)));

        using var captured = await PostAsync(tray, "/tray/capture", new { text = "A runbook for the export", noReminder = true, suggestion = ids[2] });
        Assert.Equal(HttpStatusCode.OK, captured.StatusCode);
        using var refused = await PostAsync(tray, "/tray/capture", new { text = "A runbook for the export", noReminder = true, suggestion = ids[2] });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        using var notAnId = await PostAsync(tray, "/tray/capture", new { text = "A cache for the rates", noReminder = true, suggestion = "not-an-id" });
        Assert.Equal(HttpStatusCode.BadRequest, notAnId.StatusCode);
        Assert.Equal([ids[2]], Ids(await mcp.CallAsync("list_suggestions", new { state = "acted" })));
        Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray());
    }

    [Fact]
    public async Task The_suggestion_routes_take_the_token_or_the_panels_cookie_and_refuse_anyone_else()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        var ids = await SuggestedAsync(daemon, mcp, "A retention dashboard");
        using var anonymous = Browser(daemon);
        using var foreign = Bearer(daemon);
        foreign.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        using var panel = await SignedInAsync(daemon);

        using var readWithoutToken = await anonymous.GetAsync(new Uri("/tray/suggestions", UriKind.Relative), Ct);
        using var ignoreWithoutToken = await PostAsync(anonymous, "/tray/suggestions/ignore", new { id = ids[0] });
        using var showWithoutToken = await PostAsync(anonymous, "/tray/suggestions/show", new { type = "pasted_text:note" });
        using var shownWithoutToken = await PostAsync(anonymous, "/tray/suggestions/shown", new { ids });
        using var fromAfar = await PostAsync(foreign, "/tray/suggestions/ignore", new { id = ids[0] });
        using var shownFromAfar = await PostAsync(foreign, "/tray/suggestions/shown", new { ids });
        Assert.Equal(
            (HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden),
            (readWithoutToken.StatusCode, ignoreWithoutToken.StatusCode, showWithoutToken.StatusCode, shownWithoutToken.StatusCode, fromAfar.StatusCode, shownFromAfar.StatusCode));
        Assert.Equal(0, (await mcp.CallAsync("get_status")).GetProperty("noise").GetProperty("last7Days").GetProperty("suggestionsShown").GetInt32());
        Assert.Equal(ids, Ids(await mcp.CallAsync("list_suggestions")));

        using var shownWithCookie = await PostAsync(panel, "/tray/suggestions/shown", new { ids });
        using var withCookie = await PostAsync(panel, "/tray/suggestions/ignore", new { id = ids[0] });

        Assert.Equal((HttpStatusCode.NoContent, HttpStatusCode.OK), (shownWithCookie.StatusCode, withCookie.StatusCode));
        Assert.Empty((await mcp.CallAsync("list_suggestions")).GetProperty("suggestions").EnumerateArray());
    }

    [Fact]
    public async Task Get_status_counts_the_suggestions_the_panel_reported_shown_once_and_those_acted_on_and_ignored()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        var ids = await SuggestedAsync(daemon, mcp, "A retention dashboard", "An index on the ledger", "A runbook for the export");
        using var tray = Bearer(daemon);

        // Reading the tab's listing, for its count, shows nothing to the user.
        await mcp.CallAsync("list_suggestions");
        using (await tray.GetAsync(new Uri("/tray/suggestions", UriKind.Relative), Ct))
        using (await tray.GetAsync(new Uri("/tray/suggestions", UriKind.Relative), Ct))
        {
        }

        Assert.Equal(0, (await mcp.CallAsync("get_status")).GetProperty("noise").GetProperty("last7Days").GetProperty("suggestionsShown").GetInt32());
        using var shown = await PostAsync(tray, "/tray/suggestions/shown", new { ids });
        using var again = await PostAsync(tray, "/tray/suggestions/shown", new { ids });
        using var badId = await PostAsync(tray, "/tray/suggestions/shown", new { ids = NotAnId });
        using var noIds = await PostAsync(tray, "/tray/suggestions/shown", new { });
        Assert.Equal(
            (HttpStatusCode.NoContent, HttpStatusCode.NoContent, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest),
            (shown.StatusCode, again.StatusCode, badId.StatusCode, noIds.StatusCode));

        await mcp.CallAsync("ignore_suggestion", new { suggestionId = ids[0] });
        await mcp.CallAsync("capture", new { text = "An index on the ledger", noReminder = true, suggestion = ids[1] });

        var week = (await mcp.CallAsync("get_status")).GetProperty("noise").GetProperty("last7Days");
        Assert.Equal(
            (3, 1, 1),
            (week.GetProperty("suggestionsShown").GetInt32(), week.GetProperty("suggestionsActed").GetInt32(), week.GetProperty("suggestionsIgnored").GetInt32()));
    }

    // The box's "Undo" puts the suggestion back.
    [Fact]
    public async Task The_boxs_undo_through_the_step_route_drops_the_step_and_reopens_the_suggestion_its_save_acted_on()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        var ids = await SuggestedAsync(daemon, mcp, "A retention dashboard");
        using var tray = Bearer(daemon);
        using var saved = await PostAsync(tray, "/tray/capture", new { text = "A retention dashboard", noReminder = true, suggestion = ids[0] });
        var step = (await JsonAsync(saved)).GetProperty("step").GetString();

        using var undone = await PostAsync(tray, $"/tray/steps/{step}/answer", new { option = "drop", undoCapture = true });

        Assert.Equal(HttpStatusCode.OK, undone.StatusCode);
        Assert.Equal(ids, Ids(await mcp.CallAsync("list_suggestions")));
        Assert.Empty((await mcp.CallAsync("list_suggestions", new { state = "acted" })).GetProperty("suggestions").EnumerateArray());
        Assert.Empty((await mcp.CallAsync("list_answers")).EnumerateArray());
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient http, string route, object body) =>
        http.PostAsync(new Uri(route, UriKind.Relative), JsonContent.Create(body), Ct);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return json.RootElement.Clone();
    }

    private static HttpClient Browser(DaemonFactory daemon) =>
        daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

    private static HttpClient Bearer(DaemonFactory daemon)
    {
        var http = Browser(daemon);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        return http;
    }

    private static async Task<HttpClient> SignedInAsync(DaemonFactory daemon)
    {
        using var http = Browser(daemon);
        using var opened = await http.PostAsync(new Uri("/panel/session", UriKind.Relative), JsonContent.Create(new { token = daemon.Token }), Ct);
        Assert.Equal(HttpStatusCode.NoContent, opened.StatusCode);
        var panel = Browser(daemon);
        panel.DefaultRequestHeaders.Add("Cookie", Assert.Single(opened.Headers.GetValues("Set-Cookie")).Split(';')[0]);
        return panel;
    }
}
