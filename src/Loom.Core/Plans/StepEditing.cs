using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Intake;

namespace Loom.Core.Plans;

/// <summary>
/// The rules of the user's changes to one step: binding a condition, at confirmation or later, and the
/// edits, drops and "done" of a confirmed plan's steps. A refused change throws and changes nothing.
/// </summary>
internal static class StepEditing
{
    /// <summary>The step with <paramref name="due"/> replacing its own triggers; its wait on other steps stays.</summary>
    public static IReadOnlyList<Trigger> DueAt(Step step, DateTimeOffset due) =>
        [.. step.Triggers.OfType<AfterStepTrigger>(), new TimeTrigger(due)];

    /// <summary>
    /// The step with the condition <see cref="ConditionBinding.Condition"/>, or the triggers that text names, bound to what
    /// the binding gives: a time, a PR completed, a work item reaching a state, mentions of
    /// the user, several of them, which must all hold, or with none "I will tell you". Bound to mentions, the
    /// condition stays asserted by the user, with its mark, after the other targets.
    /// Every trigger the text names and that does not hold yet is
    /// replaced, where the first of them stood. Each trigger bound keeps the condition's text, so the user still sees what
    /// the step waits for. <paramref name="targets"/> holds the PR or work item each reference text of the
    /// binding names, looked up before the command.
    /// </summary>
    /// <exception cref="LoomCommandException">
    /// The step has no such condition still waiting, the binding names a state without a work item, or a state the work
    /// item's type does not have.
    /// </exception>
    public static Step Bind(Step step, ConditionBinding binding, BindingTargets targets)
    {
        var condition = binding.Condition;
        var named = step.Triggers.Select((t, i) => (Trigger: t, Index: i))
            .Where(x => x.Trigger.LatchedAt is null && string.Equals(NameOf(x.Trigger), condition, StringComparison.Ordinal))
            .Select(x => x.Index)
            .ToList();
        if (named.Count == 0)
        {
            throw new LoomCommandException(
                $"Step {step.Id} has no condition \"{condition}\" still waiting: it never had it, or it already held. Nothing was changed.");
        }

        if (binding.State is not null && binding.WorkItem is null)
        {
            throw new LoomCommandException($"A state (\"{binding.State}\") needs the work item that must reach it; nothing was changed.");
        }

        List<Trigger> bound = [];
        if (binding.At is { } at)
        {
            bound.Add(new TimeTrigger(at) { Condition = condition });
        }

        if (binding.PullRequest is { } pr)
        {
            bound.Add(new PullRequestTrigger(targets.Of(ReferenceKind.PullRequest, pr).Reference) { Condition = condition });
        }

        if (binding.WorkItem is { } item)
        {
            var target = targets.Of(ReferenceKind.WorkItem, item);
            bound.Add(new WorkItemStateTrigger(target.Reference, State(target, binding.State), target.States) { Condition = condition });
        }

        if (binding.Mentions || bound.Count == 0)
        {
            bound.Add(new UserAssertedTrigger(condition) { Mentions = binding.Mentions });
        }

        return step with
        {
            Triggers =
            [
                .. step.Triggers.Take(named[0]),
                .. bound,
                .. step.Triggers.Skip(named[0]).Where((_, i) => !named.Contains(named[0] + i)),
            ],
        };
    }

    /// <summary>The text a binding names a trigger by: a user-asserted trigger's text, any other trigger's condition text.</summary>
    public static string? NameOf(Trigger trigger) => trigger is UserAssertedTrigger asserted ? asserted.Text : trigger.Condition;

    // The state named, matched ignoring case and kept as the type spells it, or the one preselected.
    private static string State(BindingTarget target, string? named)
    {
        if (named is null)
        {
            return target.Preselected
                ?? throw new LoomCommandException(
                    $"{target.Reference.Display} has no state in the Completed category to preselect: name one of {string.Join(", ", target.States)}. Nothing was changed.");
        }

        return target.States.FirstOrDefault(s => string.Equals(s, named, StringComparison.OrdinalIgnoreCase))
            ?? throw new LoomCommandException(
                $"{target.Reference.Display} has no state \"{named}\"; its states are {string.Join(", ", target.States)}. Nothing was changed.");
    }

    /// <summary>
    /// The step with <paramref name="edit"/> applied. A new due time puts a due step back to pending
    /// until that time, and takes a step written down with no reminder off the list, since it now reminds. A
    /// recurrence given to a due step that nothing will ask about again asks one interval from now.
    /// </summary>
    /// <exception cref="LoomCommandException">The recurrence is negative.</exception>
    public static Step Edit(Step step, StepEdit edit, DateTimeOffset now)
    {
        if (edit.Recurrence < TimeSpan.Zero)
        {
            throw new LoomCommandException($"A recurrence cannot be negative ({edit.Recurrence}); 0 removes it. Nothing was changed.");
        }

        var edited = step with
        {
            Description = edit.Description ?? step.Description,
            Recurrence = edit.Recurrence is { } recurrence ? (recurrence == TimeSpan.Zero ? null : recurrence) : step.Recurrence,
        };

        if (edit.DueAt is { } due)
        {
            return edited with { Triggers = DueAt(step, due), State = StepState.Pending, Late = null, NextPromptAt = null, NoPrompt = false };
        }

        return edited is { State: StepState.Due, NextPromptAt: null, Recurrence: { } interval }
            ? edited with { NextPromptAt = now + interval }
            : edited;
    }

    /// <summary>
    /// The step with the new value of "change this step?" applied, on the user's yes. A date is applied as <see cref="Edit"/> applies a due time. Conditions become exactly the new ones,
    /// in the source's order, after the step's waits on other steps: the triggers already on the step whose text a new
    /// condition names (normalised) stay as they are, latched or bound; a new condition waits on the user; any other
    /// trigger is removed. A due step left waiting on something goes back to pending.
    /// </summary>
    public static Step Change(Step step, NewValue value, DateTimeOffset now)
    {
        if (value.DueAt is { } due)
        {
            return Edit(step, new StepEdit(DueAt: due), now);
        }

        var own = step.Triggers.Where(t => t is not AfterStepTrigger).ToList();
        List<Trigger> triggers =
        [
            .. step.Triggers.OfType<AfterStepTrigger>(),
            .. value.Conditions!.SelectMany(condition =>
                own.FindAll(t => NameOf(t) is { } text && Same(text, condition)) is { Count: > 0 } named
                    ? named
                    : [new UserAssertedTrigger(condition)]),
        ];

        var changed = step with { Triggers = [.. triggers.Distinct()] };
        return changed is { State: StepState.Due } && changed.Triggers.Any(t => t.LatchedAt is null)
            ? changed with { State = StepState.Pending, Late = null, NextPromptAt = null }
            : changed;

        static bool Same(string a, string b) => string.Equals(SameSourceOverlap.Normalise(a), SameSourceOverlap.Normalise(b), StringComparison.Ordinal);
    }

    /// <summary>The step done or dropped: final, and nothing asks about it again.</summary>
    public static Step End(Step step, StepState state) => step with { State = state, NextPromptAt = null };
}

/// <summary>
/// The PR or work item a binding's reference text names, as resolved before the command, with, for a
/// work item, its type's states and the one preselected from the Completed category.
/// </summary>
/// <param name="Reference">The PR or work item.</param>
/// <param name="States">For a work item, its type's states in the type's order; empty for a PR.</param>
/// <param name="Preselected">For a work item, the first state of the Completed category, or null.</param>
internal sealed record BindingTarget(ResolvedReference Reference, IReadOnlyList<string> States, string? Preselected);

/// <summary>What the reference texts of a command's bindings name, by kind and text.</summary>
internal sealed class BindingTargets(IReadOnlyDictionary<(ReferenceKind Kind, string Text), BindingTarget> targets)
{
    /// <summary>For bindings that name no PR or work item.</summary>
    public static readonly BindingTargets None = new(new Dictionary<(ReferenceKind, string), BindingTarget>());

    public BindingTarget Of(ReferenceKind kind, string text) =>
        targets.TryGetValue((kind, text), out var target)
            ? target
            : throw new InvalidOperationException($"\"{text}\" was not looked up before the command.");
}
