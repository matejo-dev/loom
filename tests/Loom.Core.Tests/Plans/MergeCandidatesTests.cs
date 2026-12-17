using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Plans;

/// <summary>
/// Merging candidates: two or more candidates waiting for an answer become one. The one
/// whose source was written first stays, with its source, and takes a copy of the others' steps after its own, oldest plan
/// first, each with its triggers and a new id, a wait on a step of the same plan pointing to its copy; it is marked edited.
/// The others are rejected as merged into it: never listed again, nothing deleted, and counted apart from confirmations
/// and rejections. Plans already answered, those confirmed in shadow mode included, are not merged.
/// </summary>
public sealed class MergeCandidatesTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    [Fact]
    public async Task The_candidate_written_first_stays_and_takes_a_copy_of_the_others_steps_after_its_own_oldest_first_with_their_triggers()
    {
        var first = await ProposedAsync(Extracted.Manual("Write the ADR"));
        _h.Time.Advance(TimeSpan.FromHours(1));
        var second = await ProposedAsync(Extracted.OnDate("Send it to Anna", Thursday), Extracted.AfterPrevious("Ask Anna to review it"));
        _h.Time.Advance(TimeSpan.FromHours(1));
        var third = await ProposedAsync(Extracted.OnConditions("Merge the streams", "the load test passed"));
        var (secondBefore, thirdBefore) = (await _h.PlanAsync(second), await _h.PlanAsync(third));

        var merged = await _h.App.MergeCandidatesAsync([third, first, second], Ct);

        Assert.Equal((first, PlanStatus.Candidate, true), (merged.Id, merged.Status, merged.Edited));
        Assert.Equal(["Write the ADR", "Send it to Anna", "Ask Anna to review it", "Merge the streams"], merged.Steps.Select(s => s.Description));
        Assert.Equal(4, merged.Steps.Select(s => s.Id).Distinct().Count());
        Assert.Empty(merged.Steps.Select(s => s.Id).Intersect([.. secondBefore.Steps.Select(s => s.Id), .. thirdBefore.Steps.Select(s => s.Id)]));
        Assert.Equal(secondBefore.Steps[0].Triggers, merged.Steps[1].Triggers);
        Assert.Equal(new AfterStepTrigger(merged.Steps[1].Id), Assert.Single(merged.Steps[2].Triggers));
        Assert.Equal(thirdBefore.Steps[0].Triggers, merged.Steps[3].Triggers);
        Assert.Equal(
            [StepAction.Remind, StepAction.Remind, StepAction.Remind, StepAction.Remind],
            merged.Steps.Select(s => s.Action));
        // A read through GetPlanAsync presents the plan it returns, so the stored plan is compared before that mark.
        Assert.Equal(merged, (await _h.PlanAsync(first)) with { PresentedAt = null });
        Assert.Contains((await _h.App.GetPlanAsync(first, Ct))!.History, e => e.Kind == PlanEventKind.Edited);

        foreach (var (id, before) in new[] { (second, secondBefore), (third, thirdBefore) })
        {
            var detail = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(id, Ct));
            Assert.Equal((PlanStatus.Rejected, (PlanId?)first), (detail.Plan.Status, detail.Plan.MergedInto));
            Assert.Equal(before.Steps, detail.Plan.Steps);
            var answer = Assert.Single(detail.History, e => e.Kind == PlanEventKind.Rejected);
            Assert.Equal((RejectionReason?)RejectionReason.Merged, answer.Reason);
        }

        Assert.Equal([first], (await _h.App.ListCandidatesAsync(Ct)).Select(p => p.Id));
    }

    [Fact]
    public async Task Merging_takes_two_or_more_different_candidates_waiting_for_an_answer_and_otherwise_changes_nothing()
    {
        var a = await ProposedAsync(Extracted.Manual("Write the ADR"));
        var b = await ProposedAsync(Extracted.Manual("Send it to Anna"));
        var confirmed = await ProposedAsync(Extracted.Manual("Book the room"));
        await _h.App.ConfirmCandidateAsync(confirmed, null, Ct);
        var rejected = await ProposedAsync(Extracted.Manual("Take the notes"));
        await _h.App.RejectCandidateAsync(rejected, RejectionReason.NotACommitment, null, Ct);
        var shadow = await ShadowPlanAsync(Extracted.Manual("Draft the plan"), Extracted.OnDate("Send the plan", Thursday));
        var (aBefore, bBefore) = (await _h.PlanAsync(a), await _h.PlanAsync(b));

        foreach (PlanId[] plans in new[] { new[] { a }, [a, a], [a, confirmed], [rejected, a], [a, PlanId.New()], [shadow.Id, a], [] })
        {
            var refused = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.MergeCandidatesAsync(plans, Ct));
            Assert.Contains("nothing was changed", refused.Message, StringComparison.Ordinal);
        }

        Assert.Equal(aBefore, await _h.PlanAsync(a));
        Assert.Equal(bBefore, await _h.PlanAsync(b));
        Assert.Equal(PlanStatus.Confirmed, (await _h.PlanAsync(confirmed)).Status);
        Assert.Equal((PlanStatus.Rejected, (PlanId?)null), ((await _h.PlanAsync(rejected)).Status, (await _h.PlanAsync(rejected)).MergedInto));
        Assert.True((await _h.PlanAsync(shadow.Id)).ConfirmedInShadowMode);
    }

    [Fact]
    public async Task A_merged_candidate_leaves_the_digest_and_the_card_that_stays_keeps_its_source_line_and_names_the_others_in_its_details()
    {
        var first = await ProposedAsync(Extracted.Manual("Write the ADR"));
        _h.Time.Advance(TimeSpan.FromHours(1));
        var second = await ProposedAsync(Extracted.Manual("Send it to Anna"));
        _h.Time.Advance(TimeSpan.FromHours(1));
        var third = await ProposedAsync(Extracted.Manual("Ask Anna to review it"));
        _h.Time.Advance(TimeSpan.FromHours(1));
        var alone = await ProposedAsync(Extracted.Manual("Book the room"));

        await _h.App.MergeCandidatesAsync([second, third, first], Ct);
        _h.Time.SetUtcNow(CoreHarness.StartOfDay(Thursday));
        var digest = Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);

        // Newest first by when loom first saw them: the plan that stays keeps the oldest, its own.
        Assert.Equal([alone, first], digest.Candidates.Select(c => c.Id));
        var card = digest.Candidates[1];
        Assert.Equal("pasted text, Wed 4 Nov, 10:30", card.SourceLine);
        Assert.Equal("Also from: pasted text, Wed 4 Nov, 11:30\nAlso from: pasted text, Wed 4 Nov, 12:30", card.DeepDive);
        Assert.Equal(["Write the ADR", "Send it to Anna", "Ask Anna to review it"], card.Steps.Select(s => s.Description));
        Assert.Null(digest.Candidates[0].DeepDive);
        var panel = await _h.App.GetPanelAsync(Ct);
        Assert.Equal([alone, first], panel.Candidates.Select(c => c.Id));
        Assert.Equal(card.DeepDive, panel.Candidates[1].DeepDive);
    }

    [Fact]
    public async Task A_candidate_others_were_merged_into_brings_their_sources_along_when_it_is_merged_in_turn()
    {
        var first = await ProposedAsync(Extracted.Manual("Write the ADR"));
        _h.Time.Advance(TimeSpan.FromHours(1));
        var second = await ProposedAsync(Extracted.Manual("Send it to Anna"));
        _h.Time.Advance(TimeSpan.FromHours(1));
        var third = await ProposedAsync(Extracted.Manual("Ask Anna to review it"));
        await _h.App.MergeCandidatesAsync([third, second], Ct);

        await _h.App.MergeCandidatesAsync([second, first], Ct);

        var card = Assert.Single((await _h.App.GetPanelAsync(Ct)).Candidates);
        Assert.Equal(first, card.Id);
        Assert.Equal("Also from: pasted text, Wed 4 Nov, 11:30\nAlso from: pasted text, Wed 4 Nov, 12:30", card.DeepDive);
        Assert.Equal(["Write the ADR", "Send it to Anna", "Ask Anna to review it"], card.Steps.Select(s => s.Description));
    }

    [Fact]
    public async Task Merged_candidates_are_counted_on_their_own_line_of_the_noise_counts_and_merged_is_no_reason_a_rejection_gives()
    {
        var first = await ProposedAsync(Extracted.Manual("Write the ADR"));
        var second = await ProposedAsync(Extracted.Manual("Send it to Anna"));
        var third = await ProposedAsync(Extracted.Manual("Ask Anna to review it"));
        var other = await ProposedAsync(Extracted.Manual("Book the room"));

        await _h.App.MergeCandidatesAsync([first, second, third], Ct);
        var refused = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.RejectCandidateAsync(other, RejectionReason.Merged, null, Ct));

        Assert.Contains("merge", refused.Message, StringComparison.Ordinal);
        Assert.Contains("nothing was changed", refused.Message, StringComparison.Ordinal);
        Assert.Equal(PlanStatus.Candidate, (await _h.PlanAsync(other)).Status);
        var counts = (await _h.App.GetStatusAsync(Ct)).Noise.Last7Days;
        Assert.Equal(
            (2, 0, 0, 0, 0, 0, 0, 0),
            (counts.Merged, counts.RejectedNotACommitment, counts.RejectedDuplicate, counts.RejectedAlreadyDone, counts.RejectedOther,
                counts.ConfirmedUnedited, counts.ConfirmedEdited, counts.ConfirmedAlreadyDone));

        await _h.App.ConfirmCandidateAsync(first, null, Ct);

        counts = (await _h.App.GetStatusAsync(Ct)).Noise.Last7Days;
        Assert.Equal((2, 0, 1), (counts.Merged, counts.ConfirmedUnedited, counts.ConfirmedEdited));
    }

    [Fact]
    public async Task Confirming_the_candidate_that_stays_puts_the_copied_steps_live_each_waiting_on_the_copy_it_waited_on()
    {
        var first = await ProposedAsync(Extracted.OnDate("Write the ADR", Thursday));
        var second = await ProposedAsync(Extracted.Manual("Send it to Anna"), Extracted.AfterPrevious("Ask Anna to review it"));
        var merged = await _h.App.MergeCandidatesAsync([first, second], Ct);

        var confirmed = await _h.App.AnswerCandidateAsync(first, CandidateOptionKind.Confirm, Ct);

        Assert.Equal([StepState.Pending, StepState.Due, StepState.Pending], confirmed.Steps.Select(s => s.State));
        await _h.App.MarkStepDoneAsync(merged.Steps[1].Id, Ct);
        Assert.Equal(StepState.Due, (await _h.StepAsync(first, merged.Steps[2].Id)).State);
        Assert.Equal(StepState.Pending, (await _h.StepAsync(first, merged.Steps[0].Id)).State);
    }

    // A candidate proposed from a pasted text, whose source time is when it was pasted.
    private async Task<PlanId> ProposedAsync(params ExtractedStep[] steps)
    {
        _h.Extraction.Yields(Extracted.Plan(steps));
        var added = await _h.App.AddSourceTextAsync("Text " + Guid.NewGuid().ToString("N"), Ct);
        return Assert.IsType<PlanId>(added.Candidate);
    }

    // A candidate confirmed the old way and marked as the migration marks it (as in
    // ShadowPlanTests).
    private async Task<Plan> ShadowPlanAsync(params ExtractedStep[] steps)
    {
        var candidate = await _h.CandidateAsync(steps);
        var shadow = candidate with { Status = PlanStatus.Confirmed, ConfirmedInShadowMode = true };
        using (var store = _h.Store.ForOwner(_h.Owner))
        using (var tx = store.Begin())
        {
            tx.Plans.Update(shadow, new PlanEvent(candidate.Id, _h.Time.GetUtcNow(), PlanEventKind.Confirmed, null, null));
            tx.Commit();
        }

        return shadow;
    }
}
