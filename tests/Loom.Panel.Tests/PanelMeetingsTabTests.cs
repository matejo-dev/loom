using System.Text.Json;
using Loom.Core.Calendar;
using Loom.Core.Extraction;
using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// The panel's Meetings tab, in Chromium
/// against the daemon on a real loopback port with a fake calendar and fake Teams transcripts. Two tabs of its own: In
/// memory, the one it opens on, holds the search box and the meetings loom keeps, each with its first three attendees and
/// how many decisions it holds, which a click opens; Missing, with its count, holds the missing transcripts, each with the
/// meeting's subject, time and attendees and its answers, "Paste it", which opens the paste form filled with the meeting
/// and sends it with the meeting's event, and "Skip"; "Dismiss all", which skips them all once confirmed; and the paste
/// form, moved there from under the box. Every answer goes through the tray API to the command MCP calls, "Dismiss all"
/// to one the panel alone has. The daemon's zone is UTC and it is Wednesday 4 November 2026, 09:30; the export sync runs
/// from 10:00 to 11:00 and is missing from 12:00.
/// </summary>
public sealed class PanelMeetingsTabTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private const string Pasted = """
        Elena Rossi: We keep the retention at ninety days.
        Dario Conti: Fine. I will write the ADR tomorrow.
        """;

    private static readonly DateTimeOffset Today = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly CalendarEvent Export =
        FakeCalendar.Meeting("evt-export", "Export sync", Today.AddHours(10), TimeSpan.FromHours(1), [FakeCalendar.Sara]);

    // Missing from 11:30, with Paolo Neri and Dario Conti alone.
    private static readonly CalendarEvent Billing =
        FakeCalendar.Meeting("evt-billing", "Billing sync", Today.AddHours(10), TimeSpan.FromMinutes(30), []);

    private static readonly string[] FiveAttendees = ["Elena Rossi", "Dario Conti", "Sara Galli", "Marco Bianchi", "Paolo Neri"];
    private static readonly string[] TwoAttendees = ["Elena Rossi", "Dario Conti"];

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static ILocator Meetings(PanelPage panel) => panel.Page.Locator("#meetings");

    private static ILocator Missing(PanelPage panel) => panel.Page.Locator("#meetings-missing");

    private static ILocator MissingRow(PanelPage panel, string eventId) => Missing(panel).Locator($"li[data-event=\"{eventId}\"]");

    private static ILocator InMemory(PanelPage panel) => panel.Page.Locator("#meetings-list");

    private static ILocator MeetingRow(PanelPage panel, string meetingId) => InMemory(panel).Locator($"li[data-meeting=\"{meetingId}\"]");

    private static ILocator Refused(PanelPage panel) => panel.Page.Locator("#meetings-refused");

    private static ILocator Form(PanelPage panel) => panel.Page.Locator("#transcript-form");

    private static ILocator Field(PanelPage panel, string label) =>
        Form(panel).GetByLabel(label, new LocatorGetByLabelOptions { Exact = true });

    private DaemonFactory StartDaemon(FakeTranscripts? fireflies = null, params CalendarEvent[] meetings)
    {
        var daemon = LoopbackDaemon.Start(
            _root.Path, calendar: new FakeCalendar().Holding(meetings.Length > 0 ? meetings : [Export]), transcripts: new FakeTranscripts(), fireflies: fireflies);
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        return daemon;
    }

    // The calendar read at start, then polls until the export sync is missing, 60 minutes after its end, and the other
    // meetings of the calendar with it.
    private static async Task MissingAsync(DaemonFactory daemon, LoomMcp mcp, int missing = 1)
    {
        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("calendarReadAt").ValueKind == JsonValueKind.String,
            "the calendar's read at start committed");
        await Polls.StartedAsync(mcp);
        foreach (var minutes in new[] { 65, 80, 95, 110, 125 })
        {
            await Polls.AtAsync(daemon, mcp, Today.AddHours(10).AddMinutes(minutes));
        }

        var watches = (await mcp.CallAsync("list_meetings")).GetProperty("watches").EnumerateArray().ToList();
        Assert.Equal(missing, watches.Count);
        Assert.All(watches, w => Assert.Equal("missing", w.GetProperty("state").GetString()));
    }

    // The Meetings tab, on the tab of its own given: In memory, the one it opens on, or Missing.
    private async Task<PanelPage> OpenOnMeetingsAsync(DaemonFactory daemon, string tab = "meetings-memory")
    {
        var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();
        await panel.Tab("meetings").ClickAsync();
        await panel.Tab(tab).ClickAsync();
        return panel;
    }

    private static ILocator Decisions(PanelPage panel, string meetingId, string name) => PanelPage.Button(MeetingRow(panel, meetingId), name);

    [Fact]
    public async Task The_meetings_tab_opens_on_in_memory_and_missing_shows_its_count_and_holds_the_missing_transcripts_with_their_attendees_and_answers()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp);
        await mcp.CallAsync("add_transcript", new { text = Pasted, subject = "Release review", start = "2026-11-03T14:00:00+00:00" });
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();

        await panel.Tab("meetings").ClickAsync();

        await Expect(Meetings(panel)).ToBeVisibleAsync();
        await Expect(panel.Tab("meetings-memory")).ToHaveAttributeAsync("aria-selected", "true");
        await Expect(panel.Tab("meetings-missing")).ToHaveAttributeAsync("aria-selected", "false");
        await Expect(panel.Tab("meetings-missing")).ToHaveTextAsync("Missing 1");
        await Expect(InMemory(panel).Locator("li[data-meeting]")).ToHaveCountAsync(1);
        await Expect(InMemory(panel)).ToContainTextAsync("Release review");
        await Expect(InMemory(panel)).ToBeVisibleAsync();
        await Expect(MissingRow(panel, "evt-export")).ToBeHiddenAsync();
        await Expect(panel.Page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Paste a transcript", Exact = true })).ToBeHiddenAsync();

        // The arrow keys move between the two, as between the panel's own tabs; the panel's tabs stay as they are.
        await panel.Tab("meetings-memory").FocusAsync();
        await panel.Page.Keyboard.PressAsync("ArrowRight");

        await Expect(panel.Tab("meetings-missing")).ToHaveAttributeAsync("aria-selected", "true");
        await Expect(panel.Tab("meetings-missing")).ToBeFocusedAsync();
        await Expect(panel.Tab("meetings")).ToHaveAttributeAsync("aria-selected", "true");
        await Expect(InMemory(panel)).ToBeHiddenAsync();
        var row = MissingRow(panel, "evt-export");
        await Expect(row).ToBeVisibleAsync();
        await Expect(row).ToContainTextAsync("Export sync");
        await Expect(row).ToContainTextAsync("Wed 4 Nov, 10:00");
        await Expect(row).ToContainTextAsync("Paolo Neri, Dario Conti, Sara Galli");
        await Expect(PanelPage.Button(row, "Paste it")).ToBeVisibleAsync();
        await Expect(PanelPage.Button(row, "Skip")).ToBeVisibleAsync();
        await Expect(PanelPage.Button(Meetings(panel), "Dismiss all")).ToBeVisibleAsync();
        await Expect(panel.Page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Paste a transcript", Exact = true })).ToBeVisibleAsync();
        // With no second source, the row names no other source.
        await Expect(row.GetByText("Fireflies")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Settings_opened_and_closed_over_the_meetings_tab_leaves_its_own_tab_as_it_was()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp);
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();
        await panel.Tab("meetings").ClickAsync();
        await panel.Tab("meetings-missing").ClickAsync();
        await Expect(MissingRow(panel, "evt-export")).ToBeVisibleAsync();

        await panel.SettingsButton.ClickAsync();
        await Expect(Meetings(panel)).ToBeHiddenAsync();
        await panel.SettingsButton.ClickAsync();

        // Settings hides the panel's tabs alone: the Meetings tab comes back on its own tab, Missing, with its rows.
        await Expect(panel.Tab("meetings")).ToHaveAttributeAsync("aria-selected", "true");
        await Expect(panel.Tab("meetings-missing")).ToHaveAttributeAsync("aria-selected", "true");
        await Expect(MissingRow(panel, "evt-export")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Paste_it_opens_the_form_filled_with_the_meeting_and_adding_the_transcript_links_it_and_the_meeting_leaves_the_missing_list()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp);
        await using var panel = await OpenOnMeetingsAsync(daemon, "meetings-missing");

        await PanelPage.Button(MissingRow(panel, "evt-export"), "Paste it").ClickAsync();

        await Expect(Form(panel)).ToBeVisibleAsync();
        await Expect(Field(panel, "Subject")).ToHaveValueAsync("Export sync");
        await Expect(Field(panel, "Start")).ToHaveValueAsync("2026-11-04T10:00");
        await Expect(Field(panel, "End")).ToHaveValueAsync("2026-11-04T11:00");
        await Expect(Field(panel, "Attendees")).ToHaveValueAsync("Paolo Neri\nDario Conti\nSara Galli");
        await Field(panel, "Transcript").FillAsync(Pasted);
        await PanelPage.Button(Form(panel), "Add").ClickAsync();

        await Expect(panel.Page.Locator("#transcript-added")).ToContainTextAsync("Export sync");
        await Expect(MissingRow(panel, "evt-export")).ToHaveCountAsync(0);
        await Expect(InMemory(panel)).ToContainTextAsync("Export sync");
        var meeting = Assert.Single((await mcp.CallAsync("list_meetings")).GetProperty("meetings").EnumerateArray());
        var detail = (await mcp.CallAsync("get_meeting", new { meetingId = meeting.GetProperty("id").GetString() })).GetProperty("meeting");
        Assert.Equal("evt-export", detail.GetProperty("eventId").GetString());
        Assert.Empty((await mcp.CallAsync("list_meetings")).GetProperty("watches").EnumerateArray());
    }

    [Fact]
    public async Task Skip_answers_a_missing_transcript_and_the_meeting_leaves_the_list()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp);
        await using var panel = await OpenOnMeetingsAsync(daemon, "meetings-missing");

        await PanelPage.Button(MissingRow(panel, "evt-export"), "Skip").ClickAsync();

        await Expect(MissingRow(panel, "evt-export")).ToHaveCountAsync(0);
        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("list_meetings")).GetProperty("watches").GetArrayLength() == 0,
            "the watch skipped by the daemon");
        await panel.ReadAgainAsync();
        await Expect(MissingRow(panel, "evt-export")).ToHaveCountAsync(0);
    }

    // A missing row offers the other source only when its check found the
    // meeting; "Take it from Fireflies" sends the event to POST /tray/transcripts/fetch, and the meeting leaves the missing
    // list while Fireflies is read.
    [Fact]
    public async Task A_missing_transcript_fireflies_has_offers_take_it_from_fireflies_which_moves_the_watch_there()
    {
        using var daemon = StartDaemon(FakeTranscripts.Fireflies().AlwaysCheck("evt-export", FakeTranscripts.HasIt));
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp);
        await using var panel = await OpenOnMeetingsAsync(daemon, "meetings-missing");
        var row = MissingRow(panel, "evt-export");
        await Expect(PanelPage.Button(row, "Paste it")).ToBeVisibleAsync();
        await Expect(PanelPage.Button(row, "Skip")).ToBeVisibleAsync();
        await Expect(PanelPage.Button(row, "Take it from Fireflies")).ToBeVisibleAsync();

        await PanelPage.Button(row, "Take it from Fireflies").ClickAsync();

        await Expect(MissingRow(panel, "evt-export")).ToHaveCountAsync(0);
        await Eventually.HoldsAsync(
            async () => Assert.Single((await mcp.CallAsync("list_meetings")).GetProperty("watches").EnumerateArray()).GetProperty("source").GetString() == "fireflies",
            "the watch moved to Fireflies by the daemon");
    }

    [Fact]
    public async Task A_missing_transcript_fireflies_has_none_of_says_so_and_offers_no_fireflies_answer()
    {
        using var daemon = StartDaemon(FakeTranscripts.Fireflies());
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp);
        await using var panel = await OpenOnMeetingsAsync(daemon, "meetings-missing");
        var row = MissingRow(panel, "evt-export");

        await Expect(row).ToContainTextAsync("Fireflies has none");
        await Expect(PanelPage.Button(row, "Take it from Fireflies")).ToHaveCountAsync(0);
        await Expect(PanelPage.Button(row, "Paste it")).ToBeVisibleAsync();
        await Expect(PanelPage.Button(row, "Skip")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task The_paste_form_is_in_the_meetings_tab_and_no_longer_under_the_box()
    {
        using var daemon = StartDaemon();
        await using var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();

        Assert.Equal(0, await panel.Page.Locator("#capture #transcript-open").CountAsync());
        Assert.Equal(1, await panel.Page.Locator("#meetings #transcript-open").CountAsync());
        Assert.Equal(1, await panel.Page.Locator("#meetings #transcript-form").CountAsync());
        await Expect(panel.Page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Paste a transcript", Exact = true })).ToBeHiddenAsync();

        await panel.Tab("meetings").ClickAsync();
        await panel.Tab("meetings-missing").ClickAsync();

        await Expect(panel.Page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Paste a transcript", Exact = true })).ToBeVisibleAsync();
        await Expect(Missing(panel).Locator("li")).ToHaveCountAsync(0);
        await Expect(panel.Tab("meetings-missing")).ToHaveTextAsync("Missing");
        await Expect(PanelPage.Button(Meetings(panel), "Dismiss all")).ToBeHiddenAsync();
    }

    // "Dismiss all" asks first, in the page; "Cancel" leaves every missing transcript as it was, "Yes" answers "Skip" for all
    // of them through POST /tray/transcripts/skip-all with the events of the rows shown.
    [Fact]
    public async Task Dismiss_all_asks_first_cancel_keeps_the_missing_transcripts_and_yes_skips_them_all()
    {
        using var daemon = StartDaemon(null, Export, Billing);
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp, missing: 2);
        await using var panel = await OpenOnMeetingsAsync(daemon, "meetings-missing");
        await Expect(Missing(panel).Locator("li")).ToHaveCountAsync(2);
        await Expect(MissingRow(panel, "evt-billing")).ToContainTextAsync("Paolo Neri, Dario Conti");

        await PanelPage.Button(Meetings(panel), "Dismiss all").ClickAsync();
        await Expect(Meetings(panel)).ToContainTextAsync("Skip the 2 missing transcripts?");
        await PanelPage.Button(Meetings(panel), "Cancel").ClickAsync();

        await Expect(PanelPage.Button(Meetings(panel), "Dismiss all")).ToBeVisibleAsync();
        await Expect(Missing(panel).Locator("li")).ToHaveCountAsync(2);
        Assert.Equal(2, (await mcp.CallAsync("list_meetings")).GetProperty("watches").GetArrayLength());

        await PanelPage.Button(Meetings(panel), "Dismiss all").ClickAsync();
        await PanelPage.Button(Meetings(panel), "Yes").ClickAsync();

        await Expect(Missing(panel).Locator("li")).ToHaveCountAsync(0);
        await Expect(panel.Tab("meetings-missing")).ToHaveTextAsync("Missing");
        await Expect(PanelPage.Button(Meetings(panel), "Dismiss all")).ToBeHiddenAsync();
        Assert.Empty((await mcp.CallAsync("list_meetings")).GetProperty("watches").EnumerateArray());
        await panel.ReadAgainAsync();
        await panel.Tab("meetings-memory").ClickAsync();
        await panel.Tab("meetings-missing").ClickAsync();
        await Expect(Missing(panel).Locator("li")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task A_refused_dismiss_all_brings_the_rows_back_and_keeps_the_daemons_reason_in_the_band()
    {
        using var daemon = StartDaemon(null, Export, Billing);
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp, missing: 2);
        await using var panel = await OpenOnMeetingsAsync(daemon, "meetings-missing");
        await Expect(Missing(panel).Locator("li")).ToHaveCountAsync(2);
        await panel.Page.RouteAsync("**/tray/transcripts/skip-all", route => route.FulfillAsync(new RouteFulfillOptions
        {
            Status = 500,
            ContentType = "application/problem+json",
            Body = """{"status":500,"detail":"The store is busy."}""",
        }));

        await PanelPage.Button(Meetings(panel), "Dismiss all").ClickAsync();
        await PanelPage.Button(Meetings(panel), "Yes").ClickAsync();

        // The page reads the list again after the refusal: the rows come back and the reason stays until the next answer.
        await Expect(Missing(panel).Locator("li")).ToHaveCountAsync(2);
        await Expect(Refused(panel)).ToHaveTextAsync("The store is busy.");
        await Expect(Refused(panel)).ToBeVisibleAsync();
        Assert.Equal(2, (await mcp.CallAsync("list_meetings")).GetProperty("watches").GetArrayLength());
    }

    // The meetings in memory say who was there and how many decisions each holds; the decisions' texts come on a click, read
    // through GET /tray/meetings/{id}, what get_meeting answers, once.
    [Fact]
    public async Task A_meeting_in_memory_shows_its_first_three_attendees_and_how_many_more_and_its_decisions_open_on_a_click()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Nothing() with
        {
            Decisions =
            [
                new ExtractedDecision("Retention stays at 90 days", "we keep the retention at ninety days"),
                new ExtractedDecision("Dario writes the ADR", "I will write the ADR tomorrow"),
            ],
        });
        var retention = (await mcp.CallAsync("add_transcript", new
        {
            text = Pasted,
            subject = "Retention review",
            start = "2026-11-03T14:00:00+00:00",
            attendees = FiveAttendees,
        })).GetProperty("meeting").GetString()!;
        daemon.Extraction.Yields(Extracted.Nothing() with { Decisions = [new ExtractedDecision("Retention stays at 90 days", "we keep the retention at ninety days")] });
        var single = (await mcp.CallAsync("add_transcript", new { text = Pasted, subject = "Quick sync", start = "2026-11-02T09:00:00+00:00" }))
            .GetProperty("meeting").GetString()!;
        var none = (await mcp.CallAsync("add_transcript", new
        {
            text = Pasted,
            subject = "Badge check",
            start = "2026-11-01T09:00:00+00:00",
            attendees = TwoAttendees,
        })).GetProperty("meeting").GetString()!;
        await using var panel = await OpenOnMeetingsAsync(daemon);

        await Expect(MeetingRow(panel, retention)).ToContainTextAsync("Elena Rossi, Dario Conti, Sara Galli +2");
        await Expect(Decisions(panel, retention, "2 decisions")).ToHaveAttributeAsync("aria-expanded", "false");
        await Expect(MeetingRow(panel, retention)).Not.ToContainTextAsync("Retention stays at 90 days");
        await Expect(Decisions(panel, single, "1 decision")).ToBeVisibleAsync();
        await Expect(MeetingRow(panel, none)).ToContainTextAsync("Elena Rossi, Dario Conti");
        await Expect(MeetingRow(panel, none).GetByRole(AriaRole.Button)).ToHaveCountAsync(0);
        await Expect(MeetingRow(panel, none)).Not.ToContainTextAsync("decision");
        await Expect(MeetingRow(panel, none)).Not.ToContainTextAsync("+");

        await Decisions(panel, retention, "2 decisions").ClickAsync();

        await Expect(Decisions(panel, retention, "2 decisions")).ToHaveAttributeAsync("aria-expanded", "true");
        await Expect(MeetingRow(panel, retention).Locator(".decisions li")).ToHaveTextAsync(["Retention stays at 90 days", "Dario writes the ADR"]);

        await Decisions(panel, retention, "2 decisions").ClickAsync();
        await Expect(MeetingRow(panel, retention).Locator(".decisions")).ToBeHiddenAsync();
        await Expect(Decisions(panel, retention, "2 decisions")).ToHaveAttributeAsync("aria-expanded", "false");

        // From the keyboard, as any button.
        await Decisions(panel, single, "1 decision").FocusAsync();
        await panel.Page.Keyboard.PressAsync("Enter");
        await Expect(MeetingRow(panel, single).Locator(".decisions li")).ToHaveTextAsync(["Retention stays at 90 days"]);
        await Expect(Refused(panel)).ToBeHiddenAsync();
    }

    [Fact]
    public async Task The_decisions_of_a_meeting_loom_no_longer_holds_show_the_daemons_reason_in_the_tabs_band()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Nothing() with { Decisions = [new ExtractedDecision("Retention stays at 90 days", "we keep the retention at ninety days")] });
        var meetingId = (await mcp.CallAsync("add_transcript", new { text = Pasted, subject = "Retention review", start = "2026-11-03T14:00:00+00:00" }))
            .GetProperty("meeting").GetString()!;
        await using var panel = await OpenOnMeetingsAsync(daemon);
        await Expect(Decisions(panel, meetingId, "1 decision")).ToBeVisibleAsync();
        await mcp.CallAsync("delete_meeting", new { meetingId });

        await Decisions(panel, meetingId, "1 decision").ClickAsync();

        await Expect(Refused(panel)).ToBeVisibleAsync();
        await Expect(Refused(panel)).ToContainTextAsync("no such meeting");
        await Expect(Decisions(panel, meetingId, "1 decision")).ToHaveAttributeAsync("aria-expanded", "false");
    }
}
