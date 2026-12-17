using Loom.Core.Application;
using Loom.Core.Plans;

namespace Loom.Core.Decisions;

/// <summary>A decision answered: the plan it changed, the events of its steps' transitions, and the decision itself.</summary>
/// <param name="Plan">The plan it changed; null for a notice, which is about no plan.</param>
/// <param name="Reminder">The decision asking again about the steps the user said they do themselves, or null.</param>
/// <param name="Others">
/// The other cards the answer settled, each with the disposition it was read with: those about a step the answer left due.
/// </param>
internal sealed record Answered(
    Plan? Plan, IReadOnlyList<PlanEvent> Events, Decision Decision, IReadOnlyList<(Decision Decision, DecisionDisposition Expected)> Others);

/// <summary>
/// The rules of answering a decision: one option it offers per step it still asks
/// about, the whole decision at once. Yes on "mark this step done?" marks the step done, on "change this step?" applies the
/// new value, on a mention match latches its condition as "it happened" does; no changes nothing (a declined mention match is never proposed again because each condition and mention is checked once). A notice asks about no step and is answered with none: "OK". A refused answer throws and changes nothing.
/// </summary>
internal static class DecisionAnswers
{
    // The answers that leave a step due and set when it is asked about again.
    private static readonly DecisionOptionKind[] Pushing =
        [DecisionOptionKind.SnoozeOneHour, DecisionOptionKind.SnoozeUntilStartOfDay, DecisionOptionKind.Postpone];

    /// <param name="plan">The plan the decision is about; null for a notice.</param>
    /// <param name="decision">The decision answered.</param>
    /// <param name="answers">One answer per step it still asks about.</param>
    /// <param name="others">The decisions about <paramref name="plan"/>, which an answer that leaves a step due settles.</param>
    /// <param name="now">The time of the answer.</param>
    /// <param name="settings">The settings snoozes and postponements are counted with.</param>
    /// <exception cref="LoomCommandException">
    /// The decision is answered or withdrawn, or the answer leaves out a step it still asks about, names another, or picks
    /// an option not offered.
    /// </exception>
    public static Answered Apply(
        Plan? plan, Decision decision, IReadOnlyList<StepAnswer> answers, IReadOnlyList<Decision> others, DateTimeOffset now, LoomSettings settings)
    {
        if (!DueSteps.Live(decision))
        {
            throw new LoomCommandException(decision.Disposition == DecisionDisposition.Answered
                ? "This decision is already answered; nothing was changed."
                : "This decision was withdrawn: no step is left to ask about. Nothing was changed.");
        }

        var steps = (plan?.Steps ?? []).ToList();
        var waiting = DueSteps.Waiting(decision, steps);
        if (answers.Count != waiting.Count || !answers.Select(a => a.Step).ToHashSet().SetEquals(waiting))
        {
            throw new LoomCommandException(
                $"An answer to decision {decision.Id} names each step it still asks about once: {string.Join(", ", waiting)}. Nothing was changed.");
        }

        var events = new List<PlanEvent>();
        var recorded = new List<StepAnswer>();
        var context = plan?.CommitmentsByOthers ?? [];
        foreach (var given in answers)
        {
            var answer = given;
            // "Another meeting" is one option per meeting it names: the answer names one the card offers.
            var option = decision.Options.FirstOrDefault(o => o.Step == answer.Step && o.Kind == answer.Option
                    && (o.Kind != DecisionOptionKind.OtherMeeting || string.Equals(o.Meeting, answer.Meeting, StringComparison.Ordinal)))
                ?? throw new LoomCommandException(answer.Option == DecisionOptionKind.OtherMeeting
                    ? $"Decision {decision.Id} does not offer that meeting for step {answer.Step}; nothing was changed."
                    : $"Decision {decision.Id} does not offer {answer.Option} for step {answer.Step}; nothing was changed.");
            var index = steps.FindIndex(s => s.Id == answer.Step);
            var step = steps[index];
            if (decision.Kind == DecisionKind.OwnerNotStated)
            {
                // Whose the step is: applied as on a confirmed plan, its commitment kept in the plan's context.
                answer = StepOwners.Checked(step, answer);
                var owned = StepOwners.Applied(plan! with { Steps = steps, CommitmentsByOthers = context }, answer);
                context = owned.CommitmentsByOthers;
                steps[index] = owned.Steps[index];
            }
            else
            {
                answer = answer with { Person = null };
            }

            // Postpone carries by how much, another meeting the meeting it names; no other option keeps
            // either.
            answer = answer with
            {
                Meeting = answer.Option == DecisionOptionKind.OtherMeeting ? answer.Meeting : null,
                Postpone = answer.Option == DecisionOptionKind.Postpone
                    ? answer.Postpone ?? throw new LoomCommandException(
                        $"Postpone takes a number from 1 to 99 and a unit, hours, days or months, for step {answer.Step}; nothing was changed.")
                    : null,
            };
            recorded.Add(answer);
            steps[index] = decision.Kind switch
            {
                DecisionKind.OwnerNotStated => steps[index],
                DecisionKind.MeetingFound => MeetingQuestion.Answered(step, decision, answer),
                _ => Applied(step, decision, answer, now, settings),
            };

            // A change applied is the user's change to the step, even when it puts a
            // due step back to pending; a meeting bound from "is it this meeting?" is the condition bound, as a binding by the
            // user is; any other transition is the step done or dropped.
            PlanEventKind? happened = answer.Option == DecisionOptionKind.Yes && decision.Kind == DecisionKind.ChangeStep
                ? PlanEventKind.StepEdited
                : decision.Kind == DecisionKind.MeetingFound && answer.Option != DecisionOptionKind.No
                ? PlanEventKind.ConditionBound
                : steps[index].State switch
                {
                    _ when steps[index].State == step.State => null,
                    StepState.Done => PlanEventKind.StepDone,
                    _ => PlanEventKind.StepDropped,
                };
            if (happened is { } kind)
            {
                events.Add(new PlanEvent(plan!.Id, now, kind, null, null, step.Id));
            }
        }

        var answered = decision with { Disposition = DecisionDisposition.Answered, AnsweredAt = now, Answer = [.. recorded] };
        var pushed = recorded.Where(a => Pushing.Contains(a.Option)).Select(a => a.Step).ToHashSet();
        return new Answered(
            plan is null ? null : plan with { Steps = steps, CommitmentsByOthers = context }, events, answered, Settled(decision, pushed, others, now));
    }

    // An answer that leaves a step due, a snooze or a postpone, ends every other live card that asks about that step as a
    // step due (at most one decision per step): otherwise a recurring reminder
    // whose older card was deferred is asked again at once on its newer card, before its snooze ends. A card about that
    // step alone is withdrawn, as the poll withdraws a card whose steps are done; one that also asks about other steps
    // loses that step and stays for the others.
    private static List<(Decision Decision, DecisionDisposition Expected)> Settled(
        Decision answered, HashSet<StepId> pushed, IReadOnlyList<Decision> others, DateTimeOffset now) =>
    [
        .. others
            .Where(d => d.Id != answered.Id && d.Kind == DecisionKind.StepsDue && DueSteps.Live(d) && d.Steps.Any(pushed.Contains))
            .Select(d => (
                d.Steps.All(pushed.Contains)
                    ? d with { Disposition = DecisionDisposition.Withdrawn, WithdrawnAt = now }
                    : d with { Steps = [.. d.Steps.Where(s => !pushed.Contains(s))], Options = [.. d.Options.Where(o => !pushed.Contains(o.Step))] },
                d.Disposition)),
    ];

    // What an option does to the step it answers, for every kind but "whose step?" and "is it this meeting?".
    private static Step Applied(Step step, Decision decision, StepAnswer answer, DateTimeOffset now, LoomSettings settings) =>
        answer.Option switch
        {
            DecisionOptionKind.Done => StepEditing.End(step, StepState.Done),
            DecisionOptionKind.Drop => StepEditing.End(step, StepState.Dropped),
            DecisionOptionKind.SnoozeOneHour => step with { NextPromptAt = now.AddHours(1) },
            DecisionOptionKind.SnoozeUntilStartOfDay => step with { NextPromptAt = settings.NextStartOfDay(now) },
            DecisionOptionKind.Postpone => step with { NextPromptAt = settings.Postponed(now, answer.Postpone!) },
            DecisionOptionKind.Yes when decision.Kind == DecisionKind.MarkStepDone => StepEditing.End(step, StepState.Done),
            DecisionOptionKind.Yes when decision.Kind == DecisionKind.MentionMatch => step with { Triggers = Latched(step.Triggers, decision.Trigger!, now) },
            DecisionOptionKind.Yes => StepEditing.Change(step, decision.NewValue!, now),
            DecisionOptionKind.No => step,
            _ => step with { Triggers = Latched(step.Triggers, decision.Trigger!, now) },
        };

    // "It happened" latches the condition asked about, and only that one.
    private static IReadOnlyList<Trigger> Latched(IReadOnlyList<Trigger> triggers, Trigger asked, DateTimeOffset now)
    {
        var index = triggers.ToList().IndexOf(asked);
        return [.. triggers.Select((t, i) => i == index ? t with { LatchedAt = now } : t)];
    }
}
