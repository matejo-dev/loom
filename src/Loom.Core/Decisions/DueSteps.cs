using Loom.Core.Application;
using Loom.Core.Plans;

namespace Loom.Core.Decisions;

/// <summary>What changed a confirmed plan, which decides what settling it may do.</summary>
internal enum Occasion
{
    /// <summary>The plan was just confirmed: the steps due now go into one decision already deferred.</summary>
    Confirmation,

    /// <summary>A command changed one of its steps or answered one of its decisions.</summary>
    Command,

    /// <summary>A poll: time triggers latch and next prompt times are honoured.</summary>
    Poll,
}

/// <summary>
/// A plan after settling: the plan, the events of its steps' transitions, the decisions opened and the decisions changed,
/// each with the disposition it was read with (the compare-and-set).
/// </summary>
internal sealed record Settled(
    Plan Plan,
    IReadOnlyList<PlanEvent> Events,
    IReadOnlyList<Decision> Opened,
    IReadOnlyList<(Decision Decision, DecisionDisposition Expected)> Changed);

/// <summary>
/// The rules of due steps and their decisions, one pure function of a confirmed plan, its
/// decisions and the time. Every command that changes a step and every poll ends by settling the plans it touched, so
/// the rules hold whichever surface or timer made the change.
/// </summary>
internal static class DueSteps
{
    // In the order of their grid of two columns: done and drop, the two quick snoozes, then postpone on a row of its own.
    private static readonly IReadOnlyList<DecisionOptionKind> ReminderOptions =
    [
        DecisionOptionKind.Done,
        DecisionOptionKind.Drop,
        DecisionOptionKind.SnoozeOneHour,
        DecisionOptionKind.SnoozeUntilStartOfDay,
        DecisionOptionKind.Postpone,
    ];

    /// <summary>
    /// Settles <paramref name="plan"/>, in order: triggers latch (a time, or a meeting's end, on a poll at or after it; another step once it is
    /// done, or dropped, after handing on what it still waited on); pending steps whose triggers all hold become due, with one decision per firing trigger;
    /// on a poll, due steps whose next prompt time passed are asked again, unless a decision about them is
    /// open or presented; every "I will tell you" condition still waiting has its "it happened?" decision; a decision left
    /// with no step to ask about is withdrawn. A candidate, a rejected plan and a plan confirmed in shadow mode are never
    /// evaluated.
    /// </summary>
    public static Settled Settle(
        Plan plan, IReadOnlyList<Decision> decisions, DateTimeOffset now, Occasion occasion, TimeSpan pollInterval)
    {
        if (plan.Status != PlanStatus.Confirmed || plan.ConfirmedInShadowMode)
        {
            return new Settled(plan, [], [], []);
        }

        var ended = plan.Steps.Where(s => s.State is StepState.Done or StepState.Dropped).Select(s => s.Id).ToHashSet();
        var dropped = plan.Steps.Where(s => s.State == StepState.Dropped).ToDictionary(s => s.Id);
        // A step whose owner is not stated is never evaluated until the user answers whose it is: its triggers do not latch, it never becomes due and its conditions are not asked about. Nor is a step
        // written down with no reminder: it waits on the user's list.
        var steps = plan.Steps
            .Select(s => s is { State: StepState.Pending, OwnerNotStated: false, NoPrompt: false }
                ? s with { Triggers = [.. HandedOn(s.Triggers, dropped).Select(t => Latch(t, ended, now, occasion))] }
                : s)
            .ToList();

        var events = new List<PlanEvent>();
        var newlyDue = new List<(Step Step, Trigger? Firing)>();
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is { State: StepState.Pending, OwnerNotStated: false, NoPrompt: false } step && step.Triggers.All(t => t.LatchedAt is not null))
            {
                // At confirmation no trigger fired: the user is looking at the steps.
                var firing = occasion == Occasion.Confirmation ? null : step.Triggers.MaxBy(t => t.LatchedAt);
                steps[i] = step with { State = StepState.Due, Late = LateSince(firing, pollInterval) };
                events.Add(new PlanEvent(plan.Id, now, PlanEventKind.StepDue, null, null, step.Id));
                newlyDue.Add((steps[i], firing));
            }
        }

        var opened = new List<Decision>();
        var disposition = occasion == Occasion.Confirmation ? DecisionDisposition.Deferred : DecisionDisposition.Open;
        foreach (var group in newlyDue.GroupBy(d => FiringTarget(d.Firing)))
        {
            opened.Add(StepsDue(plan.Id, [.. group.Select(d => d.Step.Id)], group.First().Firing, disposition, now));
        }

        if (occasion == Occasion.Poll)
        {
            Prompt(plan.Id, steps, decisions, now, opened);
        }

        foreach (var step in steps.Where(s => s.State == StepState.Pending))
        {
            if (step.OwnerNotStated)
            {
                if (!decisions.Any(d => Live(d) && d.Kind == DecisionKind.OwnerNotStated && d.Steps[0] == step.Id))
                {
                    opened.Add(StepOwners.Question(plan.Id, step.Id, now));
                }

                continue;
            }

            foreach (var condition in step.Triggers.OfType<UserAssertedTrigger>().Where(t => t.LatchedAt is null))
            {
                if (!decisions.Any(d => Live(d) && d.Kind == DecisionKind.ConditionHappened && d.Steps[0] == step.Id && Equals(d.Trigger, condition)))
                {
                    opened.Add(new Decision(
                        DecisionId.New(), DecisionKind.ConditionHappened, plan.Id, [step.Id], condition,
                        [new DecisionOption(step.Id, DecisionOptionKind.ItHappened)],
                        DecisionDisposition.Deferred, now, null, now, null, []));
                }
            }
        }

        // Each decision opened about a step starts its recurrence over.
        foreach (var id in opened.Where(d => d.Kind == DecisionKind.StepsDue).SelectMany(d => d.Steps))
        {
            var index = steps.FindIndex(s => s.Id == id);
            steps[index] = steps[index] with { NextPromptAt = now + steps[index].Recurrence };
        }

        var settled = plan with { Steps = steps };
        List<(Decision, DecisionDisposition)> changed =
        [
            .. decisions
                .Where(d => Live(d) && Waiting(d, steps).Count == 0)
                .Select(d => (d with { Disposition = DecisionDisposition.Withdrawn, WithdrawnAt = now }, d.Disposition)),
        ];

        return new Settled(settled, events, opened, changed);
    }

    /// <summary>
    /// The steps <paramref name="decision"/> still asks about: for steps due, those still due; for "it happened?", the step
    /// while it still waits on that condition; for "mark this step done?" and "change this step?", the step until it is done
    /// or dropped; for "yours, someone else's (who?), or nobody's?", the step while it is pending and its owner not stated.
    /// An answer names exactly these.
    /// </summary>
    public static IReadOnlyList<StepId> Waiting(Decision decision, IReadOnlyList<Step> steps) =>
    [
        .. decision.Steps.Where(id => steps.FirstOrDefault(s => s.Id == id) is { } step && decision.Kind switch
        {
            DecisionKind.StepsDue => step.State == StepState.Due,
            DecisionKind.MarkStepDone or DecisionKind.ChangeStep => step.State is StepState.Pending or StepState.Due,
            DecisionKind.OwnerNotStated => step is { State: StepState.Pending, OwnerNotStated: true },
            _ => step.State == StepState.Pending && step.Triggers.Contains(decision.Trigger!),
        }),
    ];

    /// <summary>
    /// "Mark this step done?" or "change this step?" about one step, answered yes or
    /// no: created deferred, so it is asked in the digest and not in a flyout, like the other kinds that raise no flyout.
    /// </summary>
    public static Decision YesOrNo(DecisionKind kind, PlanId plan, StepId step, NewValue? value, DateTimeOffset now) =>
        new(
            DecisionId.New(), kind, plan, [step], null,
            [new DecisionOption(step, DecisionOptionKind.Yes), new DecisionOption(step, DecisionOptionKind.No)],
            DecisionDisposition.Deferred, now, null, now, null, [], NewValue: value);

    /// <summary>
    /// A decision about due steps of <paramref name="plan"/>: every step is a reminder, answered done,
    /// dropped, snoozed or postponed; a work item step too, since loom writes to no work tracker and the user
    /// does the work item.
    /// </summary>
    public static Decision StepsDue(
        PlanId plan, IReadOnlyList<StepId> asked, Trigger? firing, DecisionDisposition disposition, DateTimeOffset now) =>
        new(
            DecisionId.New(), DecisionKind.StepsDue, plan, asked, firing,
            [.. asked.SelectMany(id => ReminderOptions.Select(kind => new DecisionOption(id, kind)))],
            disposition, now, null, disposition == DecisionDisposition.Deferred ? now : null, null, []);

    /// <summary>Not yet answered nor withdrawn: listed, answerable, and counted by the rule of one decision per step.</summary>
    public static bool Live(Decision decision) =>
        decision.Disposition is DecisionDisposition.Open or DecisionDisposition.Presented or DecisionDisposition.Deferred;

    // The trigger's binding words and read progress belong to the step, not the card.
    private static Trigger? FiringTarget(Trigger? trigger) => trigger switch
    {
        WatchedTrigger watched => watched with { Condition = null, LatchedAt = null, Watermark = null, Blocked = null },
        { } firing => firing with { Condition = null, LatchedAt = null },
        null => null,
    };

    private static Trigger Latch(Trigger trigger, HashSet<StepId> ended, DateTimeOffset now, Occasion occasion) => trigger switch
    {
        { LatchedAt: not null } => trigger,
        TimeTrigger time when occasion == Occasion.Poll && time.At <= now => trigger with { LatchedAt = now },
        MeetingTrigger meeting when occasion == Occasion.Poll && meeting.End <= now => trigger with { LatchedAt = now },
        AfterStepTrigger after when ended.Contains(after.Step) => trigger with { LatchedAt = now },
        _ => trigger,
    };

    // A wait on a dropped step brings along what that step still waited on, as when a step is removed from a candidate:
    // the step waits on it instead of becoming due at once. The wait on the dropped step
    // itself then latches, so this hands on once.
    private static IEnumerable<Trigger> HandedOn(IEnumerable<Trigger> triggers, IReadOnlyDictionary<StepId, Step> dropped) =>
        triggers.SelectMany(t => t is AfterStepTrigger { LatchedAt: null } after && dropped.TryGetValue(after.Step, out var gone)
                ? HandedOn(gone.Triggers.Where(u => u.LatchedAt is null), dropped).Prepend(t)
                : [t])
            .Distinct();

    // A time trigger latched by a poll that started more than one poll interval after its instant.
    private static DateTimeOffset? LateSince(Trigger? firing, TimeSpan pollInterval) =>
        firing is TimeTrigger time && time.LatchedAt - time.At > pollInterval ? time.At : null;

    // A due step whose next prompt time passed is asked again in one decision per plan, unless a decision about it is open
    // or presented: then its prompt time moves on by one interval.
    private static void Prompt(PlanId plan, List<Step> steps, IReadOnlyList<Decision> decisions, DateTimeOffset now, List<Decision> opened)
    {
        List<StepId> asked = [];
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is { State: StepState.Due, NextPromptAt: { } at } step && at <= now)
            {
                if (decisions.Any(d => d.Disposition is DecisionDisposition.Open or DecisionDisposition.Presented && d.Steps.Contains(step.Id)))
                {
                    steps[i] = step with { NextPromptAt = at + step.Recurrence };
                }
                else
                {
                    asked.Add(step.Id);
                }
            }
        }

        if (asked.Count > 0)
        {
            opened.Add(StepsDue(plan, asked, null, DecisionDisposition.Open, now));
        }
    }
}
