namespace Loom.Core.Plans;

/// <summary>
/// Merging candidates that are one commitment, as one pure function of the candidates: the
/// one whose source was written first stays, with its source, and takes a copy of the others' steps after its own, oldest
/// plan first; the others are rejected as merged into it, their steps left as they were.
/// </summary>
internal static class CandidateMerging
{
    /// <summary>
    /// The plan that stays, marked edited, and the others, rejected as merged into it. Plans written at the same time keep
    /// the order given.
    /// </summary>
    /// <param name="candidates">Two or more different candidates.</param>
    public static (Plan Stays, IReadOnlyList<Plan> Merged) Merge(IReadOnlyList<Plan> candidates)
    {
        var ordered = candidates.OrderBy(p => p.SourceTimestamp).ThenBy(p => p.CreatedAt).ToList();
        var stays = ordered[0];
        var others = ordered.Skip(1).ToList();
        return (
            stays with { Steps = [.. stays.Steps, .. others.SelectMany(Copies)], Edited = true },
            [.. others.Select(p => p with { Status = PlanStatus.Rejected, MergedInto = stays.Id })]);
    }

    // A plan's steps with new ids and their triggers, a wait on a step of the same plan pointing to its copy.
    private static IEnumerable<Step> Copies(Plan plan)
    {
        var ids = plan.Steps.ToDictionary(s => s.Id, _ => StepId.New());
        return plan.Steps.Select(s => s with
        {
            Id = ids[s.Id],
            Triggers = [.. s.Triggers.Select(t => t is AfterStepTrigger after ? after with { Step = ids[after.Step] } : t)],
        });
    }
}
