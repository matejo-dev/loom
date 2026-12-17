using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Plans;

namespace Loom.Core.Presenting;

/// <summary>
/// The panel's tab "Your list": which steps it holds, in what order, and when each reminds in
/// the core's words, so that the page only draws them. It holds every step still waiting in the confirmed
/// plans that has no card of its own: no step of a candidate or of a plan confirmed in shadow mode (a card of *Waiting*),
/// and no step a decision not yet answered still asks about (open, presented or deferred: it is on that card, "No card
/// twice"). Steps with a time come first, by that time; then the steps waiting on another step, a PR or a work
/// item, by their plan's first seen; then the steps with no reminder, by first seen.
/// </summary>
internal static class YourList
{
    /// <summary>
    /// The steps of the list, in its order, each with its plan and its "when" words.
    /// </summary>
    /// <param name="confirmed">Every confirmed plan.</param>
    /// <param name="live">Every decision not yet answered nor withdrawn.</param>
    /// <param name="firstSeen">When loom first saw a plan.</param>
    /// <param name="settings">The user's zone, for the words of a time.</param>
    public static IReadOnlyList<(Step Step, Plan Plan, string When)> Of(
        IEnumerable<Plan> confirmed, IReadOnlyList<Decision> live, Func<Plan, DateTimeOffset> firstSeen, LoomSettings settings)
    {
        var rows = confirmed
            .Where(p => p is { Status: PlanStatus.Confirmed, ConfirmedInShadowMode: false })
            .SelectMany(plan =>
            {
                // A step is on a card while a live decision still asks about it: the steps that card shows.
                var onCards = live
                    .Where(d => d.Plan == plan.Id)
                    .SelectMany(d => DueSteps.Waiting(d, plan.Steps))
                    .ToHashSet();
                var seen = firstSeen(plan);
                return plan.Steps
                    .Where(s => s.State is StepState.Pending or StepState.Due && !onCards.Contains(s.Id))
                    .Select(s => (Step: s, Plan: plan, Reminds: Reminds(s), Seen: seen));
            })
            .ToList();

        // A stable sort: steps falling due together, or first seen together, keep their plans' and their plan's order.
        return
        [
            .. rows
                .OrderBy(r => r.Reminds.Group)
                .ThenBy(r => r.Reminds.Group == Group.Time ? r.Reminds.At!.Value : r.Seen)
                .ThenBy(r => r.Seen)
                .Select(r => (r.Step, r.Plan, Words(r.Step, r.Plan, settings))),
        ];
    }

    // The list's three groups, in its order.
    private enum Group
    {
        Time,
        Waiting,
        NoReminder,
    }

    // A step's group, and for a step with a time, that time. A step due reminds at its next prompt time, once a snooze or a
    // postponement answered its decision. A pending step has a time when every
    // trigger it still waits on is one, a meeting's end included; the latest, since all must hold. A step due that nothing
    // will ask about again, and a pending step that waits on nothing, have no reminder.
    private static (Group Group, DateTimeOffset? At) Reminds(Step step)
    {
        if (step.NoPrompt)
        {
            return (Group.NoReminder, null);
        }

        if (step.State == StepState.Due)
        {
            return step.NextPromptAt is { } next ? (Group.Time, next) : (Group.NoReminder, null);
        }

        var waiting = Unlatched(step);
        if (waiting.Count == 0)
        {
            return (Group.NoReminder, null);
        }

        var times = waiting.Select(TimeOf).ToList();
        return times.All(t => t is not null) ? (Group.Time, times.Max()) : (Group.Waiting, null);
    }

    // The instant a time-like trigger falls due at: a time, or a meeting's end; null for every other trigger.
    private static DateTimeOffset? TimeOf(Trigger trigger) => trigger switch
    {
        TimeTrigger time => time.At,
        MeetingTrigger meeting => meeting.End,
        _ => null,
    };

    // When the step reminds, in words: a time as the cards write one; what it
    // still waits on as the candidate's card says it, joined by "and" since all must hold; "no reminder" otherwise.
    private static string Words(Step step, Plan plan, LoomSettings settings) => Reminds(step) switch
    {
        { Group: Group.NoReminder } => "no reminder",
        { At: { } next } when step.State == StepState.Due => FlyoutBuilder.When(next, settings),
        _ => string.Join(
            " and ",
            Unlatched(step).Select(t => t is TimeTrigger time ? FlyoutBuilder.When(time.At, settings) : FlyoutBuilder.WaitsFor(t, plan, settings))),
    };

    private static List<Trigger> Unlatched(Step step) => [.. step.Triggers.Where(t => t.LatchedAt is null)];
}
