using Loom.Core.Answering;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Presenting;

/// <summary>
/// The flyout after an answer: its answered cards stay at its end, each with "Undo", while
/// a card of it is still to answer; there is no flyout once its last card is answered. "Undo" brings the card back among
/// those to answer. Its "later" and its X name only the cards still to answer, so an answered card stays answered.
/// </summary>
public sealed class AnsweredInTheFlyoutTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static DateTimeOffset Nine => CoreHarness.StartOfDay(Thursday);

    [Fact]
    public async Task A_flyout_keeps_its_answered_card_at_its_end_while_another_is_still_to_answer_and_is_gone_once_the_last_is_answered()
    {
        var (first, second) = await TwoRemindersShownAsync();

        await _h.App.AnswerDecisionAsync(first.Decision.Id, [new StepAnswer(first.Step, DecisionOptionKind.Done)], Ct);

        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.Equal([second.Decision.Id], flyout.Decisions.Select(d => d.Id));
        var answered = Assert.Single(flyout.Answered);
        Assert.Equal(
            (AnswerCardKind.Decision, first.Decision.Id.ToString(), "Send the minutes", "Done"),
            (answered.Card, answered.CardId, answered.Title, answered.Taken));

        await _h.App.AnswerDecisionAsync(second.Decision.Id, [new StepAnswer(second.Step, DecisionOptionKind.Drop)], Ct);

        Assert.Null(await _h.FlyoutAsync());
    }

    [Fact]
    public async Task Undo_on_an_answered_card_of_the_flyout_brings_it_back_among_the_cards_to_answer()
    {
        var (first, second) = await TwoRemindersShownAsync();
        await _h.App.AnswerDecisionAsync(first.Decision.Id, [new StepAnswer(first.Step, DecisionOptionKind.Done)], Ct);
        var answered = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Answered);

        await _h.App.UndoAnswerAsync(answered.Id, Ct);

        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.Equal(
            new HashSet<DecisionId> { first.Decision.Id, second.Decision.Id },
            flyout.Decisions.Select(d => d.Id).ToHashSet());
        Assert.Empty(flyout.Answered);
    }

    [Fact]
    public async Task Later_on_a_flyout_with_an_answered_card_defers_only_the_cards_still_to_answer()
    {
        var (first, second) = await TwoRemindersShownAsync();
        await _h.App.AnswerDecisionAsync(first.Decision.Id, [new StepAnswer(first.Step, DecisionOptionKind.Done)], Ct);
        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());

        await _h.App.FlyoutLaterAsync(CoreHarness.ReportOf(flyout), Ct);

        Assert.Equal([second.Decision.Id], CoreHarness.ReportOf(flyout).Decisions);
        Assert.Equal(StepState.Done, (await _h.StepAsync(first.Plan, first.Step)).State);
        Assert.Equal(DecisionDisposition.Deferred, Assert.Single(await _h.DecisionsAboutAsync(second.Step)).Disposition);
        Assert.Empty(await _h.DecisionsAboutAsync(first.Step));
    }

    [Fact]
    public async Task A_candidate_answered_on_the_digest_stays_at_the_flyouts_end_while_another_candidate_waits()
    {
        var first = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        _h.Time.Advance(TimeSpan.FromHours(1));
        var second = await _h.CandidateAsync(Extracted.Manual("Book the room"));
        _h.Time.SetUtcNow(Nine);
        var shown = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(shown), Ct);

        await _h.App.AnswerCandidateAsync(first.Id, CandidateOptionKind.Confirm, Ct);

        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.Equal([second.Id], Assert.IsType<FlyoutDigest>(flyout.Digest).Candidates.Select(c => c.Id));
        var answered = Assert.Single(flyout.Answered);
        Assert.Equal(
            (AnswerCardKind.Candidate, first.Id.ToString(), "Write the ADR", "Confirm"),
            (answered.Card, answered.CardId, answered.Title, answered.Taken));
    }

    [Fact]
    public async Task An_answered_card_stays_at_the_flyouts_end_when_a_new_card_joins_the_flyout_still_on_screen()
    {
        var (first, second) = await TwoRemindersShownAsync();
        await _h.App.AnswerDecisionAsync(first.Decision.Id, [new StepAnswer(first.Step, DecisionOptionKind.Done)], Ct);
        _h.Time.SetUtcNow(Nine.AddMinutes(5));
        var third = await _h.ConfirmedAsync(Extracted.OnDate("Chase Luca", Thursday));

        // Due at the next poll, released once the grouping window since the last flyout shown has passed.
        await _h.PollAtAsync(Nine.AddMinutes(70));
        var joined = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(joined), Ct);

        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        var thirdDecision = Assert.Single(await _h.DecisionsAboutAsync(third.Steps[0].Id));
        Assert.Equal(
            new HashSet<DecisionId> { second.Decision.Id, thirdDecision.Id },
            flyout.Decisions.Select(d => d.Id).ToHashSet());
        Assert.Equal([first.Decision.Id.ToString()], flyout.Answered.Select(a => a.CardId));
    }

    [Fact]
    public async Task Once_a_flyout_is_closed_its_answered_cards_are_on_no_later_flyout_and_stay_in_the_panels_answered()
    {
        var (first, _) = await TwoRemindersShownAsync();
        await _h.App.AnswerDecisionAsync(first.Decision.Id, [new StepAnswer(first.Step, DecisionOptionKind.Done)], Ct);
        await _h.App.FlyoutLaterAsync(CoreHarness.ReportOf(Assert.IsType<Flyout>(await _h.FlyoutAsync())), Ct);
        _h.Time.SetUtcNow(Nine.AddMinutes(5));
        await _h.ConfirmedAsync(Extracted.OnDate("Chase Luca", Thursday));

        await _h.PollAtAsync(Nine.AddMinutes(70));

        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.Single(flyout.Decisions);
        Assert.Empty(flyout.Answered);
        Assert.Equal([first.Decision.Id.ToString()], (await _h.App.GetPanelAsync(Ct)).Answered.Select(a => a.CardId));
    }

    // Two reminders of two plans due Thursday at the start of day: two cards of one flyout, reported shown.
    private async Task<((PlanId Plan, StepId Step, Decision Decision) First, (PlanId Plan, StepId Step, Decision Decision) Second)> TwoRemindersShownAsync()
    {
        var first = await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));
        var second = await _h.ConfirmedAsync(Extracted.OnDate("Book the retro", Thursday));
        await _h.PollAtAsync(Nine);
        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.Equal(2, flyout.Decisions.Count);
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(flyout), Ct);
        return (
            (first.Id, first.Steps[0].Id, Assert.Single(await _h.DecisionsAboutAsync(first.Steps[0].Id))),
            (second.Id, second.Steps[0].Id, Assert.Single(await _h.DecisionsAboutAsync(second.Steps[0].Id))));
    }
}
