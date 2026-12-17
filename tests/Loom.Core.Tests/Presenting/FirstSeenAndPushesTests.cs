using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Presenting;

/// <summary>
/// Age and pushes on every card: when loom first saw what the card is about (a candidate's
/// source as received, a captured line when written, a reminder its plan's; a merged plan the oldest) and how many times
/// it was pushed later ("later", a closed flyout, a snooze and a postponement each count once), with the text the core
/// writes for the shells: "first seen Wed 4 Nov, 10:30 · pushed later 3 times", the count left out with no push. Pushes
/// are counted from what loom already keeps, so those made count too: the snoozes and postponements answered
/// on the step's decisions, and the noise log's "later" and dismissed entries naming them.
/// </summary>
public sealed class FirstSeenAndPushesTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static DateTimeOffset Nine => CoreHarness.StartOfDay(Thursday);

    [Fact]
    public async Task A_candidates_card_says_when_loom_received_its_source_and_no_count_before_any_push()
    {
        var received = _h.Time.GetUtcNow();
        var candidate = await _h.CandidateAsync(Extracted.OnDate("Send the retention ADR", Thursday));
        _h.Time.Advance(TimeSpan.FromHours(2));

        var card = Assert.Single((await _h.App.GetPanelAsync(Ct)).Candidates);
        _h.Time.SetUtcNow(Nine);
        var inDigest = Assert.Single(Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest).Candidates);

        Assert.Equal(candidate.Id, card.Id);
        Assert.Equal((received, 0, "first seen Wed 4 Nov, 10:30"), (card.FirstSeen, card.Pushes, card.FirstSeenLine));
        Assert.Equal((received, 0, "first seen Wed 4 Nov, 10:30"), (inDigest.FirstSeen, inDigest.Pushes, inDigest.FirstSeenLine));
    }

    [Fact]
    public async Task A_reminders_card_counts_each_later_closed_flyout_snooze_and_postponement_once_and_is_first_seen_with_its_plan()
    {
        var pasted = _h.Time.GetUtcNow();
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the retention ADR", Thursday));
        var step = plan.Steps[0].Id;
        await _h.PollAtAsync(Nine);

        // "Later", then the window's X, each on a flyout showing the card.
        await _h.App.FlyoutLaterAsync(await ShownAsync(), Ct);
        await ResurfaceAsync(step);
        _h.Time.SetUtcNow(Nine.AddHours(1));
        await _h.App.FlyoutDismissedAsync(await ShownAsync(), Ct);
        await ResurfaceAsync(step);
        _h.Time.SetUtcNow(Nine.AddHours(2));
        var card = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);
        Assert.Equal((pasted, 2, "first seen Wed 4 Nov, 10:30 · pushed later 2 times"), (card.FirstSeen, card.Pushes, card.FirstSeenLine));

        // A snooze, then a postponement, each asked again at its time.
        await _h.App.AnswerDecisionAsync(card.Id, [new StepAnswer(step, DecisionOptionKind.SnoozeOneHour)], Ct);
        await _h.PollAtAsync(Nine.AddHours(3));
        var snoozed = Assert.Single(await _h.DecisionsAboutAsync(step));
        await _h.App.AnswerDecisionAsync(snoozed.Id, [new StepAnswer(step, DecisionOptionKind.Postpone, Postpone: new Postponement(1, PostponeUnit.Hours))], Ct);
        await _h.PollAtAsync(Nine.AddHours(4));

        card = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);
        Assert.Equal((pasted, 4, "first seen Wed 4 Nov, 10:30 · pushed later 4 times"), (card.FirstSeen, card.Pushes, card.FirstSeenLine));
    }

    [Fact]
    public async Task One_push_is_written_as_one_time()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the retention ADR", Thursday));
        await _h.PollAtAsync(Nine);

        await _h.App.FlyoutLaterAsync(await ShownAsync(), Ct);

        var card = Assert.Single((await _h.App.GetPanelAsync(Ct)).Deferred);
        Assert.Equal(plan.Steps[0].Id, Assert.Single(card.Steps).Id);
        Assert.Equal((1, "first seen Wed 4 Nov, 10:30 · pushed later 1 time"), (card.Pushes, card.FirstSeenLine));
    }

    [Fact]
    public async Task A_candidate_on_a_digest_closed_with_later_counts_one_push()
    {
        await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        _h.Time.SetUtcNow(Nine);

        await _h.App.FlyoutLaterAsync(await ShownAsync(), Ct);

        var card = Assert.Single((await _h.App.GetPanelAsync(Ct)).Candidates);
        Assert.Equal((1, "first seen Wed 4 Nov, 10:30 · pushed later 1 time"), (card.Pushes, card.FirstSeenLine));
    }

    [Fact]
    public async Task A_plan_others_were_merged_into_keeps_the_oldest_first_seen()
    {
        var first = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        var oldest = _h.Time.GetUtcNow();
        _h.Time.Advance(TimeSpan.FromHours(1));
        var second = await _h.CandidateAsync(Extracted.Manual("Send it to Anna"));

        await _h.App.MergeCandidatesAsync([second.Id, first.Id], Ct);

        var card = Assert.Single((await _h.App.GetPanelAsync(Ct)).Candidates);
        Assert.Equal((first.Id, oldest, "first seen Wed 4 Nov, 10:30"), (card.Id, card.FirstSeen, card.FirstSeenLine));
    }

    [Fact]
    public async Task A_line_written_down_with_no_reminder_is_first_seen_when_written()
    {
        _h.Time.Advance(TimeSpan.FromMinutes(12));
        var written = _h.Time.GetUtcNow();
        await _h.App.CaptureAsync("Comprare il latte", null, noReminder: true, Ct);

        var item = Assert.Single((await _h.App.GetPanelAsync(Ct)).List);
        Assert.Equal((written, 0, "first seen Wed 4 Nov, 10:42"), (item.FirstSeen, item.Pushes, item.FirstSeenLine));
    }

    [Fact]
    public async Task Pushes_are_counted_from_the_decisions_snoozes_and_postponements_and_the_noise_logs_later_and_dismissed_so_older_ones_count_too()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the retention ADR", Thursday));
        var step = plan.Steps[0].Id;
        await _h.PollAtAsync(Nine);
        var asked = Assert.Single(await _h.DecisionsAboutAsync(step));

        // Written straight to the store, as a store from holds them: no plan event records a push.
        using (var store = _h.Store.ForOwner(_h.Owner))
        using (var tx = store.Begin())
        {
            Decision Earlier(DecisionOptionKind option, Postponement? postpone, int hoursBefore) => asked with
            {
                Id = DecisionId.New(),
                Disposition = DecisionDisposition.Answered,
                OpenedAt = Nine.AddHours(-hoursBefore),
                AnsweredAt = Nine.AddHours(-hoursBefore).AddMinutes(1),
                Answer = [new StepAnswer(step, option, Postpone: postpone)],
            };
            tx.Decisions.Insert(Earlier(DecisionOptionKind.SnoozeOneHour, null, 3));
            tx.Decisions.Insert(Earlier(DecisionOptionKind.Postpone, new Postponement(1, PostponeUnit.Hours), 2));
            tx.Noise.Append(new Loom.Core.Noise.NoiseEvent(Nine.AddMinutes(1), Loom.Core.Noise.NoiseEventKind.FlyoutLater, asked.Id.ToString()));
            tx.Noise.Append(new Loom.Core.Noise.NoiseEvent(Nine.AddMinutes(2), Loom.Core.Noise.NoiseEventKind.FlyoutDismissed, asked.Id.ToString()));
            tx.Commit();
        }

        var card = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);
        Assert.Equal((4, "first seen Wed 4 Nov, 10:30 · pushed later 4 times"), (card.Pushes, card.FirstSeenLine));
    }

    // The flyout now, reported shown, and the report its "later" or its X sends.
    private async Task<FlyoutReport> ShownAsync()
    {
        var report = CoreHarness.ReportOf(Assert.IsType<Flyout>(await _h.FlyoutAsync()));
        await _h.App.FlyoutShownAsync(report, Ct);
        return report;
    }

    private async Task ResurfaceAsync(StepId step) =>
        await _h.App.ResurfaceDecisionAsync(Assert.Single(await _h.DecisionsAboutAsync(step)).Id, Ct);
}
