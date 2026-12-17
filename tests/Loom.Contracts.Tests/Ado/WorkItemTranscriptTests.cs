using Loom.Sources.Ado;

namespace Loom.Contracts.Tests.Ado;

/// <summary>
/// How a work item's description and comments are written for the extraction: the format the work item feed sends and the evaluation measures.
/// </summary>
public sealed class WorkItemTranscriptTests
{
    private static readonly DateTimeOffset Morning = new(2026, 11, 4, 9, 0, 0, TimeSpan.FromHours(1));

    private static WorkItemTranscriptComment Comment(string author, string text, int minutes = 0) => new(Morning.AddMinutes(minutes), author, text);

    [Fact]
    public void The_description_is_a_line_naming_it_then_its_text() =>
        Assert.Equal(
            "Description of the work item:\nSplit the export job into a reader and a writer.\n- The reader pages the ledger.",
            WorkItemTranscript.Description("Split the export job into a reader and a writer.\n- The reader pages the ledger."));

    [Fact]
    public void A_comment_is_one_line_with_its_time_in_the_users_zone_and_its_author_as_a_pr_thread_writes_it() =>
        Assert.Equal(
            "[2026-11-04 09:20 +01:00] Dario Conti: I will add the retry policy once PR 1301 is merged.",
            WorkItemTranscript.Comment(Comment("Dario Conti", "I will add the retry policy once PR 1301 is merged.", 20)));

    [Fact]
    public void A_comment_on_several_lines_keeps_its_line_breaks() =>
        Assert.Equal(
            "[2026-11-04 09:00 +01:00] Anna Ferri: Reproduced on staging.\nThe fix is in review.",
            WorkItemTranscript.Comment(Comment("Anna Ferri", "Reproduced on staging.\nThe fix is in review.")));

    [Fact]
    public void The_description_comes_first_then_after_a_blank_line_the_comments_one_per_line_in_the_order_given()
    {
        var text = WorkItemTranscript.Text(
            "Split the export job.",
            [Comment("Anna Ferri", "The writer needs the retry policy."), Comment("Dario Conti", "I will add it after the merge.", 20)]);

        Assert.Equal(
            "Description of the work item:\nSplit the export job.\n\n"
            + "[2026-11-04 09:00 +01:00] Anna Ferri: The writer needs the retry policy.\n"
            + "[2026-11-04 09:20 +01:00] Dario Conti: I will add it after the merge.",
            text);
        Assert.Equal(
            text,
            WorkItemTranscript.Join(
                WorkItemTranscript.Description("Split the export job."),
                [
                    WorkItemTranscript.Comment(Comment("Anna Ferri", "The writer needs the retry policy.")),
                    WorkItemTranscript.Comment(Comment("Dario Conti", "I will add it after the merge.", 20)),
                ]));
    }

    [Fact]
    public void Comments_sent_without_the_description_are_the_comment_lines_alone() =>
        Assert.Equal(
            "[2026-11-04 09:00 +01:00] Luca Moretti: The reader is done.\n[2026-11-04 09:05 +01:00] Dario Conti: Thanks.",
            WorkItemTranscript.Text(null, [Comment("Luca Moretti", "The reader is done."), Comment("Dario Conti", "Thanks.", 5)]));

    [Fact]
    public void A_description_sent_without_comments_is_the_description_block_alone() =>
        Assert.Equal(
            "Description of the work item:\nPublish ADR-021 on the wiki once it is merged.",
            WorkItemTranscript.Text("Publish ADR-021 on the wiki once it is merged.", []));
}
