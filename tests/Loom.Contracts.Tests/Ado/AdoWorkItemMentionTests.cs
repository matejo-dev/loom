using Loom.Core;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Sources.Ado;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.Ado;

/// <summary>
/// The mentions the work item feed reports: with each excerpt, every
/// comment in it whose <c>mentions[]</c> holds a <c>targetId</c> equal to the user's id, ignoring case, that the user did not
/// write, and that was written after the watermark's latest comment; its id is <c>comment/{id}</c>. Earlier comments sent
/// as context, the user's own comments, the user's name as plain text and a mention in the description are not reported;
/// a baseline reports none; a work item that enters the set reports every mention it holds, since it is read from its
/// start. The shape case runs over the recorded fixtures and against the fake ADO, seeded alike
/// (<see cref="AdoWorkItemSample"/>); the others run against the fake. No case calls ADO.
/// </summary>
public sealed class AdoWorkItemMentionTests
{
    /// <summary>A fixed +01:00 zone, so that no test depends on the OS time zone database.</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    private static readonly SourceKey Key4620 = AdoWorkItemFeed.SourceOf(AdoSample.Organization, "Platform", 4620);
    private static readonly SourceKey Key4630 = AdoWorkItemFeed.SourceOf(AdoSample.Organization, "Billing", 4630);
    private static readonly SourceKey Key4640 = AdoWorkItemFeed.SourceOf(AdoSample.Organization, "Platform", 4640);
    private static readonly SourceKey Key4700 = AdoWorkItemFeed.SourceOf(AdoSample.Organization, "Platform", 4700);

    private static readonly ReportedMention AnnasMention = new(
        "comment/462001", "Anna Ferri", AdoWorkItemSample.At(8, 0), "The writer needs the new retry policy. @Dario Conti can you take it once PR 1301 is merged?");

    private static readonly ReportedMention MarcosMention = new(
        "comment/464001", "Marco Bianchi", AdoWorkItemSample.At(8, 50), "@Dario Conti the ADR is merged, please close the follow-up.");

    private static readonly ReportedMention LucasMention = new(
        "comment/462005", "Luca Moretti", AdoWorkItemSample.At(9, 0), "@Dario Conti the retry policy PR is up: PR 1510.");

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));

    public enum Mode
    {
        Recorded,
        Fake,
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<SourceKey, Watermark> Nothing => [];

    private static IReadOnlyCollection<ResolvedReference> NoReferences => [];

    private AdoWorkItemFeed Feed(HttpMessageHandler handler) =>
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
            return (recorded, () => recorded
                .Use("work-items-watched.json", "work-items-watched-grown.json")
                .Use("work-item-4620-comments.json", "work-item-4620-comments-grown.json"));
        }

        var ado = new FakeAdo();
        var (wi4620, _, _) = AdoWorkItemSample.Seed(ado);
        return (ado, () => AdoWorkItemSample.Grow(wi4620));
    }

    // ---- Shape case, recorded and against the fake ----

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task A_comment_whose_mentions_name_the_user_is_reported_with_its_id_author_time_and_text_and_the_name_as_plain_text_is_not(Mode mode)
    {
        var (handler, grow) = World(mode);
        var feed = Feed(handler);

        var first = await feed.PollAsync(Nothing, NoReferences, Ct);

        // 4620: Anna's HTML anchor names the user, the user's own reply does not count, Luca names Anna and a stranger.
        // 4630: Sara writes the user's name as plain text. 4640: Marco's markdown names the user by an upper-case id.
        Assert.Equal([AnnasMention], Mentions(first, Key4620));
        Assert.Empty(Mentions(first, Key4630));
        Assert.Equal([MarcosMention], Mentions(first, Key4640));

        // The earlier comments come again as context; only the new one is reported.
        grow();
        var grown = await feed.PollAsync(After(first), NoReferences, Ct);
        Assert.Equal([LucasMention], Mentions(grown, Key4620));
    }

    // ---- Against the fake ----

    [Fact]
    public async Task A_baseline_reports_no_mention_and_the_next_read_reports_only_those_written_after_it()
    {
        var ado = new FakeAdo();
        var (wi4620, _, _) = AdoWorkItemSample.Seed(ado);
        var feed = Feed(ado);

        var baseline = await feed.BaselineAsync(NoReferences, Ct);
        Assert.All(baseline.Sources, s => Assert.Empty(s.Excerpts));

        AdoWorkItemSample.Grow(wi4620);
        var next = await feed.PollAsync(After(baseline), NoReferences, Ct);

        Assert.Equal([LucasMention], Mentions(next, Key4620));
    }

    [Fact]
    public async Task The_users_own_comment_naming_the_user_and_a_mention_in_the_description_are_not_mentions()
    {
        var ado = new FakeAdo();
        ado.WorkItem(4700, "Platform", "Rotate the export keys", createdBy: AdoPerson.Luca, assignedTo: AdoPerson.Dario,
                description: $"<div>{FakeWorkItem.HtmlMention(AdoPerson.Dario)} owns the rotation.</div>")
            .Comment(AdoPerson.Dario, AdoWorkItemSample.At(8, 0), $"Note to self, @<{AdoPerson.Dario.Id}>: rotate before the audit.")
            .Comment(AdoPerson.Luca, AdoWorkItemSample.At(8, 5), $"@<{AdoPerson.Anna.Id}> can you check the vault?");

        var poll = await Feed(ado).PollAsync(Nothing, NoReferences, Ct);

        Assert.Single(poll.Sources.Single(s => s.Source == Key4700).Excerpts);
        Assert.Empty(Mentions(poll, Key4700));
    }

    [Fact]
    public async Task The_users_id_is_compared_ignoring_case()
    {
        // connectionData names the user in upper case; mentions[] lists ids in lower case.
        var user = AdoPerson.Dario with { Id = AdoPerson.Dario.Id.ToUpperInvariant() };
        var ado = new FakeAdo(user: user);
        ado.WorkItem(4700, "Platform", "Rotate the export keys", createdBy: AdoPerson.Luca, assignedTo: user)
            .Comment(AdoPerson.Luca, AdoWorkItemSample.At(8, 0), $"@<{AdoPerson.Dario.Id}> the keys are in the vault.");

        var poll = await Feed(ado).PollAsync(Nothing, NoReferences, Ct);

        Assert.Equal(["comment/470001"], Mentions(poll, Key4700).Select(m => m.CommentId));
    }

    [Fact]
    public async Task A_work_item_that_enters_the_set_after_the_baseline_reports_every_mention_it_holds_written_before_it_entered()
    {
        var ado = new FakeAdo();
        AdoWorkItemSample.Seed(ado);
        var item = ado.WorkItem(4700, "Platform", "Rotate the export keys", createdBy: AdoPerson.Luca, assignedTo: AdoPerson.Anna);
        item.Comment(AdoPerson.Luca, AdoWorkItemSample.At(8, 0), $"@<{AdoPerson.Dario.Id}> you will get this one after the audit.");
        var feed = Feed(ado);
        var since = After(await feed.BaselineAsync(NoReferences, Ct));

        item.AssignTo(AdoPerson.Dario, AdoWorkItemSample.At(12, 30));
        var poll = await feed.PollAsync(since, NoReferences, Ct);

        Assert.Equal(
            [new ReportedMention("comment/470001", "Luca Moretti", AdoWorkItemSample.At(8, 0), "@Dario Conti you will get this one after the audit.")],
            Mentions(poll, Key4700));
    }

    [Fact]
    public async Task Each_mention_of_a_discussion_sent_as_several_excerpts_is_reported_once()
    {
        var ado = new FakeAdo();
        var item = ado.WorkItem(4700, "Platform", "Rewrite the invoice engine", createdBy: AdoPerson.Luca, assignedTo: AdoPerson.Dario);
        for (var i = 0; i < 30; i++)
        {
            var text = i is 5 or 25 ? $"@<{AdoPerson.Dario.Id}> REMARK-{i:D2} " : $"REMARK-{i:D2} ";
            item.Comment(AdoPerson.Luca, AdoWorkItemSample.At(8, i), text + new string('r', 2000));
        }

        var poll = await Feed(ado).PollAsync(Nothing, NoReferences, Ct);

        Assert.True(poll.Sources.Single(s => s.Source == Key4700).Excerpts.Count >= 2);
        Assert.Equal(["comment/470006", "comment/470026"], Mentions(poll, Key4700).Select(m => m.CommentId));
    }
}
