using System.Diagnostics;
using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Core.Watching;

namespace Loom.Core.Intake;

/// <summary>
/// Turns the typed extraction result into a candidate plan. Each reference keeps the text the source gave,
/// with the PR or work item it resolved to, if any. Binding at extraction: a step
/// waiting on a PR completed with exactly one resolved PR among its references waits on that PR, watched; one waiting on
/// a work item state with exactly one resolved work item waits on it reaching the first state of its type's Completed
/// category. Each keeps, as its condition text, the text the intake first gave it, which names the PR or work item by its
/// display form and title. Any other trigger on a PR, a work item or a meeting waits on the user with that text, and so does
/// a wait on a step of a confirmed plan, which no trigger can watch from another plan.
/// </summary>
internal static class CandidateBuilder
{
    // The texts a step waiting on a PR or a work item waited on, kept as its watched trigger's condition text.
    private const string Completed = " is completed";

    private const string Reaches = " reaches the expected state";

    private const string Done = " is done";

    /// <summary>
    /// The candidate made of <paramref name="newSteps"/>, the steps of an ok extraction outcome that are new to their
    /// source with their marks, or null when there is none. <paramref name="resolved"/> holds what each reference text
    /// resolved to; a text absent from it is unresolved. <paramref name="states"/> holds the states of the types of the
    /// work items a step waits on; a work item absent from it was not asked or could not be.
    /// </summary>
    public static Plan? Build(
        Excerpt excerpt,
        ExtractionOutcome outcome,
        IReadOnlyList<NewStep> newSteps,
        IReadOnlyDictionary<string, ResolvedReference> resolved,
        IReadOnlyDictionary<ResolvedReference, IReadOnlyList<WorkItemTypeState>> states,
        LoomSettings settings,
        DateTimeOffset now)
    {
        var result = outcome.Result!;
        if (newSteps.Count == 0)
        {
            return null;
        }

        var steps = new List<Step>(newSteps.Count);
        foreach (var (extracted, possibleDuplicateOf, waitsOn) in newSteps)
        {
            var previous = steps.Count > 0 ? steps[^1].Id : (StepId?)null;
            List<StepReference> references = [.. extracted.References.Select(r => new StepReference(r, resolved.GetValueOrDefault(r)))];
            steps.Add(new Step(
                StepId.New(),
                Action(extracted.Action),
                extracted.Description,
                references,
                Triggers(extracted, waitsOn, references, previous, states, settings),
                StepState.Pending,
                possibleDuplicateOf,
                OwnerNotStated: !extracted.OwnerStated));
        }

        return new Plan(
            PlanId.New(),
            PlanStatus.Candidate,
            excerpt.Id,
            excerpt.Source,
            excerpt.Timestamp,
            now,
            steps,
            [.. result.CommitmentsByOthers],
            outcome.PromptVersion,
            Edited: false,
            PresentedAt: null);
    }

    private static List<Trigger> Triggers(
        ExtractedStep step,
        Step? waitsOn,
        IReadOnlyList<StepReference> references,
        StepId? previous,
        IReadOnlyDictionary<ResolvedReference, IReadOnlyList<WorkItemTypeState>> states,
        LoomSettings settings) => step.Trigger switch
    {
        ExtractedTrigger.Manual => [],
        ExtractedTrigger.AfterPreviousStep when waitsOn is not null => [new UserAssertedTrigger($"\"{waitsOn.Description}\"" + Done)],
        ExtractedTrigger.AfterPreviousStep => previous is { } p ? [new AfterStepTrigger(p)] : [],
        ExtractedTrigger.Condition when step.Conditions.Count > 0 => [.. step.Conditions.Select(c => new UserAssertedTrigger(c))],
        ExtractedTrigger.Condition => [new UserAssertedTrigger("a condition the source did not state")],
        ExtractedTrigger.Time when step.DueDate is { } date => [new TimeTrigger(settings.StartOfDayOn(date))],
        ExtractedTrigger.Time => [new UserAssertedTrigger("a time the source did not state")],
        ExtractedTrigger.PrCompleted when Only(references, ReferenceKind.PullRequest) is { } pr =>
            [new PullRequestTrigger(pr) { Condition = Naming(references, "the PR") + Completed }],
        ExtractedTrigger.PrCompleted => [new UserAssertedTrigger(Naming(references, "the PR") + Completed)],
        ExtractedTrigger.WorkItemState when Only(references, ReferenceKind.WorkItem) is { } item
            && states.TryGetValue(item, out var known)
            && WatchedItems.Preselected(known) is { } state =>
            [new WorkItemStateTrigger(item, state, [.. known.Select(s => s.Name)]) { Condition = Naming(references, "the work item") + Reaches }],
        ExtractedTrigger.WorkItemState => [new UserAssertedTrigger(Naming(references, "the work item") + Reaches)],
        ExtractedTrigger.MeetingEnded => [new UserAssertedTrigger(Naming(references, "the meeting") + " has ended")],
        _ => throw new UnreachableException(),
    };

    private static ResolvedReference? Only(IReadOnlyList<StepReference> references, ReferenceKind kind) =>
        WatchedItems.OnlyOne(references.Select(r => r.Resolved), kind);

    // A resolved reference is named by its tracker's display form and its title, so that the user sees which PR or work
    // item the step waits on.
    private static string Naming(IReadOnlyList<StepReference> references, string fallback) =>
        references.Count > 0 ? string.Join(", ", references.Select(Named)) : fallback;

    private static string Named(StepReference reference) =>
        reference.Resolved is { } resolved ? $"{resolved.Display} \"{resolved.Title}\"" : reference.Text;

    // Every action is kept by name: which ones the core carries out is decided where actions run.
    public static StepAction Action(ExtractedAction action) => action switch
    {
        ExtractedAction.CreateWorkItem => StepAction.CreateWorkItem,
        ExtractedAction.UpdateWorkItem => StepAction.UpdateWorkItem,
        ExtractedAction.PrepareMeeting => StepAction.PrepareMeeting,
        ExtractedAction.Remind => StepAction.Remind,
        ExtractedAction.RequestFromUser => StepAction.RequestFromUser,
        ExtractedAction.SendMessage => StepAction.SendMessage,
        ExtractedAction.WriteDocument => StepAction.WriteDocument,
        ExtractedAction.ChangeCode => StepAction.ChangeCode,
        ExtractedAction.ReviewPullRequest => StepAction.ReviewPullRequest,
        ExtractedAction.Decide => StepAction.Decide,
        ExtractedAction.Investigate => StepAction.Investigate,
        _ => throw new UnreachableException(),
    };
}
