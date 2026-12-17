using Loom.Testing;

namespace Loom.Contracts.Tests.GitHub;

/// <summary>
/// The pull requests of the GitHub PR feed's contract cases, seeded into
/// the fake GitHub, whose shapes follow GitHub's documentation. All times are UTC on 2026-11-04; the user is <see cref="FakeGitHub.DefaultUser"/>.
/// </summary>
/// <remarks>
/// <para>
/// PR <c>billing-service#21</c> (the user is its author): a description written with CRLF line ends, as a browser sends
/// it; a resolved code remark on one line; a remark on a range of lines with a mention; a remark on a whole file; a bot's
/// review comment; a conversation with a follow-up agreed and a bot's comment in it; a review requesting changes, a bare
/// approval and a pending review.
/// </para>
/// <para>
/// PR <c>platform-docs#7</c> (the user's review is requested in person): two conversation comments. PR
/// <c>billing-service#30</c> (the user has already reviewed it, so GitHub dropped the request): a review with a body.
/// Never read: <c>platform-docs#9</c>, whose review is requested only from a team; <c>billing-service#18</c>, closed;
/// <c>billing-service#22</c>, an issue; <c>other-gh/tools#4</c>, another owner's.
/// </para>
/// </remarks>
internal static class GitHubSample
{
    public const string Owner = "example-gh";

    public const string Luca = "luca-moretti";
    public const string Anna = "anna-ferri";
    public const string Sara = "sara-galli";
    public const string Bot = "ci-helper[bot]";

    /// <summary>The description of PR 21 as GitHub stores it, with the CRLF line ends a browser sends.</summary>
    public const string Description21 = "Moves LEDGER to the new schema.\r\n\r\nThe cleanup of LEDGER_OLD follows in a separate issue.";

    /// <summary>The same description as it is written into the text, with LF line ends.</summary>
    public const string Description21Text = "Moves LEDGER to the new schema.\n\nThe cleanup of LEDGER_OLD follows in a separate issue.";

    public static DateTimeOffset At(int hour, int minute) => new(2026, 11, 4, hour, minute, 0, TimeSpan.Zero);

    /// <summary>Seeds the pull requests; the ones the tests change are returned.</summary>
    public static (FakeGitHubItem Pr21, FakeGitHubItem Pr7, FakeGitHubItem Pr30) Seed(FakeGitHub github)
    {
        var billing = github.Repository(Owner, "billing-service");
        var docs = github.Repository(Owner, "platform-docs");

        var pr21 = billing.PullRequest(21, "Migrate the ledger tables", "feature/ledger");
        pr21.Body = Description21;
        pr21.RequestReview(Luca);
        pr21.ReviewThread("src/Ledger/LedgerMigration.cs", line: 42)
            .Comment(Luca, At(8, 5), "Rename tmp to subtotal.")
            .Comment(FakeGitHub.DefaultUser, At(8, 20), "Done.");
        pr21.Comment(Luca, At(8, 10), "The cleanup of LEDGER_OLD should not be in this PR. Can you open an issue for it after the merge?");
        pr21.Comment(Bot, At(8, 11), "BOT-COMMENT preview deployed.");
        pr21.Review(Luca, "CHANGES_REQUESTED", At(8, 15), "Two remarks before this can go in.");
        pr21.Comment(FakeGitHub.DefaultUser, At(8, 25), "Agreed, I will open the issue once this is merged.");
        pr21.ReviewThread("src/Ledger/LedgerViews.sql", line: 12, startLine: 10)
            .Comment(Anna, At(8, 30), "@dario-conti please check the rollback script.");
        pr21.ReviewThread("docs/runbook.md")
            .Comment(Luca, At(8, 32), "The runbook needs a section on the migration.");
        pr21.ReviewThread("src/Ledger/LedgerMigration.cs", line: 50)
            .Comment(Bot, At(8, 33), "BOT-COMMENT coverage dropped by 0.2%.");
        pr21.Review(Luca, "APPROVED", At(8, 34));
        pr21.Review(Anna, "PENDING", At(8, 35), "PENDING-REVIEW not submitted yet.");

        var pr7 = docs.PullRequest(7, "ADR-021: tenant isolation", "adr/021", author: Anna);
        pr7.Body = "Tenants are isolated by schema.";
        pr7.RequestReview(FakeGitHub.DefaultUser).RequestReview(Luca);
        pr7.Comment(Anna, At(8, 40), "Dario, can you review the isolation section by Friday?");
        pr7.Comment(FakeGitHub.DefaultUser, At(8, 45), "Yes, I will review it on Friday.");

        var pr30 = billing.PullRequest(30, "Retry policy for the export job", "feature/retries", author: Sara);
        pr30.Body = "Adds retries.";
        pr30.RequestReview(FakeGitHub.DefaultUser);
        pr30.Review(FakeGitHub.DefaultUser, "COMMENTED", At(8, 50), "REVIEWED-BEFORE Looks fine apart from the retry count.");

        var pr9 = docs.PullRequest(9, "Pricing engine", "feature/pricing", author: Sara);
        pr9.Body = "TEAM-ONLY";
        pr9.RequestTeamReview("platform-reviewers");
        pr9.Comment(Sara, At(8, 55), "TEAM-ONLY please review the pricing rules.");

        var closed = billing.PullRequest(18, "Old ledger attempt", "feature/old-ledger");
        closed.Body = "CLOSED-PR";
        closed.State = "closed";

        billing.Issue(22, "ISSUE-NOT-PR").Body = "ISSUE-NOT-PR";

        github.Repository("other-gh", "tools").PullRequest(4, "Pin the formatter", "feature/pin").Body = "OTHER-OWNER";

        return (pr21, pr7, pr30);
    }

    /// <summary>
    /// What happens to PR 21 after the first read: a reply in its first review thread, two conversation comments and a
    /// review; its other threads do not change.
    /// </summary>
    public static void Grow(FakeGitHubItem pr21)
    {
        pr21.ReviewThreads[0].Comment(Luca, At(9, 0), "Thanks. Also drop the two legacy views.");
        pr21.Comment(Anna, At(9, 5), "After the merge, will someone update the runbook?");
        pr21.Comment(FakeGitHub.DefaultUser, At(9, 10), "Yes, I will update the runbook after the merge.");
        pr21.Review(Anna, "COMMENTED", At(9, 12), "RUNBOOK-REVIEW the runbook section is missing.");
    }
}
