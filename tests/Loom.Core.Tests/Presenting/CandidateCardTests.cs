using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Presenting;

/// <summary>
/// Candidates answered from the digest: a candidate waiting is a card of every digest,
/// written by the core with every word the tray shows, and answered in one click: confirmed as it is,
/// confirmed as already done, or rejected with one of three reasons. Edits, bindings and owners
/// stay in the panel. A candidate counts as presented the first time a flyout carrying it is reported shown.
/// </summary>
public sealed class CandidateCardTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger").Resolved!;
    private static readonly ResolvedReference ExportJob = Resolved.WorkItem(4512, "Split the export job").Resolved!;

    private readonly FakeWorkTracker _tracker = new();
    private readonly CoreHarness _h;

    public CandidateCardTests()
    {
        _h = new CoreHarness(workTracker: _tracker);
        _tracker.Claims("PR 1301", "pr 1301").Finds("pr 1301", Ledger);
        _tracker.Claims("work item 4512", "wi 4512").Finds("wi 4512", ExportJob).HasStates(ExportJob, TypeStates.Bug);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    /// <summary>Thursday at the start of day, the default digest time.</summary>
    private static DateTimeOffset Digest => CoreHarness.StartOfDay(Thursday);

    [Fact]
    public async Task A_candidate_waiting_is_a_card_of_the_digest_with_its_source_line_its_steps_and_five_answers()
    {
        var id = await ProposedAsync(
            Extracted.OnDate("Send the retention ADR", Thursday.AddDays(1), ExtractedAction.SendMessage),
            Extracted.AfterPrevious("Ask Anna to review it"));

        var digest = await DigestAtAsync(Digest);

        var card = Assert.Single(digest.Candidates);
        Assert.Empty(digest.Lines);
        Assert.Equal((id, "To review", "pasted text, Wed 4 Nov, 10:30"), (card.Id, card.Title, card.SourceLine));
        var plan = await _h.PlanAsync(id);
        Assert.Equal(
            [
                (plan.Steps[0].Id, "Send the retention ADR", "message", "on Fri 6 Nov, 09:00"),
                (plan.Steps[1].Id, "Ask Anna to review it", "reminder", "after: Send the retention ADR"),
            ],
            card.Steps.Select(s => (s.Id, s.Description, s.ActionLabel, s.When)));
        Assert.Equal(
            [
                (CandidateOptionKind.Confirm, "Confirm", true),
                (CandidateOptionKind.AlreadyDone, "Already done", true),
                (CandidateOptionKind.NotACommitment, "Not a commitment", true),
                (CandidateOptionKind.Duplicate, "Duplicate", true),
                (CandidateOptionKind.Other, "Reject", true),
            ],
            card.Options.Select(o => (o.Kind, o.Label, o.Available)));
    }

    [Fact]
    public async Task Each_step_of_a_card_says_what_it_waits_for_in_plain_words_and_owner_not_stated_when_the_source_does_not_say_whose()
    {
        await ProposedAsync(
            Extracted.Manual("Write the ADR"),
            Extracted.OnConditions("Review it", "Anna is back"),
            Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"),
            Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "work item 4512"),
            Extracted.OnConditions("Merge the streams", "Anna is back", "the load test passed"),
            Extracted.OnDate("Update the runbook", Thursday.AddDays(1)) with { OwnerStated = false },
            Extracted.Manual("Take the notes") with { OwnerStated = false });

        var card = Assert.Single((await DigestAtAsync(Digest)).Candidates);

        Assert.Equal(
            [
                null,
                "when you say: Anna is back",
                "when PR 1301 is completed",
                "when work item 4512 reaches Closed",
                "when you say: Anna is back and when you say: the load test passed",
                "on Fri 6 Nov, 09:00; owner not stated",
                "owner not stated",
            ],
            card.Steps.Select(s => s.When));
    }

    [Fact]
    public async Task A_plan_confirmed_in_shadow_mode_is_a_card_to_confirm_again_with_its_pending_steps_and_no_rejection_offered()
    {
        var shadow = await ShadowPlanAsync(
            Extracted.Manual("Write the ADR"), Extracted.OnDate("Send it", Thursday.AddDays(3)), Extracted.Manual("Book the room"));

        var card = Assert.Single((await DigestAtAsync(Digest)).Candidates);

        Assert.Equal((shadow.Id, "To confirm again"), (card.Id, card.Title));
        Assert.Equal([shadow.Steps[1].Id], card.Steps.Select(s => s.Id));
        Assert.Equal(
            [
                (CandidateOptionKind.Confirm, true),
                (CandidateOptionKind.AlreadyDone, true),
                (CandidateOptionKind.NotACommitment, false),
                (CandidateOptionKind.Duplicate, false),
                (CandidateOptionKind.Other, false),
            ],
            card.Options.Select(o => (o.Kind, o.Available)));
        var refused = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.AnswerCandidateAsync(shadow.Id, CandidateOptionKind.Other, Ct));
        Assert.Contains("nothing was changed", refused.Message, StringComparison.Ordinal);
        Assert.Equal(shadow.Steps.Select(s => s.State), (await _h.PlanAsync(shadow.Id)).Steps.Select(s => s.State));

        var again = await _h.App.AnswerCandidateAsync(shadow.Id, CandidateOptionKind.AlreadyDone, Ct);

        Assert.Equal((PlanStatus.Confirmed, false), (again.Status, again.ConfirmedInShadowMode));
        Assert.Equal([StepState.Done, StepState.Done, StepState.Dropped], again.Steps.Select(s => s.State));
        var answer = Assert.Single((await _h.App.GetPlanAsync(shadow.Id, Ct))!.History, e => e.Kind == PlanEventKind.Reconfirmed);
        Assert.Equal((PlanEventKind.Reconfirmed, (RejectionReason?)RejectionReason.AlreadyDone), (answer.Kind, answer.Reason));
        Assert.Null(await _h.FlyoutAsync());
    }

    [Theory]
    [InlineData(CandidateOptionKind.Confirm, PlanStatus.Confirmed, PlanEventKind.Confirmed, null, StepState.Pending)]
    [InlineData(CandidateOptionKind.AlreadyDone, PlanStatus.Confirmed, PlanEventKind.Confirmed, RejectionReason.AlreadyDone, StepState.Done)]
    [InlineData(CandidateOptionKind.NotACommitment, PlanStatus.Rejected, PlanEventKind.Rejected, RejectionReason.NotACommitment, StepState.Pending)]
    [InlineData(CandidateOptionKind.Duplicate, PlanStatus.Rejected, PlanEventKind.Rejected, RejectionReason.Duplicate, StepState.Pending)]
    [InlineData(CandidateOptionKind.Other, PlanStatus.Rejected, PlanEventKind.Rejected, RejectionReason.Other, StepState.Pending)]
    public async Task Each_answer_of_a_card_confirms_or_rejects_its_candidate_in_one_click_with_no_note_and_the_card_leaves_the_digest(
        CandidateOptionKind option, PlanStatus status, PlanEventKind kind, RejectionReason? reason, StepState state)
    {
        var id = await ProposedAsync(Extracted.OnDate("Send the retention ADR", Thursday.AddDays(1)));
        Assert.Single((await DigestAtAsync(Digest)).Candidates);

        var answered = await _h.App.AnswerCandidateAsync(id, option, Ct);

        Assert.Equal((id, status), (answered.Id, answered.Status));
        var detail = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(id, Ct));
        Assert.Equal(state, Assert.Single(detail.Plan.Steps).State);
        var answer = Assert.Single(detail.History, e => e.Kind is PlanEventKind.Confirmed or PlanEventKind.Rejected);
        Assert.Equal((kind, reason, (string?)null), (answer.Kind, answer.Reason, answer.Note));
        Assert.Null(await _h.FlyoutAsync());
    }

    [Fact]
    public async Task A_candidate_already_answered_is_refused_without_naming_it_and_nothing_changes()
    {
        var confirmed = await ProposedAsync(Extracted.Manual("Write the ADR"));
        var rejected = await ProposedAsync(Extracted.Manual("Book the room"));
        await _h.App.AnswerCandidateAsync(confirmed, CandidateOptionKind.Confirm, Ct);
        await _h.App.AnswerCandidateAsync(rejected, CandidateOptionKind.Duplicate, Ct);

        var again = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.AnswerCandidateAsync(confirmed, CandidateOptionKind.NotACommitment, Ct));
        var late = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.AnswerCandidateAsync(rejected, CandidateOptionKind.Confirm, Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.AnswerCandidateAsync(PlanId.New(), CandidateOptionKind.Confirm, Ct));

        Assert.All(new[] { again, late }, e => Assert.Contains("already answered", e.Message, StringComparison.Ordinal));
        Assert.DoesNotContain(confirmed.ToString(), again.Message, StringComparison.Ordinal);
        Assert.Equal((PlanStatus.Confirmed, PlanStatus.Rejected), ((await _h.PlanAsync(confirmed)).Status, (await _h.PlanAsync(rejected)).Status));
    }

    [Fact]
    public async Task Confirming_from_the_card_leaves_an_owner_not_stated_asked_and_a_condition_waiting_on_i_will_tell_you()
    {
        var id = await ProposedAsync(
            Extracted.Manual("Update the runbook") with { OwnerStated = false }, Extracted.OnConditions("Review it", "Anna is back"));

        var plan = await _h.App.AnswerCandidateAsync(id, CandidateOptionKind.Confirm, Ct);

        Assert.Equal((true, StepState.Pending), (plan.Steps[0].OwnerNotStated, plan.Steps[0].State));
        Assert.Single(await _h.DecisionsAboutAsync(plan.Steps[0].Id), d => d.Kind == DecisionKind.OwnerNotStated);
        Assert.IsType<UserAssertedTrigger>(Assert.Single(plan.Steps[1].Triggers));
        Assert.Single(await _h.DecisionsAboutAsync(plan.Steps[1].Id), d => d.Kind == DecisionKind.ConditionHappened);
    }

    [Fact]
    public async Task A_candidate_counts_as_presented_the_first_time_a_flyout_carrying_it_is_reported_shown_and_later_leaves_it_waiting()
    {
        var id = await ProposedAsync(Extracted.Manual("Write the ADR"));
        _h.Time.SetUtcNow(Digest);
        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.Equal(0, await PresentedAsync());

        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(flyout), Ct);
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(flyout), Ct);
        await _h.App.FlyoutLaterAsync(CoreHarness.ReportOf(flyout), Ct);

        Assert.Equal(1, await PresentedAsync());
        Assert.Equal((PlanStatus.Candidate, (DateTimeOffset?)Digest.AddMinutes(1)), Stored(id));
        _h.Time.SetUtcNow(Digest.AddDays(1));
        var next = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.Equal([id], Assert.IsType<FlyoutDigest>(next.Digest).Candidates.Select(c => c.Id));
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(next), Ct);
        await _h.App.FlyoutDismissedAsync(CoreHarness.ReportOf(next), Ct);
        Assert.Equal(1, await PresentedAsync());
        Assert.Equal((PlanStatus.Candidate, (DateTimeOffset?)Digest.AddMinutes(1)), Stored(id));
    }

    // A candidate proposed from a pasted text and never read back, so not yet presented.
    private async Task<PlanId> ProposedAsync(params ExtractedStep[] steps)
    {
        _h.Extraction.Yields(Extracted.Plan(steps));
        var added = await _h.App.AddSourceTextAsync("Text " + Guid.NewGuid().ToString("N"), Ct);
        return Assert.IsType<PlanId>(added.Candidate);
    }

    private async Task<FlyoutDigest> DigestAtAsync(DateTimeOffset at)
    {
        _h.Time.SetUtcNow(at);
        return Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);
    }

    private async Task<int> PresentedAsync() => (await _h.App.GetStatusAsync(Ct)).Noise.Last7Days.Presented;

    // The plan's status and when it was presented, read through the store, which marks nothing presented.
    private (PlanStatus, DateTimeOffset?) Stored(PlanId id)
    {
        using var store = _h.Store.ForOwner(_h.Owner);
        using var tx = store.Begin();
        var plan = tx.Plans.Get(id)!;
        return (plan.Status, plan.PresentedAt);
    }

    // A candidate confirmed the old way and marked as the migration marks it (as in
    // ShadowPlanTests), its first step done and its last dropped since.
    private async Task<Plan> ShadowPlanAsync(params ExtractedStep[] steps)
    {
        var candidate = await _h.CandidateAsync(steps);
        var shadow = candidate with
        {
            Status = PlanStatus.Confirmed,
            ConfirmedInShadowMode = true,
            Steps =
            [
                candidate.Steps[0] with { State = StepState.Done },
                .. candidate.Steps.Skip(1).Take(candidate.Steps.Count - 2),
                candidate.Steps[^1] with { State = StepState.Dropped },
            ],
        };
        using (var store = _h.Store.ForOwner(_h.Owner))
        using (var tx = store.Begin())
        {
            tx.Plans.Update(shadow, new PlanEvent(candidate.Id, _h.Time.GetUtcNow(), PlanEventKind.Confirmed, null, null));
            tx.Commit();
        }

        return shadow;
    }
}
