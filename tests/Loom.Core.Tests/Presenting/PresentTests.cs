using Loom.Core.Presenting;
using static Loom.Core.Tests.Presenting.PresentWorld;

namespace Loom.Core.Tests.Presenting;

/// <summary>
/// The present function on chosen states: the digest's time, its range and its
/// contents, and how the grouping window and the meeting rule hold it like any new flyout. The application's own use of it
/// is tested through <c>LoomApp</c> in <c>FlyoutTests</c> and <c>DigestTests</c>.
/// </summary>
public sealed class PresentTests
{
    private static readonly DateTimeOffset Wednesday9 = Thursday9.AddDays(-1);

    [Fact]
    public void The_first_open_decision_is_shown_at_once_when_no_flyout_showed_anything_within_the_window()
    {
        var open = Open(Thursday9.AddMinutes(10));

        var presented = Present.Flyout(Input(Thursday9.AddMinutes(10), [open], lastShown: Thursday9.AddMinutes(-61), lastDigest: DigestClosedAt(Thursday9)));

        Assert.NotNull(presented);
        Assert.Equal([open.Id], presented.Decisions);
    }

    [Fact]
    public void At_the_digest_time_one_digest_lists_what_was_deferred_and_what_entered_the_panel_since_the_end_of_the_last_digest()
    {
        var deferredSince = Deferred(Wednesday9.AddHours(1));
        var deferredBefore = Deferred(Wednesday9.AddHours(-1));
        var candidate = Candidate(Wednesday9.AddHours(2));
        var shadow = Shadow(Wednesday9.AddHours(3));
        var notAnalysedBefore = NotAnalysed(Wednesday9.AddHours(-2));
        var open = Open(Thursday9.AddMinutes(-30));

        var presented = Present.Flyout(Input(
            Thursday9, [deferredSince, deferredBefore, open], [candidate, shadow, notAnalysedBefore], lastDigest: DigestClosedAt(Wednesday9)));

        Assert.NotNull(presented);
        Assert.Equal([open.Id], presented.Decisions);
        var digest = Assert.IsType<DigestPresentation>(presented.Digest);
        Assert.Equal(((DateTimeOffset?)Wednesday9, Thursday9), (digest.From, digest.Until));
        Assert.Equal([deferredSince.Id], digest.Decisions);
        Assert.Empty(digest.Stale);
        Assert.Equal([candidate, shadow], digest.Items);
    }

    [Fact]
    public void A_digest_with_nothing_new_since_the_last_one_is_not_shown()
    {
        var presented = Present.Flyout(Input(
            Thursday9.AddMinutes(5), [Deferred(Wednesday9.AddMinutes(-1))], [NotAnalysed(Wednesday9.AddHours(-3))], lastDigest: DigestClosedAt(Wednesday9)));

        Assert.Null(presented);
    }

    [Fact]
    public void The_first_digest_lists_everything_up_to_its_time_and_what_enters_after_the_digest_time_waits_for_the_next_one()
    {
        var before = NotAnalysed(Wednesday9.AddHours(1));
        var after = Deferred(Thursday9.AddMinutes(10));

        var first = Present.Flyout(Input(Thursday9.AddMinutes(30), [after], [before]));
        var sameDay = Present.Flyout(Input(Thursday9.AddMinutes(40), [after], [before], lastShown: Thursday9.AddMinutes(30), lastDigest: new ShownDigest(null, Thursday9, Closed: true)));
        var nextDay = Present.Flyout(Input(Thursday9.AddDays(1), [after], [before], lastShown: Thursday9.AddMinutes(30), lastDigest: new ShownDigest(null, Thursday9, Closed: true)));

        var digest = Assert.IsType<DigestPresentation>(Assert.IsType<Presentation>(first).Digest);
        Assert.Equal(((DateTimeOffset?)null, Thursday9), (digest.From, digest.Until));
        Assert.Equal([before], digest.Items);
        Assert.Empty(digest.Decisions);
        Assert.Null(sameDay);
        var next = Assert.IsType<DigestPresentation>(Assert.IsType<Presentation>(nextDay).Digest);
        Assert.Equal(((DateTimeOffset?)Thursday9, Thursday9.AddDays(1)), (next.From, next.Until));
        Assert.Equal([after.Id], next.Decisions);
        Assert.Empty(next.Items);
    }

    [Fact]
    public void A_digest_time_with_nothing_to_list_is_skipped_and_the_next_digest_starts_from_the_last_one_shown()
    {
        var deferred = Deferred(Thursday9.AddHours(2));

        var thursday = Present.Flyout(Input(Thursday9, [deferred], lastDigest: DigestClosedAt(Wednesday9)));
        var friday = Present.Flyout(Input(Thursday9.AddDays(1), [deferred], lastDigest: DigestClosedAt(Wednesday9)));

        Assert.Null(thursday);
        var digest = Assert.IsType<DigestPresentation>(Assert.IsType<Presentation>(friday).Digest);
        Assert.Equal(((DateTimeOffset?)Wednesday9, Thursday9.AddDays(1)), (digest.From, digest.Until));
        Assert.Equal([deferred.Id], digest.Decisions);
    }

    [Fact]
    public void A_deferred_decision_is_listed_again_marked_stale_by_the_digest_whose_range_holds_the_end_of_its_seventh_day()
    {
        var deferred = Deferred(Wednesday9.AddHours(1));
        var staleAt = deferred.DeferredAt!.Value + CoreHarness.Settings.StaleAfter;

        var dayBefore = Present.Flyout(Input(Thursday9.AddDays(5), [deferred], lastDigest: DigestClosedAt(Thursday9.AddDays(4))));
        var thatDay = Present.Flyout(Input(Thursday9.AddDays(7), [deferred], lastDigest: DigestClosedAt(Thursday9.AddDays(6))));

        Assert.Equal(Wednesday9.AddDays(7).AddHours(1), staleAt);
        Assert.Null(dayBefore);
        var digest = Assert.IsType<DigestPresentation>(Assert.IsType<Presentation>(thatDay).Digest);
        Assert.Equal([deferred.Id], digest.Decisions);
        Assert.Equal([deferred.Id], digest.Stale);
    }

    [Fact]
    public void A_digest_due_within_the_window_after_a_flyout_waits_for_the_window_to_end()
    {
        var deferred = Deferred(Wednesday9.AddHours(1));
        var lastShown = Thursday9.AddMinutes(-10);

        var held = Present.Flyout(Input(Thursday9, [deferred], lastShown: lastShown, lastDigest: DigestClosedAt(Wednesday9)));
        var released = Present.Flyout(Input(Thursday9.AddMinutes(50), [deferred], lastShown: lastShown, lastDigest: DigestClosedAt(Wednesday9)));

        Assert.Null(held);
        Assert.Equal([deferred.Id], Assert.IsType<DigestPresentation>(Assert.IsType<Presentation>(released).Digest).Decisions);
    }

    [Fact]
    public void A_digest_due_during_a_meeting_is_shown_when_the_meeting_ends()
    {
        var deferred = Deferred(Wednesday9.AddHours(1));
        var calendar = CalendarView.With(new BusyInterval(Thursday9.AddMinutes(-30), Thursday9.AddMinutes(45)));

        var held = Present.Flyout(Input(Thursday9.AddMinutes(10), [deferred], calendar: calendar, lastDigest: DigestClosedAt(Wednesday9)));
        var released = Present.Flyout(Input(Thursday9.AddMinutes(45), [deferred], calendar: calendar, lastDigest: DigestClosedAt(Wednesday9)));

        Assert.Null(held);
        Assert.Equal(Thursday9, Assert.IsType<DigestPresentation>(Assert.IsType<Presentation>(released).Digest).Until);
    }

    [Fact]
    public void A_digest_shown_and_not_closed_stays_on_screen_with_what_is_still_deferred_and_is_gone_once_closed()
    {
        var stillDeferred = Deferred(Wednesday9.AddHours(1));
        var candidate = Candidate(Wednesday9.AddHours(2));
        var onScreen = new ShownDigest(Wednesday9, Thursday9, Closed: false);

        // A second decision of that digest was answered since: the application hands present only those not yet answered.
        var open = Present.Flyout(Input(Thursday9.AddMinutes(20), [stillDeferred], [candidate], lastShown: Thursday9, lastDigest: onScreen));
        var closed = Present.Flyout(Input(Thursday9.AddMinutes(20), [stillDeferred], [candidate], lastShown: Thursday9, lastDigest: onScreen with { Closed = true }));

        var digest = Assert.IsType<DigestPresentation>(Assert.IsType<Presentation>(open).Digest);
        Assert.Equal(((DateTimeOffset?)Wednesday9, Thursday9), (digest.From, digest.Until));
        Assert.Equal([stillDeferred.Id], digest.Decisions);
        Assert.Equal([candidate], digest.Items);
        Assert.Null(closed);
    }

    [Fact]
    public void After_the_pc_was_off_the_digest_due_at_the_last_digest_time_is_shown_at_the_first_read_with_what_was_held()
    {
        var deferredFriday = Deferred(Thursday9.AddDays(1).AddHours(6));
        var dueSaturday = Open(Thursday9.AddDays(4).AddMinutes(90));
        var monday1030 = Thursday9.AddDays(4).AddMinutes(90);

        var presented = Present.Flyout(Input(monday1030, [deferredFriday, dueSaturday], lastShown: Thursday9.AddDays(1), lastDigest: DigestClosedAt(Thursday9)));

        Assert.NotNull(presented);
        Assert.Equal([dueSaturday.Id], presented.Decisions);
        var digest = Assert.IsType<DigestPresentation>(presented.Digest);
        Assert.Equal(((DateTimeOffset?)Thursday9, Thursday9.AddDays(4)), (digest.From, digest.Until));
        Assert.Equal([deferredFriday.Id], digest.Decisions);
    }

    [Fact]
    public void The_digest_times_are_a_setting_by_default_the_start_of_day_and_14_00()
    {
        var evening = CoreHarness.Settings with { DigestTimes = [new TimeOnly(18, 0)] };
        var deferred = Deferred(Thursday9.AddHours(1));
        var lastDigest = DigestClosedAt(Thursday9);

        var beforeTwo = Present.Flyout(Input(Thursday9.AddHours(5).AddMinutes(-1), [deferred], lastDigest: lastDigest));
        var atTwo = Present.Flyout(Input(Thursday9.AddHours(5), [deferred], lastDigest: lastDigest));
        var atTwoInTheEvening = Present.Flyout(Input(Thursday9.AddHours(5), [deferred], lastDigest: lastDigest, settings: evening));
        var atSix = Present.Flyout(Input(Thursday9.AddHours(9), [deferred], lastDigest: lastDigest, settings: evening));

        Assert.Null(CoreHarness.Settings.DigestTimes);
        Assert.Null(beforeTwo);
        Assert.Equal(Thursday9.AddHours(5), Assert.IsType<DigestPresentation>(Assert.IsType<Presentation>(atTwo).Digest).Until);
        Assert.Null(atTwoInTheEvening);
        Assert.Equal(Thursday9.AddHours(9), Assert.IsType<DigestPresentation>(Assert.IsType<Presentation>(atSix).Digest).Until);
    }

    [Fact]
    public void Each_digest_of_the_day_lists_what_was_deferred_since_the_one_before_and_every_candidate_waiting()
    {
        var two = Thursday9.AddHours(5);
        var morning = Deferred(Thursday9.AddHours(1));
        var afternoon = Deferred(two.AddHours(1));
        var candidate = Candidate(Wednesday9);

        var atTwo = Assert.IsType<DigestPresentation>(
            Assert.IsType<Presentation>(Present.Flyout(Input(two, [morning, afternoon], [candidate], lastDigest: DigestClosedAt(Thursday9)))).Digest);
        var nextMorning = Assert.IsType<DigestPresentation>(
            Assert.IsType<Presentation>(Present.Flyout(Input(Thursday9.AddDays(1), [morning, afternoon], [candidate], lastDigest: DigestClosedAt(two)))).Digest);

        Assert.Equal(((DateTimeOffset?)Thursday9, two), (atTwo.From, atTwo.Until));
        Assert.Equal([morning.Id], atTwo.Decisions);
        Assert.Equal([candidate], atTwo.Items);
        Assert.Equal(((DateTimeOffset?)two, Thursday9.AddDays(1)), (nextMorning.From, nextMorning.Until));
        Assert.Equal([afternoon.Id], nextMorning.Decisions);
        Assert.Equal([candidate], nextMorning.Items);
    }

    [Theory]
    [InlineData("07:59", "2026-11-04T17:30:00+01:00")]
    [InlineData("12:29", "2026-11-05T08:00:00+01:00")]
    [InlineData("12:30", "2026-11-05T12:30:00+01:00")]
    [InlineData("23:59", "2026-11-05T17:30:00+01:00")]
    public void With_several_digest_times_the_digest_is_due_at_the_latest_at_or_before_now_today_or_yesterday(string now, string due)
    {
        var settings = CoreHarness.Settings with { DigestTimes = [new TimeOnly(12, 30), new TimeOnly(8, 0), new TimeOnly(17, 30)] };
        var at = new DateTimeOffset(new DateOnly(2026, 11, 5).ToDateTime(TimeOnly.ParseExact(now, "HH:mm", System.Globalization.CultureInfo.InvariantCulture)), TimeSpan.FromHours(1));

        var digest = Present.Flyout(Input(at, items: [Candidate(Wednesday9.AddDays(-1))], settings: settings));

        Assert.Equal(DateTimeOffset.Parse(due, System.Globalization.CultureInfo.InvariantCulture), Assert.IsType<DigestPresentation>(Assert.IsType<Presentation>(digest).Digest).Until);
    }

    // ---- Candidates waiting are in every digest ----

    [Fact]
    public void A_candidate_or_a_shadow_plan_waiting_is_listed_by_every_digest_whose_end_is_after_its_proposal_whatever_the_digests_start()
    {
        var candidate = Candidate(Wednesday9.AddDays(-3));
        var shadow = Shadow(Wednesday9.AddDays(-2));
        var notAnalysed = NotAnalysed(Wednesday9.AddDays(-3));

        var presented = Present.Flyout(Input(Thursday9, items: [candidate, shadow, notAnalysed], lastDigest: DigestClosedAt(Wednesday9)));

        var digest = Assert.IsType<DigestPresentation>(Assert.IsType<Presentation>(presented).Digest);
        Assert.Equal(((DateTimeOffset?)Wednesday9, Thursday9), (digest.From, digest.Until));
        Assert.Equal([candidate, shadow], digest.Items);
    }

    [Fact]
    public void A_digest_with_a_candidate_waiting_is_never_empty_and_one_shown_and_closed_does_not_come_back_the_same_day()
    {
        var candidate = Candidate(Wednesday9.AddHours(1));

        var days = Enumerable.Range(1, 5).Select(day => Present.Flyout(Input(
            Wednesday9.AddDays(day), items: [candidate], lastShown: Wednesday9.AddDays(day - 1), lastDigest: DigestClosedAt(Wednesday9.AddDays(day - 1)))));
        var sameDay = Present.Flyout(Input(
            Thursday9.AddHours(3), items: [candidate], lastShown: Thursday9, lastDigest: DigestClosedAt(Thursday9)));

        Assert.All(days, d => Assert.Equal([candidate], Assert.IsType<DigestPresentation>(Assert.IsType<Presentation>(d).Digest).Items));
        Assert.Null(sameDay);
    }

    [Fact]
    public void A_candidate_proposed_at_or_after_the_digest_time_waits_for_the_next_digest()
    {
        var atTheTime = Candidate(Thursday9);
        var after = Candidate(Thursday9.AddHours(2));

        var thursday = Present.Flyout(Input(Thursday9.AddHours(3), items: [atTheTime, after], lastDigest: DigestClosedAt(Wednesday9)));
        var friday = Present.Flyout(Input(Thursday9.AddDays(1), items: [atTheTime, after], lastDigest: DigestClosedAt(Wednesday9)));

        Assert.Null(thursday);
        Assert.Equal([atTheTime, after], Assert.IsType<DigestPresentation>(Assert.IsType<Presentation>(friday).Digest).Items);
    }

    [Fact]
    public void A_digest_on_screen_and_not_closed_keeps_its_candidates_and_a_digest_held_by_the_window_waits_with_them()
    {
        var candidate = Candidate(Wednesday9.AddHours(1));
        var onScreen = new ShownDigest(Wednesday9, Thursday9, Closed: false);

        var stays = Present.Flyout(Input(Thursday9.AddMinutes(20), items: [candidate], lastShown: Thursday9, lastDigest: onScreen));
        var held = Present.Flyout(Input(Thursday9.AddDays(1), items: [candidate], lastShown: Thursday9.AddDays(1).AddMinutes(-10), lastDigest: DigestClosedAt(Thursday9)));

        Assert.Equal([candidate], Assert.IsType<DigestPresentation>(Assert.IsType<Presentation>(stays).Digest).Items);
        Assert.Null(held);
    }
}
