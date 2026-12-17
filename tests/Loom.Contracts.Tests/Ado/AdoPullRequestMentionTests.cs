using Loom.Core;
using Loom.Core.Intake;
using Loom.Sources.Ado;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.Ado;

/// <summary>
/// The mentions the Azure DevOps PR feed reports: with each excerpt, every comment
/// in it that names the user in person, <c>@&lt;id&gt;</c> with the id <c>connectionData</c> gives, and that is new in that
/// read. A group named, the user's name as plain text, someone else named and the user's own comments are not mentions; a
/// thread sent again whole does not report its old comments again, nor an edited one; a baseline reports none. The shape
/// case runs over the recorded fixtures and against the fake ADO, seeded alike (<see cref="AdoSample"/>); the others run
/// against the fake. No case calls ADO.
/// </summary>
public sealed class AdoPullRequestMentionTests
{
    /// <summary>A fixed +01:00 zone, so that no test depends on the OS time zone database.</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    private static readonly SourceKey Key1301 = AdoPullRequestFeed.SourceOf(AdoSample.Organization, "Billing", "billing-service", 1301);
    private static readonly SourceKey Key1402 = AdoPullRequestFeed.SourceOf(AdoSample.Organization, "Platform", "platform-docs", 1402);
    private static readonly SourceKey Key1700 = AdoPullRequestFeed.SourceOf(AdoSample.Organization, "Billing", "billing-service", 1700);

    /// <summary>Anna's comment on PR 1301 as the transcript writes it: the user named, a stranger left as ADO stores the mention.</summary>
    private static readonly string AnnasMention = $"@Dario Conti please check the rollback script. @<{AdoSample.StrangerId}> FYI.";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));

    public enum Mode
    {
        Recorded,
        Fake,
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<SourceKey, Watermark> Nothing => [];

    private AdoPullRequestFeed Feed(HttpMessageHandler handler) =>
        new(new AdoPullRequestOptions(AdoSample.Organization, FakeAdo.DefaultPat, Zone), () => new HttpClient(handler, disposeHandler: false), _time);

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

    private static (HttpMessageHandler Handler, Action Grow) World(Mode mode)
    {
        if (mode == Mode.Recorded)
        {
            var recorded = new RecordedAdo();
            return (recorded, () => recorded.Use("threads-1301.json", "threads-1301-grown.json"));
        }

        var ado = new FakeAdo();
        var (pr1301, _, _) = AdoSample.Seed(ado);
        return (ado, () => AdoSample.Grow(pr1301));
    }

    private static (FakeAdo Ado, FakePullRequest Pr1301) Fake()
    {
        var ado = new FakeAdo();
        var (pr1301, _, _) = AdoSample.Seed(ado);
        return (ado, pr1301);
    }

    // ---- Shape case, recorded and against the fake ----

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task A_comment_naming_the_user_by_their_id_is_reported_with_its_thread_and_comment_id_author_time_and_text_and_a_plain_name_is_not(Mode mode)
    {
        var (handler, grow) = World(mode);
        var feed = Feed(handler);

        var first = await feed.PollAsync(Nothing, [], Ct);

        // ADO stores Anna's mention of the user with the id in upper case: ids are compared ignoring case.
        Assert.Equal([new ReportedMention("130104/1", "Anna Ferri", AdoSample.At(8, 30), AnnasMention)], Mentions(first, Key1301));
        Assert.Empty(Mentions(first, Key1402));

        // The later read sends the general thread whole with a reply and a new thread: neither names the user.
        grow();
        var grown = await feed.PollAsync(After(first), [], Ct);
        Assert.NotEmpty(grown.Sources.Single(s => s.Source == Key1301).Excerpts);
        Assert.Empty(Mentions(grown, Key1301));
    }

    // ---- Against the fake ----

    [Fact]
    public async Task A_group_the_users_name_as_plain_text_someone_else_named_and_the_users_own_comment_are_not_mentions()
    {
        var ado = new FakeAdo();
        var reviewers = AdoPerson.Group("Billing", "Billing Reviewers");
        var pr = ado.PullRequest(1700, "Billing", "billing-service", "Tidy the ledger client", AdoPerson.Luca, AdoSample.At(7, 0))
            .Reviewer(AdoPerson.Dario)
            .GroupReviewer(reviewers, userInGroup: true);
        pr.Thread(AdoSample.At(8, 0))
            .Comment(AdoPerson.Luca, AdoSample.At(8, 0), $"@<{reviewers.Id}> please have a look before Friday.")
            .Comment(AdoPerson.Anna, AdoSample.At(8, 5), "Dario Conti said the client is ready.")
            .Comment(AdoPerson.Anna, AdoSample.At(8, 10), $"@<{AdoPerson.Luca.Id}> over to you.")
            .Comment(AdoPerson.Dario, AdoSample.At(8, 15), $"Note to self, @<{AdoPerson.Dario.Id}>: check the retries.")
            .Comment(AdoPerson.Sara, AdoSample.At(8, 20), $"@<{AdoPerson.Dario.Id}> the client is ready for you.");

        var poll = await Feed(ado).PollAsync(Nothing, [], Ct);

        var mention = Assert.Single(Mentions(poll, Key1700));
        Assert.Equal(
            (pr.Threads[0].Id.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/5", "Sara Galli", AdoSample.At(8, 20), "@Dario Conti the client is ready for you."),
            (mention.CommentId, mention.Author, mention.WrittenAt, mention.Text));
    }

    [Fact]
    public async Task The_users_id_in_a_pr_description_is_not_a_mention_and_one_in_a_comment_of_the_same_read_is()
    {
        var ado = new FakeAdo();
        var pr = ado.PullRequest(1700, "Billing", "billing-service", "Tidy the ledger client", AdoPerson.Luca, AdoSample.At(7, 0),
                $"@<{AdoPerson.Dario.Id}> please review once the retries are in.")
            .Reviewer(AdoPerson.Dario);
        pr.Thread(AdoSample.At(8, 0)).Comment(AdoPerson.Luca, AdoSample.At(8, 0), $"@<{AdoPerson.Dario.Id}> the retries are in.");

        var poll = await Feed(ado).PollAsync(Nothing, [], Ct);

        Assert.Single(poll.Sources.Single(s => s.Source == Key1700).Excerpts);
        Assert.Equal(["@Dario Conti the retries are in."], Mentions(poll, Key1700).Select(m => m.Text));
    }

    [Fact]
    public async Task A_thread_sent_again_whole_reports_only_its_comments_new_in_that_read()
    {
        var (ado, pr1301) = Fake();
        var feed = Feed(ado);
        var since = After(await feed.PollAsync(Nothing, [], Ct));
        var views = pr1301.Threads.Single(t => t.Id == 130104);

        views.Comment(AdoPerson.Luca, AdoSample.At(9, 0), "The rollback script is checked.");
        var reply = await feed.PollAsync(since, [], Ct);
        since = After(reply, since);

        Assert.Contains(AnnasMention, Assert.Single(reply.Sources.Single(s => s.Source == Key1301).Excerpts).Text, StringComparison.Ordinal);
        Assert.Empty(Mentions(reply, Key1301));
        views.Comment(AdoPerson.Luca, AdoSample.At(9, 30), $"@<{AdoPerson.Dario.Id}> one more thing: the two views.");
        Assert.Equal(
            [new ReportedMention("130104/3", "Luca Moretti", AdoSample.At(9, 30), "@Dario Conti one more thing: the two views.")],
            Mentions(await feed.PollAsync(since, [], Ct), Key1301));
    }

    [Fact]
    public async Task A_mention_edited_after_it_was_reported_is_not_reported_again()
    {
        var (ado, pr1301) = Fake();
        var feed = Feed(ado);
        var first = await feed.PollAsync(Nothing, [], Ct);
        Assert.Single(Mentions(first, Key1301));
        var since = After(first);

        pr1301.Threads.Single(t => t.Id == 130104).Edit(1, $"@<{AdoPerson.Dario.Id}> please check the rollback script again.", AdoSample.At(9, 0));
        var edited = await feed.PollAsync(since, [], Ct);

        Assert.Contains("please check the rollback script again", Assert.Single(edited.Sources.Single(s => s.Source == Key1301).Excerpts).Text, StringComparison.Ordinal);
        Assert.Empty(Mentions(edited, Key1301));
    }

    [Fact]
    public async Task A_baseline_reports_no_mention_and_the_next_read_reports_only_the_mentions_written_after_it()
    {
        var (ado, pr1301) = Fake();
        var feed = Feed(ado);

        var baseline = await feed.BaselineAsync([], Ct);

        Assert.All(baseline.Sources, s => Assert.Empty(s.Excerpts));
        pr1301.Thread(AdoSample.At(12, 30)).Comment(AdoPerson.Luca, AdoSample.At(12, 30), $"@<{AdoPerson.Dario.Id}> added the three files.");
        var next = await feed.PollAsync(After(baseline), [], Ct);
        Assert.Equal(["@Dario Conti added the three files."], Mentions(next, Key1301).Select(m => m.Text));
    }

    [Fact]
    public async Task A_pr_that_enters_the_set_after_the_baseline_is_read_from_its_start_with_its_mentions()
    {
        var (ado, _) = Fake();
        var feed = Feed(ado);
        var since = After(await feed.BaselineAsync([], Ct));

        var newer = ado.PullRequest(1700, "Billing", "billing-service", "Tidy the ledger client", AdoPerson.Luca, AdoSample.At(10, 0))
            .Reviewer(AdoPerson.Dario);
        newer.Thread(AdoSample.At(10, 5)).Comment(AdoPerson.Luca, AdoSample.At(10, 5), $"@<{AdoPerson.Dario.Id}> can you check the backoff?");

        Assert.Equal(["@Dario Conti can you check the backoff?"], Mentions(await feed.PollAsync(since, [], Ct), Key1700).Select(m => m.Text));
    }
}
