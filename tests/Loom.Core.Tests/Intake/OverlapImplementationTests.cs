using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// What the implementation does for "change this step?" and "mark this step done?" beyond the basic cases: conditions applied to a due step, the waits on other steps kept, the digest's
/// text of a change of conditions, and a copy told by two different lines. Same harness as StepChangeTests and CopyOfDraftTests: a scripted PR
/// feed and a work tracker faked at the level of its meaning.
/// </summary>
public sealed class OverlapImplementationTests : IDisposable
{
    private const string Review = "Review the ledger migration";
    private const string Line1 = "Thanks Luca, the cleanup of LEDGER_OLD moves to a separate work item.";

    private static readonly SourceKey Thread = new("ado-pr:example/Billing/billing-service/1301");
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger").Resolved!;

    private readonly ScriptedFeed _feed = new("ado-prs");
    private readonly FakeWorkTracker _tracker = new();
    private readonly CoreHarness _h;
    private int _reads;

    public OverlapImplementationTests()
    {
        _h = new CoreHarness(feed: _feed, workTracker: _tracker);
        _tracker.Claims("PR 1301", "pr 1301").Finds("pr 1301", Ledger);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static ExtractedStep ReviewWhen(params string[] conditions) =>
        new(ExtractedAction.ReviewPullRequest, ExtractedTrigger.Condition, conditions, ["PR 1301"], null, Review);

    /// <summary>One poll in which the PR thread has a new text, read as <paramref name="steps"/>, holding <paramref name="userComments"/>.</summary>
    private async Task ReadAsync(IReadOnlyList<string>? userComments, params ExtractedStep[] steps)
    {
        _reads++;
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(
            Thread,
            new Watermark($"w{_reads}"),
            new SourceExcerpt(
                SourceKind.PrReview, _h.Time.GetUtcNow(), "Pull request 1301 'Migrate the ledger'", $"Thread on the pull request\ncomment {_reads}",
                Item: Ledger, UserComments: userComments))));
        _h.Extraction.Yields(Extracted.Plan(steps));
        await _h.App.RunPollAsync(Ct);
    }

    private async Task<Decision> OnlyAsync(DecisionKind kind) =>
        Assert.Single(await _h.App.ListDecisionsAsync(Ct), d => d.Kind == kind);

    [Fact]
    public async Task Yes_on_other_conditions_puts_a_due_step_back_to_pending_records_it_edited_and_withdraws_its_steps_due_decision()
    {
        // Due at confirmation: no trigger, and one deferred decision about it.
        var plan = await _h.ConfirmedAsync(new ExtractedStep(ExtractedAction.ReviewPullRequest, ExtractedTrigger.Manual, [], ["PR 1301"], null, Review));
        var step = plan.Steps.Single();
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, step.Id)).State);
        await ReadAsync(null, ReviewWhen("Anna approves the schema"));
        var change = await OnlyAsync(DecisionKind.ChangeStep);

        await _h.App.AnswerDecisionAsync(change.Id, [new StepAnswer(step.Id, DecisionOptionKind.Yes)], Ct);

        var changed = await _h.StepAsync(plan.Id, step.Id);
        Assert.Equal(StepState.Pending, changed.State);
        Assert.Equal([new UserAssertedTrigger("Anna approves the schema")], changed.Triggers);
        var asked = Assert.Single(await _h.DecisionsAboutAsync(step.Id));
        Assert.Equal(DecisionKind.ConditionHappened, asked.Kind);
        var history = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(plan.Id, Ct)).History.Where(e => e.Step == step.Id).Select(e => e.Kind);
        Assert.Contains(PlanEventKind.StepEdited, history);
        Assert.DoesNotContain(PlanEventKind.StepDropped, history);
    }

    [Fact]
    public async Task A_step_waiting_on_another_step_keeps_that_wait_when_its_conditions_change()
    {
        var plan = await _h.ConfirmedAsync(
            Extracted.Manual("Update the runbook", ExtractedAction.WriteDocument, "runbook"),
            new ExtractedStep(ExtractedAction.ReviewPullRequest, ExtractedTrigger.AfterPreviousStep, [], ["PR 1301"], null, Review));
        var (first, second) = (plan.Steps[0], plan.Steps[1]);
        await ReadAsync(null, ReviewWhen("Anna approves the schema"));

        await _h.App.AnswerDecisionAsync((await OnlyAsync(DecisionKind.ChangeStep)).Id, [new StepAnswer(second.Id, DecisionOptionKind.Yes)], Ct);

        Assert.Equal(
            [new AfterStepTrigger(first.Id), new UserAssertedTrigger("Anna approves the schema")],
            (await _h.StepAsync(plan.Id, second.Id)).Triggers);
    }

    [Fact]
    public async Task A_step_waiting_on_one_that_leaves_as_a_change_waits_for_the_user_to_say_the_confirmed_step_is_done()
    {
        await _h.ConfirmedAsync(ReviewWhen("Luca pushes the fix"));

        await ReadAsync(null, ReviewWhen("Anna approves the schema"), Extracted.AfterPrevious("Send the summary"));

        await OnlyAsync(DecisionKind.ChangeStep);
        var candidate = Assert.Single(await _h.App.ListCandidatesAsync(Ct), p => p.Source == Thread);
        var summary = Assert.Single(candidate.Steps);
        Assert.Equal("Send the summary", summary.Description);
        Assert.Equal([new UserAssertedTrigger($"\"{Review}\" is done")], summary.Triggers);
        // Confirmed, it waits: it is not due at once.
        await _h.App.ConfirmCandidateAsync(candidate.Id, null, Ct);
        Assert.Equal(StepState.Pending, (await _h.StepAsync(candidate.Id, summary.Id)).State);
    }

    [Fact]
    public async Task A_step_waiting_on_one_that_leaves_as_a_change_does_not_wait_on_the_step_before_it_instead()
    {
        await _h.ConfirmedAsync(ReviewWhen("Luca pushes the fix"));

        await ReadAsync(
            null, Extracted.Manual("Update the runbook"), ReviewWhen("Anna approves the schema"), Extracted.AfterPrevious("Send the summary"),
            Extracted.AfterPrevious("Close the epic"));

        var steps = Assert.Single(await _h.App.ListCandidatesAsync(Ct), p => p.Source == Thread).Steps;
        Assert.Equal(["Update the runbook", "Send the summary", "Close the epic"], steps.Select(s => s.Description));
        Assert.Empty(steps[0].Triggers);
        Assert.Equal([new UserAssertedTrigger($"\"{Review}\" is done")], steps[1].Triggers);
        Assert.Equal([new AfterStepTrigger(steps[1].Id)], steps[2].Triggers);
    }

    [Fact]
    public async Task A_step_read_again_is_not_proposed_again_for_the_sake_of_one_that_waits_on_a_change()
    {
        await _h.ConfirmedAsync(ReviewWhen("Luca pushes the fix"));
        await ReadAsync(null, Extracted.Manual("Update the runbook"));

        await ReadAsync(null, Extracted.Manual("Update the runbook"), ReviewWhen("Anna approves the schema"), Extracted.AfterPrevious("Send the summary"));

        Assert.Equal(
            [["Update the runbook"], ["Send the summary"]],
            (await _h.App.ListCandidatesAsync(Ct)).Where(p => p.Source == Thread).Select(p => p.Steps.Select(s => s.Description)));
    }

    [Fact]
    public async Task The_digest_titles_a_change_of_conditions_by_the_step_and_the_conditions()
    {
        await _h.ConfirmedAsync(ReviewWhen("Luca pushes the fix"));
        await ReadAsync(null, ReviewWhen("Anna approves the schema", "the build is green"));

        _h.Time.SetUtcNow(CoreHarness.StartOfDay(new DateOnly(2026, 11, 5)));
        var digest = Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);

        var shown = Assert.Single(digest.Decisions, d => d.Kind == DecisionKind.ChangeStep);
        Assert.Equal($"Change this step? {Review}: waiting on Anna approves the schema; the build is green", shown.Title);
        Assert.Equal(["Yes", "No"], Assert.Single(shown.Steps).Options.Select(o => o.Label));
    }

    [Theory]
    [InlineData(ExtractedTrigger.Time)]
    [InlineData(ExtractedTrigger.Condition)]
    public async Task A_new_step_whose_date_or_conditions_the_source_did_not_state_changes_nothing(ExtractedTrigger trigger)
    {
        await _h.ConfirmedAsync(ReviewWhen("Luca pushes the fix"));

        await ReadAsync(null, new ExtractedStep(ExtractedAction.ReviewPullRequest, trigger, [], ["PR 1301"], null, "Review the migration"));

        Assert.DoesNotContain(await _h.App.ListDecisionsAsync(Ct), d => d.Kind == DecisionKind.ChangeStep);
        Assert.Single(await _h.App.ListCandidatesAsync(Ct), p => p.Source == Thread);
    }

    [Fact]
    public async Task A_comment_repeating_one_line_of_the_draft_is_not_a_copy_however_often_it_repeats_it()
    {
        _h.Extraction.Yields(Extracted.Plan(new ExtractedStep(ExtractedAction.SendMessage, ExtractedTrigger.Manual, [], ["PR 1301"], null, "Post the reply")));
        var pasted = await _h.App.AddSourceTextAsync("ASSISTANT: Here is the reply:\n> " + Line1, Ct);
        await _h.App.ConfirmCandidateAsync(Assert.IsType<PlanId>(pasted.Candidate), null, Ct);

        await ReadAsync([Line1 + "\n" + Line1.ToUpperInvariant() + "\n" + Line1]);

        Assert.DoesNotContain(await _h.App.ListDecisionsAsync(Ct), d => d.Kind == DecisionKind.MarkStepDone);
    }
}
