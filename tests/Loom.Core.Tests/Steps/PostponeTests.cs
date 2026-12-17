using System.Globalization;
using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Steps;

/// <summary>
/// Postpone: a reminder's option next to the two quick snoozes, which stay, answered with a
/// number from 1 to 99 and a unit. Hours are counted on the clock; days and months on the user's calendar, in the user's
/// zone, so that the reminder comes back at the same local time, and a month after 31 January is the end of February. The
/// core writes the option's label, its number box and the units' words, and the options in the order of their
/// grid.
/// </summary>
public sealed class PostponeTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    /// <summary>
    /// A zone of +01:00 with summer time at +02:00 from the last Sunday of March to the last Sunday of October, as the
    /// user's, built here so that no case depends on the OS time zone database.
    /// </summary>
    private static readonly TimeZoneInfo SummerTimeZone = TimeZoneInfo.CreateCustomTimeZone(
        "loom-test-summer",
        TimeSpan.FromHours(1),
        "loom test summer time",
        "loom test +01",
        "loom test +02",
        [
            TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                DateTime.MinValue.Date,
                DateTime.MaxValue.Date,
                TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday)),
        ]);

    private readonly CoreHarness _h = new();

    // The plan of the step DueStepAsync made due.
    private PlanId _plan;

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static DateTimeOffset Due => CoreHarness.StartOfDay(Thursday);

    [Fact]
    public async Task A_reminder_offers_done_and_drop_the_two_quick_snoozes_and_postpone_in_the_order_of_their_grid()
    {
        var step = await DueStepAsync();

        var decision = Assert.Single(await _h.DecisionsAboutAsync(step.Id));

        Assert.Equal(
            [DecisionOptionKind.Done, DecisionOptionKind.Drop, DecisionOptionKind.SnoozeOneHour, DecisionOptionKind.SnoozeUntilStartOfDay, DecisionOptionKind.Postpone],
            decision.Options.Select(o => o.Kind));
    }

    [Fact]
    public async Task The_card_writes_postpone_with_its_number_box_starting_at_two_hours_and_the_words_of_its_units()
    {
        await DueStepAsync();

        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());

        var options = Assert.Single(Assert.Single(flyout.Decisions).Steps).Options;
        Assert.Equal(["Done", "Drop", "In an hour", "At the start of day", "Postpone"], options.Select(o => o.Label));
        Assert.All(options.Take(4), o => Assert.Null(o.Postpone));
        var postpone = Assert.IsType<FlyoutPostpone>(options[4].Postpone);
        Assert.Equal((2, PostponeUnit.Hours, 1, 99), (postpone.Amount, postpone.Unit, postpone.Least, postpone.Most));
        Assert.Equal(
            [(PostponeUnit.Hours, "hours"), (PostponeUnit.Days, "days"), (PostponeUnit.Months, "months")],
            postpone.Units.Select(u => (u.Unit, u.Label)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(99)]
    public async Task A_reminder_postponed_by_hours_is_asked_again_that_many_hours_later_and_not_before(int hours)
    {
        var step = await DueStepAsync();

        await PostponeAsync(_h, step.Id, new Postponement(hours, PostponeUnit.Hours));

        var postponed = await _h.StepAsync(_plan, step.Id);
        Assert.Equal((StepState.Due, (DateTimeOffset?)Due.AddHours(hours)), (postponed.State, postponed.NextPromptAt));
        await _h.PollAtAsync(Due.AddHours(hours).AddMinutes(-1));
        Assert.Empty(await _h.DecisionsAboutAsync(step.Id));
        await _h.PollAtAsync(Due.AddHours(hours));
        Assert.Single(await _h.DecisionsAboutAsync(step.Id));
    }

    [Theory]
    [InlineData("2027-03-27T10:00:00+01:00", 2, PostponeUnit.Days, "2027-03-29T10:00:00+02:00")]
    [InlineData("2027-03-27T10:00:00+01:00", 24, PostponeUnit.Hours, "2027-03-28T11:00:00+02:00")]
    [InlineData("2027-01-31T00:30:00+01:00", 1, PostponeUnit.Months, "2027-02-28T00:30:00+01:00")]
    [InlineData("2028-01-31T18:00:00+01:00", 1, PostponeUnit.Months, "2028-02-29T18:00:00+01:00")]
    [InlineData("2027-03-15T10:00:00+01:00", 1, PostponeUnit.Months, "2027-04-15T10:00:00+02:00")]
    [InlineData("2027-10-30T08:15:00+02:00", 3, PostponeUnit.Days, "2027-11-02T08:15:00+01:00")]
    public async Task Days_and_months_keep_the_local_time_on_the_users_calendar_across_summer_time_and_month_ends_and_hours_count_the_clock(
        string answeredAt, int amount, PostponeUnit unit, string expected)
    {
        using var h = new CoreHarness(settings: CoreHarness.Settings with { TimeZone = SummerTimeZone });
        var at = DateTimeOffset.Parse(answeredAt, CultureInfo.InvariantCulture);
        var plan = await h.ConfirmedAsync(Extracted.OnDate("Chase Luca for the load test", DateOnly.FromDateTime(at.DateTime).AddDays(-1)));
        await h.PollAtAsync(at);

        await PostponeAsync(h, plan.Steps[0].Id, new Postponement(amount, unit));

        Assert.Equal(DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture), (await h.StepAsync(plan.Id, plan.Steps[0].Id)).NextPromptAt);
    }

    [Fact]
    public void A_postponement_takes_a_number_from_1_to_99_and_a_unit_and_anything_else_is_refused()
    {
        Assert.Equal(new Postponement(1, PostponeUnit.Hours), Postponement.Of(1, PostponeUnit.Hours));
        Assert.Equal(new Postponement(99, PostponeUnit.Months), Postponement.Of(99, PostponeUnit.Months));

        foreach (var (amount, unit) in new (int?, PostponeUnit?)[] { (0, PostponeUnit.Hours), (100, PostponeUnit.Days), (-1, PostponeUnit.Days), (null, PostponeUnit.Days), (3, null) })
        {
            var refused = Assert.Throws<FormatException>(() => Postponement.Of(amount, unit));
            Assert.Contains("from 1 to 99", refused.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Postpone_answered_without_a_number_and_a_unit_is_refused_and_nothing_changes()
    {
        var step = await DueStepAsync();
        var decision = Assert.Single(await _h.DecisionsAboutAsync(step.Id));

        var refused = await Assert.ThrowsAsync<LoomCommandException>(() =>
            _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(step.Id, DecisionOptionKind.Postpone)], Ct));

        Assert.Contains("nothing was changed", refused.Message, StringComparison.Ordinal);
        var still = Assert.Single(await _h.DecisionsAboutAsync(step.Id));
        Assert.Equal((decision.Id, decision.Disposition, decision.AnsweredAt), (still.Id, still.Disposition, still.AnsweredAt));
        Assert.Equal(step, await _h.StepAsync(_plan, step.Id));
    }

    [Fact]
    public async Task The_number_and_unit_are_kept_with_the_answer_and_no_other_option_keeps_one()
    {
        var step = await DueStepAsync();
        var first = Assert.Single(await _h.DecisionsAboutAsync(step.Id));

        await _h.App.AnswerDecisionAsync(first.Id, [new StepAnswer(step.Id, DecisionOptionKind.Postpone, Postpone: new Postponement(3, PostponeUnit.Days))], Ct);
        await _h.PollAtAsync(Due.AddDays(3));
        var second = Assert.Single(await _h.DecisionsAboutAsync(step.Id));
        await _h.App.AnswerDecisionAsync(second.Id, [new StepAnswer(step.Id, DecisionOptionKind.SnoozeOneHour, Postpone: new Postponement(4, PostponeUnit.Months))], Ct);

        Assert.Equal([new StepAnswer(step.Id, DecisionOptionKind.Postpone, null, new Postponement(3, PostponeUnit.Days))], Stored(first.Id).Answer);
        Assert.Equal([new StepAnswer(step.Id, DecisionOptionKind.SnoozeOneHour)], Stored(second.Id).Answer);
        Assert.Equal(Due.AddDays(3).AddHours(1), (await _h.StepAsync(_plan, step.Id)).NextPromptAt);
    }

    private static async Task PostponeAsync(CoreHarness h, StepId step, Postponement postponement)
    {
        var decision = Assert.Single(await h.DecisionsAboutAsync(step));
        await h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(step, DecisionOptionKind.Postpone, Postpone: postponement)], Ct);
    }

    // A decision as the store keeps it, answered or not.
    private Decision Stored(DecisionId id)
    {
        using var store = _h.Store.ForOwner(_h.Owner);
        using var tx = store.Begin();
        return tx.Decisions.Get(id)!;
    }

    // A reminder due on Thursday, made due by a poll at its time.
    private async Task<Step> DueStepAsync()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Chase Luca for the load test", Thursday));
        _plan = plan.Id;
        await _h.PollAtAsync(Due);
        return await _h.StepAsync(plan.Id, plan.Steps[0].Id);
    }
}
