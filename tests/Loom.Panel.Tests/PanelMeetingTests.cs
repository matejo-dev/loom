using System.Text.Json;
using Loom.Core.Calendar;
using Loom.Scenarios.Tests;
using Loom.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Loom.Panel.Tests;

/// <summary>
/// The panel's capture box with a line that waits on a meeting with someone, in
/// Chromium against the daemon on a real loopback port and a fake calendar read at start: the preview's meeting line, the
/// save that binds it, and the box's one offer to remember a name that is no alias yet. The daemon's zone is UTC and it is
/// Wednesday 4 November 2026, 09:30.
/// </summary>
public sealed class PanelMeetingTests(Chromium chromium) : IClassFixture<Chromium>, IDisposable
{
    private static readonly DateTimeOffset Today = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);

    private static readonly CalendarEvent Budget = FakeCalendar.Meeting("evt-budget", "Budget review", Today.AddHours(13), TimeSpan.FromHours(1), [FakeCalendar.Sara]);
    private static readonly CalendarEvent Roadmap = FakeCalendar.Meeting("evt-roadmap", "Roadmap", Today.AddHours(15), TimeSpan.FromHours(1), [FakeCalendar.Sara]);
    private static readonly CalendarEvent Design = FakeCalendar.Meeting("evt-design", "Design sync", Today.AddHours(16), TimeSpan.FromMinutes(30), [FakeCalendar.Elena]);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static ILocator Box(PanelPage panel) => panel.Page.GetByLabel("Write something down");

    private static ILocator Reading(PanelPage panel) => panel.Page.Locator("#capture-reading");

    private static ILocator Saved(PanelPage panel) => panel.Page.Locator("#capture-saved");

    private DaemonFactory StartDaemon() => LoopbackDaemon.Start(_root.Path, calendar: new FakeCalendar().Holding(Budget, Roadmap, Design));

    // The calendar's read at start committed, then the page open and signed in.
    private async Task<PanelPage> OpenAsync(DaemonFactory daemon, LoomMcp mcp)
    {
        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("calendarReadAt").ValueKind == JsonValueKind.String,
            "the calendar's read at start committed");
        var panel = await PanelPage.OpenAsync(chromium, daemon);
        await panel.SignInAsync(daemon.Token);
        await panel.ReadAsync();
        return panel;
    }

    private static async Task TypeAsync(PanelPage panel, string line)
    {
        await Box(panel).FillAsync(line);
        await panel.Page.Clock.RunForAsync(200);
    }

    [Fact]
    public async Task The_preview_shows_the_meeting_the_line_waits_on_and_enter_binds_it()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await OpenAsync(daemon, mcp);

        await TypeAsync(panel, "Mandare il verbale dopo la riunione con Sara");

        await Expect(Reading(panel)).ToHaveTextAsync("→ \"Budget review\", Wed 4 Nov, 13:00–14:00: reminds you at 14:00");

        await Box(panel).PressAsync("Enter");

        await Expect(Saved(panel)).ToContainTextAsync("✓ Saved: → \"Budget review\", Wed 4 Nov, 13:00–14:00: reminds you at 14:00");
        var planId = Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray()).GetProperty("id").GetString()!;
        var trigger = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0].GetProperty("triggers")[0];
        Assert.Equal(("meeting", "evt-budget"), (trigger.GetProperty("kind").GetString(), trigger.GetProperty("eventId").GetString()));
    }

    // In the panel the meetings are buttons under the preview's meeting line; Tab
    // keeps its meaning in the browser.
    [Fact]
    public async Task The_meetings_found_are_buttons_under_the_meeting_line_and_clicking_the_second_reads_and_saves_that_one()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await OpenAsync(daemon, mcp);
        await TypeAsync(panel, "Mandare il verbale dopo la riunione con Sara");
        var meetings = panel.Page.Locator("#capture-meetings");
        await Expect(meetings.GetByRole(AriaRole.Button)).ToHaveCountAsync(2);
        await Expect(PanelPage.Button(meetings, "\"Budget review\", Wed 4 Nov, 13:00–14:00")).ToHaveAttributeAsync("aria-pressed", "true");

        await PanelPage.Button(meetings, "\"Roadmap\", Wed 4 Nov, 15:00–16:00").ClickAsync();
        await panel.Page.Clock.RunForAsync(200);

        await Expect(Reading(panel)).ToHaveTextAsync("→ \"Roadmap\", Wed 4 Nov, 15:00–16:00: reminds you at 16:00");
        await Expect(PanelPage.Button(meetings, "\"Roadmap\", Wed 4 Nov, 15:00–16:00")).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(Box(panel)).ToBeFocusedAsync();

        await Box(panel).PressAsync("Enter");

        await Expect(Saved(panel)).ToContainTextAsync("✓ Saved: → \"Roadmap\"");
        var planId = Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray()).GetProperty("id").GetString()!;
        Assert.Equal("evt-roadmap", (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0].GetProperty("triggers")[0].GetProperty("eventId").GetString());
    }

    [Fact]
    public async Task After_saving_a_name_that_is_no_alias_the_box_offers_once_to_remember_it_and_yes_adds_the_person()
    {
        using var daemon = StartDaemon();
        await using var mcp = await daemon.ConnectAsync();
        await using var panel = await OpenAsync(daemon, mcp);
        await TypeAsync(panel, "Mandare il verbale dopo la call con Ele");

        await Box(panel).PressAsync("Enter");

        await Expect(Saved(panel)).ToContainTextAsync("Remember Ele = Elena Rossi?");
        await PanelPage.Button(Saved(panel), "Yes").ClickAsync();

        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("list_people")).EnumerateArray().Any(p => p.GetProperty("alias").GetString() == "Ele"),
            "Ele added to the user's people");
        var ele = Assert.Single((await mcp.CallAsync("list_people")).EnumerateArray());
        Assert.Equal(("Elena Rossi", "elena.rossi@example.com"), (ele.GetProperty("name").GetString(), ele.GetProperty("address").GetString()));
        await Expect(PanelPage.Button(Saved(panel), "Yes")).ToHaveCountAsync(0);
    }
}
