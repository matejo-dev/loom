using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Presenting;

/// <summary>
/// The digest through the application: at the start of day, one flyout listing the deferred
/// decisions, the "it happened?" questions, the candidates not reviewed, the texts not analysed and, once, the plans
/// confirmed in shadow mode, each entered since the last digest shown; stale decisions.
/// </summary>
public sealed class DigestTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    /// <summary>Thursday at the start of day, the default digest time.</summary>
    private static DateTimeOffset Digest => CoreHarness.StartOfDay(Thursday);

    [Fact]
    public async Task At_the_start_of_day_one_digest_lists_the_deferred_decisions_the_conditions_to_confirm_the_candidates_to_review_and_the_texts_not_analysed()
    {
        var manual = await _h.ConfirmedAsync(Extracted.Manual("Write the ADR"));
        var condition = await _h.ConfirmedAsync(Extracted.OnConditions("Review the ADR streams", "PR 7101 is merged"));
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        var candidate = await _h.CandidateAsync(Extracted.Manual("Book the room"));
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        _h.Extraction.Fails(ExtractionStatus.Malformed);
        var garbled = await _h.App.AddSourceTextAsync("A text the provider garbles", Ct);
        Assert.Equal(ExcerptStatus.NotAnalysed, garbled.Status);
        Assert.Null(await _h.FlyoutAsync());

        // No poll: the digest is due when the tray reads at or after its time.
        _h.Time.SetUtcNow(Digest);
        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());

        Assert.Empty(flyout.Decisions);
        var digest = Assert.IsType<FlyoutDigest>(flyout.Digest);
        Assert.Equal(Digest, digest.Until);
        Assert.Equal(2, digest.Decisions.Count);
        Assert.Single(digest.Decisions, d => d.Kind == DecisionKind.StepsDue && d.Steps.Single().Id == manual.Steps[0].Id);
        var question = Assert.Single(digest.Decisions, d => d.Kind == DecisionKind.ConditionHappened);
        Assert.Contains("PR 7101 is merged", question.Title, StringComparison.Ordinal);
        var itHappened = Assert.Single(Assert.Single(question.Steps).Options);
        Assert.Equal((DecisionOptionKind.ItHappened, true), (itHappened.Kind, itHappened.Available));
        Assert.False(string.IsNullOrWhiteSpace(itHappened.Label));
        // The candidate is a card of its own, answered in one click; the text not analysed is a line.
        Assert.Equal([candidate.Id], digest.Candidates.Select(c => c.Id));
        Assert.Equal([(DigestItemKind.ExcerptNotAnalysed, garbled.Excerpt.ToString())], digest.Lines.Select(l => (l.Kind, l.Subject)));
        Assert.All(digest.Lines, l => Assert.False(string.IsNullOrWhiteSpace(l.Text)));

        // "It happened" in one click from the digest makes the step due.
        await _h.App.AnswerDecisionAsync(question.Id, [new StepAnswer(condition.Steps[0].Id, DecisionOptionKind.ItHappened)], Ct);
        Assert.Equal(StepState.Due, (await _h.StepAsync(condition.Id, condition.Steps[0].Id)).State);
    }

    [Fact]
    public async Task An_empty_digest_is_not_shown_and_what_is_deferred_after_the_digest_time_waits_for_the_next_one()
    {
        _h.Time.SetUtcNow(Digest);
        Assert.Null(await _h.FlyoutAsync());

        _h.Time.SetUtcNow(Digest.AddMinutes(30));
        var plan = await _h.ConfirmedAsync(Extracted.Manual("Write the ADR"));
        Assert.Null(await _h.FlyoutAsync());
        _h.Time.SetUtcNow(Digest.AddHours(5).AddMinutes(-1));
        Assert.Null(await _h.FlyoutAsync());

        // The next digest is the afternoon's, at 14:00 by default.
        _h.Time.SetUtcNow(Digest.AddHours(5));
        var digest = Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);
        Assert.Equal(Digest.AddHours(5), digest.Until);
        Assert.Equal([plan.Steps[0].Id], Assert.Single(digest.Decisions).Steps.Select(s => s.Id));
    }

    [Fact]
    public async Task A_digest_shown_stays_on_screen_until_closed_less_what_is_answered_and_nothing_it_listed_is_listed_again()
    {
        var manual = await _h.ConfirmedAsync(Extracted.Manual("Write the ADR"));
        await _h.ConfirmedAsync(Extracted.OnConditions("Send it", "Anna is back"));
        _h.Time.SetUtcNow(Digest);
        var shown = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(shown), Ct);

        _h.Time.SetUtcNow(Digest.AddMinutes(5));
        var still = Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);
        Assert.Equal((Digest, 2), (still.Until, still.Decisions.Count));
        var steps = still.Decisions.Single(d => d.Kind == DecisionKind.StepsDue);
        await _h.App.AnswerDecisionAsync(steps.Id, [new StepAnswer(manual.Steps[0].Id, DecisionOptionKind.Done)], Ct);
        var less = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.Equal(DecisionKind.ConditionHappened, Assert.Single(Assert.IsType<FlyoutDigest>(less.Digest).Decisions).Kind);
        await _h.App.FlyoutLaterAsync(CoreHarness.ReportOf(less), Ct);

        Assert.Null(await _h.FlyoutAsync());
        _h.Time.SetUtcNow(Digest.AddDays(1));
        Assert.Null(await _h.FlyoutAsync());
    }

    [Fact]
    public async Task A_deferred_decision_is_stale_seven_days_after_it_was_deferred_still_listed_and_answerable_and_the_digest_lists_it_again_as_stale()
    {
        var deferredAt = _h.Time.GetUtcNow();
        var plan = await _h.ConfirmedAsync(Extracted.Manual("Write the ADR"));
        Assert.False(Assert.Single(await _h.App.ListDecisionsAsync(Ct)).Stale);
        _h.Time.SetUtcNow(Digest);
        var first = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.False(Assert.Single(Assert.IsType<FlyoutDigest>(first.Digest).Decisions).Stale);
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(first), Ct);
        await _h.App.FlyoutLaterAsync(CoreHarness.ReportOf(first), Ct);

        _h.Time.SetUtcNow(deferredAt.AddDays(7).AddMinutes(-1));
        Assert.False(Assert.Single(await _h.App.ListDecisionsAsync(Ct)).Stale);
        _h.Time.SetUtcNow(deferredAt.AddDays(7));
        var stale = Assert.Single(await _h.App.ListDecisionsAsync(Ct));
        Assert.Equal((DecisionDisposition.Deferred, true), (stale.Disposition, stale.Stale));
        _h.Time.SetUtcNow(Digest.AddDays(7));
        var listed = Assert.Single(Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest).Decisions);

        Assert.Equal((stale.Id, true), (listed.Id, listed.Stale));
        await _h.App.AnswerDecisionAsync(stale.Id, [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Done)], Ct);
        Assert.Equal(StepState.Done, (await _h.StepAsync(plan.Id, plan.Steps[0].Id)).State);
    }

    [Fact]
    public async Task Plans_confirmed_in_shadow_mode_are_listed_by_every_digest_until_confirmed_again()
    {
        // Listed again each day until answered, not only once.
        var shadow = await ShadowPlanAsync(Extracted.OnDate("Send it", Thursday.AddDays(3)));
        _h.Time.SetUtcNow(Digest);

        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        var digest = Assert.IsType<FlyoutDigest>(flyout.Digest);
        Assert.Equal([shadow.Id], digest.Candidates.Select(c => c.Id));
        Assert.Empty(digest.Lines);
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(flyout), Ct);
        await _h.App.FlyoutDismissedAsync(CoreHarness.ReportOf(flyout), Ct);

        _h.Time.SetUtcNow(Digest.AddDays(1));
        var next = Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);
        Assert.Equal([shadow.Id], next.Candidates.Select(c => c.Id));
        await _h.App.AnswerCandidateAsync(shadow.Id, CandidateOptionKind.Confirm, Ct);
        Assert.Null(await _h.FlyoutAsync());
        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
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
