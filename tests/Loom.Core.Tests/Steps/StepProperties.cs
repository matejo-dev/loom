using FsCheck.Xunit;
using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Steps;

/// <summary>
/// The properties: nothing gets lost and a dropped
/// reminder never fires again, for any sequence of commands, polls, clock advances and restarts. Each byte of
/// the script is one event: its low bits pick the event, the others its argument.
/// </summary>
public sealed class StepProperties
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private static CancellationToken Ct => CoreHarness.Ct;

    [Property(MaxTest = 30)]
    public async Task Every_step_of_a_confirmed_plan_stays_in_one_of_the_four_states_done_and_dropped_are_final_and_none_is_removed(byte[] script)
    {
        using var h = new CoreHarness();
        var plan = await h.ConfirmedAsync(
            Extracted.Manual("Write the ADR"),
            Extracted.AfterPrevious("Share it"),
            Extracted.OnDate("Book the room", Thursday),
            Extracted.OnConditions("Review it", "Anna is back"));
        var ids = plan.Steps.Select(s => s.Id).ToList();
        var final = new Dictionary<StepId, StepState>();

        foreach (var op in script)
        {
            var step = ids[(op >> 3) % ids.Count];
            try
            {
                switch (op & 7)
                {
                    case 0:
                        await h.PollAtAsync(h.Time.GetUtcNow().AddMinutes(40 * ((op >> 3) + 1)));
                        break;
                    case 1:
                        await h.App.MarkStepDoneAsync(step, Ct);
                        break;
                    case 2:
                        await h.App.DropStepAsync(step, Ct);
                        break;
                    case 3:
                        await h.App.EditStepAsync(step, new StepEdit("edited " + op.ToString(System.Globalization.CultureInfo.InvariantCulture)), Ct);
                        break;
                    case 4:
                        await AnswerFirstAsync(h, plan.Id, op >> 3);
                        break;
                    case 5:
                        h.Restart();
                        break;
                    case 6 when FirstOf(await h.App.ListDecisionsAsync(Ct)) is { } decision:
                        _ = decision.Disposition == DecisionDisposition.Deferred
                            ? await h.App.ResurfaceDecisionAsync(decision.Id, Ct)
                            : await h.App.DeferDecisionAsync(decision.Id, Ct);
                        break;
                    case 7:
                        await h.App.EditStepAsync(step, new StepEdit(Recurrence: TimeSpan.FromHours(1)), Ct);
                        break;
                }
            }
            catch (LoomCommandException)
            {
                // Refused, and so changed nothing: a step already done or dropped, an option no longer offered.
            }

            var now = await h.PlanAsync(plan.Id);
            Assert.Equal(ids, now.Steps.Select(s => s.Id));
            Assert.All(now.Steps, s => Assert.Contains(s.State, new[] { StepState.Pending, StepState.Due, StepState.Done, StepState.Dropped }));
            foreach (var (id, state) in final)
            {
                Assert.Equal(state, now.Steps.Single(s => s.Id == id).State);
            }

            foreach (var ended in now.Steps.Where(s => s.State is StepState.Done or StepState.Dropped))
            {
                final.TryAdd(ended.Id, ended.State);
            }

            Assert.Contains(plan.Id, (await h.App.ListPlansAsync(Ct)).Select(p => p.Id));
        }
    }

    [Property(MaxTest = 30)]
    public async Task No_time_based_step_is_lost_whatever_the_starts_stops_and_clock_advances(byte[] script)
    {
        using var h = new CoreHarness();
        var start = h.Time.GetUtcNow();
        int[] offsets = [10, 50, 130, 2900];
        var candidate = await h.CandidateAsync([.. offsets.Select(o => Extracted.Manual("Step at +" + o.ToString(System.Globalization.CultureInfo.InvariantCulture)))]);
        var plan = await h.App.ConfirmCandidateAsync(
            candidate.Id,
            new CandidateEdit(
                [.. candidate.Steps.Select((s, i) => new StepChange(s.Id, DueAt: start.AddMinutes(offsets[i] + (script.Length > i ? script[i] : 0))))],
                []),
            Ct);
        var dueAt = plan.Steps.ToDictionary(s => s.Id, s => Assert.IsType<TimeTrigger>(Assert.Single(s.Triggers)).At);
        var firedBy = new Dictionary<StepId, DateTimeOffset>();

        foreach (var op in script)
        {
            switch (op & 3)
            {
                case 0:
                    await PollAsync(h.Time.GetUtcNow().AddMinutes(5 * ((op >> 2) + 1)));
                    break;
                case 1:
                    // Between two polls, or the PC asleep: the clock moves and nothing runs.
                    h.Time.Advance(TimeSpan.FromMinutes(7 * (op >> 2)));
                    break;
                case 2:
                    // loom stopped for a while; the daemon polls when it starts.
                    h.Restart();
                    await PollAsync(h.Time.GetUtcNow().AddHours(op >> 2));
                    break;
                default:
                    await PollAsync(h.Time.GetUtcNow());
                    break;
            }

            var now = await h.PlanAsync(plan.Id);
            Assert.Equal(dueAt.Keys, now.Steps.Select(s => s.Id));
            var asked = (await h.App.ListDecisionsAsync(Ct)).SelectMany(d => d.Steps).ToHashSet();
            foreach (var step in now.Steps)
            {
                if (firedBy.TryGetValue(step.Id, out var poll))
                {
                    Assert.Equal(StepState.Due, step.State);
                    Assert.Contains(step.Id, asked);
                    Assert.Equal(poll - dueAt[step.Id] > CoreHarness.Settings.PollInterval ? dueAt[step.Id] : null, step.Late);
                }
                else
                {
                    Assert.Equal(StepState.Pending, step.State);
                }
            }
        }

        async Task PollAsync(DateTimeOffset at)
        {
            await h.PollAtAsync(at);
            foreach (var (step, due) in dueAt.Where(d => d.Value <= at))
            {
                firedBy.TryAdd(step, at);
            }
        }
    }

    [Property(MaxTest = 30)]
    public async Task A_dropped_reminder_never_gets_a_new_decision_whatever_follows_restarts_included(byte[] script)
    {
        using var h = new CoreHarness();
        var plan = await h.ConfirmedAsync(
            Extracted.OnDate("Chase Luca", Thursday), Extracted.OnDate("Send the minutes", Thursday), Extracted.Manual("Book the room"));
        var (dropped, others) = (plan.Steps[0].Id, plan.Steps.Skip(1).Select(s => s.Id).ToList());
        await h.App.EditStepAsync(dropped, new StepEdit(Recurrence: TimeSpan.FromHours(1)), Ct);

        // Dropped before it is due, by command once due, or by the answer to its decision.
        switch (script.Length % 3)
        {
            case 0:
                await h.App.DropStepAsync(dropped, Ct);
                break;
            case 1:
                await h.PollAtAsync(CoreHarness.StartOfDay(Thursday));
                await h.App.DropStepAsync(dropped, Ct);
                break;
            default:
                await h.PollAtAsync(CoreHarness.StartOfDay(Thursday));
                var decision = (await h.DecisionsAboutAsync(dropped)).Single();
                await h.App.AnswerDecisionAsync(
                    decision.Id, [new StepAnswer(dropped, DecisionOptionKind.Drop), new StepAnswer(others[0], DecisionOptionKind.SnoozeOneHour)], Ct);
                break;
        }

        var before = (await h.App.ListDecisionsAsync(Ct)).Select(d => d.Id).ToHashSet();

        foreach (var op in script)
        {
            try
            {
                switch (op & 3)
                {
                    case 0:
                        await h.PollAtAsync(h.Time.GetUtcNow().AddMinutes(13 * ((op >> 2) + 1)));
                        break;
                    case 1:
                        h.Restart();
                        break;
                    case 2:
                        await AnswerFirstAsync(h, plan.Id, op >> 2);
                        break;
                    default:
                        if (FirstOf(await h.App.ListDecisionsAsync(Ct)) is { } decision)
                        {
                            _ = decision.Disposition == DecisionDisposition.Deferred
                                ? await h.App.ResurfaceDecisionAsync(decision.Id, Ct)
                                : await h.App.DeferDecisionAsync(decision.Id, Ct);
                        }

                        break;
                }
            }
            catch (LoomCommandException)
            {
                // Refused, and so changed nothing.
            }

            Assert.Equal(StepState.Dropped, (await h.StepAsync(plan.Id, dropped)).State);
            Assert.DoesNotContain(await h.App.ListDecisionsAsync(Ct), d => !before.Contains(d.Id) && d.Steps.Contains(dropped));
        }
    }

    private static Decision? FirstOf(IReadOnlyList<Decision> decisions) => decisions.Count > 0 ? decisions[0] : null;

    // Answers the first decision not yet answered: each step it asks about that is still waiting gets one of its available
    // options, picked by <paramref name="pick"/>.
    private static async Task AnswerFirstAsync(CoreHarness h, PlanId plan, int pick)
    {
        if (FirstOf(await h.App.ListDecisionsAsync(Ct)) is not { } decision)
        {
            return;
        }

        var states = (await h.PlanAsync(plan)).Steps.ToDictionary(s => s.Id, s => s.State);
        IReadOnlyList<StepId> waiting = decision.Kind == DecisionKind.ConditionHappened
            ? decision.Steps
            : [.. decision.Steps.Where(s => states[s] == StepState.Due)];
        List<StepAnswer> answers = [];
        foreach (var step in waiting)
        {
            var options = decision.Options.Where(o => o.Step == step).ToList();
            answers.Add(new StepAnswer(step, options[pick % options.Count].Kind));
        }

        await h.App.AnswerDecisionAsync(decision.Id, answers, Ct);
    }
}
