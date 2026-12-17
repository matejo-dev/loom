using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Extraction;

namespace Loom.Core.Plans;

/// <summary>The rules of <see cref="CandidateEdit"/>. A refused edit throws and changes nothing.</summary>
internal static class CandidateEditing
{
    public static bool IsEmpty(CandidateEdit? edit) =>
        edit is null || (edit.Changes.Count == 0 && edit.Removed.Count == 0 && edit.Bindings is null or [] && edit.Owners is null or []);

    /// <summary>
    /// The candidate with <paramref name="edit"/> applied: its conditions bound, then its steps changed and removed (on a
    /// plan confirmed in shadow mode, dropped). It is marked as edited when a step was changed or removed; binding a
    /// condition is part of confirming, not a correction of the extraction, and so is answering whose a step
    /// whose owner is not stated is, applied last. <paramref name="targets"/> holds what the bindings' reference
    /// texts name, looked up before the command.
    /// </summary>
    /// <exception cref="LoomCommandException">
    /// The edit names a step of another plan or a condition the step does not have, removes every step, or answers whose a
    /// step is wrongly (<see cref="StepOwners.Checked"/>).
    /// </exception>
    public static Plan Apply(Plan plan, CandidateEdit edit, BindingTargets targets)
    {
        var bindings = edit.Bindings ?? [];
        var known = plan.Steps.Select(s => s.Id).ToHashSet();
        var owners = edit.Owners ?? [];
        foreach (var id in edit.Changes.Select(c => c.Step).Concat(edit.Removed).Concat(bindings.Select(b => b.Step)).Concat(owners.Select(o => o.Step)))
        {
            if (!known.Contains(id))
            {
                throw new LoomCommandException($"Step {id} is not a step of plan {plan.Id}; nothing was changed.");
            }
        }

        var steps = plan.Steps.ToList();
        foreach (var binding in bindings)
        {
            var index = steps.FindIndex(s => s.Id == binding.Step);
            steps[index] = StepEditing.Bind(steps[index], binding, targets);
        }

        foreach (var change in edit.Changes)
        {
            var index = steps.FindIndex(s => s.Id == change.Step);
            steps[index] = Change(steps[index], change);
        }

        // A plan confirmed in shadow mode, edited as it is confirmed again, was already confirmed: its steps are never
        // deleted, so a removed one is dropped, and evaluation hands on its waits.
        foreach (var removed in edit.Removed.Distinct())
        {
            steps = plan.Status == PlanStatus.Confirmed
                ? [.. steps.Select(s => s.Id == removed && s.State is StepState.Pending or StepState.Due ? StepEditing.End(s, StepState.Dropped) : s)]
                : Remove(steps, removed);
        }

        if (steps.Count == 0)
        {
            throw new LoomCommandException($"An edit cannot remove every step of plan {plan.Id}; reject the candidate instead.");
        }

        var answered = plan with { Steps = steps };
        foreach (var owner in owners)
        {
            answered = Owned(answered, owner);
        }

        return answered with { Edited = plan.Edited || edit.Changes.Count > 0 || edit.Removed.Count > 0 };
    }

    // Whose a step is, answered at confirmation. Someone else's takes the step out of a candidate as a
    // removal does and adds the commitment to its context; on a plan already confirmed (one confirmed again from shadow
    // mode), or for a candidate's only step, the step is dropped instead, as every other answer applies.
    private static Plan Owned(Plan plan, StepAnswer owner)
    {
        var step = plan.Steps.FirstOrDefault(s => s.Id == owner.Step)
            ?? throw new LoomCommandException($"Step {owner.Step} is answered twice or also removed; nothing was changed.");
        var answer = StepOwners.Checked(step, owner);

        // NOTE: a candidate whose only step is someone else's keeps it, dropped, rather than becoming a confirmed plan with no
        // step: removal refuses to remove every step, and rejecting would count a correct extraction as noise.
        if (answer.Option != DecisionOptionKind.SomeoneElse || plan.Status != PlanStatus.Candidate || plan.Steps.Count == 1)
        {
            return StepOwners.Applied(plan, answer);
        }

        return plan with
        {
            Steps = Remove([.. plan.Steps], step.Id),
            CommitmentsByOthers = [.. plan.CommitmentsByOthers, new CommitmentByOther(answer.Person!, step.Description)],
        };
    }

    private static Step Change(Step step, StepChange change) =>
        step with
        {
            Description = change.Description ?? step.Description,
            Action = change.Action ?? step.Action,
            References = change.References is { } references ? [.. references.Select(r => Kept(step.References, r))] : step.References,
            Triggers = change.DueAt is { } due ? StepEditing.DueAt(step, due) : step.Triggers,
        };

    // A reference the edit leaves unchanged keeps its resolution; new text is unresolved, because a command makes no call
    // to Azure DevOps.
    private static StepReference Kept(IReadOnlyList<StepReference> before, string text) =>
        before.FirstOrDefault(r => string.Equals(r.Text, text, StringComparison.Ordinal)) ?? new StepReference(text);

    // A step that waited on the removed step waits on what the removed step waited on.
    private static List<Step> Remove(List<Step> steps, StepId removed)
    {
        var gone = steps.Find(s => s.Id == removed)!;
        var waitOn = new AfterStepTrigger(removed);
        return
        [
            .. steps
                .Where(s => s.Id != removed)
                .Select(s => s.Triggers.Contains(waitOn)
                    ? s with { Triggers = [.. s.Triggers.Where(t => t != waitOn).Concat(gone.Triggers).Distinct()] }
                    : s),
        ];
    }
}
