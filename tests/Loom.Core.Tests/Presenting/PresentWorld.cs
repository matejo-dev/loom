using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Presenting;

namespace Loom.Core.Tests.Presenting;

/// <summary>
/// Builders for the inputs of the present function, so that its tests state only the decisions, panel items and times
/// they are about. Times are in the test zone of <see cref="CoreHarness"/> (+01:00), whose start of day, 09:00, is the
/// digest time.
/// </summary>
internal static class PresentWorld
{
    /// <summary>Thursday 2026-11-05, 09:00 in the test zone: a digest time.</summary>
    public static readonly DateTimeOffset Thursday9 = new(2026, 11, 5, 9, 0, 0, TimeSpan.FromHours(1));

    public static TimeSpan Window => CoreHarness.Settings.GroupingWindow;

    public static Decision Open(DateTimeOffset openedAt) => Make(DecisionDisposition.Open, openedAt);

    public static Decision Presented(DateTimeOffset openedAt, DateTimeOffset presentedAt) =>
        Make(DecisionDisposition.Presented, openedAt) with { PresentedAt = presentedAt };

    public static Decision Deferred(DateTimeOffset deferredAt) =>
        Make(DecisionDisposition.Deferred, deferredAt.AddMinutes(-5)) with { DeferredAt = deferredAt };

    /// <summary>
    /// A disposition the present function is never handed by the application, which passes only decisions not yet answered
    /// nor withdrawn; it must show none of them all the same.
    /// </summary>
    public static Decision Ended(DecisionDisposition disposition, DateTimeOffset at) =>
        Make(disposition, at.AddMinutes(-5)) with
        {
            AnsweredAt = disposition == DecisionDisposition.Answered ? at : null,
            WithdrawnAt = disposition == DecisionDisposition.Withdrawn ? at : null,
        };

    public static DigestItem Candidate(DateTimeOffset proposedAt) => new(DigestItemKind.Candidate, PlanId.New().ToString(), proposedAt);

    public static DigestItem NotAnalysed(DateTimeOffset receivedAt) => new(DigestItemKind.ExcerptNotAnalysed, ExcerptId.New().ToString(), receivedAt);

    public static DigestItem Shadow(DateTimeOffset proposedAt) => new(DigestItemKind.ShadowPlan, PlanId.New().ToString(), proposedAt);

    /// <summary>The last digest shown, ended at <paramref name="until"/> and closed: nothing of it is on screen.</summary>
    public static ShownDigest DigestClosedAt(DateTimeOffset until) => new(until.AddDays(-1), until, Closed: true);

    public static PresentInput Input(
        DateTimeOffset now,
        IEnumerable<Decision>? decisions = null,
        IEnumerable<DigestItem>? items = null,
        CalendarView? calendar = null,
        DateTimeOffset? lastShown = null,
        ShownDigest? lastDigest = null,
        LoomSettings? settings = null) =>
        new(now, [.. decisions ?? []], [.. items ?? []], calendar ?? CalendarView.Unavailable, lastShown, lastDigest, settings ?? CoreHarness.Settings);

    /// <summary>The world a script of bytes decodes to (see <see cref="Decode"/>).</summary>
    public sealed record World(List<Decision> Decisions, List<DigestItem> Items, DateTimeOffset? LastShown, ShownDigest? LastDigest);

    // Everything happens before now: a decision opened, presented, deferred, answered or withdrawn up to about 19 hours
    // earlier, a panel item, the last flyout shown and the last digest shown.
    public static World Decode(byte[] script, DateTimeOffset now)
    {
        var decisions = new List<Decision>();
        var items = new List<DigestItem>();
        DateTimeOffset? lastShown = null;
        ShownDigest? lastDigest = null;
        foreach (var op in script)
        {
            var at = now.AddMinutes(-1 - ((op >> 3) * 37));
            switch (op & 7)
            {
                case 0:
                    decisions.Add(Open(at));
                    break;
                case 1:
                    decisions.Add(Presented(at.AddMinutes(-5), at));
                    break;
                case 2:
                    decisions.Add(Deferred(at));
                    break;
                case 3:
                    decisions.Add(Ended(DecisionDisposition.Answered, at));
                    break;
                case 4:
                    decisions.Add(Ended(DecisionDisposition.Withdrawn, at));
                    break;
                case 5:
                    items.Add((op & 8) == 0 ? Candidate(at) : NotAnalysed(at));
                    break;
                case 6:
                    lastShown = at;
                    break;
                case 7:
                    lastDigest = new ShownDigest(at.AddDays(-1), at, Closed: (op & 8) == 0);
                    break;
            }
        }

        return new World(decisions, items, lastShown, lastDigest);
    }

    private static Decision Make(DecisionDisposition disposition, DateTimeOffset openedAt)
    {
        var step = StepId.New();
        return new Decision(
            DecisionId.New(), DecisionKind.StepsDue, PlanId.New(), [step], null,
            [new DecisionOption(step, DecisionOptionKind.Done)],
            disposition, openedAt, null, null, null, []);
    }
}
