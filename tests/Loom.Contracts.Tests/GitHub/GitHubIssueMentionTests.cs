using System.Globalization;
using Loom.Core;
using Loom.Core.Intake;
using Loom.Sources.GitHub;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.GitHub;

/// <summary>
/// The mentions the GitHub issue feed reports: with each excerpt,
/// every comment in it whose text holds <c>@login</c>, with the login <c>/user</c> gives, as a word of its own and ignoring
/// case, that the user did not write, and that was written after the watermark's latest comment; its id is
/// <c>issue-comment/{id}</c>, as a PR's conversation comment's. A team, a longer login, an address, the login without
/// <c>@</c>, the user's own comments and a mention in the description are not reported; earlier comments sent as context
/// are not reported again, nor an edited one; a baseline reports none; an issue that enters the set reports every mention
/// it holds. Every case runs against the fake GitHub seeded with <see cref="GitHubIssueSample"/>, whose user is
/// <c>example-gh</c>; no case calls GitHub.
/// </summary>
public sealed class GitHubIssueMentionTests : IDisposable
{
    private const string Owner = GitHubIssueSample.Owner;
    private const string Repository = GitHubIssueSample.Repository;
    private const string User = GitHubIssueSample.User;

    /// <summary>A fixed +01:00 zone, so that no test depends on the OS time zone database.</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    private static readonly SourceKey Key2 = GitHubIssueFeed.SourceOf(Owner, Repository, 2);
    private static readonly SourceKey Key3 = GitHubIssueFeed.SourceOf(Owner, Repository, 3);
    private static readonly SourceKey Key5 = GitHubIssueFeed.SourceOf(Owner, Repository, 5);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeGitHub _github = new(GitHubIssueSample.User);
    private readonly GitHubIssueSample.Seeded _seeded;

    public GitHubIssueMentionTests()
    {
        _seeded = GitHubIssueSample.Seed(_github);
    }

    public void Dispose() => _github.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<SourceKey, Watermark> Nothing => [];

    private GitHubIssueFeed Feed() =>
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
    public async Task A_comment_naming_the_users_login_is_reported_with_its_id_author_time_and_text_and_a_plain_name_is_not()
    {
        var anna = _seeded.Issue3.Comment(GitHubIssueSample.Anna, GitHubIssueSample.At(8, 45), "@example-gh the rounding rule is in the wiki.");

        var poll = await Feed().PollAsync(Nothing, [], Ct);

        // Luca's comment names the user as "Dario", in plain words: no mention.
        Assert.Equal(
            [new ReportedMention("issue-comment/" + Id(anna.Id), GitHubIssueSample.Anna, GitHubIssueSample.At(8, 45), "@example-gh the rounding rule is in the wiki.")],
            Mentions(poll, Key3));
        Assert.Empty(Mentions(poll, Key2));
    }

    [Fact]
    public async Task A_new_comment_naming_the_user_is_reported_whatever_the_case_of_the_login()
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, [], Ct));
        var comment = _seeded.Issue2.Comment(GitHubIssueSample.Luca, GitHubIssueSample.At(9, 0), "@Example-GH the vault is ready.\r\nGo ahead.");

        var poll = await feed.PollAsync(since, [], Ct);

        Assert.Equal(
            [new ReportedMention("issue-comment/" + Id(comment.Id), GitHubIssueSample.Luca, GitHubIssueSample.At(9, 0), "@Example-GH the vault is ready.\nGo ahead.")],
            Mentions(poll, Key2));
    }

    [Fact]
    public async Task A_team_a_longer_login_an_address_the_login_without_at_and_the_users_own_comment_are_not_mentions()
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, [], Ct));
        var issue = _seeded.Issue2;
        issue.Comment(GitHubIssueSample.Anna, GitHubIssueSample.At(9, 0), "@example-gh/platform-reviewers please have a look before Friday.");
        issue.Comment(GitHubIssueSample.Luca, GitHubIssueSample.At(9, 1), "@example-gh-old was the previous account, ignore it.");
        issue.Comment(GitHubIssueSample.Anna, GitHubIssueSample.At(9, 2), "Write to ops@example-gh.example.com for the vault access.");
        issue.Comment(GitHubSample.Sara, GitHubIssueSample.At(9, 3), "example-gh said the keys are ready.");
        issue.Comment(User, GitHubIssueSample.At(9, 4), "Note to self, @example-gh: check the rotation log.");
        var real = issue.Comment(GitHubSample.Sara, GitHubIssueSample.At(9, 5), "Over to you, @example-gh.");

        var poll = await feed.PollAsync(since, [], Ct);

        Assert.Equal(["issue-comment/" + Id(real.Id)], Mentions(poll, Key2).Select(m => m.CommentId));
    }

    [Fact]
    public async Task A_mention_in_the_description_is_not_reported()
    {
        var feed = Feed();
        var since = After(await feed.PollAsync(Nothing, [], Ct));

        _seeded.Issue2.Describe("Rotate the export signing keys before the audit. @example-gh owns the rotation.", GitHubIssueSample.At(9, 0));
        var poll = await feed.PollAsync(since, [], Ct);

        Assert.Contains("@example-gh owns the rotation.", Assert.Single(poll.Sources, s => s.Source == Key2).Excerpts.Single().Text, StringComparison.Ordinal);
        Assert.Empty(Mentions(poll, Key2));
    }

    [Fact]
    public async Task Earlier_comments_sent_again_as_context_are_not_reported_again()
    {
        var feed = Feed();
        var first = await feed.PollAsync(Nothing, [], Ct);
        _seeded.Issue2.Comment(GitHubIssueSample.Anna, GitHubIssueSample.At(9, 0), "@example-gh the audit moved to the 27th.");
        var second = await feed.PollAsync(After(first), [], Ct);
        Assert.Single(Mentions(second, Key2));
        var since = After(second, After(first));

        _seeded.Issue2.Comment(GitHubIssueSample.Luca, GitHubIssueSample.At(9, 30), "Noted, the rotation moves too.");
        var third = await feed.PollAsync(since, [], Ct);

        var text = Assert.Single(third.Sources.Single(s => s.Source == Key2).Excerpts).Text;
        Assert.Contains("@example-gh the audit moved to the 27th.", text, StringComparison.Ordinal);
        Assert.Empty(Mentions(third, Key2));
    }

    [Fact]
    public async Task A_mention_edited_after_it_was_reported_is_not_reported_again()
    {
        var anna = _seeded.Issue3.Comment(GitHubIssueSample.Anna, GitHubIssueSample.At(8, 45), "@example-gh the rounding rule is in the wiki.");
        var feed = Feed();
        var first = await feed.PollAsync(Nothing, [], Ct);
        Assert.Single(Mentions(first, Key3));

        anna.Edit("@example-gh the rounding rule is in the wiki, page two.", GitHubIssueSample.At(9, 0));
        _seeded.Issue3.Changed(GitHubIssueSample.At(9, 0));
        var edited = await feed.PollAsync(After(first), [], Ct);

        Assert.Empty(Mentions(edited, Key3));
    }

    [Fact]
    public async Task A_baseline_reports_no_mention_and_the_next_read_reports_only_the_mentions_written_after_it()
    {
        _seeded.Issue2.Comment(GitHubIssueSample.Luca, GitHubIssueSample.At(8, 30), "@example-gh BEFORE-THE-BASELINE the vault is ready.");
        var feed = Feed();

        var baseline = await feed.BaselineAsync([], Ct);

        Assert.All(baseline.Sources, s => Assert.Empty(s.Excerpts));
        _seeded.Issue2.Comment(GitHubIssueSample.Luca, GitHubIssueSample.At(12, 30), "@example-gh the keys are in the vault.");
        var next = await feed.PollAsync(After(baseline), [], Ct);
        Assert.Equal(["@example-gh the keys are in the vault."], Mentions(next, Key2).Select(m => m.Text));
    }

    [Fact]
    public async Task An_issue_that_enters_the_set_after_the_baseline_reports_every_mention_it_holds()
    {
        var issue5 = _seeded.Issue5;
        issue5.Comment(GitHubIssueSample.Anna, GitHubIssueSample.At(8, 0), "@example-gh can you take this over next week?");
        var feed = Feed();
        var since = After(await feed.BaselineAsync([], Ct));

        issue5.AssignTo(User, GitHubIssueSample.At(12, 30));
        var poll = await feed.PollAsync(since, [], Ct);

        Assert.Equal(["@example-gh can you take this over next week?"], Mentions(poll, Key5).Select(m => m.Text));
    }
}
