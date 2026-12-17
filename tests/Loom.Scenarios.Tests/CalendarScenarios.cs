using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Loom.Core.Calendar;
using Loom.Core.Extraction;
using Loom.Host;
using Loom.Testing;
using Microsoft.Extensions.Configuration;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end: the daemon reads a fake calendar on its own schedule, at start and every
/// <c>Calendar:ReadEveryMinutes</c>; the meeting hold through the tray; <c>get_status</c> with the calendar's age and the
/// hold; the connector gone. The daemon's zone is UTC and its start of day 09:00; its clock starts on Wednesday
/// 2026-11-04 at 09:30.
/// </summary>
public sealed class CalendarScenarios : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);
    private static readonly DateTimeOffset Start = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ThursdayNine = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task The_calendar_is_read_at_start_for_today_and_every_30_minutes_while_a_meeting_is_still_to_end_and_get_status_says_when()
    {
        var calendar = new FakeCalendar().Holding(FakeCalendar.Event("Billing sync", Start.AddHours(3), TimeSpan.FromHours(1)));
        using var daemon = new DaemonFactory(_root.Path, calendar: calendar);
        await using var mcp = await daemon.ConnectAsync();

        await ReadsAsync(calendar, 1);
        var status = await StatusWhenReadAsync(mcp);
        Assert.True(status.GetProperty("meetingHoldActive").GetBoolean());
        Assert.Equal(Start, status.GetProperty("calendarReadAt").GetDateTimeOffset());
        Assert.Equal((Start.Date, Start.Date.AddDays(1)), (calendar.Reads[0].From.UtcDateTime, calendar.Reads[0].Until.UtcDateTime));

        daemon.Time.Advance(TimeSpan.FromMinutes(30));
        await ReadsAsync(calendar, 2);
    }

    [Fact]
    public async Task Calendar_ReadEveryMinutes_sets_how_often_the_calendar_is_read()
    {
        var calendar = new FakeCalendar().Holding(FakeCalendar.Event("Billing sync", Start.AddHours(3), TimeSpan.FromHours(1)));
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["Calendar:ReadEveryMinutes"] = "10" }, calendar: calendar);
        await using var mcp = await daemon.ConnectAsync();
        await ReadsAsync(calendar, 1);

        daemon.Time.Advance(TimeSpan.FromMinutes(10));

        await ReadsAsync(calendar, 2);
    }

    [Fact]
    public async Task With_no_meeting_left_today_the_calendar_is_not_read_again_before_the_next_start_of_day()
    {
        var calendar = new FakeCalendar();
        using var daemon = new DaemonFactory(_root.Path, calendar: calendar);
        await using var mcp = await daemon.ConnectAsync();
        await ReadsAsync(calendar, 1);
        await Polls.StartedAsync(mcp);

        await Polls.AtAsync(daemon, mcp, Start.AddHours(6));
        Assert.Single(calendar.Reads);

        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        await ReadsAsync(calendar, 2);
    }

    [Fact]
    public async Task A_reminder_due_inside_a_busy_meeting_is_not_on_the_tray_until_the_meeting_ends()
    {
        var calendar = new FakeCalendar().Holding(FakeCalendar.Event("Billing sync", ThursdayNine.AddMinutes(-15), TimeSpan.FromMinutes(45)));
        using var daemon = new DaemonFactory(_root.Path, calendar: calendar);
        await using var mcp = await daemon.ConnectAsync();
        using var tray = TrayClient(daemon);
        await ReadsAsync(calendar, 1);
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Send the minutes", Thursday)));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") })).GetProperty("candidate").GetString()!;
        await mcp.CallAsync("confirm_candidate", new { planId });

        await Polls.AtAsync(daemon, mcp, ThursdayNine);
        Assert.Null(await FlyoutAsync(tray));

        daemon.Time.Advance(TimeSpan.FromMinutes(30));
        var flyout = Assert.IsType<JsonElement>(await FlyoutAsync(tray));
        Assert.Equal("steps_due", Assert.Single(flyout.GetProperty("decisions").EnumerateArray()).GetProperty("kind").GetString());
        Assert.False(flyout.GetProperty("meetingHoldInactive").GetBoolean());
    }

    [Fact]
    public async Task The_connector_gone_is_one_notice_and_get_status_says_the_hold_is_inactive()
    {
        var calendar = new FakeCalendar { Calendar = FakeCalendar.NotAvailable };
        using var daemon = new DaemonFactory(_root.Path, calendar: calendar);
        await using var mcp = await daemon.ConnectAsync();

        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("list_decisions")).EnumerateArray().Any(d => d.GetProperty("source").GetString() == "m365-calendar"),
            "the notice about the calendar");

        var notice = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal("source_unreachable", notice.GetProperty("kind").GetString());
        var status = await mcp.CallAsync("get_status");
        Assert.False(status.GetProperty("meetingHoldActive").GetBoolean());
        var failing = Assert.Single(status.GetProperty("failingSources").EnumerateArray());
        Assert.Equal(("m365-calendar", "not_available"), (failing.GetProperty("source").GetString(), failing.GetProperty("kind").GetString()));
    }

    [Fact]
    public void The_calendar_is_read_every_30_minutes_unless_configured_0_never_and_its_model_is_pinned_to_haiku()
    {
        Assert.Equal(TimeSpan.FromMinutes(30), Settings(null).ReadEvery);
        Assert.Equal(TimeSpan.FromMinutes(45), Settings("45").ReadEvery);
        Assert.Equal(TimeSpan.Zero, Settings("0").ReadEvery);
        Assert.Equal("claude-haiku-5-5", Settings(null).Model);
        Assert.Null(Settings("0").CreatePort(null!, "unused").Source);
    }

    [Theory]
    [InlineData("-5")]
    [InlineData("1.5")]
    [InlineData("half an hour")]
    public void A_read_interval_that_is_not_a_whole_number_of_minutes_stops_the_daemon(string value)
    {
        var ex = Assert.Throws<DaemonConfigurationException>(() => Settings(value));

        Assert.Contains("Calendar:ReadEveryMinutes", ex.Message, StringComparison.Ordinal);
    }

    // The settings as the daemon reads them: the shipped appsettings.json, then the value under test.
    private static CalendarSettings Settings(string? readEveryMinutes) =>
        CalendarSettings.Read(new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Calendar:ReadEveryMinutes"] = readEveryMinutes })
            .Build());

    private static Task ReadsAsync(FakeCalendar calendar, int count) =>
        Eventually.HoldsAsync(() => Task.FromResult(calendar.Reads.Count >= count), $"{count} read(s) of the calendar");

    private static async Task<JsonElement> StatusWhenReadAsync(LoomMcp mcp)
    {
        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("calendarReadAt").ValueKind == JsonValueKind.String,
            "the calendar's read committed");
        return await mcp.CallAsync("get_status");
    }

    private static HttpClient TrayClient(DaemonFactory daemon)
    {
        var http = daemon.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        return http;
    }

    private static async Task<JsonElement?> FlyoutAsync(HttpClient tray)
    {
        using var response = await tray.GetAsync(new Uri("/tray/flyout", UriKind.Relative), TestContext.Current.CancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return json.RootElement.Clone();
    }
}
