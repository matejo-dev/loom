using Loom.Sources.Ado;

namespace Loom.Contracts.Tests.Ado;

/// <summary>
/// How a PR's threads and description are written for the extraction: the format the PR feed sends
/// and the evaluation measures.
/// </summary>
public sealed class PrThreadTranscriptTests
{
    private static readonly DateTimeOffset Morning = new(2026, 11, 4, 9, 5, 0, TimeSpan.FromHours(1));

    private static PrTranscriptComment Comment(string author, string text, int minutes = 0) => new(Morning.AddMinutes(minutes), author, text);

    [Theory]
    [InlineData("active", "Active")]
    [InlineData("fixed", "Resolved")]
    [InlineData("wontFix", "Won't fix")]
    [InlineData("closed", "Closed")]
    [InlineData("byDesign", "By design")]
    [InlineData("pending", "Pending")]
    [InlineData("someNewStatus", "someNewStatus")]
    public void A_thread_status_is_written_with_the_label_ado_shows_and_an_unknown_one_as_it_is(string status, string label) =>
        Assert.Equal(label, PrThreadTranscript.StatusLabel(status));

    [Fact]
    public void A_thread_on_a_line_of_a_file_names_the_file_the_line_and_the_status_then_one_timed_line_per_comment() =>
        Assert.Equal(
            "Thread on /src/Ledger/LedgerMigration.cs, line 42 (status: Resolved)\n"
            + "[2026-11-04 09:05 +01:00] Luca Moretti: Rename tmp to subtotal.\n"
            + "[2026-11-04 09:20 +01:00] Dario Conti: Done.",
            PrThreadTranscript.Thread(new PrTranscriptThread(
                "fixed", "/src/Ledger/LedgerMigration.cs", 42, null,
                [Comment("Luca Moretti", "Rename tmp to subtotal."), Comment("Dario Conti", "Done.", 15)])));

    [Fact]
    public void A_thread_on_a_range_of_lines_names_the_range() =>
        Assert.StartsWith(
            "Thread on /src/Ledger/LedgerViews.sql, lines 10-12 (status: Closed)\n",
            PrThreadTranscript.Thread(new PrTranscriptThread("closed", "/src/Ledger/LedgerViews.sql", 10, 12, [Comment("Anna Ferri", "Check the rollback.")])),
            StringComparison.Ordinal);

    [Fact]
    public void A_thread_with_no_file_is_on_the_pull_request_and_one_with_no_status_says_none() =>
        Assert.Equal(
            "Thread on the pull request\n[2026-11-04 09:05 +01:00] Anna Ferri: Looks good.\nSecond line of the same comment.",
            PrThreadTranscript.Thread(new PrTranscriptThread(null, null, null, null, [Comment("Anna Ferri", "Looks good.\nSecond line of the same comment.")])));

    [Fact]
    public void The_description_comes_first_and_blocks_are_separated_by_a_blank_line()
    {
        var thread = PrThreadTranscript.Thread(new PrTranscriptThread("active", null, null, null, [Comment("Luca Moretti", "One question.")]));

        Assert.Equal(
            "Description of the pull request:\nMoves LEDGER to the new schema.\n\nThread on the pull request (status: Active)\n"
            + "[2026-11-04 09:05 +01:00] Luca Moretti: One question.",
            PrThreadTranscript.Join([PrThreadTranscript.Description("Moves LEDGER to the new schema."), thread]));
    }
}
