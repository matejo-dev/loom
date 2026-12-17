using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// Turning the typed extraction result into a candidate is core logic. In these tests no PR
/// or work item reference can be resolved: Azure DevOps is not read here, so every such trigger waits on the
/// user, carrying the text the source gave.
/// </summary>
public sealed class CandidateFromExtractionTests : IDisposable
{
    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task A_manual_step_waits_on_nothing()
    {
        var plan = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));

        Assert.Empty(Assert.Single(plan.Steps).Triggers);
    }

    [Fact]
    public async Task A_step_after_the_previous_one_waits_on_that_step()
    {
        var plan = await _h.CandidateAsync(
            Extracted.Manual("Draft the migration plan"),
            Extracted.AfterPrevious("Send it to the team"));

        var trigger = Assert.IsType<AfterStepTrigger>(Assert.Single(plan.Steps[1].Triggers));
        Assert.Equal(plan.Steps[0].Id, trigger.Step);
    }

    [Fact]
    public async Task A_first_step_marked_after_the_previous_one_waits_on_nothing()
    {
        var plan = await _h.CandidateAsync(Extracted.AfterPrevious("Send the summary"));

        Assert.Empty(Assert.Single(plan.Steps).Triggers);
    }

    [Fact]
    public async Task Each_condition_becomes_one_user_asserted_trigger_with_its_text_verbatim()
    {
        var plan = await _h.CandidateAsync(
            Extracted.OnConditions("Review the ADR streams", "the ADR PR is merged", "Anna is back from leave"));

        var texts = Assert.Single(plan.Steps).Triggers.Select(t => Assert.IsType<UserAssertedTrigger>(t).Text);
        Assert.Equal(["the ADR PR is merged", "Anna is back from leave"], texts);
    }

    [Fact]
    public async Task A_date_becomes_a_time_at_the_start_of_the_users_day_in_the_users_zone()
    {
        var plan = await _h.CandidateAsync(Extracted.OnDate("Send the retention numbers", new DateOnly(2026, 11, 6)));

        var trigger = Assert.IsType<TimeTrigger>(Assert.Single(Assert.Single(plan.Steps).Triggers));
        Assert.Equal(new DateTimeOffset(2026, 11, 6, 9, 0, 0, TimeSpan.FromHours(1)), trigger.At);
    }

    [Fact]
    public async Task A_time_step_without_a_date_waits_on_the_user()
    {
        var step = new ExtractedStep(ExtractedAction.Remind, ExtractedTrigger.Time, [], [], null, "Call the vendor");

        var plan = await _h.CandidateAsync(step);

        var trigger = Assert.IsType<UserAssertedTrigger>(Assert.Single(Assert.Single(plan.Steps).Triggers));
        Assert.False(string.IsNullOrWhiteSpace(trigger.Text));
    }

    [Theory]
    [InlineData(ExtractedTrigger.PrCompleted, "PR 7001")]
    [InlineData(ExtractedTrigger.WorkItemState, "work item 4512")]
    [InlineData(ExtractedTrigger.MeetingEnded, "the architecture sync")]
    public async Task A_reference_loom_cannot_resolve_becomes_a_user_asserted_trigger_naming_it(ExtractedTrigger kind, string reference)
    {
        var plan = await _h.CandidateAsync(Extracted.When(kind, "Open the follow-up item", reference));

        var trigger = Assert.IsType<UserAssertedTrigger>(Assert.Single(Assert.Single(plan.Steps).Triggers));
        Assert.Contains(reference, trigger.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ExtractedTrigger.PrCompleted, "the PR is completed")]
    [InlineData(ExtractedTrigger.WorkItemState, "the work item reaches the expected state")]
    [InlineData(ExtractedTrigger.MeetingEnded, "the meeting has ended")]
    public async Task A_reference_the_source_did_not_name_still_says_what_the_step_waits_for(ExtractedTrigger kind, string expected)
    {
        var plan = await _h.CandidateAsync(Extracted.When(kind, "Open the follow-up item"));

        var trigger = Assert.IsType<UserAssertedTrigger>(Assert.Single(Assert.Single(plan.Steps).Triggers));
        Assert.Equal(expected, trigger.Text);
    }

    [Fact]
    public async Task A_condition_step_whose_condition_the_source_did_not_state_waits_on_the_user()
    {
        var plan = await _h.CandidateAsync(Extracted.OnConditions("Review the ADR streams"));

        var trigger = Assert.IsType<UserAssertedTrigger>(Assert.Single(Assert.Single(plan.Steps).Triggers));
        Assert.False(string.IsNullOrWhiteSpace(trigger.Text));
    }

    [Fact]
    public async Task Action_description_references_and_order_are_kept_and_every_step_is_pending()
    {
        var plan = await _h.CandidateAsync(
            Extracted.Manual("Open the item for the export split", ExtractedAction.CreateWorkItem, "PR 1234", "Luca Moretti"),
            Extracted.Manual("Prepare the review meeting", ExtractedAction.PrepareMeeting));

        Assert.Equal(PlanStatus.Candidate, plan.Status);
        Assert.Equal([StepAction.CreateWorkItem, StepAction.PrepareMeeting], plan.Steps.Select(s => s.Action));
        Assert.Equal("Open the item for the export split", plan.Steps[0].Description);
        Assert.Equal(["PR 1234", "Luca Moretti"], plan.Steps[0].References.Select(r => r.Text));
        Assert.All(plan.Steps, s => Assert.Equal(StepState.Pending, s.State));
        Assert.Equal(2, plan.Steps.Select(s => s.Id).Distinct().Count());
    }

    public static TheoryData<ExtractedAction> EveryExtractedAction => [.. Enum.GetValues<ExtractedAction>()];

    // The core carries out three actions and reminds of every other, but no action is collapsed into
    // another, so the kind of work the source named is what the user sees, also after a restart.
    [Theory]
    [MemberData(nameof(EveryExtractedAction))]
    public async Task Every_extracted_action_is_kept_as_the_steps_action_of_the_same_name_across_a_restart(ExtractedAction action)
    {
        var id = (await _h.CandidateAsync(Extracted.Manual("Send the release notes to Marco", action, "Marco Bianchi"))).Id;
        _h.Restart();

        var step = Assert.Single(Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(id, CoreHarness.Ct)).Plan.Steps);
        Assert.Equal(action.ToString(), step.Action.ToString());
        Assert.Equal("Send the release notes to Marco", step.Description);
    }

    [Fact]
    public async Task The_candidate_records_its_source_the_prompt_version_and_the_commitments_of_others()
    {
        _h.Extraction.Yields(Extracted.With(
            steps: [Extracted.Manual("Write the ADR")],
            commitmentsByOthers: [new CommitmentByOther("Luca Moretti", "rerun the load test")]));

        var result = await _h.App.AddSourceTextAsync("We agreed: I write the ADR, Luca reruns the load test.", CoreHarness.Ct);

        var plan = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(Assert.IsType<PlanId>(result.Candidate), CoreHarness.Ct)).Plan;
        Assert.Equal(result.Excerpt, plan.Excerpt);
        Assert.Equal(StubExtraction.PromptVersion, plan.PromptVersion);
        Assert.Equal(_h.Time.GetUtcNow(), plan.CreatedAt);
        Assert.Equal("Luca Moretti", Assert.Single(plan.CommitmentsByOthers).Person);
    }

    [Fact]
    public async Task An_extraction_with_no_steps_yields_no_candidate_but_keeps_its_suggestions()
    {
        _h.Extraction.Yields(Extracted.With(suggestions: ["Consider a retention dashboard"]));

        var result = await _h.App.AddSourceTextAsync("Maybe one day a retention dashboard would help.", CoreHarness.Ct);

        Assert.Null(result.Candidate);
        Assert.Equal(ExcerptStatus.Analysed, result.Status);
        Assert.Equal(1, result.Suggestions);
        Assert.Empty(await _h.App.ListCandidatesAsync(CoreHarness.Ct));
        Assert.Equal("Consider a retention dashboard", Assert.Single((await _h.App.ListSuggestionsAsync(null, CoreHarness.Ct)).Suggestions).Text);
    }
}
