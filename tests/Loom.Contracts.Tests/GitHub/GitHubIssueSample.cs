using Loom.Testing;

namespace Loom.Contracts.Tests.GitHub;

/// <summary>
/// The issues of the GitHub issue feed's contract cases, written once
/// for the two modes of the suite: seeded into the fake GitHub here, and written as the fixtures under
/// <c>GitHub/Fixtures</c> (<c>search-issues-*.json</c>, <c>issue-2-comments*.json</c>, <c>issue-3-comments.json</c>,
/// <c>issue-4*.json</c>), hand-written in the shape GitHub documents, with invented content. The
/// owner, as in <see cref="RecordedGitHub"/>, is the user's own account, so <see cref="User"/> is both. All times are UTC
/// on 2026-11-04, as in <see cref="GitHubSample"/>.
/// </summary>
/// <remarks>
/// Issue <c>bar#2</c> (assigned to the user, opened by Anna): a description written with CRLF line ends and
/// markdown, a comment of Anna, a bot's comment, and the user's own reply. Issue <c>bar#3</c> (opened by the
/// user, assigned to no one): no description, one comment of Luca on two lines. Issue <c>bar#4</c> (opened by
/// Luca and assigned to him, closed as completed): read only when a plan references it. Never read: <c>#5</c>, Anna's;
/// <c>#6</c>, the user's but closed; <c>#1</c>, a PR the user opened.
/// </remarks>
internal static class GitHubIssueSample
{
    /// <summary>The owner, and the login of the user the token belongs to.</summary>
    public const string User = RecordedGitHub.Owner;

    public const string Owner = RecordedGitHub.Owner;

    public const string Repository = RecordedGitHub.Repository;

    public const string Anna = GitHubSample.Anna;

    public const string Luca = GitHubSample.Luca;

    public const string Bot = GitHubSample.Bot;

    /// <summary>The description of issue 2 as GitHub stores it, with the CRLF line ends a browser sends.</summary>
    public const string Description2 = "Rotate the export signing keys before the audit.\r\n\r\nThe audit starts on **20 November**.";

    /// <summary>The same description as it is written into the text, with LF line ends and the markdown kept.</summary>
    public const string Description2Text = "Rotate the export signing keys before the audit.\n\nThe audit starts on **20 November**.";

    public const string Description4 = "Publish ADR-021 on the wiki once it is merged.";

    public static DateTimeOffset At(int hour, int minute) => GitHubSample.At(hour, minute);

    /// <summary>Seeds the issues into a fake GitHub whose user is <see cref="User"/>; the repository and the issues the tests change are returned.</summary>
    public static Seeded Seed(FakeGitHub github)
    {
        var repository = github.Repository(Owner, Repository);

        var issue2 = repository.Issue(2, "Rotate the export signing keys", author: Anna, created: new DateTimeOffset(2026, 11, 3, 10, 0, 0, TimeSpan.Zero));
        issue2.Describe(Description2, new DateTimeOffset(2026, 11, 3, 10, 0, 0, TimeSpan.Zero));
        issue2.AssignTo(User, new DateTimeOffset(2026, 11, 3, 10, 0, 0, TimeSpan.Zero));
        issue2.Comment(Anna, At(8, 0), "The vault path is `secret/export`. Can you also update the runbook once the keys are rotated?");
        issue2.Comment(Bot, At(8, 5), "BOT-COMMENT stale check passed.");
        issue2.Comment(User, At(8, 20), "Yes, I will update the runbook once the keys are rotated, after #1 is merged.");

        var issue3 = repository.Issue(3, "Ledger totals off by one cent", author: User, created: new DateTimeOffset(2026, 11, 3, 11, 0, 0, TimeSpan.Zero));
        issue3.Comment(Luca, At(8, 40), "Reproduced on the staging ledger.\r\nThe fix is in review; Dario, can you confirm the rounding rule?");

        var issue4 = repository.Issue(4, "Publish the ledger ADR", author: Luca, created: new DateTimeOffset(2026, 11, 2, 9, 0, 0, TimeSpan.Zero));
        issue4.Describe(Description4, new DateTimeOffset(2026, 11, 2, 9, 0, 0, TimeSpan.Zero));
        issue4.AssignTo(Luca, new DateTimeOffset(2026, 11, 2, 9, 0, 0, TimeSpan.Zero));
        issue4.Comment(Luca, At(8, 50), "The ADR is merged; the wiki page is up.");
        issue4.Close(At(8, 55));

        var issue5 = repository.Issue(5, "Tune the pricing cache", author: Anna, created: new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero));
        issue5.Describe("NOT-MINE tune the cache.", new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero));
        issue5.AssignTo(Anna, new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero));

        repository.Issue(6, "Old ledger attempt", author: User, created: new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero))
            .Describe("CLOSED-ISSUE the old attempt.", new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero))
            .Close(new DateTimeOffset(2026, 10, 2, 9, 0, 0, TimeSpan.Zero));

        repository.PullRequest(1, "Test pull request", "test-pr", author: User).Body = "PR-NOT-ISSUE";

        return new Seeded(repository, issue2, issue3, issue4, issue5);
    }

    /// <summary>
    /// What happens to issue 2 after the first read: Anna's new comment. Written as <c>search-issues-assignee-grown.json</c>
    /// and <c>issue-2-comments-grown.json</c>.
    /// </summary>
    public static void Grow(FakeGitHubItem issue2) =>
        issue2.Comment(Anna, At(9, 0), "The keys are rotated. Can the runbook be done by Friday?");

    /// <summary>What <see cref="Seed"/> wrote: the repository, and its issues 2 to 5.</summary>
    public sealed record Seeded(FakeGitHubRepository Repository, FakeGitHubItem Issue2, FakeGitHubItem Issue3, FakeGitHubItem Issue4, FakeGitHubItem Issue5);
}
