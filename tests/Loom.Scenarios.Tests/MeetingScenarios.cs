using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Loom.Core.Calendar;
using Loom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end: a line that waits on
/// a meeting with someone, through the daemon in memory and a fake calendar. The capture box's preview offers the meetings
/// with that person among today's events read and saving binds the meeting trigger; with none, the poll after the save reads
/// the next seven days for that person and the digest asks "Is it ...?", answered through the tray and MCP; with the
/// calendar not available nothing is read. The daemon's zone is UTC, its day starts at 09:00, and it is Wednesday
/// 4 November 2026, 09:30; the calendar is read at start.
/// </summary>
public sealed class MeetingScenarios : IDisposable
{
    private const string Line = "Mandare il verbale dopo la riunione con Sara";

    private static readonly DateTimeOffset Start = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Today = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ThursdayNine = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);

    // Today with Sara, 13:00–14:00 and 15:00–16:00; with Elena, 16:00–16:30.
    private static readonly CalendarEvent Budget = FakeCalendar.Meeting("evt-budget", "Budget review", Today.AddHours(13), TimeSpan.FromHours(1), [FakeCalendar.Sara]);
    private static readonly CalendarEvent Roadmap = FakeCalendar.Meeting("evt-roadmap", "Roadmap", Today.AddHours(15), TimeSpan.FromHours(1), [FakeCalendar.Sara]);
    private static readonly CalendarEvent Design = FakeCalendar.Meeting("evt-design", "Design sync", Today.AddHours(16), TimeSpan.FromMinutes(30), [FakeCalendar.Elena]);

    // In the days ahead with Sara, each 10:00–11:00.
    private static readonly CalendarEvent Thursday = FakeCalendar.Meeting("evt-thursday", "Budget review", Today.AddDays(1).AddHours(10), TimeSpan.FromHours(1), [FakeCalendar.Sara]);
    private static readonly CalendarEvent Friday = FakeCalendar.Meeting("evt-friday", "Roadmap", Today.AddDays(2).AddHours(10), TimeSpan.FromHours(1), [FakeCalendar.Sara]);
    private static readonly CalendarEvent Monday = FakeCalendar.Meeting("evt-monday", "Retro", Today.AddDays(5).AddHours(10), TimeSpan.FromHours(1), [FakeCalendar.Sara]);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_preview_route_offers_the_meetings_with_the_person_of_today_and_tab_picks_another()
    {
        var calendar = new FakeCalendar().Holding(Budget, Roadmap, Design);
        using var daemon = new DaemonFactory(_root.Path, calendar: calendar);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        await ReadAtStartAsync(mcp);

        var best = await JsonAsync(await PostAsync(tray, "/tray/capture/preview", new { text = Line }));
        var picked = await JsonAsync(await PostAsync(tray, "/tray/capture/preview", new { text = Line, meeting = "evt-roadmap" }));

        Assert.Equal("→ \"Budget review\", Wed 4 Nov, 13:00–14:00: reminds you at 14:00", best.GetProperty("reading").GetString());
        Assert.Equal("evt-budget", best.GetProperty("meeting").GetString());
        Assert.Equal(
            [
                ("evt-budget", "Budget review", Budget.Start, Budget.End, "Galli, Sara", "Wed 4 Nov, 13:00–14:00"),
                ("evt-roadmap", "Roadmap", Roadmap.Start, Roadmap.End, "Galli, Sara", "Wed 4 Nov, 15:00–16:00"),
            ],
            best.GetProperty("meetings").EnumerateArray().Select(m => (
                m.GetProperty("id").GetString(),
                m.GetProperty("subject").GetString(),
                m.GetProperty("start").GetDateTimeOffset(),
                m.GetProperty("end").GetDateTimeOffset(),
                m.GetProperty("with").GetProperty("name").GetString(),
                m.GetProperty("when").GetString())));
        Assert.Equal("→ \"Roadmap\", Wed 4 Nov, 15:00–16:00: reminds you at 16:00", picked.GetProperty("reading").GetString());
        Assert.Equal("evt-roadmap", picked.GetProperty("meeting").GetString());
        Assert.Empty(calendar.AttendeeReads);
        Assert.Empty((await mcp.CallAsync("list_plans")).EnumerateArray());
    }

    [Fact]
    public async Task Saving_binds_the_meeting_trigger_shown_by_get_plan_and_the_reminder_is_on_the_tray_when_the_meeting_ends()
    {
        var calendar = new FakeCalendar().Holding(Budget, Roadmap, Design);
        using var daemon = new DaemonFactory(_root.Path, calendar: calendar);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        await ReadAtStartAsync(mcp);

        var captured = await JsonAsync(await PostAsync(tray, "/tray/capture", new { text = Line, meeting = "evt-budget" }));

        Assert.Equal("→ \"Budget review\", Wed 4 Nov, 13:00–14:00: reminds you at 14:00", captured.GetProperty("reading").GetString());
        var planId = captured.GetProperty("plan").GetProperty("id").GetString()!;
        var trigger = Assert.Single((await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0].GetProperty("triggers").EnumerateArray());
        Assert.Equal(
            ("meeting", "evt-budget", "Budget review", Budget.End, "sara.galli@example.com", "dopo la riunione con Sara"),
            (
                trigger.GetProperty("kind").GetString(),
                trigger.GetProperty("eventId").GetString(),
                trigger.GetProperty("subject").GetString(),
                trigger.GetProperty("end").GetDateTimeOffset(),
                trigger.GetProperty("with").GetProperty("address").GetString(),
                trigger.GetProperty("condition").GetString()));

        await Polls.AtAsync(daemon, mcp, Budget.End);
        daemon.Time.Advance(TimeSpan.FromMinutes(1));

        var flyout = await JsonAsync(await tray.GetAsync(new Uri("/tray/flyout", UriKind.Relative), Ct));
        var card = Assert.Single(flyout.GetProperty("decisions").EnumerateArray());
        Assert.Equal(("steps_due", "Ended: \"Budget review\""), (card.GetProperty("kind").GetString(), card.GetProperty("title").GetString()));
    }

    [Fact]
    public async Task A_name_that_is_no_alias_is_offered_to_remember_and_the_box_adds_the_person_through_the_people_route()
    {
        var calendar = new FakeCalendar().Holding(Budget, Roadmap, Design);
        using var daemon = new DaemonFactory(_root.Path, calendar: calendar);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        await ReadAtStartAsync(mcp);

        var captured = await JsonAsync(await PostAsync(tray, "/tray/capture", new { text = "Mandare il verbale dopo la call con Ele" }));

        var remember = captured.GetProperty("remember");
        Assert.Equal(
            ("Ele", "Elena Rossi", "elena.rossi@example.com", "Remember Ele = Elena Rossi?"),
            (remember.GetProperty("alias").GetString(), remember.GetProperty("name").GetString(), remember.GetProperty("address").GetString(), remember.GetProperty("text").GetString()));
        using var added = await PostAsync(tray, "/tray/people", new
        {
            alias = remember.GetProperty("alias").GetString(),
            name = remember.GetProperty("name").GetString(),
            address = remember.GetProperty("address").GetString(),
        });
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);

        var again = await JsonAsync(await PostAsync(tray, "/tray/capture", new { text = "Chiedere a Ele del layout dopo la call con Ele" }));
        Assert.Equal(JsonValueKind.Null, again.GetProperty("remember").ValueKind);
    }

    [Fact]
    public async Task With_no_meeting_today_the_next_poll_reads_seven_days_for_the_person_and_the_digest_asks_is_it_with_the_next_two_and_no()
    {
        var calendar = new FakeCalendar().ThenRead(CalendarRead.Ok([])).Holding(Thursday, Friday, Monday);
        using var daemon = new DaemonFactory(_root.Path, calendar: calendar);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        await ReadAtStartAsync(mcp);

        var captured = await JsonAsync(await PostAsync(tray, "/tray/capture", new { text = Line }));
        Assert.Equal(
            "condition: dopo la riunione con Sara, asked in the digest; loom looks for the meeting with Sara in the next 7 days",
            captured.GetProperty("reading").GetString());
        Assert.Empty(calendar.AttendeeReads);

        var poll = Start.AddMinutes(15);
        await Polls.AtAsync(daemon, mcp, poll);

        Assert.Equal([("sara", poll, poll.AddDays(7))], calendar.AttendeeReads);
        var found = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray(), d => d.GetProperty("kind").GetString() == "meeting_found");
        Assert.Equal("deferred", found.GetProperty("disposition").GetString());
        Assert.Equal(["evt-thursday", "evt-friday", "evt-monday"], found.GetProperty("meetings").EnumerateArray().Select(m => m.GetProperty("id").GetString()));

        daemon.Time.Advance(ThursdayNine - daemon.Time.GetUtcNow());
        var flyout = await JsonAsync(await tray.GetAsync(new Uri("/tray/flyout", UriKind.Relative), Ct));
        var card = Assert.Single(flyout.GetProperty("digest").GetProperty("decisions").EnumerateArray(), d => d.GetProperty("kind").GetString() == "meeting_found");
        Assert.Equal("Is it \"Budget review\", Thu 5 Nov, 10:00–11:00?", card.GetProperty("title").GetString());
        Assert.Equal(
            [
                ("yes", "Yes", (string?)null),
                ("other_meeting", "\"Roadmap\", Fri 6 Nov, 10:00–11:00", "evt-friday"),
                ("other_meeting", "\"Retro\", Mon 9 Nov, 10:00–11:00", "evt-monday"),
                ("no", "No, keep the condition", null),
            ],
            card.GetProperty("steps")[0].GetProperty("options").EnumerateArray().Select(o => (
                o.GetProperty("kind").GetString(),
                o.GetProperty("label").GetString(),
                o.TryGetProperty("meeting", out var meeting) && meeting.ValueKind == JsonValueKind.String ? meeting.GetString() : null)));
    }

    [Fact]
    public async Task Yes_on_the_tray_binds_the_first_meeting_and_another_meeting_through_mcp_binds_that_one()
    {
        var calendar = new FakeCalendar().ThenRead(CalendarRead.Ok([])).Holding(Thursday, Friday, Monday);
        using var daemon = new DaemonFactory(_root.Path, calendar: calendar);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        await ReadAtStartAsync(mcp);
        var first = await JsonAsync(await PostAsync(tray, "/tray/capture", new { text = Line }));
        var second = await JsonAsync(await PostAsync(tray, "/tray/capture", new { text = "Chiedere del budget dopo la call con Sara" }));
        await Polls.AtAsync(daemon, mcp, Start.AddMinutes(15));
        var cards = (await mcp.CallAsync("list_decisions")).EnumerateArray().Where(d => d.GetProperty("kind").GetString() == "meeting_found").ToList();
        var firstStep = first.GetProperty("step").GetString()!;
        var secondStep = second.GetProperty("step").GetString()!;
        var firstCard = cards.Single(d => d.GetProperty("steps")[0].GetString() == firstStep).GetProperty("id").GetString()!;
        var secondCard = cards.Single(d => d.GetProperty("steps")[0].GetString() == secondStep).GetProperty("id").GetString()!;

        using var yes = await PostAsync(tray, $"/tray/decisions/{firstCard}/answer", new { answers = new[] { new { stepId = firstStep, option = "yes" } } });
        await mcp.CallAsync("answer_decision", new { decisionId = secondCard, answers = new[] { new { stepId = secondStep, option = "other_meeting", meeting = "evt-monday" } } });

        Assert.Equal(HttpStatusCode.OK, yes.StatusCode);
        Assert.Equal("evt-thursday", (await TriggerAsync(mcp, first)).GetProperty("eventId").GetString());
        Assert.Equal("evt-monday", (await TriggerAsync(mcp, second)).GetProperty("eventId").GetString());
        Assert.DoesNotContain(
            (await mcp.CallAsync("list_decisions")).EnumerateArray(),
            d => d.GetProperty("steps").EnumerateArray().Any(s => s.GetString() == firstStep || s.GetString() == secondStep));
    }

    [Fact]
    public async Task No_on_the_tray_keeps_the_condition_asked_in_the_digest()
    {
        var calendar = new FakeCalendar().ThenRead(CalendarRead.Ok([])).Holding(Thursday, Friday, Monday);
        using var daemon = new DaemonFactory(_root.Path, calendar: calendar);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        await ReadAtStartAsync(mcp);
        var captured = await JsonAsync(await PostAsync(tray, "/tray/capture", new { text = Line }));
        var step = captured.GetProperty("step").GetString()!;
        await Polls.AtAsync(daemon, mcp, Start.AddMinutes(15));
        var card = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray(), d => d.GetProperty("kind").GetString() == "meeting_found").GetProperty("id").GetString()!;

        using var no = await PostAsync(tray, $"/tray/decisions/{card}/answer", new { answers = new[] { new { stepId = step, option = "no" } } });

        Assert.Equal(HttpStatusCode.OK, no.StatusCode);
        var trigger = await TriggerAsync(mcp, captured);
        Assert.Equal(("user_asserted", "dopo la riunione con Sara"), (trigger.GetProperty("kind").GetString(), trigger.GetProperty("text").GetString()));
        var left = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal("condition_happened", left.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task With_the_calendar_not_available_no_read_is_made_for_the_person_and_the_line_keeps_its_condition()
    {
        var calendar = new FakeCalendar { Calendar = FakeCalendar.NotAvailable };
        using var daemon = new DaemonFactory(_root.Path, calendar: calendar);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = Bearer(daemon);
        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("list_decisions")).EnumerateArray().Any(d => d.GetProperty("source").GetString() == "m365-calendar"),
            "the notice about the calendar");

        var captured = await JsonAsync(await PostAsync(tray, "/tray/capture", new { text = Line, meeting = (string?)null }));
        await Polls.AtAsync(daemon, mcp, Start.AddMinutes(15));

        Assert.Empty(calendar.AttendeeReads);
        Assert.Equal("user_asserted", (await TriggerAsync(mcp, captured)).GetProperty("kind").GetString());
        Assert.DoesNotContain((await mcp.CallAsync("list_decisions")).EnumerateArray(), d => d.GetProperty("kind").GetString() == "meeting_found");
    }

    // The read at start committed: get_status says when.
    private static Task ReadAtStartAsync(LoomMcp mcp) => Eventually.HoldsAsync(
        async () => (await mcp.CallAsync("get_status")).GetProperty("calendarReadAt").ValueKind == JsonValueKind.String,
        "the calendar's read at start committed");

    private static async Task<JsonElement> TriggerAsync(LoomMcp mcp, JsonElement captured)
    {
        var planId = captured.GetProperty("plan").GetProperty("id").GetString()!;
        return Assert.Single((await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0].GetProperty("triggers").EnumerateArray());
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient http, string route, object body) =>
        http.PostAsync(new Uri(route, UriKind.Relative), JsonContent.Create(body), Ct);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            return json.RootElement.Clone();
        }
    }

    private static HttpClient Bearer(DaemonFactory daemon)
    {
        var http = daemon.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        return http;
    }
}
