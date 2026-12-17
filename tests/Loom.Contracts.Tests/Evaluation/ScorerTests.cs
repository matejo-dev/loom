using Loom.Core.Extraction;
using Loom.Eval;

namespace Loom.Contracts.Tests.Evaluation;

/// <summary>
/// The evaluation's deterministic scorer, on typed results written by hand: no provider is called.
/// Two checks beyond the extraction ones: the owner flag of each step (case P23), and references kept as the
/// source wrote them, the kind word included, in the step's references themselves.
/// </summary>
public class ScorerTests
{
    private static ExtractedStep Step(
        ExtractedAction action, ExtractedTrigger trigger, string description = "A step", bool ownerStated = true, params string[] references) =>
        new(action, trigger, [], references, null, description, ownerStated);

    private static ExtractionResult Result(params ExtractedStep[] steps) => new(steps, [], []);

    private static Expected Expect(params ExpectedStep[] steps) => new(steps);

    private static ExpectedStep Want(
        ExtractedAction action, ExtractedTrigger trigger, bool ownerStated = true, string[]? asWritten = null, params string[] references) =>
        new(action, trigger, references, null, ownerStated, asWritten);

    // ---- The owner flag ----

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public void A_step_passes_only_when_its_owner_flag_is_the_expected_one(bool expectedStated, bool answeredStated, bool passes)
    {
        var (pass, outcome) = Scorer.Score(
            Expect(Want(ExtractedAction.WriteDocument, ExtractedTrigger.Manual, ownerStated: expectedStated)),
            Result(Step(ExtractedAction.WriteDocument, ExtractedTrigger.Manual, ownerStated: answeredStated)));

        Assert.Equal(passes, pass);
        if (!passes)
        {
            Assert.Contains("wrong_owner:WriteDocument/Manual", outcome, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Of_two_steps_alike_but_for_their_owner_each_expected_step_is_matched_with_the_one_of_its_owner_whatever_their_order()
    {
        var (pass, outcome) = Scorer.Score(
            Expect(
                Want(ExtractedAction.WriteDocument, ExtractedTrigger.Time, ownerStated: false),
                Want(ExtractedAction.WriteDocument, ExtractedTrigger.Time, ownerStated: true)),
            Result(
                Step(ExtractedAction.WriteDocument, ExtractedTrigger.Time, "Write the release notes", ownerStated: true),
                Step(ExtractedAction.WriteDocument, ExtractedTrigger.Time, "Update the runbook", ownerStated: false)));

        Assert.True(pass, outcome);
    }

    [Fact]
    public void A_step_whose_owner_is_not_stated_still_counts_as_a_step_so_a_negative_case_fails_on_it()
    {
        var (pass, outcome) = Scorer.Score(Expect(), Result(Step(ExtractedAction.Investigate, ExtractedTrigger.Manual, ownerStated: false)));

        Assert.False(pass);
        Assert.Equal("false_positive(1)", outcome);
    }

    // ---- References as written ----

    [Theory]
    [InlineData("PR 1301", "Create the cleanup item")]
    [InlineData("pr 1301", "Create the cleanup item")]
    [InlineData("PR 1301 \"Migrate the ledger\"", "Create the cleanup item")]
    public void A_reference_kept_with_its_kind_word_among_the_steps_references_passes(string reference, string description)
    {
        var (pass, outcome) = Scorer.Score(
            Expect(Want(ExtractedAction.CreateWorkItem, ExtractedTrigger.PrCompleted, asWritten: ["PR 1301"])),
            Result(Step(ExtractedAction.CreateWorkItem, ExtractedTrigger.PrCompleted, description, references: reference)));

        Assert.True(pass, outcome);
    }

    [Theory]
    [InlineData("1301", "Create the cleanup item after PR 1301 is merged", "PR 1301")]
    [InlineData("", "Create the cleanup item after PR 1301 is merged", "PR 1301")]
    [InlineData("4512", "Update work item 4512 with the notes", "work item 4512")]
    public void A_bare_number_or_a_kind_word_found_only_in_the_description_fails_with_the_reference_named(
        string reference, string description, string expected)
    {
        string[] references = reference.Length == 0 ? [] : [reference];

        var (pass, outcome) = Scorer.Score(
            Expect(Want(ExtractedAction.CreateWorkItem, ExtractedTrigger.PrCompleted, asWritten: [expected])),
            Result(Step(ExtractedAction.CreateWorkItem, ExtractedTrigger.PrCompleted, description, references: references)));

        Assert.False(pass);
        Assert.Contains($"not_as_written:{expected}", outcome, StringComparison.Ordinal);
    }

    [Fact]
    public void An_expected_reference_that_is_not_a_tracker_item_is_still_found_in_the_steps_description()
    {
        var (pass, outcome) = Scorer.Score(
            Expect(Want(ExtractedAction.PrepareMeeting, ExtractedTrigger.AfterPreviousStep, references: "Paolo")),
            Result(Step(ExtractedAction.PrepareMeeting, ExtractedTrigger.AfterPreviousStep, "Walk Paolo through the RFC")));

        Assert.True(pass, outcome);
    }
}
