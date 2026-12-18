using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// A meeting's transcript given by hand through the daemon in memory:
/// the MCP tools <c>add_transcript</c>, <c>list_meetings</c>, <c>get_meeting</c> and <c>delete_meeting</c>, and the route the
/// panel's form sends to, <c>POST /tray/transcripts</c>, under the tray routes' rules (the token or the panel's cookie).
/// JSON is camelCase; enum values are snake_case strings; ids are strings.
/// </summary>
public sealed class TranscriptScenarios : IDisposable
{
    private const string Teams = """
        WEBVTT

        0f3c2a1e-5b7d-4c11-9a0e-6d2f8b1c4e01/12-0
        00:00:03.120 --> 00:00:05.480
        <v Rossi, Elena>We keep the retention at ninety days.</v>

        0f3c2a1e-5b7d-4c11-9a0e-6d2f8b1c4e01/13-0
        00:00:09.200 --> 00:00:14.900
        <v Conti, Dario>Fine. I will write the ADR tomorrow.</v>

        0f3c2a1e-5b7d-4c11-9a0e-6d2f8b1c4e01/14-0
        00:00:15.000 --> 00:00:19.000
        <v Galli, Sara>I will review it by Friday.</v>
        """;

    private static readonly string[] TwoAttendees = ["Dario Conti", "Elena Rossi"];

    private static readonly string Rome = OperatingSystem.IsWindows() ? "W. Europe Standard Time" : "Europe/Rome";

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ExtractionResult Answer() =>
        Extracted.With(
            steps: [Extracted.OnDate("Write the ADR", new DateOnly(2026, 11, 4), ExtractedAction.WriteDocument)],
            commitmentsByOthers: [new CommitmentByOther("Sara Galli", "Review the ADR by Friday")])
        with
        {
            Decisions =
            [
                new ExtractedDecision("Retention stays at 90 days", "we keep the retention at ninety days"),
                new ExtractedDecision("The export moves to a queue", "we move the export to a queue"),
            ],
        };

    private static object Transcript(string subject = "Export sync") => new
    {
        text = Teams,
        subject,
        start = "2026-11-03T14:00:00+01:00",
        end = "2026-11-03T15:00:00+01:00",
        attendees = new[] { "Dario Conti", "Elena Rossi", "Sara Galli" },
    };

    [Fact]
    public async Task A_transcript_given_through_MCP_becomes_a_meeting_with_its_decisions_and_one_candidate_of_the_users_steps()
    {
        using var daemon = new DaemonFactory(_root.Path);
        daemon.Extraction.Yields(Answer());
        await using var mcp = await daemon.ConnectAsync();

        var intake = await mcp.CallAsync("add_transcript", Transcript());

        var meetingId = intake.GetProperty("meeting").GetString()!;
        var planId = intake.GetProperty("candidate").GetString();
        Assert.Equal(("analysed", 3, 1, 1), (intake.GetProperty("status").GetString(), intake.GetProperty("passages").GetInt32(), intake.GetProperty("decisions").GetInt32(), intake.GetProperty("decisionsDropped").GetInt32()));
        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.Equal((SourceKind.Transcript, new DateTimeOffset(2026, 11, 3, 15, 0, 0, TimeSpan.FromHours(1))), (request.SourceKind, request.Timestamp));

        var listed = Assert.Single((await mcp.CallAsync("list_meetings")).GetProperty("meetings").EnumerateArray());
        Assert.Equal(meetingId, listed.GetProperty("id").GetString());
        Assert.Equal(("Export sync", "pasted", 3, 1), (listed.GetProperty("subject").GetString(), listed.GetProperty("origin").GetString(), listed.GetProperty("passages").GetInt32(), listed.GetProperty("decisions").GetInt32()));
        Assert.Equal(new DateTimeOffset(2026, 11, 3, 13, 0, 0, TimeSpan.Zero), listed.GetProperty("start").GetDateTimeOffset());
        Assert.Equal(["Dario Conti", "Elena Rossi", "Sara Galli"], listed.GetProperty("attendees").EnumerateArray().Select(a => a.GetString()));

        var meeting = await mcp.CallAsync("get_meeting", new { meetingId });
        Assert.Equal(["Dario Conti", "Elena Rossi", "Sara Galli"], meeting.GetProperty("meeting").GetProperty("attendees").EnumerateArray().Select(a => a.GetString()));
        var decision = Assert.Single(meeting.GetProperty("decisions").EnumerateArray());
        Assert.Equal(("Retention stays at 90 days", "We keep the retention at ninety days", 1), (decision.GetProperty("text").GetString(), decision.GetProperty("quote").GetString(), decision.GetProperty("passage").GetInt32()));
        Assert.Equal(1, meeting.GetProperty("decisionsDropped").GetInt32());
        var other = Assert.Single(meeting.GetProperty("commitmentsByOthers").EnumerateArray());
        Assert.Equal("Sara Galli", other.GetProperty("person").GetString());
        Assert.Equal(planId, meeting.GetProperty("plan").GetString());

        var candidate = Assert.Single((await mcp.CallAsync("list_candidates")).EnumerateArray());
        Assert.Equal(planId, candidate.GetProperty("id").GetString());
        Assert.Equal(["Write the ADR"], candidate.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("description").GetString()));
        var excerpt = Assert.Single((await mcp.CallAsync("list_excerpts")).EnumerateArray());
        Assert.Equal(("meeting:" + meetingId, "transcript"), (excerpt.GetProperty("source").GetString(), excerpt.GetProperty("kind").GetString()));
    }

    [Fact]
    public async Task MCP_refuses_the_same_meeting_with_the_id_it_holds_a_transcript_with_no_subject_or_start_and_nothing_is_kept()
    {
        using var daemon = new DaemonFactory(_root.Path);
        daemon.Extraction.Yields(Answer());
        await using var mcp = await daemon.ConnectAsync();
        var first = (await mcp.CallAsync("add_transcript", Transcript())).GetProperty("meeting").GetString()!;

        var again = await mcp.CallFailingAsync("add_transcript", Transcript());
        await mcp.CallFailingAsync("add_transcript", new { text = Teams, subject = "Release review" });
        await mcp.CallFailingAsync("add_transcript", new { text = Teams, start = "2026-11-04T14:00:00+01:00" });
        await mcp.CallFailingAsync("add_transcript", new { text = Teams, subject = "  ", start = "2026-11-04T14:00:00+01:00" });

        Assert.Contains(first, again, StringComparison.Ordinal);
        Assert.Equal([first], (await mcp.CallAsync("list_meetings")).GetProperty("meetings").EnumerateArray().Select(m => m.GetProperty("id").GetString()));
        Assert.Single(daemon.Extraction.Requests);
    }

    [Fact]
    public async Task Delete_meeting_removes_the_meeting_and_leaves_the_plan_made_from_it_and_a_meeting_loom_does_not_hold_is_refused()
    {
        using var daemon = new DaemonFactory(_root.Path);
        daemon.Extraction.Yields(Answer());
        await using var mcp = await daemon.ConnectAsync();
        var intake = await mcp.CallAsync("add_transcript", Transcript());
        var meetingId = intake.GetProperty("meeting").GetString()!;
        var planId = intake.GetProperty("candidate").GetString()!;
        await mcp.CallAsync("confirm_candidate", new { planId });

        var deleted = await mcp.CallAsync("delete_meeting", new { meetingId });

        Assert.Equal(meetingId, deleted.GetProperty("id").GetString());
        Assert.Empty((await mcp.CallAsync("list_meetings")).GetProperty("meetings").EnumerateArray());
        await mcp.CallFailingAsync("get_meeting", new { meetingId });
        Assert.Equal("confirmed", (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("status").GetString());
        await mcp.CallFailingAsync("delete_meeting", new { meetingId });
        Assert.Contains("\"not-an-id\" is not a meeting id.", await mcp.CallFailingAsync("delete_meeting", new { meetingId = "not-an-id" }), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Meeting_memory_survives_a_restart_of_the_daemon()
    {
        string listed;
        string meeting;
        string meetingId;
        using (var first = new DaemonFactory(_root.Path))
        {
            first.Extraction.Yields(Answer());
            await using var mcp = await first.ConnectAsync();
            meetingId = (await mcp.CallAsync("add_transcript", Transcript())).GetProperty("meeting").GetString()!;
            listed = (await mcp.CallAsync("list_meetings")).GetRawText();
            meeting = (await mcp.CallAsync("get_meeting", new { meetingId })).GetRawText();
        }

        using var second = new DaemonFactory(_root.Path);
        await using var again = await second.ConnectAsync();

        Assert.Equal(listed, (await again.CallAsync("list_meetings")).GetRawText());
        Assert.Equal(meeting, (await again.CallAsync("get_meeting", new { meetingId })).GetRawText());
    }

    // The panel's form sends to the same command through the tray API. Its start and end are
    // what a date-and-time field gives, with no offset, read in the user's zone; one with an offset is taken as it is.
    [Fact]
    public async Task The_transcript_route_adds_the_meeting_reading_a_time_with_no_offset_in_the_users_zone_and_answers_409_or_400()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["TimeZone"] = Rome });
        daemon.Extraction.AlwaysYields(Answer());
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);

        using var added = await PostAsync(tray, "/tray/transcripts", new
        {
            text = Teams,
            subject = "Export sync",
            start = "2026-11-03T14:00",
            end = "2026-11-03T15:00",
            attendees = TwoAttendees,
        });

        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var intake = await JsonAsync(added);
        var meetingId = intake.GetProperty("meeting").GetString()!;
        Assert.Equal(3, intake.GetProperty("passages").GetInt32());
        var meeting = (await mcp.CallAsync("get_meeting", new { meetingId })).GetProperty("meeting");
        Assert.Equal(new DateTimeOffset(2026, 11, 3, 13, 0, 0, TimeSpan.Zero), meeting.GetProperty("start").GetDateTimeOffset());
        Assert.Equal(new DateTimeOffset(2026, 11, 3, 14, 0, 0, TimeSpan.Zero), meeting.GetProperty("end").GetDateTimeOffset());
        Assert.Equal(["Dario Conti", "Elena Rossi"], meeting.GetProperty("attendees").EnumerateArray().Select(a => a.GetString()));

        using var twice = await PostAsync(tray, "/tray/transcripts", new { text = Teams, subject = "Export sync", start = "2026-11-03T14:00:00+01:00" });
        Assert.Equal(HttpStatusCode.Conflict, twice.StatusCode);
        Assert.Contains(meetingId, (await JsonAsync(twice)).GetProperty("detail").GetString(), StringComparison.Ordinal);

        using var noStart = await PostAsync(tray, "/tray/transcripts", new { text = Teams, subject = "Release review" });
        using var badStart = await PostAsync(tray, "/tray/transcripts", new { text = Teams, subject = "Release review", start = "tomorrow" });
        using var noSubject = await PostAsync(tray, "/tray/transcripts", new { text = Teams, start = "2026-11-04T10:00" });
        Assert.Equal(
            (HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest),
            (noStart.StatusCode, badStart.StatusCode, noSubject.StatusCode));
        Assert.Single((await mcp.CallAsync("list_meetings")).GetProperty("meetings").EnumerateArray());
    }

    [Fact]
    public async Task The_transcript_route_takes_the_token_or_the_panels_cookie_and_refuses_a_foreign_origin()
    {
        using var daemon = new DaemonFactory(_root.Path);
        daemon.Extraction.AlwaysYields(Answer());
        await using var mcp = await daemon.ConnectAsync();
        using var anonymous = Browser(daemon);
        using var foreign = Bearer(daemon);
        foreign.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        using var panel = await SignedInAsync(daemon);
        var route = new Uri("/tray/transcripts", UriKind.Relative);

        using var withoutToken = await anonymous.PostAsync(route, JsonContent.Create(Transcript()), Ct);
        using var fromAfar = await foreign.PostAsync(route, JsonContent.Create(Transcript()), Ct);
        using var withCookie = await panel.PostAsync(route, JsonContent.Create(Transcript()), Ct);

        Assert.Equal(
            (HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.OK),
            (withoutToken.StatusCode, fromAfar.StatusCode, withCookie.StatusCode));
        Assert.Single((await mcp.CallAsync("list_meetings")).GetProperty("meetings").EnumerateArray());
    }

    // The Meetings tab's row of a meeting with decisions opens them through GET /tray/meetings/{id}: what get_meeting answers,
    // under the tray routes' rules.
    [Fact]
    public async Task The_meeting_route_gives_what_get_meeting_answers_and_answers_404_for_a_meeting_loom_does_not_hold_and_400_for_a_bad_id()
    {
        using var daemon = new DaemonFactory(_root.Path);
        daemon.Extraction.Yields(Answer());
        await using var mcp = await daemon.ConnectAsync();
        var meetingId = (await mcp.CallAsync("add_transcript", Transcript())).GetProperty("meeting").GetString()!;
        using var tray = Bearer(daemon);
        using var anonymous = Browser(daemon);
        using var panel = await SignedInAsync(daemon);

        using var read = await panel.GetAsync(new Uri($"/tray/meetings/{meetingId}", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal((await mcp.CallAsync("get_meeting", new { meetingId })).GetRawText(), (await JsonAsync(read)).GetRawText());

        using var unknown = await tray.GetAsync(new Uri($"/tray/meetings/{Guid.NewGuid()}", UriKind.Relative), Ct);
        using var bad = await tray.GetAsync(new Uri("/tray/meetings/not-an-id", UriKind.Relative), Ct);
        using var withoutToken = await anonymous.GetAsync(new Uri($"/tray/meetings/{meetingId}", UriKind.Relative), Ct);
        Assert.Equal(
            (HttpStatusCode.NotFound, HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized),
            (unknown.StatusCode, bad.StatusCode, withoutToken.StatusCode));
        Assert.False(string.IsNullOrWhiteSpace((await JsonAsync(unknown)).GetProperty("detail").GetString()));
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
