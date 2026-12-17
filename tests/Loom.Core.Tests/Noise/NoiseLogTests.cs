using Loom.Core.Application;
using Loom.Core.Noise;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Noise;

/// <summary>
/// The noise log for candidates: a candidate is presented when a read first
/// returns it; the answer is confirm, confirm with edits, or reject with a reason.
/// </summary>
public sealed class NoiseLogTests : IDisposable
{
    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private async Task<NoiseWindow> Last7DaysAsync() => (await _h.App.GetStatusAsync(Ct)).Noise.Last7Days;

    [Fact]
    public async Task A_candidate_counts_as_presented_once_however_many_times_it_is_read()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));

        await _h.App.ListCandidatesAsync(Ct);
        await _h.App.ListCandidatesAsync(Ct);
        await _h.App.GetPlanAsync(candidate.Id, Ct);

        Assert.Equal(1, (await Last7DaysAsync()).Presented);
    }

    [Fact]
    public async Task The_first_read_stamps_when_the_candidate_was_presented()
    {
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        await _h.App.AddSourceTextAsync("I will write the ADR.", Ct);
        Assert.Equal(0, (await Last7DaysAsync()).Presented);
        _h.Time.Advance(TimeSpan.FromHours(2));
        var presentedAt = _h.Time.GetUtcNow();

        var listed = Assert.Single(await _h.App.ListCandidatesAsync(Ct));
        _h.Time.Advance(TimeSpan.FromHours(1));
        var again = Assert.Single(await _h.App.ListCandidatesAsync(Ct));

        Assert.Equal(presentedAt, listed.PresentedAt);
        Assert.Equal(presentedAt, again.PresentedAt);
    }

    [Fact]
    public async Task Answers_are_counted_as_confirmed_unedited_confirmed_edited_and_rejected_by_reason()
    {
        var doneBeforeTheAnswer = await _h.CandidateAsync(Extracted.Manual("g"));
        var asProposed = await _h.CandidateAsync(Extracted.Manual("a"));
        var edited = await _h.CandidateAsync(Extracted.Manual("b"));
        var notACommitment = await _h.CandidateAsync(Extracted.Manual("c"));
        var duplicate = await _h.CandidateAsync(Extracted.Manual("d"));
        var alreadyDone = await _h.CandidateAsync(Extracted.Manual("e"));
        var other = await _h.CandidateAsync(Extracted.Manual("f"));

        await _h.App.ConfirmCandidateAsync(asProposed.Id, null, Ct);
        await _h.App.EditCandidateAsync(edited.Id, new CandidateEdit([new StepChange(edited.Steps[0].Id, Description: "b2")], []), Ct);
        await _h.App.ConfirmCandidateAsync(edited.Id, null, Ct);
        await _h.App.RejectCandidateAsync(notACommitment.Id, RejectionReason.NotACommitment, null, Ct);
        await _h.App.RejectCandidateAsync(duplicate.Id, RejectionReason.Duplicate, null, Ct);
        await _h.App.RejectCandidateAsync(alreadyDone.Id, RejectionReason.AlreadyDone, null, Ct);
        await _h.App.RejectCandidateAsync(other.Id, RejectionReason.Other, "a joke", Ct);
        await _h.App.ConfirmCandidateAsync(doneBeforeTheAnswer.Id, null, alreadyDone: true, note: null, Ct);

        Assert.Equal(new NoiseWindow(7, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0), await Last7DaysAsync());
    }

    [Fact]
    public async Task A_candidate_confirmed_as_already_done_is_counted_once_apart_from_every_other_answer_whether_edited_or_not()
    {
        var unedited = await _h.CandidateAsync(Extracted.Manual("a"));
        var editedFirst = await _h.CandidateAsync(Extracted.Manual("b"));
        var editedWhileConfirming = await _h.CandidateAsync(Extracted.Manual("c"));

        await _h.App.ConfirmCandidateAsync(unedited.Id, null, alreadyDone: true, note: null, Ct);
        await _h.App.EditCandidateAsync(editedFirst.Id, new CandidateEdit([new StepChange(editedFirst.Steps[0].Id, Description: "b2")], []), Ct);
        await _h.App.ConfirmCandidateAsync(editedFirst.Id, null, alreadyDone: true, note: "sent on Tuesday", Ct);
        await _h.App.ConfirmCandidateAsync(
            editedWhileConfirming.Id,
            new CandidateEdit([new StepChange(editedWhileConfirming.Steps[0].Id, Description: "c2")], []),
            alreadyDone: true,
            note: null,
            Ct);

        Assert.Equal(new NoiseWindow(3, 0, 0, 3, 0, 0, 0, 0, 0, 0, 0), await Last7DaysAsync());
    }

    [Fact]
    public async Task A_plan_confirmed_as_usual_whose_steps_are_all_done_later_is_not_counted_as_already_done()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("a"));
        var plan = await _h.App.ConfirmCandidateAsync(candidate.Id, null, Ct);

        // A step marked done after a confirmation: the store is written
        // directly, to the state it will leave. The counts must read the answer from the event.
        using (var store = _h.Store.ForOwner(_h.Owner))
        using (var tx = store.Begin())
        {
            tx.Plans.Update(
                plan with { Steps = [.. plan.Steps.Select(s => s with { State = StepState.Done })] },
                new PlanEvent(plan.Id, _h.Time.GetUtcNow(), PlanEventKind.Edited, null, null));
            tx.Commit();
        }

        var window = await Last7DaysAsync();
        Assert.Equal((1, 0), (window.ConfirmedUnedited, window.ConfirmedAlreadyDone));
    }

    [Fact]
    public async Task A_candidate_confirmed_as_already_done_in_time_is_not_counted_as_unreviewed()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("a"));
        _h.Time.Advance(TimeSpan.FromHours(1));
        await _h.App.ConfirmCandidateAsync(candidate.Id, null, alreadyDone: true, note: null, Ct);

        _h.Time.Advance(TimeSpan.FromHours(72));

        Assert.Equal(0, (await Last7DaysAsync()).UnreviewedOver48Hours);
    }

    [Fact]
    public async Task Candidates_confirmed_with_edits_count_as_edited_whether_edited_before_or_while_confirming()
    {
        var editedFirst = await _h.CandidateAsync(Extracted.Manual("a"));
        var editedWhileConfirming = await _h.CandidateAsync(Extracted.Manual("b"));

        await _h.App.EditCandidateAsync(editedFirst.Id, new CandidateEdit([new StepChange(editedFirst.Steps[0].Id, Description: "a2")], []), Ct);
        await _h.App.ConfirmCandidateAsync(editedFirst.Id, null, Ct);
        await _h.App.ConfirmCandidateAsync(
            editedWhileConfirming.Id, new CandidateEdit([new StepChange(editedWhileConfirming.Steps[0].Id, Description: "b2")], []), Ct);

        var window = await Last7DaysAsync();
        Assert.Equal((0, 2), (window.ConfirmedUnedited, window.ConfirmedEdited));
    }

    [Fact]
    public async Task An_event_leaves_the_7_day_window_but_stays_in_the_30_day_window()
    {
        var candidate = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        await _h.App.ConfirmCandidateAsync(candidate.Id, null, Ct);

        _h.Time.Advance(TimeSpan.FromDays(8));
        var counts = (await _h.App.GetStatusAsync(Ct)).Noise;

        Assert.Equal((0, 0), (counts.Last7Days.Presented, counts.Last7Days.ConfirmedUnedited));
        Assert.Equal((1, 1), (counts.Last30Days.Presented, counts.Last30Days.ConfirmedUnedited));

        _h.Time.Advance(TimeSpan.FromDays(23));
        Assert.Equal(new NoiseWindow(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), (await _h.App.GetStatusAsync(Ct)).Noise.Last30Days);
    }

    [Fact]
    public async Task A_candidate_left_unanswered_for_more_than_48_hours_counts_as_unreviewed_even_once_answered()
    {
        var answeredLate = await _h.CandidateAsync(Extracted.Manual("late"));
        var answeredInTime = await _h.CandidateAsync(Extracted.Manual("in time"));
        await _h.CandidateAsync(Extracted.Manual("still open"));

        _h.Time.Advance(TimeSpan.FromHours(47));
        await _h.App.ConfirmCandidateAsync(answeredInTime.Id, null, Ct);
        _h.Time.Advance(TimeSpan.FromHours(2));
        await _h.App.RejectCandidateAsync(answeredLate.Id, RejectionReason.Other, null, Ct);

        Assert.Equal(2, (await Last7DaysAsync()).UnreviewedOver48Hours);
    }

    [Fact]
    public async Task A_candidate_younger_than_48_hours_is_not_yet_unreviewed()
    {
        await _h.CandidateAsync(Extracted.Manual("open"));

        _h.Time.Advance(TimeSpan.FromHours(48));

        Assert.Equal(0, (await Last7DaysAsync()).UnreviewedOver48Hours);
    }
}
