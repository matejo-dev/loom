using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Recall over meeting memory through the daemon in memory, with
/// the Answer recall operation stubbed at the level of its meaning: the MCP tools <c>search_meetings</c>, which searches by
/// code with no LLM call, and <c>recall</c>, which runs the same search and then the operation; and the route of the panel's
/// search box, <c>GET /tray/meetings/search?q=</c>, under the tray routes' rules (the token or the panel's cookie). JSON is
/// camelCase; enum values are snake_case strings; ids are strings; an offset is <c>hh:mm:ss</c>.
/// </summary>
public sealed class RecallScenarios : IDisposable
{
    private const string October = """
        [00:40] Sara Galli: Retention is thirty days for now.
        [01:10] Dario Conti: Agreed.
        """;

    private const string November = """
        [00:05] Elena Rossi: We keep the retention at ninety days.
        [00:12] Dario Conti: Fine.
        [00:20] Elena Rossi: Release on Friday.
        """;

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The two meetings on the retention, the later given first, each with its decisions.
    private static async Task<(string November, string October)> MeetingsAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        daemon.Extraction.Yields(Extracted.Nothing() with
        {
            Decisions =
            [
                new ExtractedDecision("Retention stays at 90 days", "we keep the retention at ninety days"),
                new ExtractedDecision("The release moves to Friday", "release on Friday"),
            ],
        });
        var november = (await mcp.CallAsync("add_transcript", new { text = November, subject = "Export sync", start = "2026-11-03T14:00:00+00:00" }))
            .GetProperty("meeting").GetString()!;
        daemon.Extraction.Yields(Extracted.Nothing() with { Decisions = [new ExtractedDecision("Retention is 30 days", "retention is thirty days")] });
        var october = (await mcp.CallAsync("add_transcript", new { text = October, subject = "Retention review", start = "2026-10-27T10:00:00+00:00" }))
            .GetProperty("meeting").GetString()!;
        return (november, october);
    }

    [Fact]
    public async Task Search_meetings_answers_its_terms_and_the_meetings_found_latest_first_each_with_its_passages_their_context_and_its_decisions()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (november, october) = await MeetingsAsync(daemon, mcp);

        var found = await mcp.CallAsync("search_meetings", new { query = "What did we decide about the retention?" });

        Assert.Equal(["decide", "retention"], found.GetProperty("terms").EnumerateArray().Select(t => t.GetString()));
        var meetings = found.GetProperty("meetings").EnumerateArray().ToList();
        Assert.Equal([november, october], meetings.Select(m => m.GetProperty("id").GetString()));
        Assert.Equal(("Export sync", new DateTimeOffset(2026, 11, 3, 14, 0, 0, TimeSpan.Zero)), (meetings[0].GetProperty("subject").GetString(), meetings[0].GetProperty("start").GetDateTimeOffset()));
        Assert.Equal(
            [(1, "Elena Rossi", "00:00:05", "We keep the retention at ninety days.", false), (2, "Dario Conti", "00:00:12", "Fine.", true)],
            meetings[0].GetProperty("passages").EnumerateArray().Select(p => (
                p.GetProperty("number").GetInt32(),
                p.GetProperty("speaker").GetString(),
                p.GetProperty("offset").GetString(),
                p.GetProperty("text").GetString(),
                p.GetProperty("context").GetBoolean())));
        Assert.Equal(
            [("Retention stays at 90 days", "We keep the retention at ninety days", 1), ("The release moves to Friday", "Release on Friday", 3)],
            meetings[0].GetProperty("decisions").EnumerateArray().Select(d => (d.GetProperty("text").GetString(), d.GetProperty("quote").GetString(), d.GetProperty("passage").GetInt32())));
        Assert.Empty(daemon.Recall.Requests);
    }

    [Fact]
    public async Task Recall_answers_not_covered_when_no_meeting_holds_the_questions_words_and_calls_no_provider()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await MeetingsAsync(daemon, mcp);

        var answer = await mcp.CallAsync("recall", new { question = "What did we decide about the badge printer?" });

        Assert.Equal(("ok", false), (answer.GetProperty("status").GetString(), answer.GetProperty("covered").GetBoolean()));
        Assert.Empty(answer.GetProperty("findings").EnumerateArray());
        Assert.Empty(answer.GetProperty("found").GetProperty("meetings").EnumerateArray());
        Assert.Empty(daemon.Recall.Requests);
    }

    [Fact]
    public async Task Recall_lists_the_findings_latest_meeting_first_each_with_its_meeting_date_passage_and_quote_and_marks_the_one_a_later_meeting_superseded()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (november, october) = await MeetingsAsync(daemon, mcp);
        daemon.Recall
            .Shows("Retention is thirty days", "The retention was set to 30 days", superseded: true)
            .Shows("We keep the retention at ninety days", "The retention is 90 days");

        var answer = await mcp.CallAsync("recall", new { question = "What did we decide about the retention?" });

        Assert.Equal(("ok", true), (answer.GetProperty("status").GetString(), answer.GetProperty("covered").GetBoolean()));
        Assert.Equal(
            [
                (november, "Export sync", new DateTimeOffset(2026, 11, 3, 14, 0, 0, TimeSpan.Zero), 1, "Elena Rossi", "The retention is 90 days", "We keep the retention at ninety days", false),
                (october, "Retention review", new DateTimeOffset(2026, 10, 27, 10, 0, 0, TimeSpan.Zero), 1, "Sara Galli", "The retention was set to 30 days", "Retention is thirty days", true),
            ],
            answer.GetProperty("findings").EnumerateArray().Select(f => (
                f.GetProperty("meeting").GetString(),
                f.GetProperty("subject").GetString(),
                f.GetProperty("start").GetDateTimeOffset(),
                f.GetProperty("passage").GetInt32(),
                f.GetProperty("speaker").GetString(),
                f.GetProperty("decision").GetString(),
                f.GetProperty("quote").GetString(),
                f.GetProperty("superseded").GetBoolean())));
        var request = Assert.Single(daemon.Recall.Requests);
        Assert.Equal("What did we decide about the retention?", request.Question);
    }

    [Fact]
    public async Task When_the_operation_fails_recall_answers_the_failure_with_the_passages_found_for_the_session_to_read()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        var (november, october) = await MeetingsAsync(daemon, mcp);
        daemon.Recall.Fails(ExtractionStatus.Unavailable);

        var answer = await mcp.CallAsync("recall", new { question = "What did we decide about the retention?" });

        Assert.Equal("unavailable", answer.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("covered").ValueKind);
        Assert.Empty(answer.GetProperty("findings").EnumerateArray());
        Assert.False(string.IsNullOrWhiteSpace(answer.GetProperty("detail").GetString()));
        Assert.Equal([november, october], answer.GetProperty("found").GetProperty("meetings").EnumerateArray().Select(m => m.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task The_search_route_answers_what_search_meetings_answers_and_400_with_no_query()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await MeetingsAsync(daemon, mcp);
        using var tray = Bearer(daemon);

        using var searched = await tray.GetAsync(new Uri("/tray/meetings/search?q=retention%20ninety", UriKind.Relative), Ct);
        using var nothing = await tray.GetAsync(new Uri("/tray/meetings/search?q=parking", UriKind.Relative), Ct);
        using var noQuery = await tray.GetAsync(new Uri("/tray/meetings/search", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, searched.StatusCode);
        Assert.Equal(
            (await mcp.CallAsync("search_meetings", new { query = "retention ninety" })).GetRawText(),
            (await JsonAsync(searched)).GetRawText());
        Assert.Equal(HttpStatusCode.OK, nothing.StatusCode);
        Assert.Empty((await JsonAsync(nothing)).GetProperty("meetings").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, noQuery.StatusCode);
        Assert.Empty(daemon.Recall.Requests);
    }

    // The words one letter apart from a term that the search
    // also looked for, under variants as {term, words}, a term with none not listed and an empty list when no term has any;
    // the route of the panel answers the same, and recall's found carries them.
    [Fact]
    public async Task Search_meetings_the_search_route_and_recalls_found_answer_the_words_one_letter_apart_they_also_searched_under_variants()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        var supplier = (await mcp.CallAsync("add_transcript", new
        {
            text = "[00:05] Elena Rossi: Mathias sends the Contoso offer today.\n[00:12] Dario Conti: Then Matias checks the invoice.",
            subject = "Supplier call",
            start = "2026-12-09T11:00:00+00:00",
        })).GetProperty("meeting").GetString()!;
        var invoices = (await mcp.CallAsync("add_transcript", new
        {
            text = "[00:40] Sara Galli: Matias chases the example.org invoice.",
            subject = "Invoice review",
            start = "2026-12-02T10:00:00+00:00",
        })).GetProperty("meeting").GetString()!;
        using var tray = Bearer(daemon);

        var found = await mcp.CallAsync("search_meetings", new { query = "Mathias invoice" });
        var none = await mcp.CallAsync("search_meetings", new { query = "Contoso" });
        using var routed = await tray.GetAsync(new Uri("/tray/meetings/search?q=Mathias%20invoice", UriKind.Relative), Ct);
        var recalled = await mcp.CallAsync("recall", new { question = "What did Mathias do?" });

        Assert.Equal(["mathias", "invoice"], found.GetProperty("terms").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal([("mathias", "matias")], Variants(found));
        Assert.Equal([supplier, invoices], found.GetProperty("meetings").EnumerateArray().Select(m => m.GetProperty("id").GetString()));
        Assert.Equal(JsonValueKind.Array, none.GetProperty("variants").ValueKind);
        Assert.Empty(none.GetProperty("variants").EnumerateArray());
        Assert.Equal(found.GetRawText(), (await JsonAsync(routed)).GetRawText());
        Assert.Equal([("mathias", "matias")], Variants(recalled.GetProperty("found")));
    }

    // Each variant as (term, its words joined by a space).
    private static IEnumerable<(string?, string)> Variants(JsonElement found) =>
        found.GetProperty("variants").EnumerateArray().Select(v => (
            v.GetProperty("term").GetString(),
            string.Join(' ', v.GetProperty("words").EnumerateArray().Select(w => w.GetString()))));

    [Fact]
    public async Task The_search_route_takes_the_token_or_the_panels_cookie_and_refuses_a_foreign_origin()
    {
        using var daemon = new DaemonFactory(_root.Path);
        await using var mcp = await daemon.ConnectAsync();
        await MeetingsAsync(daemon, mcp);
        using var anonymous = Browser(daemon);
        using var foreign = Bearer(daemon);
        foreign.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        using var panel = await SignedInAsync(daemon);
        var route = new Uri("/tray/meetings/search?q=retention", UriKind.Relative);

        using var withoutToken = await anonymous.GetAsync(route, Ct);
        using var fromAfar = await foreign.GetAsync(route, Ct);
        using var withCookie = await panel.GetAsync(route, Ct);

        Assert.Equal(
            (HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.OK),
            (withoutToken.StatusCode, fromAfar.StatusCode, withCookie.StatusCode));
        Assert.Equal(2, (await JsonAsync(withCookie)).GetProperty("meetings").GetArrayLength());
    }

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
