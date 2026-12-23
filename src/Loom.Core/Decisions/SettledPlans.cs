using Loom.Core.Plans;
using Loom.Core.Storage;

namespace Loom.Core.Decisions;

/// <summary>Persists settled plans and their decisions in the caller's transaction.</summary>
internal static class SettledPlans
{
    // Writes a settled plan with its events, those of the change that caused the settling first, then the decisions it
    // opened and withdrew. A plan with no event and no step changed is not written. The decisions withdrawn were read in
    // this transaction, inside the one-at-a-time section, so their compare-and-set cannot fail.
    internal static void Save(IStoreTransaction tx, Plan before, Settled settled, params PlanEvent[] cause)
    {
        IReadOnlyList<PlanEvent> events = [.. cause, .. settled.Events];
        if (events.Count > 0 || !before.Steps.SequenceEqual(settled.Plan.Steps))
        {
            tx.Plans.Update(settled.Plan, events);
        }

        foreach (var decision in settled.Opened)
        {
            tx.Decisions.Insert(decision);
        }

        foreach (var (decision, expected) in settled.Changed)
        {
            _ = tx.Decisions.Update(decision, expected);
        }
    }
}
