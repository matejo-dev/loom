using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// Same-source deduplication: a source read again
/// as it grows does not propose again a step loom already proposed from it, whatever the user answered. A step equal to an earlier one in everything but its description is proposed, marked as a
/// possible duplicate of it, instead of being dropped.
/// </summary>
public sealed class SameSourceOverlapTests : IDisposable
{
    private static readonly SourceKey Session = new("cc-session:s1");
    private static readonly SourceKey OtherSession = new("cc-session:s2");

    private readonly ScriptedFeed _feed = new("cc-sessions");
    private readonly CoreHarness _h;
    private int _reads;

    public SameSourceOverlapTests()
    {
        _h = new CoreHarness(feed: _feed);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static ExtractedStep CleanupWorkItem(params string[] references) =>
        new(ExtractedAction.CreateWorkItem, ExtractedTrigger.PrCompleted, [], references, null, "Create the work item to drop LEDGER_OLD");

    private static ExtractedStep Runbook() =>
        Extracted.Manual("Update the runbook", ExtractedAction.WriteDocument, "runbook");

    private static ExtractedStep WorkItemAfterPr1301(string description) =>
        new(ExtractedAction.CreateWorkItem, ExtractedTrigger.PrCompleted, [], ["PR 1301"], null, description);

    /// <summary>One poll in which <paramref name="source"/> grew and its new excerpt yields <paramref name="result"/>.</summary>
    private async Task<IReadOnlyList<Plan>> ReadAsync(SourceKey source, ExtractionResult result)
    {
        _reads++;
        var text = $"USER: part {_reads} of the session";
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(
            source,
            new Watermark($"w{_reads}"),
            new SourceExcerpt(SourceKind.ClaudeSession, _h.Time.GetUtcNow(), "Claude Code session", text))));
        _h.Extraction.Yields(result);
        await _h.App.RunPollAsync(Ct);
        return await _h.App.ListCandidatesAsync(Ct);
    }

    private async Task<Plan> ProposedAsync(SourceKey source, params ExtractedStep[] steps) =>
        Assert.Single(await ReadAsync(source, Extracted.Plan(steps)));

    [Theory]
    [InlineData("confirmed")]
    [InlineData("rejected")]
    public async Task A_step_already_proposed_from_the_same_source_and_answered_is_not_proposed_again(string answer)
    {
        var first = await ProposedAsync(Session, CleanupWorkItem("PR 1301"));
        if (answer == "confirmed")
        {
            await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);
        }
        else
        {
            await _h.App.RejectCandidateAsync(first.Id, RejectionReason.NotACommitment, null, Ct);
        }

        var candidates = await ReadAsync(Session, Extracted.Plan(CleanupWorkItem("PR 1301"), Runbook()));

        var second = Assert.Single(candidates);
        var step = Assert.Single(second.Steps);
        Assert.Equal("Update the runbook", step.Description);
    }

    [Fact]
    public async Task A_step_of_a_candidate_not_yet_answered_is_not_proposed_again_and_the_candidate_is_left_as_it_was()
    {
        var first = await ProposedAsync(Session, CleanupWorkItem("PR 1301"));

        var candidates = await ReadAsync(Session, Extracted.Plan(CleanupWorkItem("PR 1301"), Runbook()));

        Assert.Equal(2, candidates.Count);
        Assert.Equal(first.Id, candidates[0].Id);
        Assert.Equal(first.Steps, candidates[0].Steps);
        Assert.Equal("Update the runbook", Assert.Single(candidates[1].Steps).Description);
    }

    [Fact]
    public async Task When_every_step_was_proposed_before_no_candidate_is_made_but_the_text_is_analysed_and_its_suggestions_kept()
    {
        var first = await ProposedAsync(Session, CleanupWorkItem("PR 1301"));
        await _h.App.RejectCandidateAsync(first.Id, RejectionReason.Duplicate, null, Ct);

        var candidates = await ReadAsync(
            Session,
            Extracted.With(steps: [CleanupWorkItem("PR 1301")], suggestions: ["Archive the old ingestion dashboards"]));

        Assert.Empty(candidates);
        var second = Assert.Single(await _h.App.ListExcerptsAsync(Ct), e => e.Text.EndsWith("part 2 of the session", StringComparison.Ordinal));
        Assert.Equal(ExcerptStatus.Analysed, second.Status);
        Assert.Null(second.Candidate);
        Assert.Equal("Archive the old ingestion dashboards", Assert.Single((await _h.App.ListSuggestionsAsync(null, Ct)).Suggestions).Text);
    }

    [Fact]
    public async Task References_match_ignoring_case_spacing_and_order()
    {
        var first = await ProposedAsync(Session, CleanupWorkItem("PR 1301", "WI 4521"));
        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);

        var candidates = await ReadAsync(Session, Extracted.Plan(CleanupWorkItem(" wi  4521", "pr 1301 "), Runbook()));

        Assert.Equal("Update the runbook", Assert.Single(Assert.Single(candidates).Steps).Description);
    }

    [Theory]
    [InlineData("action")]
    [InlineData("trigger")]
    [InlineData("due date")]
    [InlineData("references")]
    public async Task A_step_that_differs_in_one_of_the_compared_fields_is_proposed_again(string difference)
    {
        var earlier = new ExtractedStep(ExtractedAction.CreateWorkItem, ExtractedTrigger.Time, [], ["PR 1301"], new DateOnly(2026, 11, 6), "Create the cleanup work item");
        var later = difference switch
        {
            "action" => earlier with { Action = ExtractedAction.Remind },
            "trigger" => earlier with { Trigger = ExtractedTrigger.PrCompleted, DueDate = null },
            "due date" => earlier with { DueDate = new DateOnly(2026, 11, 13) },
            // Spelled differently, not only in case or spacing: loom does not guess they are the same PR.
            "references" => earlier with { References = ["#1301"] },
            _ => throw new ArgumentOutOfRangeException(nameof(difference)),
        };
        var first = await ProposedAsync(Session, earlier);
        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);

        var candidates = await ReadAsync(Session, Extracted.Plan(later));

        var step = Assert.Single(Assert.Single(candidates).Steps);
        Assert.Equal("Create the cleanup work item", step.Description);
        Assert.Null(step.PossibleDuplicateOf);
    }

    [Fact]
    public async Task A_step_with_no_reference_is_not_proposed_again_when_its_description_is_equal_ignoring_case_spacing_and_trailing_punctuation()
    {
        var first = await ProposedAsync(Session, Extracted.Manual("Write the ADR.", ExtractedAction.WriteDocument));
        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);

        var candidates = await ReadAsync(
            Session, Extracted.Plan(Extracted.Manual(" write the  adr", ExtractedAction.WriteDocument), Runbook()));

        Assert.Equal("Update the runbook", Assert.Single(Assert.Single(candidates).Steps).Description);
    }

    // ---- Possible duplicates instead of silent drops ----

    [Fact]
    public async Task A_step_whose_description_is_equal_ignoring_case_spacing_and_trailing_punctuation_is_not_proposed_again()
    {
        var first = await ProposedAsync(Session, WorkItemAfterPr1301("Open a work item for the table cleanup."));
        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);

        var candidates = await ReadAsync(Session, Extracted.Plan(WorkItemAfterPr1301("open a work item for the  TABLE cleanup!"), Runbook()));

        Assert.Equal("Update the runbook", Assert.Single(Assert.Single(candidates).Steps).Description);
    }

    [Theory]
    [InlineData("not answered")]
    [InlineData("confirmed")]
    [InlineData("rejected")]
    public async Task A_step_that_differs_from_an_earlier_one_only_in_its_description_is_proposed_marked_as_a_possible_duplicate_of_it(string answer)
    {
        var first = await ProposedAsync(Session, WorkItemAfterPr1301("Open a work item for the table cleanup"));
        if (answer == "confirmed")
        {
            await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);
        }
        else if (answer == "rejected")
        {
            await _h.App.RejectCandidateAsync(first.Id, RejectionReason.Duplicate, null, Ct);
        }

        var candidates = await ReadAsync(Session, Extracted.Plan(WorkItemAfterPr1301("Open a work item for the docs")));

        var step = Assert.Single(Assert.Single(candidates, c => c.Id != first.Id).Steps);
        Assert.Equal("Open a work item for the docs", step.Description);
        Assert.Equal(new PossibleDuplicate(first.Id, first.Steps[0].Id, "Open a work item for the table cleanup"), step.PossibleDuplicateOf);
    }

    [Fact]
    public async Task A_step_with_no_reference_that_differs_from_an_earlier_one_only_in_its_description_is_marked_too()
    {
        var first = await ProposedAsync(Session, Extracted.Manual("Write the ADR", ExtractedAction.WriteDocument));
        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);

        var candidates = await ReadAsync(Session, Extracted.Plan(Extracted.Manual("Write the release note", ExtractedAction.WriteDocument)));

        var step = Assert.Single(Assert.Single(candidates).Steps);
        Assert.Equal("Write the release note", step.Description);
        Assert.Equal(new PossibleDuplicate(first.Id, first.Steps[0].Id, "Write the ADR"), step.PossibleDuplicateOf);
    }

    [Fact]
    public async Task A_step_equal_only_to_the_users_edit_of_an_earlier_step_is_marked_not_dropped_since_steps_are_compared_as_the_source_proposed_them()
    {
        var first = await ProposedAsync(Session, WorkItemAfterPr1301("Open a work item for the table cleanup"));
        await _h.App.ConfirmCandidateAsync(
            first.Id, new CandidateEdit([new StepChange(first.Steps[0].Id, Description: "Open a work item to drop LEDGER_OLD")], []), Ct);

        var candidates = await ReadAsync(Session, Extracted.Plan(WorkItemAfterPr1301("Open a work item to drop LEDGER_OLD")));

        var step = Assert.Single(Assert.Single(candidates).Steps);
        Assert.Equal(new PossibleDuplicate(first.Id, first.Steps[0].Id, "Open a work item for the table cleanup"), step.PossibleDuplicateOf);
    }

    [Fact]
    public async Task The_mark_is_returned_by_every_read_of_the_candidate_also_after_a_restart()
    {
        var first = await ProposedAsync(Session, WorkItemAfterPr1301("Open a work item for the table cleanup"));
        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);
        var expected = new PossibleDuplicate(first.Id, first.Steps[0].Id, "Open a work item for the table cleanup");
        var marked = await ProposedAsync(Session, WorkItemAfterPr1301("Open a work item for the docs"));

        _h.Restart();

        Assert.Equal(expected, Assert.Single(marked.Steps).PossibleDuplicateOf);
        Assert.Equal(expected, Assert.Single(Assert.Single(await _h.App.ListCandidatesAsync(Ct)).Steps).PossibleDuplicateOf);
        var detail = Assert.IsType<PlanDetail>(await _h.App.GetPlanAsync(marked.Id, Ct));
        Assert.Equal(expected, Assert.Single(detail.Plan.Steps).PossibleDuplicateOf);
    }

    [Fact]
    public async Task The_noise_counts_say_how_many_marked_steps_were_presented_and_how_many_of_them_the_user_did_not_keep()
    {
        var first = await ProposedAsync(Session, WorkItemAfterPr1301("Open a work item for the table cleanup"));
        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);

        // Removed before confirming.
        var removedFrom = await ProposedAsync(Session, WorkItemAfterPr1301("Open a work item for the docs"), Runbook());
        var removed = Assert.Single(removedFrom.Steps, s => s.PossibleDuplicateOf is not null);
        await _h.App.ConfirmCandidateAsync(removedFrom.Id, new CandidateEdit([], [removed.Id]), Ct);

        // Rejected with its candidate.
        var rejected = await ProposedAsync(Session, WorkItemAfterPr1301("Open a work item for the release notes"));
        await _h.App.RejectCandidateAsync(rejected.Id, RejectionReason.Duplicate, null, Ct);

        // Kept.
        var kept = await ProposedAsync(Session, WorkItemAfterPr1301("Open a work item for the index"));
        await _h.App.ConfirmCandidateAsync(kept.Id, null, Ct);

        var window = (await _h.App.GetStatusAsync(Ct)).Noise.Last7Days;
        Assert.Equal((3, 2), (window.PossibleDuplicatesPresented, window.PossibleDuplicatesNotKept));
    }

    // One confirmed candidate at a time, beside a step that is not marked, so that a kept step and a removed one cannot
    // offset each other in the count.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task A_marked_step_confirmed_with_its_candidate_counts_as_not_kept_only_when_the_user_removed_it(bool remove, int notKept)
    {
        var first = await ProposedAsync(Session, WorkItemAfterPr1301("Open a work item for the table cleanup"));
        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);
        var second = await ProposedAsync(Session, WorkItemAfterPr1301("Open a work item for the docs"), Runbook());
        var marked = Assert.Single(second.Steps, s => s.PossibleDuplicateOf is not null);

        await _h.App.ConfirmCandidateAsync(second.Id, remove ? new CandidateEdit([], [marked.Id]) : null, Ct);

        var window = (await _h.App.GetStatusAsync(Ct)).Noise.Last7Days;
        Assert.Equal((1, notKept), (window.PossibleDuplicatesPresented, window.PossibleDuplicatesNotKept));
    }

    [Fact]
    public async Task A_step_proposed_before_that_a_new_step_waits_on_is_proposed_again_so_that_the_new_step_keeps_its_wait()
    {
        var first = await ProposedAsync(Session, CleanupWorkItem("PR 1301"));
        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);

        var candidates = await ReadAsync(
            Session,
            Extracted.Plan(CleanupWorkItem("PR 1301"), Extracted.AfterPrevious("Tell the team the legacy tables are gone", ExtractedAction.SendMessage)));

        var second = Assert.Single(candidates);
        Assert.Equal(2, second.Steps.Count);
        Assert.Equal("Create the work item to drop LEDGER_OLD", second.Steps[0].Description);
        Assert.Equal(new AfterStepTrigger(second.Steps[0].Id), Assert.Single(second.Steps[1].Triggers));
    }

    // Kept for the wait, the step still says it was proposed before.
    [Theory]
    [InlineData("Create the work item to drop LEDGER_OLD")]
    [InlineData("Create the work item for the legacy tables")]
    public async Task A_step_kept_because_a_new_step_waits_on_it_is_marked_as_a_possible_duplicate_of_the_step_it_repeats(string description)
    {
        var first = await ProposedAsync(Session, CleanupWorkItem("PR 1301"));
        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);

        var candidates = await ReadAsync(
            Session,
            Extracted.Plan(
                CleanupWorkItem("PR 1301") with { Description = description },
                Extracted.AfterPrevious("Tell the team the legacy tables are gone", ExtractedAction.SendMessage)));

        var second = Assert.Single(candidates);
        Assert.Equal(2, second.Steps.Count);
        Assert.Equal(description, second.Steps[0].Description);
        Assert.Equal(
            new PossibleDuplicate(first.Id, first.Steps[0].Id, "Create the work item to drop LEDGER_OLD"), second.Steps[0].PossibleDuplicateOf);
        Assert.Null(second.Steps[1].PossibleDuplicateOf);
    }

    [Fact]
    public async Task A_step_kept_because_a_new_step_waits_on_it_is_marked_with_the_step_it_repeats_not_with_an_earlier_one_alike_to_it()
    {
        var tableCleanup = await ProposedAsync(Session, WorkItemAfterPr1301("Open a work item for the table cleanup"));
        await _h.App.ConfirmCandidateAsync(tableCleanup.Id, null, Ct);
        var docs = await ProposedAsync(Session, WorkItemAfterPr1301("Open a work item for the docs"));
        await _h.App.ConfirmCandidateAsync(docs.Id, null, Ct);

        var candidates = await ReadAsync(
            Session,
            Extracted.Plan(
                WorkItemAfterPr1301("Open a work item for the docs"),
                Extracted.AfterPrevious("Tell the writers the docs are due", ExtractedAction.SendMessage)));

        var repeated = Assert.Single(candidates).Steps[0];
        Assert.Equal(new PossibleDuplicate(docs.Id, docs.Steps[0].Id, "Open a work item for the docs"), repeated.PossibleDuplicateOf);
    }

    [Fact]
    public async Task A_step_proposed_before_is_not_proposed_again_when_the_step_that_waits_on_it_was_proposed_before_too()
    {
        var announce = new ExtractedStep(
            ExtractedAction.SendMessage, ExtractedTrigger.AfterPreviousStep, [], ["PR 1301"], null, "Tell the team the legacy tables are gone");
        var first = await ProposedAsync(Session, CleanupWorkItem("PR 1301"), announce);
        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);

        var candidates = await ReadAsync(Session, Extracted.Plan(CleanupWorkItem("PR 1301"), announce, Runbook()));

        Assert.Equal("Update the runbook", Assert.Single(Assert.Single(candidates).Steps).Description);
    }

    [Fact]
    public async Task A_step_proposed_from_another_source_is_proposed_again()
    {
        var first = await ProposedAsync(Session, CleanupWorkItem("PR 1301"));
        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);

        var candidates = await ReadAsync(OtherSession, Extracted.Plan(CleanupWorkItem("PR 1301")));

        var second = Assert.Single(candidates);
        Assert.Equal(OtherSession, second.Source);
        Assert.Single(second.Steps);
    }

    [Fact]
    public async Task A_step_the_user_edited_before_confirming_is_still_recognised_by_what_the_source_said()
    {
        var first = await ProposedAsync(Session, CleanupWorkItem("PR 1301"));
        var step = Assert.Single(first.Steps);
        await _h.App.ConfirmCandidateAsync(
            first.Id, new CandidateEdit([new StepChange(step.Id, References: ["PR 1302"])], []), Ct);

        var candidates = await ReadAsync(Session, Extracted.Plan(CleanupWorkItem("PR 1301"), Runbook()));

        Assert.Equal("Update the runbook", Assert.Single(Assert.Single(candidates).Steps).Description);
    }

    [Fact]
    public async Task A_suggestion_with_the_same_text_from_the_same_source_is_kept_once_and_from_another_source_again()
    {
        await ReadAsync(Session, Extracted.With(suggestions: ["Archive the old ingestion dashboards"]));
        await ReadAsync(Session, Extracted.With(suggestions: ["archive the old  ingestion dashboards "]));
        await ReadAsync(OtherSession, Extracted.With(suggestions: ["Archive the old ingestion dashboards"]));

        var suggestions = (await _h.App.ListSuggestionsAsync(null, Ct)).Suggestions;

        Assert.Equal(2, suggestions.Count);
    }
}
