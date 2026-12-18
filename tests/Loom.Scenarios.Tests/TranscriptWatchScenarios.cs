using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Loom.Core.Calendar;
using Loom.Core.Extraction;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end: the daemon in memory reads a fake calendar and fake Teams
/// transcripts; a meeting of today is watched from its end, its transcript comes into meeting memory with no user action, or
/// it is missing after the grace period and listed by <c>list_meetings</c> with its event, answered by <c>skip_transcript</c>
/// or by <c>add_transcript</c> with its event, and skipped by the poll once <c>Transcripts:MissingDaysKept</c> days have passed
/// since the meeting's end; the panel's routes <c>GET /tray/meetings</c>, <c>POST /tray/transcripts/skip</c> and
/// <c>POST /tray/transcripts/skip-all</c>. The daemon's zone is UTC; its clock starts on Wednesday 2026-11-04 at 09:30, when the
/// calendar is read and the first poll runs; the export sync runs from 10:00 to 11:00.
/// </summary>
public sealed class TranscriptWatchScenarios : IDisposable
{
    private const string DaysKeptKey = "Transcripts:MissingDaysKept";

    private const string Vtt = """
        WEBVTT

        00:00:04.200 --> 00:00:08.900
        <v Rossi, Elena>We keep the retention at ninety days.</v>

        00:00:09.300 --> 00:00:13.100
        <v Conti, Dario>Fine. I will write the ADR tomorrow.</v>
        """;

    private const string Pasted = """
        Elena Rossi: We keep the retention at ninety days.
        Dario Conti: Fine. I will write the ADR tomorrow.
        """;

    private static readonly DateTimeOffset Today = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly CalendarEvent Export =
        FakeCalendar.Meeting("evt-export", "Export sync", Today.AddHours(10), TimeSpan.FromHours(1), [FakeCalendar.Sara]);

    private static readonly string[] ExportOnly = ["evt-export"];
    private static readonly string[] ExportAndUnknown = ["evt-export", "evt-unknown"];

    // Missing an hour after the export sync: from 13:00.
    private static readonly CalendarEvent Billing =
        FakeCalendar.Meeting("evt-billing", "Billing sync", Today.AddHours(11), TimeSpan.FromHours(1), [FakeCalendar.Elena]);

    private static readonly string[] ExportAttendees = ["Paolo Neri", "Dario Conti", "Sara Galli"];

    private readonly TempFolder _root = new();
    private readonly FakeTranscripts _transcripts = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(int hour, int minute) => Today.AddHours(hour).AddMinutes(minute);

    private DaemonFactory Daemon(IReadOnlyDictionary<string, string?>? settings = null, CalendarEvent[]? meetings = null)
    {
        var daemon = new DaemonFactory(_root.Path, settings: settings, calendar: new FakeCalendar().Holding(meetings ?? [Export]), transcripts: _transcripts);
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        return daemon;
    }

    // The calendar's read at start committed and the poll at start ended: the first start.
    private static async Task StartedAsync(LoomMcp mcp)
    {
        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("calendarReadAt").ValueKind == JsonValueKind.String,
            "the calendar's read at start committed");
        await Polls.StartedAsync(mcp);
    }

    private static async Task<JsonElement> WatchesAsync(LoomMcp mcp) => (await mcp.CallAsync("list_meetings")).GetProperty("watches");

    // Polls at 11:05, 11:20, 11:35, 11:50 and 12:05: with the default grace period of 60 minutes the export sync is missing.
    private static async Task MissingAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        await StartedAsync(mcp);
        foreach (var minutes in new[] { 65, 80, 95, 110, 125 })
        {
            await Polls.AtAsync(daemon, mcp, At(10, 0).AddMinutes(minutes));
        }
    }

    [Fact]
    public async Task A_transcript_that_never_comes_is_listed_missing_by_list_meetings_and_skip_transcript_stops_its_watch()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        await StartedAsync(mcp);

        await Polls.AtAsync(daemon, mcp, At(11, 5));
        var waiting = Assert.Single((await WatchesAsync(mcp)).EnumerateArray());
        Assert.Equal(("evt-export", "Export sync", "waiting", 1), (waiting.GetProperty("event").GetString(), waiting.GetProperty("subject").GetString(), waiting.GetProperty("state").GetString(), waiting.GetProperty("tries").GetInt32()));
        Assert.Equal((Export.Start, Export.End), (waiting.GetProperty("start").GetDateTimeOffset(), waiting.GetProperty("end").GetDateTimeOffset()));
        Assert.Equal(["Paolo Neri", "Dario Conti", "Sara Galli"], waiting.GetProperty("attendees").EnumerateArray().Select(a => a.GetString()));

        foreach (var minutes in new[] { 80, 95, 110, 125 })
        {
            await Polls.AtAsync(daemon, mcp, At(10, 0).AddMinutes(minutes));
        }

        Assert.Equal("missing", Assert.Single((await WatchesAsync(mcp)).EnumerateArray()).GetProperty("state").GetString());

        var skipped = await mcp.CallAsync("skip_transcript", new { @event = "evt-export" });

        Assert.Equal(("evt-export", "skipped"), (skipped.GetProperty("event").GetString(), skipped.GetProperty("state").GetString()));
        Assert.Empty((await WatchesAsync(mcp)).EnumerateArray());
        await mcp.CallFailingAsync("skip_transcript", new { @event = "evt-export" });
        await Polls.AtAsync(daemon, mcp, At(12, 20));
        Assert.Equal(5, _transcripts.ReadsOf("evt-export"));
    }

    [Fact]
    public async Task A_transcript_that_comes_after_the_meetings_end_is_in_meeting_memory_from_teams_with_no_user_action()
    {
        _transcripts.Then("evt-export", FakeTranscripts.NotYet, FakeTranscripts.Transcript(Vtt, At(10, 2)));
        using var daemon = Daemon();
        daemon.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Write the ADR", new DateOnly(2026, 11, 5), ExtractedAction.WriteDocument)));
        await using var mcp = await daemon.ConnectAsync();
        await StartedAsync(mcp);

        await Polls.AtAsync(daemon, mcp, At(11, 5));
        await Polls.AtAsync(daemon, mcp, At(11, 20));

        var listed = await mcp.CallAsync("list_meetings");
        Assert.Empty(listed.GetProperty("watches").EnumerateArray());
        var meeting = Assert.Single(listed.GetProperty("meetings").EnumerateArray());
        Assert.Equal(("Export sync", "teams", 2), (meeting.GetProperty("subject").GetString(), meeting.GetProperty("origin").GetString(), meeting.GetProperty("passages").GetInt32()));
        Assert.Equal((Export.Start, Export.End), (meeting.GetProperty("start").GetDateTimeOffset(), meeting.GetProperty("end").GetDateTimeOffset()));
        var detail = (await mcp.CallAsync("get_meeting", new { meetingId = meeting.GetProperty("id").GetString() })).GetProperty("meeting");
        Assert.Equal("evt-export", detail.GetProperty("eventId").GetString());
        Assert.Equal(
            ["paolo.neri@example.com", "dario.conti@example.com", "sara.galli@example.com"],
            detail.GetProperty("attendeeAddresses").EnumerateArray().Select(a => a.GetString()));
        var candidate = Assert.Single((await mcp.CallAsync("list_candidates")).EnumerateArray());
        Assert.Equal(["Write the ADR"], candidate.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("description").GetString()));
    }

    [Fact]
    public async Task Add_transcript_with_the_event_of_a_missing_transcript_links_the_meeting_to_it_and_the_watch_stops()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp);

        var intake = await mcp.CallAsync("add_transcript", new
        {
            text = Pasted,
            subject = "Export sync",
            start = "2026-11-04T10:00:00+00:00",
            end = "2026-11-04T11:00:00+00:00",
            @event = "evt-export",
        });

        var meetingId = intake.GetProperty("meeting").GetString();
        var meeting = (await mcp.CallAsync("get_meeting", new { meetingId })).GetProperty("meeting");
        Assert.Equal(("evt-export", "pasted"), (meeting.GetProperty("eventId").GetString(), meeting.GetProperty("origin").GetString()));
        Assert.Empty((await WatchesAsync(mcp)).EnumerateArray());
        await mcp.CallFailingAsync("add_transcript", new { text = Pasted, subject = "Another meeting", start = "2026-11-04T16:00:00+00:00", @event = "evt-unknown" });
        Assert.Single((await mcp.CallAsync("list_meetings")).GetProperty("meetings").EnumerateArray());
    }

    [Fact]
    public async Task Transcripts_GraceMinutes_sets_how_long_a_transcript_is_awaited_after_the_meetings_end()
    {
        using var daemon = Daemon(new Dictionary<string, string?> { ["Transcripts:GraceMinutes"] = "30" });
        await using var mcp = await daemon.ConnectAsync();
        await StartedAsync(mcp);

        await Polls.AtAsync(daemon, mcp, At(11, 5));
        await Polls.AtAsync(daemon, mcp, At(11, 20));
        Assert.Equal("waiting", Assert.Single((await WatchesAsync(mcp)).EnumerateArray()).GetProperty("state").GetString());

        await Polls.AtAsync(daemon, mcp, At(11, 35));
        Assert.Equal("missing", Assert.Single((await WatchesAsync(mcp)).EnumerateArray()).GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_missing_transcript_is_still_listed_after_a_restart_of_the_daemon()
    {
        string before;
        using (var first = Daemon())
        {
            await using var mcp = await first.ConnectAsync();
            await MissingAsync(first, mcp);
            before = (await WatchesAsync(mcp)).GetRawText();
        }

        using var second = Daemon();
        await using var again = await second.ConnectAsync();

        Assert.Equal(before, (await WatchesAsync(again)).GetRawText());
        Assert.Contains("\"missing\"", before, StringComparison.Ordinal);
    }

    // The Meetings tab's routes: its read is what list_meetings answers, and "Skip" sends
    // the event; "Paste it" sends the transcript form with the event to POST /tray/transcripts. Every answer is the command's.
    [Fact]
    public async Task The_meetings_route_gives_what_list_meetings_answers_and_the_skip_and_transcript_routes_answer_a_missing_transcript()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp);
        using var tray = Bearer(daemon);

        using var read = await tray.GetAsync(new Uri("/tray/meetings", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal((await mcp.CallAsync("list_meetings")).GetRawText(), (await JsonAsync(read)).GetRawText());

        using var noEvent = await PostAsync(tray, "/tray/transcripts/skip", new { });
        using var unknown = await PostAsync(tray, "/tray/transcripts/skip", new { @event = "evt-unknown" });
        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.Conflict), (noEvent.StatusCode, unknown.StatusCode));

        using var pasted = await PostAsync(tray, "/tray/transcripts", new
        {
            text = Pasted,
            subject = "Export sync",
            start = "2026-11-04T10:00",
            end = "2026-11-04T11:00",
            attendees = ExportAttendees,
            @event = "evt-export",
        });
        Assert.Equal(HttpStatusCode.OK, pasted.StatusCode);
        Assert.Empty((await WatchesAsync(mcp)).EnumerateArray());

        using var again = await PostAsync(tray, "/tray/transcripts/skip", new { @event = "evt-export" });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task The_skip_route_answers_a_missing_transcript_with_the_token_or_the_panels_cookie_and_refuses_anyone_else()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp);
        using var anonymous = Browser(daemon);
        using var foreign = Bearer(daemon);
        foreign.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        using var panel = await SignedInAsync(daemon);

        using var withoutToken = await PostAsync(anonymous, "/tray/transcripts/skip", new { @event = "evt-export" });
        using var fromAfar = await PostAsync(foreign, "/tray/transcripts/skip", new { @event = "evt-export" });
        using var meetingsWithoutToken = await anonymous.GetAsync(new Uri("/tray/meetings", UriKind.Relative), Ct);
        Assert.Equal(
            (HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized),
            (withoutToken.StatusCode, fromAfar.StatusCode, meetingsWithoutToken.StatusCode));
        Assert.Equal("missing", Assert.Single((await WatchesAsync(mcp)).EnumerateArray()).GetProperty("state").GetString());

        using var withCookie = await PostAsync(panel, "/tray/transcripts/skip", new { @event = "evt-export" });

        Assert.Equal(HttpStatusCode.OK, withCookie.StatusCode);
        Assert.Equal("skipped", (await JsonAsync(withCookie)).GetProperty("state").GetString());
        Assert.Empty((await WatchesAsync(mcp)).EnumerateArray());
    }

    // The panel's "Dismiss all": one command that answers "Skip" for the missing transcripts the page shows, by their events,
    // a route of the panel and no MCP tool (McpSurfaceTests).
    [Fact]
    public async Task The_skip_all_route_skips_the_missing_transcripts_named_with_the_token_or_the_panels_cookie_and_wants_their_events()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp);
        using var anonymous = Browser(daemon);
        using var panel = await SignedInAsync(daemon);

        using var withoutToken = await PostAsync(anonymous, "/tray/transcripts/skip-all", new { events = ExportOnly });
        using var noEvents = await PostAsync(panel, "/tray/transcripts/skip-all", new { });
        using var emptyEvents = await PostAsync(panel, "/tray/transcripts/skip-all", new { events = Array.Empty<string>() });
        Assert.Equal(
            (HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest),
            (withoutToken.StatusCode, noEvents.StatusCode, emptyEvents.StatusCode));
        Assert.False(string.IsNullOrWhiteSpace((await JsonAsync(noEvents)).GetProperty("detail").GetString()));
        Assert.Equal("missing", Assert.Single((await WatchesAsync(mcp)).EnumerateArray()).GetProperty("state").GetString());

        using var skipped = await PostAsync(panel, "/tray/transcripts/skip-all", new { events = ExportOnly });

        Assert.Equal(HttpStatusCode.OK, skipped.StatusCode);
        var watch = Assert.Single((await JsonAsync(skipped)).EnumerateArray());
        Assert.Equal(("evt-export", "skipped"), (watch.GetProperty("event").GetString(), watch.GetProperty("state").GetString()));
        Assert.Empty((await WatchesAsync(mcp)).EnumerateArray());

        // Already skipped, or never watched: passed over, with no refusal.
        using var again = await PostAsync(panel, "/tray/transcripts/skip-all", new { events = ExportAndUnknown });
        Assert.Equal((HttpStatusCode.OK, 0), (again.StatusCode, (await JsonAsync(again)).GetArrayLength()));
        await Polls.AtAsync(daemon, mcp, At(12, 20));
        Assert.Equal(5, _transcripts.ReadsOf("evt-export"));
    }

    // The panel can stay open for hours: a transcript that went missing after the page read its rows is not among the events
    // it sends, and stays missing.
    [Fact]
    public async Task A_transcript_that_went_missing_after_the_page_read_its_rows_stays_missing_after_skip_all()
    {
        using var daemon = Daemon(meetings: [Export, Billing]);
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp);
        string[] shown = [.. (await WatchesAsync(mcp)).EnumerateArray().Where(w => w.GetProperty("state").GetString() == "missing").Select(w => w.GetProperty("event").GetString()!)];
        Assert.Equal(["evt-export"], shown);
        foreach (var minutes in new[] { 20, 35, 50, 65 })
        {
            await Polls.AtAsync(daemon, mcp, At(12, 0).AddMinutes(minutes));
        }

        using var panel = await SignedInAsync(daemon);
        using var skipped = await PostAsync(panel, "/tray/transcripts/skip-all", new { events = shown });

        Assert.Equal(HttpStatusCode.OK, skipped.StatusCode);
        Assert.Equal("evt-export", Assert.Single((await JsonAsync(skipped)).EnumerateArray()).GetProperty("event").GetString());
        var left = Assert.Single((await WatchesAsync(mcp)).EnumerateArray());
        Assert.Equal(("evt-billing", "missing"), (left.GetProperty("event").GetString(), left.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task A_missing_transcript_is_skipped_by_the_first_poll_seven_days_after_its_meetings_end_by_default()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp);

        await Polls.AtAsync(daemon, mcp, Export.End.AddDays(7).AddMinutes(-15));
        Assert.Equal("missing", Assert.Single((await WatchesAsync(mcp)).EnumerateArray()).GetProperty("state").GetString());

        await Polls.AtAsync(daemon, mcp, Export.End.AddDays(7));

        Assert.Empty((await WatchesAsync(mcp)).EnumerateArray());
        await mcp.CallFailingAsync("skip_transcript", new { @event = "evt-export" });
        Assert.Equal(5, _transcripts.ReadsOf("evt-export"));
    }

    [Fact]
    public async Task The_days_a_missing_transcript_is_listed_are_a_setting_of_the_panel_from_1_to_30_7_by_default_that_applies_at_the_next_poll()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        var setting = Setting(await GetJsonAsync(tray, "/tray/settings"), DaysKeptKey);
        Assert.Equal(
            ("number", "7", "default", "now", false, false),
            (setting.GetProperty("kind").GetString(), setting.GetProperty("value").GetString(), setting.GetProperty("source").GetString(),
                setting.GetProperty("applies").GetString(), setting.GetProperty("readOnly").GetBoolean(), setting.GetProperty("inactive").GetBoolean()));
        Assert.False(string.IsNullOrWhiteSpace(setting.GetProperty("label").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(setting.GetProperty("help").GetString()));
        foreach (var bad in new[] { "0", "31", "seven", "1.5" })
        {
            using var refused = await PutSettingsAsync(tray, new() { [DaysKeptKey] = bad });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var reason = (await JsonAsync(refused)).GetProperty("reasons").EnumerateArray()
                .Single(r => r.GetProperty("key").GetString() == DaysKeptKey).GetProperty("reason").GetString();
            Assert.Contains("1 to 30", reason, StringComparison.Ordinal);
        }

        await MissingAsync(daemon, mcp);
        await Polls.AtAsync(daemon, mcp, Export.End.AddDays(2));
        Assert.Equal("missing", Assert.Single((await WatchesAsync(mcp)).EnumerateArray()).GetProperty("state").GetString());
        using (var shorter = await PutSettingsAsync(tray, new() { [DaysKeptKey] = "2" }))
        {
            Assert.Equal(HttpStatusCode.OK, shorter.StatusCode);
        }

        await Polls.AtAsync(daemon, mcp, Export.End.AddDays(2).AddMinutes(15));

        Assert.Empty((await WatchesAsync(mcp)).EnumerateArray());
        Assert.False((await GetJsonAsync(tray, "/tray/settings")).GetProperty("restartNeeded").GetBoolean());
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient http, string route)
    {
        using var response = await http.GetAsync(new Uri(route, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await JsonAsync(response);
    }

    private static Task<HttpResponseMessage> PutSettingsAsync(HttpClient tray, Dictionary<string, JsonNode?> values)
    {
        var body = new JsonObject { ["values"] = new JsonObject([.. values]) };
        return tray.PutAsync(new Uri("/tray/settings", UriKind.Relative), new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), Ct);
    }

    private static JsonElement Setting(JsonElement answer, string key) =>
        answer.GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("key").GetString() == key);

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
