using FsCheck.Xunit;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Steps;

/// <summary>
/// The property of watched triggers: a PR trigger fires exactly once, whatever the order of
/// polls, restarts, reads that fail and reads that find the PR open, abandoned or completed. Each byte of the script is one
/// event: its low bits pick the event.
/// </summary>
public sealed class WatchedProperties
{
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger").Resolved!;

    private static CancellationToken Ct => CoreHarness.Ct;

    [Property(MaxTest = 30)]
    public async Task A_pr_trigger_fires_at_most_once_and_once_the_pr_is_read_completed_it_has_fired_exactly_once(byte[] script)
    {
        var tracker = new FakeWorkTracker();
        tracker.Claims("PR 1301", "pr 1301").Finds("pr 1301", Ledger);
        using var h = new CoreHarness(workTracker: tracker);
        var plan = await h.ConfirmedAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
        var step = plan.Steps[0].Id;

        foreach (var op in script)
        {
            switch (op % 7)
            {
                case 0:
                    await h.PollAtAsync(h.Time.GetUtcNow().AddMinutes(15));
                    break;
                case 1:
                    tracker.ReadFailing = new SourceFailure(SourceFailureKind.Unreachable, "Azure DevOps cannot be reached");
                    break;
                case 2:
                    tracker.ReadFailing = null;
                    break;
                case 3:
                    h.Restart();
                    break;
                case 4:
                    tracker.Completes(Ledger);
                    break;
                case 5:
                    tracker.Blocks(Ledger, "PR 1301 was abandoned");
                    break;
                case 6:
                    tracker.Answers(Ledger, new WatchedItemState(false, [], null, null));
                    break;
            }

            Assert.True(await FiredAsync(h, plan.Id, step) <= 1, "the trigger fired more than once");
        }

        tracker.ReadFailing = null;
        tracker.Completes(Ledger);
        await h.PollAtAsync(h.Time.GetUtcNow().AddMinutes(15));

        Assert.Equal(1, await FiredAsync(h, plan.Id, step));
    }

    // How many times the step became due, and how many decisions about steps due ever asked about it: the two must agree.
    private static async Task<int> FiredAsync(CoreHarness h, PlanId plan, StepId step)
    {
        var due = (await h.App.GetPlanAsync(plan, Ct))!.History.Count(e => e.Kind == PlanEventKind.StepDue && e.Step == step);
        using var store = h.Store.ForOwner(h.Owner);
        using var tx = store.Begin();
        Assert.Equal(due, tx.Decisions.Of(plan).Count(d => d.Kind == DecisionKind.StepsDue && d.Steps.Contains(step)));
        return due;
    }
}
