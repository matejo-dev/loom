using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Plans;

namespace Loom.Core.Intake;

/// <summary>
/// The change half of the overlap check: a new step that shares the action and
/// at least one resolved reference with exactly one step of a confirmed plan not yet done or dropped, and states a date or
/// conditions other than that step's, proposes "change this step?" with the new value instead of going into the candidate.
/// Deterministic, no LLM. It runs before same-source deduplication, which does not compare conditions.
/// </summary>
internal static class StepChanges
{
    /// <summary>
    /// The extracted steps split into those that go on to same-source deduplication, in their order, and those that
    /// propose a change to a confirmed step, each with that step and its new value. A step that waited on one that leaves
    /// this way waits on the confirmed step instead.
    /// </summary>
    /// <param name="extracted">The steps of the answer.</param>
    /// <param name="resolved">What each reference text resolved to; a text absent from it is unresolved.</param>
    /// <param name="confirmed">The confirmed plans of the owner.</param>
    /// <param name="settings">The user's start of day, at which a date stated by the source is due.</param>
    public static Changes Find(
        IReadOnlyList<ExtractedStep> extracted,
        IReadOnlyDictionary<string, ResolvedReference> resolved,
        IReadOnlyList<Plan> confirmed,
        LoomSettings settings)
    {
        // Only live plans: not one confirmed in shadow mode, whose steps are not live until it is confirmed again, and not a private item, which has no reference to share.
        var live = confirmed
            .Where(p => p is { Status: PlanStatus.Confirmed, ConfirmedInShadowMode: false, Private: false })
            .SelectMany(p => p.Steps.Where(s => s.State is StepState.Pending or StepState.Due).Select(s => (Plan: p, Step: s)))
            .ToList();

        List<RemainingStep> rest = [];
        List<ProposedChange> changes = [];
        // The confirmed step the step just read would change, when it left as a change.
        Step? left = null;
        foreach (var step in extracted)
        {
            var shared = step.References.Select(r => resolved.GetValueOrDefault(r)).OfType<ResolvedReference>().Select(Key).ToHashSet();
            var action = CandidateBuilder.Action(step.Action);
            var alike = live
                .Where(x => x.Step.Action == action && x.Step.References.Any(r => r.Resolved is { } named && shared.Contains(Key(named))))
                .ToList();
            if (alike is [var only] && NewValueOf(step, only.Step, settings) is { } value)
            {
                changes.Add(new ProposedChange(step, only.Plan, only.Step, value));
                left = only.Step;
            }
            else
            {
                rest.Add(new RemainingStep(step, step.Trigger == ExtractedTrigger.AfterPreviousStep ? left : null));
                left = null;
            }
        }

        return new Changes(rest, changes);
    }

    // A date other than the step's time triggers, compared as instants, or conditions other than the texts its triggers name
    // (a condition bound to a date or a PR keeps its text), normalised and in any order; null when the new step states
    // neither, or the same.
    private static NewValue? NewValueOf(ExtractedStep step, Step confirmed, LoomSettings settings)
    {
        if (step is { Trigger: ExtractedTrigger.Time, DueDate: { } date })
        {
            var at = settings.StartOfDayOn(date);
            return confirmed.Triggers.OfType<TimeTrigger>().Any(t => t.At == at) ? null : new NewValue(DueAt: at);
        }

        if (step is { Trigger: ExtractedTrigger.Condition, Conditions.Count: > 0 })
        {
            var stated = step.Conditions.Select(SameSourceOverlap.Normalise).ToHashSet(StringComparer.Ordinal);
            return stated.SetEquals(confirmed.Triggers.Select(StepEditing.NameOf).OfType<string>().Select(SameSourceOverlap.Normalise))
                ? null
                : new NewValue(Conditions: [.. step.Conditions]);
        }

        return null;
    }

    // Two references name the same PR or work item when their tracker and locator are equal.
    private static (string Tracker, string Locator) Key(ResolvedReference reference) => (reference.Tracker, reference.Locator);
}

/// <summary>A new step that proposes a change to a step of a confirmed plan.</summary>
/// <param name="Extracted">The new step, as the extraction gave it.</param>
/// <param name="Plan">The confirmed plan of the step it would change.</param>
/// <param name="Step">The step it would change.</param>
/// <param name="Value">The date or the conditions it gives that step.</param>
internal sealed record ProposedChange(ExtractedStep Extracted, Plan Plan, Step Step, NewValue Value);

/// <summary>A step of an answer that changes no confirmed step.</summary>
/// <param name="Extracted">The step, as the extraction gave it.</param>
/// <param name="WaitsOn">
/// The confirmed step it waits on, when it waits on the step before it in the answer and that one left as a change to a
/// confirmed step; null otherwise.
/// </param>
internal sealed record RemainingStep(ExtractedStep Extracted, Step? WaitsOn);

/// <summary>What the comparison with confirmed plans made of an answer's steps.</summary>
/// <param name="Rest">The steps that go on to same-source deduplication, in their order.</param>
/// <param name="Proposed">The steps that propose a change instead, in their order.</param>
internal sealed record Changes(IReadOnlyList<RemainingStep> Rest, IReadOnlyList<ProposedChange> Proposed);
