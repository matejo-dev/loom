using Loom.Core.Calendar;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Calendar;

/// <summary>
/// Through the application: reading the calendar on its own, the meeting hold over what was read,
/// the connector gone (the hold inactive, a probe instead of reads, the read again once it answers),
/// failures counted as a source's, and the cost of each read.
/// </summary>
public sealed class CalendarReadTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly FakeCalendar _calendar = new();
    private readonly CoreHarness _h;

    public CalendarReadTests() => _h = new CoreHarness(calendar: _calendar);

    public void Dispose() => _h.Dispose();

    // A read asked half an hour later, when the schedule lets it run again.
    private Task ReadLaterAsync()
    {
        _h.Time.Advance(TimeSpan.FromMinutes(30));
        return _h.App.ReadCalendarAsync(Ct);
    }

    private static CancellationToken Ct => CoreHarness.Ct;

    // Thursday 09:00 in the test zone: when a step due on Thursday becomes due.
    private static DateTimeOffset Due => CoreHarness.StartOfDay(Thursday);

    private static ProviderCall HaikuCall => new("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, "claude-haiku-5-5", 12, 21400, 9800, 96, 0.031);

    [Fact]
    public async Task A_read_covers_today_and_get_status_says_when_and_that_the_hold_is_active()
    {
        _h.Time.SetUtcNow(Due.AddHours(-2));

        await _h.App.ReadCalendarAsync(Ct);

        Assert.Equal([MeetingHold.Window(Due.AddHours(-2), CoreHarness.Zone)], _calendar.Reads);
        var status = await _h.App.GetStatusAsync(Ct);
        Assert.True(status.MeetingHoldActive);
        Assert.Equal(Due.AddHours(-2), status.CalendarReadAt);
    }

    [Fact]
    public async Task A_step_due_inside_a_busy_meeting_waits_for_its_end_and_the_flyout_has_no_inactive_mark()
    {
        await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));
        _calendar.Holding(FakeCalendar.Event("Billing sync", Due.AddMinutes(-30), TimeSpan.FromHours(1)));
        _h.Time.SetUtcNow(Due.AddHours(-1));
        await _h.App.ReadCalendarAsync(Ct);

        await _h.PollAtAsync(Due);
        Assert.Null(await _h.FlyoutAsync());

        _h.Time.SetUtcNow(Due.AddMinutes(30));
        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.Single(flyout.Decisions);
        Assert.False(flyout.MeetingHoldInactive);
    }

    [Fact]
    public async Task A_meeting_gone_from_the_next_read_holds_nothing_any_more()
    {
        await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));
        _calendar.ThenRead(CalendarRead.Ok([FakeCalendar.Event("Billing sync", Due.AddMinutes(-30), TimeSpan.FromHours(1))]));
        _h.Time.SetUtcNow(Due.AddHours(-1));
        await _h.App.ReadCalendarAsync(Ct);
        await _h.PollAtAsync(Due);
        Assert.Null(await _h.FlyoutAsync());

        await _h.App.ReadCalendarAsync(Ct);

        Assert.NotNull(await _h.FlyoutAsync());
    }

    // A read stopped because the connector offered a write
    // tool is treated as the connector gone, its own kind kept on the record.
    [Theory]
    [InlineData(SourceFailureKind.NotAvailable)]
    [InlineData(SourceFailureKind.NotReadOnly)]
    public async Task The_connector_gone_raises_one_notice_at_once_and_makes_the_hold_inactive_until_a_probe_answers(SourceFailureKind kind)
    {
        await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));
        _calendar.Holding(FakeCalendar.Event("Billing sync", Due.AddMinutes(-30), TimeSpan.FromHours(1)));
        _h.Time.SetUtcNow(Due.AddHours(-2));
        await _h.App.ReadCalendarAsync(Ct);
        _calendar.ThenRead(kind == SourceFailureKind.NotAvailable ? FakeCalendar.NotAvailable : FakeCalendar.NotReadOnly);

        _h.Time.SetUtcNow(Due.AddHours(-1));
        await _h.App.ReadCalendarAsync(Ct);

        var notice = Assert.Single(await _h.App.ListDecisionsAsync(Ct));
        Assert.Equal(kind, Assert.Single((await _h.App.GetStatusAsync(Ct)).FailingSources).Kind);
        Assert.Equal((DecisionKind.SourceUnreachable, _calendar.Name), (notice.Kind, notice.Source));
        Assert.False((await _h.App.GetStatusAsync(Ct)).MeetingHoldActive);
        await _h.PollAtAsync(Due);
        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.True(flyout.MeetingHoldInactive);
        Assert.Contains(flyout.Decisions, d => d.Kind == DecisionKind.StepsDue);

        // Not available: the next reads only probe, and no second notice is raised.
        _calendar.ThenProbe(FakeCalendar.NotAvailable);
        await _h.App.ReadCalendarAsync(Ct);
        Assert.Equal((2, 1), (_calendar.Reads.Count, _calendar.Probes));
        Assert.Single(await _h.App.ListDecisionsAsync(Ct), d => d.Kind == DecisionKind.SourceUnreachable);

        // The probe answers: the calendar is read at once, the notice is withdrawn and the hold is active again.
        await ReadLaterAsync();
        Assert.Equal((3, 2), (_calendar.Reads.Count, _calendar.Probes));
        Assert.DoesNotContain(await _h.App.ListDecisionsAsync(Ct), d => d.Kind == DecisionKind.SourceUnreachable);
        Assert.True((await _h.App.GetStatusAsync(Ct)).MeetingHoldActive);
    }

    [Fact]
    public async Task A_probe_that_fails_otherwise_keeps_the_calendar_not_available_and_the_hold_inactive()
    {
        _calendar.Holding(FakeCalendar.Event("Billing sync", Due.AddMinutes(-30), TimeSpan.FromHours(1)));
        await _h.App.ReadCalendarAsync(Ct);
        _calendar.ThenRead(FakeCalendar.NotAvailable);
        await ReadLaterAsync();
        var timeout = CalendarRead.Failed(SourceFailureKind.Unreachable, "Claude Code did not answer within 300 s; the call was stopped.");
        _calendar.ThenProbe(timeout).ThenProbe(timeout);

        await ReadLaterAsync();
        await ReadLaterAsync();

        Assert.False((await _h.App.GetStatusAsync(Ct)).MeetingHoldActive);
        Assert.Equal((2, 2), (_calendar.Reads.Count, _calendar.Probes));
    }

    [Fact]
    public async Task Another_failure_counts_as_a_sources_and_the_last_read_keeps_holding()
    {
        _calendar.Holding(FakeCalendar.Event("Billing sync", Due.AddMinutes(-30), TimeSpan.FromHours(1)));
        _h.Time.SetUtcNow(Due.AddHours(-3));
        await _h.App.ReadCalendarAsync(Ct);
        var timeout = CalendarRead.Failed(SourceFailureKind.Unreachable, "Claude Code did not answer within 300 s; the call was stopped.");
        _calendar.ThenRead(timeout).ThenRead(timeout).ThenRead(timeout);

        await ReadLaterAsync();
        await ReadLaterAsync();
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));
        Assert.True((await _h.App.GetStatusAsync(Ct)).MeetingHoldActive);
        await ReadLaterAsync();

        Assert.Equal(_calendar.Name, Assert.Single(await _h.App.ListDecisionsAsync(Ct)).Source);
        Assert.Equal(0, _calendar.Probes);
        var status = await _h.App.GetStatusAsync(Ct);
        Assert.True(status.MeetingHoldActive);
        Assert.Equal(Due.AddHours(-3), status.CalendarReadAt);
        Assert.Equal(_calendar.Name, Assert.Single(status.FailingSources).Source);
    }

    [Fact]
    public async Task Once_no_event_of_today_is_still_to_end_nothing_is_read_until_the_next_start_of_day()
    {
        _calendar.Holding(FakeCalendar.Event("Billing sync", Due.AddHours(-3), TimeSpan.FromHours(1)));
        _h.Time.SetUtcNow(Due.AddHours(9));
        await _h.App.ReadCalendarAsync(Ct);

        _h.Time.SetUtcNow(Due.AddHours(10));
        await _h.App.ReadCalendarAsync(Ct);
        _h.Time.SetUtcNow(Due.AddDays(1).AddMinutes(-1));
        await _h.App.ReadCalendarAsync(Ct);
        Assert.Single(_calendar.Reads);

        _h.Time.SetUtcNow(Due.AddDays(1));
        await _h.App.ReadCalendarAsync(Ct);
        Assert.Equal(2, _calendar.Reads.Count);
    }

    [Fact]
    public async Task A_read_asked_before_its_time_does_nothing()
    {
        _calendar.Holding(FakeCalendar.Event("Billing sync", Due, TimeSpan.FromHours(1)));
        _h.Time.SetUtcNow(Due.AddHours(-2));
        await _h.App.ReadCalendarAsync(Ct);

        _h.Time.Advance(TimeSpan.FromMinutes(29));
        await _h.App.ReadCalendarAsync(Ct);
        Assert.Single(_calendar.Reads);
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.App.ReadCalendarAsync(Ct);
        Assert.Equal(2, _calendar.Reads.Count);
    }

    [Fact]
    public async Task Each_read_records_what_it_cost_as_a_calendar_read()
    {
        _calendar.ThenRead(CalendarRead.Ok([], HaikuCall));

        await _h.App.ReadCalendarAsync(Ct);

        var totals = Assert.Single((await _h.App.GetStatusAsync(Ct)).ProviderCalls.Last7Days);
        Assert.Equal(("ClaudeSubscription", "claude-haiku-5-5", 1, 0.031), (totals.Provider, totals.Model, totals.Calls, totals.CostUsd));
    }

    [Fact]
    public async Task Without_a_calendar_a_read_does_nothing_and_the_hold_stays_inactive()
    {
        using var none = new CoreHarness();

        await none.App.ReadCalendarAsync(Ct);

        var status = await none.App.GetStatusAsync(Ct);
        Assert.False(status.MeetingHoldActive);
        Assert.Null(status.CalendarReadAt);
    }
}
