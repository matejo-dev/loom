using FsCheck.Xunit;
using Loom.Core.Decisions;
using Loom.Core.Presenting;
using static Loom.Core.Tests.Presenting.PresentWorld;

namespace Loom.Core.Tests.Presenting;

/// <summary>
/// The present function's rules as properties: no flyout inside a
/// meeting, the grouping window, held items shown together
/// when the hold ends. Each byte of a script is one thing in the world present sees: its low bits pick what,
/// the others how long before now.
/// </summary>
public sealed class PresentProperties
{
    // One digest a day, at the start of day: the properties about the window and the candidates span the hours after one
    // digest time and before the next, which the default's second digest at 14:00 would cut short.
    private static readonly Loom.Core.Application.LoomSettings OneDigest = CoreHarness.Settings with { DigestTimes = [CoreHarness.Settings.StartOfDay] };

    [Property(MaxTest = 300)]
    public void No_flyout_is_raised_at_a_time_inside_any_calendar_meeting(byte[] script, byte meetingStart, byte meetingLength, byte into)
    {
        var start = Thursday9.AddMinutes(meetingStart * 3);
        var length = TimeSpan.FromMinutes(1 + meetingLength);
        var now = start + (length * (into / 256.0));
        var world = Decode(script, now);
        var calendar = CalendarView.With(
            new BusyInterval(start.AddHours(-5), start.AddHours(-4)),
            new BusyInterval(start, start + length),
            new BusyInterval(start + length + TimeSpan.FromHours(2), start + length + TimeSpan.FromHours(3)));

        var presented = Present.Flyout(Input(now, world.Decisions, world.Items, calendar, world.LastShown, world.LastDigest));

        Assert.Null(presented);
    }

    [Property(MaxTest = 300)]
    public void Outside_meetings_the_presented_decisions_are_always_on_screen_and_the_open_ones_join_only_once_the_window_since_the_last_flyout_has_passed(
        byte[] script, byte minutes)
    {
        // Today's digest is shown and closed, so that only decisions can be on screen.
        var now = Thursday9.AddMinutes(minutes * 2);
        var world = Decode(script, now);
        var windowPassed = world.LastShown is not { } last || now - last >= Window;
        var expected = world.Decisions
            .Where(d => d.Disposition == DecisionDisposition.Presented || (windowPassed && d.Disposition == DecisionDisposition.Open))
            .Select(d => d.Id)
            .ToHashSet();

        var presented = Present.Flyout(Input(now, world.Decisions, world.Items, lastShown: world.LastShown, lastDigest: DigestClosedAt(Thursday9), settings: OneDigest));

        if (expected.Count == 0)
        {
            Assert.Null(presented);
        }
        else
        {
            Assert.NotNull(presented);
            Assert.Equal(expected, presented.Decisions.ToHashSet());
            Assert.Null(presented.Digest);
        }
    }

    [Property(MaxTest = 200)]
    public void Every_decision_held_by_a_meeting_is_shown_in_one_flyout_when_the_meeting_ends(byte[] opened, byte meetingLength)
    {
        var start = Thursday9.AddMinutes(30);
        var end = start + TimeSpan.FromMinutes(61 + meetingLength);
        var calendar = CalendarView.With(new BusyInterval(start, end));
        var held = opened.Select(b => Open(start + ((end - start) * (b / 256.0)))).ToList();
        var lastShown = start.AddMinutes(-10);

        var during = held.Select(d => Present.Flyout(Input(d.OpenedAt, held.Where(h => h.OpenedAt <= d.OpenedAt), calendar: calendar, lastShown: lastShown, lastDigest: DigestClosedAt(Thursday9))));
        var after = Present.Flyout(Input(end, held, calendar: calendar, lastShown: lastShown, lastDigest: DigestClosedAt(Thursday9)));

        Assert.All(during, Assert.Null);
        if (held.Count == 0)
        {
            Assert.Null(after);
        }
        else
        {
            Assert.NotNull(after);
            Assert.Equal(held.Select(d => d.Id).ToHashSet(), after.Decisions.ToHashSet());
        }
    }

    [Property(MaxTest = 200)]
    public void A_deferred_answered_or_withdrawn_decision_is_never_among_the_decisions_on_screen(byte[] script, byte minutes)
    {
        var now = Thursday9.AddMinutes(minutes * 4);
        var world = Decode(script, now);

        var presented = Present.Flyout(Input(now, world.Decisions, world.Items, lastShown: world.LastShown, lastDigest: world.LastDigest));

        var notOnScreen = world.Decisions
            .Where(d => d.Disposition is DecisionDisposition.Deferred or DecisionDisposition.Answered or DecisionDisposition.Withdrawn)
            .Select(d => d.Id);
        Assert.Empty((presented?.Decisions ?? []).Intersect(notOnScreen));
    }

    [Property(MaxTest = 300)]
    public void A_candidate_waiting_is_listed_by_every_new_digest_whose_end_is_after_its_proposal_and_by_no_other(
        byte proposedHoursAgo, byte lastDigestDaysAgo, byte minutes)
    {
        // Friday, between the digest time and the evening; the last digest shown and closed one to ten days earlier.
        var until = Thursday9.AddDays(1);
        var now = until.AddMinutes(minutes * 3);
        var proposed = now.AddMinutes(-1 - (proposedHoursAgo * 60));
        var candidate = Candidate(proposed);

        var presented = Present.Flyout(Input(now, items: [candidate], lastDigest: DigestClosedAt(until.AddDays(-1 - (lastDigestDaysAgo % 10))), settings: OneDigest));

        if (proposed < until)
        {
            Assert.NotNull(presented);
            var digest = Assert.IsType<DigestPresentation>(presented.Digest);
            Assert.Equal(until, digest.Until);
            Assert.Equal([candidate], digest.Items);
        }
        else
        {
            Assert.Null(presented);
        }
    }
}
