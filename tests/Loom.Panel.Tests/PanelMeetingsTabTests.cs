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
/// against the daemon on a real loopback port with a fake calendar and fake Teams transcripts: the missing transcripts on
/// top, each with the meeting's subject and time and two answers, "Paste it", which opens the paste form filled
/// with the meeting and sends it with the meeting's event, and "Skip"; then the meetings in memory; the paste form moved
/// there from under the box. Every answer goes through the tray API to the command MCP calls. The daemon's zone is
/// UTC and it is Wednesday 4 November 2026, 09:30; the export sync runs from 10:00 to 11:00 and is missing from 12:00.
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

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static ILocator Meetings(PanelPage panel) => panel.Page.Locator("#meetings");

    private static ILocator Missing(PanelPage panel) => panel.Page.Locator("#meetings-missing");

    private static ILocator MissingRow(PanelPage panel, string eventId) => Missing(panel).Locator($"li[data-event=\"{eventId}\"]");

    private static ILocator InMemory(PanelPage panel) => panel.Page.Locator("#meetings-list");

    private static ILocator Form(PanelPage panel) => panel.Page.Locator("#transcript-form");

    private static ILocator Field(PanelPage panel, string label) =>
        Form(panel).GetByLabel(label, new LocatorGetByLabelOptions { Exact = true });

    private DaemonFactory StartDaemon(FakeTranscripts? fireflies = null)
    {
        var daemon = LoopbackDaemon.Start(
            _root.Path, calendar: new FakeCalendar().Holding(Export), transcripts: new FakeTranscripts(), fireflies: fireflies);
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        return daemon;
    }

    // The calendar read at start, then polls until the export sync is missing, 60 minutes after its end.
    private static async Task MissingAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("calendarReadAt").ValueKind == JsonValueKind.String,
            "the calendar's read at start committed");
        await Polls.StartedAsync(mcp);
        foreach (var minutes in new[] { 65, 80, 95, 110, 125 })
        {
            await Polls.AtAsync(daemon, mcp, Today.AddHours(10).AddMinutes(minutes));
        }

        Assert.Equal(
            "missing",
            Assert.Single((await mcp.CallAsync("list_meetings")).GetProperty("watches").EnumerateArray()).GetProperty("state").GetString());
    }

    private async Task<PanelPage> OpenOnMeetingsAsync(DaemonFactory daemon)
    {
        var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();
        await panel.Tab("meetings").ClickAsync();
        return panel;
    }

    [Fact]
    public async Task The_meetings_tab_lists_the_missing_transcripts_on_top_with_paste_it_and_skip_then_the_meetings_in_memory()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp);
        await mcp.CallAsync("add_transcript", new { text = Pasted, subject = "Release review", start = "2026-11-03T14:00:00+00:00" });
        await using var panel = await OpenOnMeetingsAsync(daemon);

        await Expect(Meetings(panel)).ToBeVisibleAsync();
        var row = MissingRow(panel, "evt-export");
        await Expect(row).ToContainTextAsync("Export sync");
        await Expect(row).ToContainTextAsync("Wed 4 Nov, 10:00");
        await Expect(PanelPage.Button(row, "Paste it")).ToBeVisibleAsync();
        await Expect(PanelPage.Button(row, "Skip")).ToBeVisibleAsync();
        // With no second source, the row names no other source.
        await Expect(row.GetByText("Fireflies")).ToHaveCountAsync(0);
        await Expect(InMemory(panel).Locator("li[data-meeting]")).ToHaveCountAsync(1);
        await Expect(InMemory(panel)).ToContainTextAsync("Release review");
        Assert.True(
            await panel.Page.EvaluateAsync<bool>(
                "() => document.querySelector('#meetings-missing').compareDocumentPosition(document.querySelector('#meetings-list')) & Node.DOCUMENT_POSITION_FOLLOWING"),
            "the missing transcripts are above the meetings in memory");
    }

    [Fact]
    public async Task Paste_it_opens_the_form_filled_with_the_meeting_and_adding_the_transcript_links_it_and_the_meeting_leaves_the_missing_list()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await MissingAsync(daemon, mcp);
        await using var panel = await OpenOnMeetingsAsync(daemon);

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
        await using var panel = await OpenOnMeetingsAsync(daemon);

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
        await using var panel = await OpenOnMeetingsAsync(daemon);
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
        await using var panel = await OpenOnMeetingsAsync(daemon);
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

        await Expect(panel.Page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Paste a transcript", Exact = true })).ToBeVisibleAsync();
        await Expect(Missing(panel).Locator("li")).ToHaveCountAsync(0);
    }
}
