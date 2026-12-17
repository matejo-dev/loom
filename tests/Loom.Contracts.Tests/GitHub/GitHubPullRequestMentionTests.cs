using System.Globalization;
using Loom.Core;
using Loom.Core.Intake;
using Loom.Sources.GitHub;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.GitHub;

/// <summary>
/// The mentions the GitHub PR feed reports: with each excerpt, every
/// review comment, conversation comment and review body in it that names the user in person, <c>@login</c> with the login
/// <c>/user</c> gives (ignoring case, as GitHub logins are), and that is new in that read. A team named, a longer login,
/// the login without <c>@</c> and the user's own comments are not mentions; comments sent again as a thread's or a
/// conversation's context are not reported again, nor an edited one; a baseline reports none. Every case runs against the
/// fake GitHub seeded with <see cref="GitHubSample"/>; no case calls GitHub.
/// </summary>
public sealed class GitHubPullRequestMentionTests : IDisposable
{
    private const string Owner = GitHubSample.Owner;

    /// <summary>A fixed +01:00 zone, so that no test depends on the OS time zone database.</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    private static readonly SourceKey Key21 = GitHubPullRequestFeed.SourceOf(Owner, "billing-service", 21);
    private static readonly SourceKey Key7 = GitHubPullRequestFeed.SourceOf(Owner, "platform-docs", 7);
    private static readonly SourceKey Key30 = GitHubPullRequestFeed.SourceOf(Owner, "billing-service", 30);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeGitHub _github = new();
    private readonly FakeGitHubItem _pr21;
    private readonly FakeGitHubItem _pr7;

    public GitHubPullRequestMentionTests()
    {
        (_pr21, _pr7, _) = GitHubSample.Seed(_github);
    }

    public void Dispose() => _github.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<SourceKey, Watermark> Nothing => [];

    private GitHubPullRequestFeed Feed() =>
        new(new GitHubOptions(Owner, FakeGitHub.DefaultToken), Zone, () => new HttpClient(_github, disposeHandler: false), _time);

    private static IReadOnlyList<ReportedMention> Mentions(FeedPoll poll, SourceKey source) =>
        [.. poll.Sources.Where(s => s.Source == source).SelectMany(s => s.Excerpts).SelectMany(e => e.Mentions ?? [])];

    private static Dictionary<SourceKey, Watermark> After(FeedPoll poll, Dictionary<SourceKey, Watermark>? before = null)
    {
        var after = new Dictionary<SourceKey, Watermark>(before ?? []);
        foreach (var source in poll.Sources)
        {
            if (source.Watermark is { } watermark)
            {
                after[source.Source] = watermark;
            }
        }

        return after;
    }

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    [Fact]
    public async Task A_review_comment_naming_the_users_login_is_reported_with_its_id_author_time_and_text_and_a_plain_name_is_not()
    {
        var poll = await Feed().PollAsync(Nothing, [], Ct);

        var anna = _pr21.ReviewThreads[1].Comments[0];
        Assert.Equal(
            [new ReportedMention("review-comment/" + Id(anna.Id), GitHubSample.Anna, GitHubSample.At(8, 30), "@dario-conti please check the rollback script.")],
            Mentions(poll, Key21));
        Assert.Empty(Mentions(poll, Key7));
        Assert.Empty(Mentions(poll, Key30));
    }

    [Fact]
    public async Task A_conversation_comment_and_a_review_body_naming_the_user_are_reported_whatever_the_case_of_the_login()
    {
        var since = After(await Feed().PollAsync(Nothing, [], Ct));
        var comment = _pr7.Comment(GitHubSample.Anna, GitHubSample.At(9, 0), "@Dario-Conti the isolation section is rewritten.");
        var review = _pr7.Review(GitHubSample.Luca, "COMMENTED", GitHubSample.At(9, 5), "Looks good. @dario-conti, your call on the naming.");

        var poll = await Feed().PollAsync(since, [], Ct);

        Assert.Equal(
            [
                new ReportedMention("issue-comment/" + Id(comment.Id), GitHubSample.Anna, GitHubSample.At(9, 0), "@Dario-Conti the isolation section is rewritten."),
                new ReportedMention("review/" + Id(review.Id), GitHubSample.Luca, GitHubSample.At(9, 5), "Looks good. @dario-conti, your call on the naming."),
            ],
            Mentions(poll, Key7));
    }

    [Fact]
    public async Task A_team_a_longer_login_the_login_without_at_and_the_users_own_comment_are_not_mentions()
    {
        var since = After(await Feed().PollAsync(Nothing, [], Ct));
        _pr7.Comment(GitHubSample.Anna, GitHubSample.At(9, 0), "@example-gh/platform-reviewers please have a look before Friday.");
        _pr7.Comment(GitHubSample.Luca, GitHubSample.At(9, 1), "@dario-conti-old was the previous account, ignore it.");
        _pr7.Comment(GitHubSample.Sara, GitHubSample.At(9, 2), "dario-conti said the section is ready.");
        _pr7.Comment(FakeGitHub.DefaultUser, GitHubSample.At(9, 3), "Note to self, @dario-conti: check the retries.");
        var real = _pr7.Comment(GitHubSample.Sara, GitHubSample.At(9, 4), "Over to you, @dario-conti.");

        var poll = await Feed().PollAsync(since, [], Ct);

        Assert.Equal(["issue-comment/" + Id(real.Id)], Mentions(poll, Key7).Select(m => m.CommentId));
    }

    [Fact]
    public async Task Comments_sent_again_as_a_threads_or_a_conversations_context_are_not_reported_again()
    {
        var feed = Feed();
        var first = await feed.PollAsync(Nothing, [], Ct);
        _pr21.Comment(GitHubSample.Anna, GitHubSample.At(9, 0), "@dario-conti the export job needs a retry too.");
        var second = await feed.PollAsync(After(first), [], Ct);
        Assert.Single(Mentions(second, Key21));
        var since = After(second, After(first));

        _pr21.ReviewThreads[1].Comment(GitHubSample.Luca, GitHubSample.At(9, 30), "The rollback script is checked.");
        _pr21.Comment(GitHubSample.Luca, GitHubSample.At(9, 35), "Retry added to the export job.");
        var third = await feed.PollAsync(since, [], Ct);

        var text = Assert.Single(third.Sources.Single(s => s.Source == Key21).Excerpts).Text;
        Assert.Contains("@dario-conti please check the rollback script.", text, StringComparison.Ordinal);
        Assert.Contains("@dario-conti the export job needs a retry too.", text, StringComparison.Ordinal);
        Assert.Empty(Mentions(third, Key21));
    }

    [Fact]
    public async Task A_mention_edited_after_it_was_reported_is_not_reported_again()
    {
        var feed = Feed();
        var first = await feed.PollAsync(Nothing, [], Ct);
        Assert.Single(Mentions(first, Key21));
        var since = After(first);

        _pr21.ReviewThreads[1].Comments[0].Edit("@dario-conti please check the rollback script again.", GitHubSample.At(9, 0));
        var edited = await feed.PollAsync(since, [], Ct);

        Assert.Contains("please check the rollback script again", Assert.Single(edited.Sources.Single(s => s.Source == Key21).Excerpts).Text, StringComparison.Ordinal);
        Assert.Empty(Mentions(edited, Key21));
    }

    [Fact]
    public async Task A_baseline_reports_no_mention_and_the_next_read_reports_only_the_mentions_written_after_it()
    {
        var feed = Feed();

        var baseline = await feed.BaselineAsync([], Ct);

        Assert.All(baseline.Sources, s => Assert.Empty(s.Excerpts));
        _pr21.Comment(GitHubSample.Luca, GitHubSample.At(12, 30), "@dario-conti added the three files.");
        var next = await feed.PollAsync(After(baseline), [], Ct);
        Assert.Equal(["@dario-conti added the three files."], Mentions(next, Key21).Select(m => m.Text));
    }
}
