using Loom.Sources.GitHub;

namespace Loom.Contracts.Tests.GitHub;

/// <summary>
/// How a GitHub PR's description, review threads, conversation and reviews are written for the extraction: the format the GitHub PR feed sends.
/// </summary>
public sealed class GitHubPrTranscriptTests
{
    private static readonly DateTimeOffset Morning = new(2026, 11, 4, 9, 5, 0, TimeSpan.FromHours(1));

    private static GitHubTranscriptComment Comment(string login, string text, int minutes = 0) => new(Morning.AddMinutes(minutes), login, text);

    [Theory]
    [InlineData("APPROVED", "approved")]
    [InlineData("CHANGES_REQUESTED", "changes requested")]
    [InlineData("COMMENTED", "commented")]
    [InlineData("DISMISSED", "dismissed")]
    [InlineData("SOME_NEW_STATE", "SOME_NEW_STATE")]
    public void A_review_state_is_written_in_words_and_an_unknown_one_as_github_writes_it(string state, string label) =>
        Assert.Equal(label, GitHubPrTranscript.ReviewStateLabel(state));

    [Fact]
    public void A_thread_on_a_line_names_the_file_and_the_line_then_one_timed_line_per_comment_and_never_a_status() =>
        Assert.Equal(
            "Thread on src/Ledger/LedgerMigration.cs, line 42\n"
            + "[2026-11-04 09:05 +01:00] luca-moretti: Rename tmp to subtotal.\n"
            + "[2026-11-04 09:20 +01:00] dario-conti: Done.",
            GitHubPrTranscript.Thread(new GitHubTranscriptThread(
                "src/Ledger/LedgerMigration.cs", 42, null,
                [Comment("luca-moretti", "Rename tmp to subtotal."), Comment("dario-conti", "Done.", 15)])));

    [Theory]
    [InlineData(12, 10, "Thread on src/Ledger/LedgerViews.sql, lines 10-12\n")]
    [InlineData(12, 12, "Thread on src/Ledger/LedgerViews.sql, line 12\n")]
    [InlineData(null, null, "Thread on src/Ledger/LedgerViews.sql\n")]
    public void A_thread_on_a_range_names_the_range_and_one_on_the_whole_file_names_only_the_file(int? line, int? startLine, string header) =>
        Assert.StartsWith(
            header,
            GitHubPrTranscript.Thread(new GitHubTranscriptThread("src/Ledger/LedgerViews.sql", line, startLine, [Comment("anna-ferri", "Check the rollback.")])),
            StringComparison.Ordinal);

    [Fact]
    public void The_conversation_is_one_block_of_timed_lines_with_logins_and_mentions_as_github_gives_them() =>
        Assert.Equal(
            "Conversation on the pull request\n"
            + "[2026-11-04 09:05 +01:00] anna-ferri: @dario-conti can you open an issue for it?\n"
            + "[2026-11-04 09:10 +01:00] dario-conti: Yes, after the release.\nSecond line of the same comment.",
            GitHubPrTranscript.Conversation(
                [Comment("anna-ferri", "@dario-conti can you open an issue for it?"), Comment("dario-conti", "Yes, after the release.\nSecond line of the same comment.", 5)]));

    [Fact]
    public void A_review_names_its_author_and_its_state_then_its_body_as_a_timed_line() =>
        Assert.Equal(
            "Review by luca-moretti (changes requested)\n[2026-11-04 09:05 +01:00] luca-moretti: Two remarks before this can go in.",
            GitHubPrTranscript.Review(new GitHubTranscriptReview(Morning, "luca-moretti", "CHANGES_REQUESTED", "Two remarks before this can go in.")));

    [Fact]
    public void The_description_comes_first_and_blocks_are_separated_by_a_blank_line()
    {
        var thread = GitHubPrTranscript.Thread(new GitHubTranscriptThread("docs/runbook.md", null, null, [Comment("luca-moretti", "One question.")]));

        Assert.Equal(
            "Description of the pull request:\nMoves LEDGER to the new schema.\n\nThread on docs/runbook.md\n"
            + "[2026-11-04 09:05 +01:00] luca-moretti: One question.",
            GitHubPrTranscript.Join([GitHubPrTranscript.Description("Moves LEDGER to the new schema."), thread]));
    }
}
