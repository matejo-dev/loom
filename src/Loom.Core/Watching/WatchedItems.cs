using Loom.Core.Intake;
using Loom.Core.Plans;

namespace Loom.Core.Watching;

/// <summary>
/// The rules of watched PRs and work items, pure functions of plans and of what the trackers
/// read: which items each tracker is asked for at a poll, what a read does to the triggers waiting on them, and which PR,
/// work item and state a trigger is made on.
/// </summary>
internal static class WatchedItems
{
    /// <summary>The category whose first state a watched work item trigger preselects.</summary>
    private const string CompletedCategory = "Completed";

    /// <summary>
    /// The items each tracker is asked for at a poll, by tracker id: those the pending steps of the confirmed plans wait on,
    /// not yet latched. A candidate, a plan confirmed in shadow mode, a step whose owner is
    /// not stated and a latched trigger are never read. Equal items are asked once.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<WatchedItem>> Of(IEnumerable<Plan> plans) =>
        plans
            .Where(p => p.Status == PlanStatus.Confirmed && !p.ConfirmedInShadowMode)
            .SelectMany(p => Waiting(p).Select(t => (t.Reference.Tracker, Item: ItemOf(p, t))))
            .Distinct()
            .GroupBy(x => x.Tracker, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<WatchedItem>)[.. g.Select(x => x.Item)], StringComparer.Ordinal);

    /// <summary>
    /// The references of open plans every feed read is handed: the
    /// work items, of every tracker, that a step not done or dropped (pending or due) of a confirmed plan not in shadow mode
    /// references or waits on, latched or not, each once. A candidate and a plan confirmed in shadow mode hand
    /// none, and a PR is never handed: the work item feed adds those of its own tracker to its watched set.
    /// </summary>
    public static IReadOnlyCollection<ResolvedReference> OpenPlanReferences(IEnumerable<Plan> plans) =>
        [
            .. plans
                .Where(p => p.Status == PlanStatus.Confirmed && !p.ConfirmedInShadowMode)
                .SelectMany(p => p.Steps)
                .Where(s => s.State is StepState.Pending or StepState.Due)
                .SelectMany(s => s.References.Select(r => r.Resolved).Concat(s.Triggers.OfType<WatchedTrigger>().Select(t => t.Reference)))
                .OfType<ResolvedReference>()
                .Where(r => r.Kind == ReferenceKind.WorkItem)
                .DistinctBy(r => (r.Tracker, r.Locator)),
        ];

    /// <summary>
    /// <paramref name="plan"/> with what the reads found applied to every watched trigger they answered: a PR completed, or
    /// a work item whose reached states include the one picked, latches at <paramref name="now"/>; otherwise the trigger
    /// takes the read's blocking reason, or none. Every answered trigger takes the read's watermark. A trigger no read
    /// answered (its tracker failed, or a command changed it after the items were collected) is left as it is, and so is
    /// the trigger of a step whose owner is not stated, which is never evaluated, even when another step's read
    /// answered its item.
    /// </summary>
    public static Plan Apply(Plan plan, IReadOnlyDictionary<(string Tracker, WatchedItem Item), WatchedItemState> answers, DateTimeOffset now)
    {
        if (answers.Count == 0 || plan.Status != PlanStatus.Confirmed || plan.ConfirmedInShadowMode)
        {
            return plan;
        }

        return plan with
        {
            Steps =
            [
                .. plan.Steps.Select(s => !Watching(s)
                    ? s
                    : s with { Triggers = [.. s.Triggers.Select(t => t is WatchedTrigger { LatchedAt: null } watched
                        && answers.TryGetValue((watched.Reference.Tracker, ItemOf(plan, watched)), out var read)
                            ? Read(watched, read, now)
                            : t)] }),
            ],
        };
    }

    /// <summary>
    /// The one PR or work item of <paramref name="kind"/> among <paramref name="resolved"/>, the resolutions of a step's
    /// references, or null when there is none or several. The same PR named by two texts is one.
    /// </summary>
    public static ResolvedReference? OnlyOne(IEnumerable<ResolvedReference?> resolved, ReferenceKind kind) =>
        resolved.OfType<ResolvedReference>().Where(r => r.Kind == kind).DistinctBy(r => (r.Tracker, r.Locator)).ToList() is [var only]
            ? only
            : null;

    /// <summary>The first state of the Completed category, as the type spells it, or null when the type has none.</summary>
    public static string? Preselected(IReadOnlyList<WorkItemTypeState> states) =>
        states.FirstOrDefault(s => string.Equals(s.Category, CompletedCategory, StringComparison.OrdinalIgnoreCase))?.Name;

    private static IEnumerable<WatchedTrigger> Waiting(Plan plan) =>
        plan.Steps.Where(Watching).SelectMany(s => s.Triggers).OfType<WatchedTrigger>().Where(t => t.LatchedAt is null);

    // A step whose watched triggers are read and latched: pending, and the user's or someone's as stated. One whose owner is
    // not stated is never evaluated until the user answers, as DueSteps does for time and
    // after-step triggers.
    private static bool Watching(Step step) => step is { State: StepState.Pending, OwnerNotStated: false };

    private static WatchedItem ItemOf(Plan plan, WatchedTrigger trigger) =>
        new(trigger.Reference.Kind, trigger.Reference.Locator, trigger.Watermark, plan.SourceTimestamp);

    private static WatchedTrigger Read(WatchedTrigger trigger, WatchedItemState read, DateTimeOffset now)
    {
        var reached = trigger switch
        {
            PullRequestTrigger => read.Completed,
            WorkItemStateTrigger item => read.Reached.Contains(item.State, StringComparer.OrdinalIgnoreCase),
            _ => false,
        };
        return trigger with
        {
            LatchedAt = reached ? now : null,
            Blocked = reached ? null : read.Blocked,
            Watermark = read.Watermark,
        };
    }
}
