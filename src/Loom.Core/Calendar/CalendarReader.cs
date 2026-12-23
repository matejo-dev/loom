using Loom.Core.Application;
using Loom.Core.Capturing;
using Loom.Core.Decisions;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;
using Loom.Core.Plans;
using Loom.Core.Storage;

namespace Loom.Core.Calendar;

/// <summary>Reads the user's calendar and looks up meetings with named attendees.</summary>
internal sealed class CalendarReader(
    ICalendarSource? calendarSource,
    IOwnerStore store,
    TimeProvider time,
    LoomSettings settings,
    OneAtATimeSection oneAtATime,
    SourceFailures sourceFailures,
    CalendarReadState calendarReadState,
    TranscriptReader transcriptReader)
{
    internal async Task ReadAsync(CancellationToken cancellationToken)
    {
        if (calendarSource is not { } calendar)
        {
            return;
        }

        var (due, notAvailable) = await oneAtATime.RunAsync(() =>
        {
            using var tx = store.Begin();
            var now = time.GetUtcNow();
            if (now < calendarReadState.NextRead(tx, now))
            {
                return (false, false);
            }

            calendarReadState.Started(now);
            return (true, SourceFailures.ConnectorGone(tx, calendar.Name));
        }, cancellationToken);
        if (!due)
        {
            return;
        }

        // No full read until a probe answers; a probe that answers is followed by the read at once.
        if (notAvailable && await calendar.ProbeAsync(cancellationToken) is { Failure: not null } stillGone)
        {
            await oneAtATime.RunAsync(() => CommitCalendar(calendar, stillGone, null), CancellationToken.None);
            return;
        }

        var window = MeetingHold.Window(time.GetUtcNow(), settings.TimeZone);
        var read = await calendar.ReadAsync(window.From, window.Until, cancellationToken);

        // The read is paid for: it is recorded even if the caller cancels while waiting for the section.
        await oneAtATime.RunAsync(() => CommitCalendar(calendar, read, window), CancellationToken.None);
    }

    // A read or a probe recorded in one transaction with its calls. A read replaces the last one and ends any
    // failure, withdrawing its notice; a failure counts on the calendar's own record, and "not available" raises its notice
    // at once, since it is an answer, not a hiccup. A probe that failed carries no window: whatever stopped it,
    // the calendar stays not available until a read succeeds, so that the hold never comes back on the last read meanwhile.
    private bool CommitCalendar(ICalendarSource calendar, CalendarRead read, (DateTimeOffset From, DateTimeOffset Until)? window)
    {
        using var tx = store.Begin();
        var now = time.GetUtcNow();
        calendarReadState.Finished(read);
        if (read.Failure is { } failed)
        {
            var failure = window is null ? failed with { Kind = SourceFailureKind.NotAvailable } : failed;
            sourceFailures.RecordFailure(tx, calendar.Name, calendar.Name, failure, now, noticeAfter: failure.Kind.IsConnectorGone() ? 1 : null);
        }
        else if (window is { } covered)
        {
            transcriptReader.OpenWatchesBeforeReplacingCalendar(tx, now);
            tx.Calendar.Replace(new CalendarSnapshot(now, covered.From, covered.Until, [.. read.Events.OrderBy(e => e.Start)]));
            SourceFailures.Recovered(tx, tx.Sources.Get(calendar.Name) ?? new SourceRecord(calendar.Name, calendar.Name, null, null, 0, null), now);
            FollowMeetings(tx, read.Events, covered, now);
            TranscriptReader.FollowWatches(tx, read.Events, covered, now);
        }

        foreach (var call in read.Calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(null, now, LlmOperation.ReadCalendar, call));
        }

        tx.Commit();
        return true;
    }

    // Every meeting trigger not yet latched of a pending step follows what today's read says of its meeting: moved, it waits on the new end; cancelled, or gone from a read covering its
    // start, the step waits on the condition again, with the meeting's subject in its text, asked in the digest. Settled as a
    // command is, so that a condition back opens its "it happened?" and nothing else latches here.
    private void FollowMeetings(IStoreTransaction tx, IReadOnlyList<CalendarEvent> events, (DateTimeOffset From, DateTimeOffset Until) window, DateTimeOffset now)
    {
        foreach (var plan in tx.Plans.List(PlanStatus.Confirmed).Where(p => !p.Complete))
        {
            var followed = plan with
            {
                Steps =
                [
                    .. plan.Steps.Select(s => s.State != StepState.Pending ? s : s with
                    {
                        Triggers = [.. s.Triggers.Select(t => t is MeetingTrigger meeting ? Meetings.Follow(meeting, events, window.From, window.Until) : t)],
                    }),
                ],
            };
            if (!followed.Steps.SequenceEqual(plan.Steps))
            {
                SettledPlans.Save(tx, plan, DueSteps.Settle(followed, tx.Decisions.Of(plan.Id), now, Occasion.Command, settings.PollInterval));
            }
        }
    }

    // The reads for a person: one per step whose line waits on a meeting
    // with someone no event of today showed, from now to seven days ahead, through the connector's attendee filter, outside
    // the one-at-a-time section as a calendar read is; then the meetings found are asked about in the digest. A read that
    // fails counts as the calendar's failure and is made again at the next poll; while the calendar is not available none is
    // made.
    internal async Task FindMeetingsAsync(CancellationToken cancellationToken)
    {
        if (calendarSource is not { } calendar)
        {
            return;
        }

        var wanted = await oneAtATime.RunAsync(() => MeetingsToFind(calendar), cancellationToken);
        foreach (var (step, filter) in wanted)
        {
            var now = time.GetUtcNow();
            var read = await calendar.ReadWithAsync(filter, now, now + Meetings.ReadAhead, cancellationToken);

            // The read is paid for: it is recorded even if the caller cancels while waiting for the section.
            await oneAtATime.RunAsync(() => CommitMeetingsFound(calendar, step, read), CancellationToken.None);
        }
    }

    // The steps still waiting for a read for a person, each with the filter of that read; none while the calendar is not
    // available. A step that no longer waits for one (done or dropped, its condition answered or bound to something else, or
    // a name that gives no filter the read can quote) stops waiting, in the same transaction, and is never read for.
    private List<(StepId Step, string Filter)> MeetingsToFind(ICalendarSource calendar)
    {
        using var tx = store.Begin();
        if (SourceFailures.ConnectorGone(tx, calendar.Name))
        {
            return [];
        }

        var people = tx.People.List();
        var wanted = new List<(StepId Step, string Filter)>();
        foreach (var plan in tx.Plans.List(PlanStatus.Confirmed).Where(p => p.Steps.Any(s => s.FindMeetingWith is not null)))
        {
            var steps = plan.Steps
                .Select(s => s.FindMeetingWith is { } person && (MeetingCondition(s) is null || Meetings.Filter(person, people) is null)
                    ? s with { FindMeetingWith = null }
                    : s)
                .ToList();
            if (!steps.SequenceEqual(plan.Steps))
            {
                tx.Plans.Update(plan with { Steps = steps }, []);
            }

            wanted.AddRange(steps.Where(s => s.FindMeetingWith is not null).Select(s => (s.Id, Meetings.Filter(s.FindMeetingWith!, people)!)));
        }

        tx.Commit();
        return wanted;
    }

    // A read for a person recorded in one transaction with its calls: a failure as a read of the calendar's, the
    // step still waiting for it; an answer ends the calendar's failure, opens "is it this meeting?" about the step when it
    // found meetings with that person, and the step no longer waits for a read, whatever it found. A step that stopped
    // waiting during the read is left as it is.
    private bool CommitMeetingsFound(ICalendarSource calendar, StepId stepId, CalendarRead read)
    {
        using var tx = store.Begin();
        var now = time.GetUtcNow();
        foreach (var call in read.Calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(null, now, LlmOperation.ReadCalendar, call));
        }

        if (read.Failure is { } failure)
        {
            sourceFailures.RecordFailure(tx, calendar.Name, calendar.Name, failure, now, noticeAfter: failure.Kind.IsConnectorGone() ? 1 : null);
        }
        else
        {
            if (tx.Sources.Get(calendar.Name) is { Failure: not null } failing)
            {
                SourceFailures.Recovered(tx, failing, now);
            }

            if (tx.Plans.OfStep(stepId) is { Status: PlanStatus.Confirmed } plan
                && plan.Steps.Single(s => s.Id == stepId) is { FindMeetingWith: { } person } step
                && MeetingCondition(step) is { } condition)
            {
                var found = Meetings.With(person, tx.People.List(), read.Events, now);
                if (found.Count > 0)
                {
                    tx.Decisions.Insert(MeetingQuestion.Ask(plan.Id, stepId, condition, found, now));
                }

                tx.Plans.Update(plan with { Steps = [.. plan.Steps.Select(s => s.Id == stepId ? s with { FindMeetingWith = null } : s)] }, []);
            }
        }

        tx.Commit();
        return true;
    }

    // The condition a step's read for a person is about: its first condition not yet latched whose text is a meeting clause
    // naming that person, while the step is pending; null otherwise.
    private static UserAssertedTrigger? MeetingCondition(Step step) =>
        step is { State: StepState.Pending, FindMeetingWith: { } person }
            ? step.Triggers.OfType<UserAssertedTrigger>()
                .FirstOrDefault(t => t.LatchedAt is null && string.Equals(Capture.MeetingWith(t.Text), person, StringComparison.Ordinal))
            : null;
}
