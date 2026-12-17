using Loom.Core.Application;
using Loom.Core.Decisions;

namespace Loom.Core.Plans;

/// <summary>
/// The rules of "yours, someone else's (who?), or nobody's?" about a step whose owner the source does not state, shared by the confirmation and by the decision that asks it later. A refused answer throws and
/// changes nothing.
/// </summary>
internal static class StepOwners
{
    /// <summary>The three answers, in the order the question offers them.</summary>
    public static readonly IReadOnlyList<DecisionOptionKind> Answers = [DecisionOptionKind.Mine, DecisionOptionKind.SomeoneElse, DecisionOptionKind.Nobody];

    /// <summary>
    /// <paramref name="answer"/> checked against <paramref name="step"/>, with its person trimmed for someone else's and
    /// left out for the two other answers.
    /// </summary>
    /// <exception cref="LoomCommandException">
    /// The step's owner is stated, or the step is no longer pending; the answer is none of the three; someone else's names no
    /// one.
    /// </exception>
    public static StepAnswer Checked(Step step, StepAnswer answer)
    {
        if (!step.OwnerNotStated || step.State != StepState.Pending)
        {
            throw new LoomCommandException(
                $"Step {step.Id} has no question about its owner: its owner is stated, or it is no longer pending. Nothing was changed.");
        }

        if (!Answers.Contains(answer.Option))
        {
            throw new LoomCommandException(
                $"Whose step {step.Id} is is answered mine, someone_else or nobody, not {answer.Option}. Nothing was changed.");
        }

        if (answer.Option != DecisionOptionKind.SomeoneElse)
        {
            return answer with { Person = null };
        }

        return string.IsNullOrWhiteSpace(answer.Person)
            ? throw new LoomCommandException($"Someone else's step {step.Id}: say whose it is. Nothing was changed.")
            : answer with { Person = answer.Person.Trim() };
    }

    /// <summary>
    /// The plan with a checked answer applied to its step, as the step of a confirmed plan (its steps are never deleted): mine clears the mark, and from then the step is evaluated as any step; someone else's drops it and adds to
    /// the plan's context a commitment by that person with the step's description; nobody's drops it.
    /// </summary>
    public static Plan Applied(Plan plan, StepAnswer answer)
    {
        var step = plan.Steps.Single(s => s.Id == answer.Step);
        var steps = plan.Steps.Select(s => s.Id != step.Id
            ? s
            : answer.Option == DecisionOptionKind.Mine ? s with { OwnerNotStated = false } : StepEditing.End(s, StepState.Dropped));
        return plan with
        {
            Steps = [.. steps],
            CommitmentsByOthers = answer.Option == DecisionOptionKind.SomeoneElse
                ? [.. plan.CommitmentsByOthers, new Extraction.CommitmentByOther(answer.Person!, step.Description)]
                : plan.CommitmentsByOthers,
        };
    }

    /// <summary>"Yours, someone else's (who?), or nobody's?" about one step, created deferred so that it is asked in the digest.</summary>
    public static Decision Question(PlanId plan, StepId step, DateTimeOffset now) =>
        new(
            DecisionId.New(), DecisionKind.OwnerNotStated, plan, [step], null,
            [.. Answers.Select(kind => new DecisionOption(step, kind))],
            DecisionDisposition.Deferred, now, null, now, null, []);
}
