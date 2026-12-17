using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Loom.Core.Calendar;
using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end: the daemon in memory reads a fake calendar, fake Teams
/// transcripts and fake Fireflies transcripts. A missing transcript is listed by <c>list_meetings</c> with the source it was
/// tried in and what the other source answered; <c>fetch_transcript</c> and the panel's <c>POST /tray/transcripts/fetch</c>
/// move it to the other source, read at the next poll; <c>Transcripts:WhenMissing</c> and <c>Transcripts:Primary</c> set the
/// order. The daemon's zone is UTC; its clock starts on Wednesday 2026-11-04 at 09:30, when the calendar is read and the first
/// poll runs; the export sync, a Teams meeting, runs from 10:00 to 11:00, and the grace period of 60 minutes passes at 12:00.
/// </summary>
public sealed class FirefliesTranscriptScenarios : IDisposable
{
    // The sentence lines of a Fireflies transcript, names "Family, Given".
    private const string FirefliesSentences = """
        [00:04 - 00:08] Rossi, Elena: We keep the retention at ninety days.
        [00:09 - 00:13] Conti, Dario: Fine. I will write the ADR tomorrow.
        """;

    private static readonly DateTimeOffset Today = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);

    private static readonly CalendarEvent Export =
        FakeCalendar.Meeting("evt-export", "Export sync", Today.AddHours(10), TimeSpan.FromHours(1), [FakeCalendar.Sara])
            with { ChatThread = "19:meeting_ZXhwb3J0LXN5bmM@thread.v2" };

    private readonly TempFolder _root = new();
    private readonly FakeTranscripts _teams = new();
    private readonly FakeTranscripts _fireflies = FakeTranscripts.Fireflies();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(int hour, int minute) => Today.AddHours(hour).AddMinutes(minute);

    private static TranscriptRead FoundInFireflies => TranscriptRead.Found(
        [new TeamsTranscript("01KAX4ZB2C3D5E6F7G8H9JKMNP", Export.Start, null, FirefliesSentences)], FakeTranscripts.Call);

    private DaemonFactory Daemon(IReadOnlyDictionary<string, string?>? settings = null)
    {
        var daemon = new DaemonFactory(
            _root.Path, settings: settings, calendar: new FakeCalendar().Holding(Export), transcripts: _teams, fireflies: _fireflies);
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

    // Polls at 11:05, 11:20, 11:35, 11:50 and 12:05: the primary source tried five times, the grace period passing at 12:00.
    private static async Task PastTheGraceAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        await StartedAsync(mcp);
        foreach (var minutes in new[] { 65, 80, 95, 110, 125 })
        {
            await Polls.AtAsync(daemon, mcp, At(10, 0).AddMinutes(minutes));
        }
    }

    private static (string?, string?, string?) Where(JsonElement watch) =>
        (watch.GetProperty("state").GetString(), watch.GetProperty("source").GetString(), watch.GetProperty("otherAnswer").GetString());

    [Fact]
    public async Task A_missing_transcript_fireflies_has_is_listed_with_its_answer_and_fetch_transcript_brings_it_into_meeting_memory_from_fireflies()
    {
        _fireflies.AlwaysCheck(Export.Id, FakeTranscripts.HasIt).Then(Export.Id, FoundInFireflies);
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();

        await StartedAsync(mcp);
        await Polls.AtAsync(daemon, mcp, At(11, 5));
        Assert.Equal(("waiting", "teams", "unknown"), Where(Assert.Single((await WatchesAsync(mcp)).EnumerateArray())));
        foreach (var minutes in new[] { 80, 95, 110, 125 })
        {
            await Polls.AtAsync(daemon, mcp, At(10, 0).AddMinutes(minutes));
        }

        Assert.Equal(("missing", "teams", "has_it"), Where(Assert.Single((await WatchesAsync(mcp)).EnumerateArray())));

        var moved = await mcp.CallAsync("fetch_transcript", new { @event = "evt-export" });

        Assert.Equal(("evt-export", "waiting", "fireflies"), (moved.GetProperty("event").GetString(), moved.GetProperty("state").GetString(), moved.GetProperty("source").GetString()));
        await Polls.AtAsync(daemon, mcp, At(12, 20));
        var listed = await mcp.CallAsync("list_meetings");
        Assert.Empty(listed.GetProperty("watches").EnumerateArray());
        var meeting = Assert.Single(listed.GetProperty("meetings").EnumerateArray());
        Assert.Equal(("Export sync", "fireflies", 2), (meeting.GetProperty("subject").GetString(), meeting.GetProperty("origin").GetString(), meeting.GetProperty("passages").GetInt32()));
        var detail = (await mcp.CallAsync("get_meeting", new { meetingId = meeting.GetProperty("id").GetString() })).GetProperty("meeting");
        Assert.Equal(("evt-export", "fireflies"), (detail.GetProperty("eventId").GetString(), detail.GetProperty("origin").GetString()));
        await mcp.CallFailingAsync("fetch_transcript", new { @event = "evt-export" });
        Assert.Equal(5, _teams.ReadsOf("evt-export"));
        Assert.Equal(1, _fireflies.ReadsOf("evt-export"));
    }

    [Fact]
    public async Task A_missing_transcript_fireflies_has_none_of_says_so_and_fetch_transcript_is_refused()
    {
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        await PastTheGraceAsync(daemon, mcp);

        Assert.Equal(("missing", "teams", "none"), Where(Assert.Single((await WatchesAsync(mcp)).EnumerateArray())));

        await mcp.CallFailingAsync("fetch_transcript", new { @event = "evt-export" });
        await mcp.CallFailingAsync("fetch_transcript", new { @event = "evt-unknown" });
        Assert.Equal(("missing", "teams", "none"), Where(Assert.Single((await WatchesAsync(mcp)).EnumerateArray())));
        Assert.Empty(_fireflies.Reads);
    }

    // The Meetings tab's "Take it from Fireflies" sends the event to POST /tray/transcripts/fetch;
    // as for the skip route, a body without an event is a bad request and a refusal of the command is a conflict.
    [Fact]
    public async Task The_fetch_route_moves_a_missing_transcript_to_the_other_source_and_refuses_what_the_command_refuses()
    {
        _fireflies.AlwaysCheck(Export.Id, FakeTranscripts.HasIt);
        using var daemon = Daemon();
        await using var mcp = await daemon.ConnectAsync();
        await PastTheGraceAsync(daemon, mcp);
        using var tray = Bearer(daemon);
        using var anonymous = Browser(daemon);

        using var withoutToken = await PostAsync(anonymous, "/tray/transcripts/fetch", new { @event = "evt-export" });
        using var noEvent = await PostAsync(tray, "/tray/transcripts/fetch", new { });
        using var unknown = await PostAsync(tray, "/tray/transcripts/fetch", new { @event = "evt-unknown" });
        Assert.Equal(
            (HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest, HttpStatusCode.Conflict),
            (withoutToken.StatusCode, noEvent.StatusCode, unknown.StatusCode));

        using var fetched = await PostAsync(tray, "/tray/transcripts/fetch", new { @event = "evt-export" });

        Assert.Equal(HttpStatusCode.OK, fetched.StatusCode);
        Assert.Equal("fireflies", (await JsonAsync(fetched)).GetProperty("source").GetString());
        Assert.Equal(("waiting", "fireflies", "unknown"), Where(Assert.Single((await WatchesAsync(mcp)).EnumerateArray())));
        using var again = await PostAsync(tray, "/tray/transcripts/fetch", new { @event = "evt-export" });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Transcripts_WhenMissing_other_moves_a_transcript_teams_never_gave_to_fireflies_and_the_next_poll_reads_it_with_no_question()
    {
        _fireflies.Then(Export.Id, FoundInFireflies);
        using var daemon = Daemon(new Dictionary<string, string?> { ["Transcripts:WhenMissing"] = "other" });
        await using var mcp = await daemon.ConnectAsync();
        await PastTheGraceAsync(daemon, mcp);

        Assert.Equal(("waiting", "fireflies", "unknown"), Where(Assert.Single((await WatchesAsync(mcp)).EnumerateArray())));
        Assert.Empty(_fireflies.Checks);

        await Polls.AtAsync(daemon, mcp, At(12, 20));

        var listed = await mcp.CallAsync("list_meetings");
        Assert.Empty(listed.GetProperty("watches").EnumerateArray());
        Assert.Equal("fireflies", Assert.Single(listed.GetProperty("meetings").EnumerateArray()).GetProperty("origin").GetString());
        Assert.Empty((await mcp.CallAsync("list_decisions")).EnumerateArray());
    }

    [Fact]
    public async Task Transcripts_Primary_fireflies_tries_fireflies_until_the_grace_period_and_then_checks_teams()
    {
        _teams.AlwaysCheck(Export.Id, FakeTranscripts.HasIt);
        using var daemon = Daemon(new Dictionary<string, string?> { ["Transcripts:Primary"] = "fireflies" });
        await using var mcp = await daemon.ConnectAsync();

        await PastTheGraceAsync(daemon, mcp);

        Assert.Equal(5, _fireflies.ReadsOf("evt-export"));
        Assert.Empty(_teams.Reads);
        Assert.Equal(["evt-export"], _teams.Checks);
        Assert.Equal(("missing", "fireflies", "has_it"), Where(Assert.Single((await WatchesAsync(mcp)).EnumerateArray())));
        Assert.Equal("teams", (await mcp.CallAsync("fetch_transcript", new { @event = "evt-export" })).GetProperty("source").GetString());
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
}
