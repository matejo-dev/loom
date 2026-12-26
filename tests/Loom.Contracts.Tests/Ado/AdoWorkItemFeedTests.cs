using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Sources.Ado;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.Ado;

/// <summary>
/// The contract of the work item feed. The
/// shape cases run in two modes: over the recorded fixtures under <c>Ado/Fixtures</c>, hand-written in the shape of the
/// service's responses, and against the fake ADO the scenario tests use, seeded with the same work items
/// (<see cref="AdoWorkItemSample"/>), so that the fake cannot drift from the fixtures. The other cases, failures
/// included, run against the fake. No case calls ADO.
/// </summary>
public sealed class AdoWorkItemFeedTests
{
    /// <summary>A fixed +01:00 zone, so that no test depends on the OS time zone database.</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    private static readonly SourceKey Key4620 = AdoWorkItemFeed.SourceOf(AdoSample.Organization, "Platform", 4620);
    private static readonly SourceKey Key4630 = AdoWorkItemFeed.SourceOf(AdoSample.Organization, "Billing", 4630);
    private static readonly SourceKey Key4640 = AdoWorkItemFeed.SourceOf(AdoSample.Organization, "Platform", 4640);
    private static readonly SourceKey Key4650 = AdoWorkItemFeed.SourceOf(AdoSample.Organization, "Billing", 4650);

    /// <summary>The comments of work item 4620 as the transcript writes them: HTML made plain, mentions named, the deleted one left out.</summary>
    private static readonly string Comments4620 =
        "[2026-11-04 09:00 +01:00] Anna Ferri: The writer needs the new retry policy. @Dario Conti can you take it once PR 1301 is merged?\n"
        + "[2026-11-04 09:20 +01:00] Dario Conti: Yes, I will add the retry policy once PR 1301 is merged.\n"
        + $"[2026-11-04 09:30 +01:00] Luca Moretti: @Anna Ferri the reader is done. @<{AdoSample.StrangerId}> FYI.";

    private static readonly string Text4620 = "Description of the work item:\n" + AdoWorkItemSample.Description4620Text + "\n\n" + Comments4620;

    private static readonly string Text4630 =
        "[2026-11-04 09:40 +01:00] Sara Galli: Reproduced on the staging ledger.\nThe fix is in review; Dario, can you confirm the rounding rule?";

    private static readonly string Text4640 =
        "Description of the work item:\nPublish ADR-021 on the wiki once it is merged.\n\n"
        + "[2026-11-04 09:50 +01:00] Marco Bianchi: @Dario Conti the ADR is merged, please close the follow-up.\n"
        + "[2026-11-04 09:55 +01:00] Dario Conti: Thanks, closing it.";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));

    public enum Mode
    {
        Recorded,
        Fake,
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<SourceKey, Watermark> Nothing => [];

    private static IReadOnlyCollection<ResolvedReference> NoReferences => [];

    private AdoWorkItemFeed Feed(HttpMessageHandler handler, string? pat = FakeAdo.DefaultPat) =>
        new(new AdoPullRequestOptions(AdoSample.Organization, pat, Zone), () => new HttpClient(handler, disposeHandler: false), _time);

    private static IReadOnlyList<SourceExcerpt> Excerpts(FeedPoll poll, SourceKey source) =>
        [.. poll.Sources.Where(s => s.Source == source).SelectMany(s => s.Excerpts)];

    private static SourcePoll Read(FeedPoll poll, SourceKey source) => Assert.Single(poll.Sources, s => s.Source == source);

    /// <summary>The watermarks the core would hand the next poll: those before, replaced by those this poll returned.</summary>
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

    /// <summary>A work item of an organisation as its tracker resolves it, the reference a plan hands the feed.</summary>
    private static ResolvedReference WorkItem(string project, int id, string title, string tracker = "ado:example") =>
        new(tracker, ReferenceKind.WorkItem, Resolved.WorkItemLocator(project, id), "work item " + id.ToString(CultureInfo.InvariantCulture), title);

    /// <summary>The work item ids a request to read several by id asked for; none for any other request.</summary>
    private static IReadOnlyList<int> IdsAsked(FakeAdoRequest request)
    {
        if (!request.Uri.AbsolutePath.EndsWith("/_apis/wit/workitems", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var query = Uri.UnescapeDataString(request.Uri.Query);
        var at = query.IndexOf("ids=", StringComparison.Ordinal);
        if (at < 0)
        {
            return [];
        }

        var ids = query[(at + 4)..];
        var end = ids.IndexOf('&', StringComparison.Ordinal);
        return [.. (end < 0 ? ids : ids[..end]).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(i => int.Parse(i, CultureInfo.InvariantCulture))];
    }

    /// <summary>Whether a request reads work item <paramref name="id"/>: by id, alone or with others, or its comments.</summary>
    private static bool Reads(FakeAdoRequest request, int id) =>
        IdsAsked(request).Contains(id)
        || request.Uri.AbsolutePath.Contains("/workItems/" + id.ToString(CultureInfo.InvariantCulture) + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>The work item world of a shape case, in the mode asked: its handler, and how work item 4620 grows.</summary>
    private static (HttpMessageHandler Handler, Action Grow) World(Mode mode, bool paged = false)
    {
        if (mode == Mode.Recorded)
        {
            var recorded = new RecordedAdo();
            return (recorded, () => recorded
                .Use("work-items-watched.json", "work-items-watched-grown.json")
                .Use("work-item-4620-comments.json", "work-item-4620-comments-grown.json"));
        }

        var ado = new FakeAdo();
        if (paged)
        {
            ado.MaxCommentsPerPage = 1;
        }

        var (wi4620, _, _) = AdoWorkItemSample.Seed(ado);
        return (ado, () => AdoWorkItemSample.Grow(wi4620));
    }

    private static (FakeAdo Ado, FakeWorkItem Wi4620, FakeWorkItem Wi4630, FakeWorkItem Wi4640) Fake()
    {
        var ado = new FakeAdo();
        var (wi4620, wi4630, wi4640) = AdoWorkItemSample.Seed(ado);
        return (ado, wi4620, wi4630, wi4640);
    }

    // ---- The feed's name in plain words ----

    [Fact]
    public void A_notice_names_the_feed_azure_devops_work_items()
    {
        var feed = Feed(new FakeAdo());

        Assert.Equal(("ado-work-items", "Azure DevOps work items"), (feed.Name.Value, feed.DisplayName));
    }

    [Fact]
    public async Task Each_work_item_read_is_named_in_plain_words_by_its_id()
    {
        var (ado, _, _, _) = Fake();

        var poll = await Feed(ado).PollAsync(Nothing, NoReferences, Ct);

        Assert.Equal("Azure DevOps work item 4620", Read(poll, Key4620).DisplayName);
    }

    // ---- Shape cases, recorded and against the fake ----

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task Only_work_items_assigned_to_or_created_by_the_user_are_read_in_any_project_and_any_state(Mode mode)
    {
        var (handler, _) = World(mode);

        var poll = await Feed(handler).PollAsync(Nothing, NoReferences, Ct);

        Assert.Null(poll.Failure);
        Assert.Equal(
            [Key4630.Value, Key4620.Value, Key4640.Value],
            poll.Sources.Select(s => s.Source.Value).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(poll.Sources.SelectMany(s => s.Excerpts), e => e.Text.Contains("NOT-MINE", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task A_work_item_read_from_its_start_is_its_description_as_plain_text_then_its_comments_oldest_first_without_the_deleted_one(Mode mode)
    {
        var (handler, _) = World(mode);

        var excerpt = Assert.Single(Excerpts(await Feed(handler).PollAsync(Nothing, NoReferences, Ct), Key4620));

        // The HTML description and the HTML comment are made plain; a mention of someone the work item knows is written with
        // the name, one of a stranger as ADO stores it; the markdown comments are kept as written.
        Assert.Equal(Text4620, excerpt.Text);
        Assert.DoesNotContain("DELETED-COMMENT", excerpt.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task A_work_item_with_no_description_sends_its_comments_alone_each_html_block_ending_a_line(Mode mode)
    {
        var (handler, _) = World(mode);

        var excerpt = Assert.Single(Excerpts(await Feed(handler).PollAsync(Nothing, NoReferences, Ct), Key4630));

        Assert.Equal(Text4630, excerpt.Text);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task The_excerpt_is_a_work_item_dated_by_its_latest_comment_whose_context_names_the_item_its_type_state_project_and_the_users_part(Mode mode)
    {
        var (handler, _) = World(mode);

        var poll = await Feed(handler).PollAsync(Nothing, NoReferences, Ct);

        var assigned = Assert.Single(Excerpts(poll, Key4620));
        Assert.Equal(SourceKind.WorkItem, assigned.Kind);
        Assert.Equal(AdoWorkItemSample.At(8, 30), assigned.Timestamp);
        Assert.Equal("Work item 4620 'Split the export job' (Task, Active) in Platform, the user is the assignee", assigned.Context);
        var created = Assert.Single(Excerpts(poll, Key4630));
        Assert.Equal(AdoWorkItemSample.At(8, 40), created.Timestamp);
        Assert.Equal("Work item 4630 'Ledger totals off by one cent' (Bug, Active) in Billing, the user is the creator", created.Context);
        var closed = Assert.Single(Excerpts(poll, Key4640));
        Assert.Equal(AdoWorkItemSample.At(8, 55), closed.Timestamp);
        Assert.Equal("Work item 4640 'Publish the ledger ADR' (User Story, Closed) in Platform, the user is the creator", closed.Context);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task Each_excerpt_names_the_work_item_as_its_tracker_resolves_it_and_the_comments_the_user_wrote_in_it_as_written(Mode mode)
    {
        var (handler, _) = World(mode);

        var poll = await Feed(handler).PollAsync(Nothing, NoReferences, Ct);

        var assigned = Assert.Single(Excerpts(poll, Key4620));
        Assert.Equal(
            new ResolvedReference("ado:example", ReferenceKind.WorkItem, Resolved.WorkItemLocator("Platform", 4620), "work item 4620", "Split the export job"),
            assigned.Item);
        Assert.Equal(["Yes, I will add the retry policy once PR 1301 is merged."], assigned.UserComments);
        var closed = Assert.Single(Excerpts(poll, Key4640));
        Assert.Equal(
            new ResolvedReference("ado:example", ReferenceKind.WorkItem, Resolved.WorkItemLocator("Platform", 4640), "work item 4640", "Publish the ledger ADR"),
            closed.Item);
        Assert.Equal(["Thanks, closing it."], closed.UserComments);
        Assert.Empty(Assert.Single(Excerpts(poll, Key4630)).UserComments ?? []);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task Comments_are_read_page_after_page_while_a_continuation_token_is_given(Mode mode)
    {
        var (handler, _) = World(mode, paged: true);

        var poll = await Feed(handler).PollAsync(Nothing, NoReferences, Ct);

        Assert.Equal(Text4640, Assert.Single(Excerpts(poll, Key4640)).Text);
        Assert.Equal(Text4620, Assert.Single(Excerpts(poll, Key4620)).Text);
    }

    // On the comments: a full page of comments loom leaves out,
    // here with no text, adds nothing to the discussion, yet it is not the service ignoring the token: the next page is read.
    [Fact]
    public async Task A_full_page_of_comments_with_no_text_does_not_end_the_read_and_the_comment_on_the_next_page_is_read()
    {
        var ado = new FakeAdo { MaxCommentsPerPage = 2 };
        ado.WorkItem(4700, "Platform", "Rotate the export keys", assignedTo: AdoPerson.Dario)
            .Comment(AdoPerson.Luca, AdoWorkItemSample.At(8, 0), " ")
            .Comment(AdoPerson.Luca, AdoWorkItemSample.At(8, 1), " ")
            .Comment(AdoPerson.Anna, AdoWorkItemSample.At(8, 5), "NEXT-PAGE the keys are rotated.");

        var excerpt = Assert.Single(Excerpts(
            await Feed(ado).PollAsync(Nothing, NoReferences, Ct), AdoWorkItemFeed.SourceOf("example", "Platform", 4700)));

        Assert.Equal("[2026-11-04 09:05 +01:00] Anna Ferri: NEXT-PAGE the keys are rotated.", excerpt.Text);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task A_work_item_whose_revision_did_not_move_is_absent_and_its_comments_are_not_read_again(Mode mode)
    {
        var (handler, _) = World(mode);
        var feed = Feed(handler);
        var since = After(await feed.PollAsync(Nothing, NoReferences, Ct));
        var asked = Requests(handler).Count;

        var poll = await feed.PollAsync(since, NoReferences, Ct);

        Assert.Null(poll.Failure);
        Assert.Empty(poll.Sources);
        Assert.DoesNotContain(Requests(handler).Skip(asked), r => r.AbsolutePath.EndsWith("/comments", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task A_baseline_places_every_work_item_at_its_current_position_with_no_excerpt_and_only_what_follows_is_read(Mode mode)
    {
        var (handler, grow) = World(mode);
        var feed = Feed(handler);

        var baseline = await feed.BaselineAsync(NoReferences, Ct);

        Assert.Null(baseline.Failure);
        Assert.Equal([Key4630.Value, Key4620.Value, Key4640.Value], baseline.Sources.Select(s => s.Source.Value).Order(StringComparer.Ordinal));
        Assert.All(baseline.Sources, s =>
        {
            Assert.Empty(s.Excerpts);
            Assert.Null(s.Failure);
            Assert.NotNull(s.Watermark);
        });

        var since = After(baseline);
        Assert.Empty((await feed.PollAsync(since, NoReferences, Ct)).Sources);

        grow();
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, NoReferences, Ct), Key4620));
        Assert.DoesNotContain("Description of the work item", excerpt.Text, StringComparison.Ordinal);
        Assert.EndsWith("[2026-11-04 10:00 +01:00] Luca Moretti: @Dario Conti the retry policy PR is up: PR 1510.", excerpt.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task Only_comments_written_after_the_watermark_are_new_and_the_earlier_ones_come_before_them_as_context(Mode mode)
    {
        var (handler, grow) = World(mode);
        var feed = Feed(handler);
        var since = After(await feed.PollAsync(Nothing, NoReferences, Ct));

        grow();
        var poll = await feed.PollAsync(since, NoReferences, Ct);

        Assert.Equal([Key4620], poll.Sources.Select(s => s.Source));
        var excerpt = Assert.Single(Excerpts(poll, Key4620));
        Assert.Equal(Comments4620 + "\n[2026-11-04 10:00 +01:00] Luca Moretti: @Dario Conti the retry policy PR is up: PR 1510.", excerpt.Text);
        Assert.Equal(AdoWorkItemSample.At(9, 0), excerpt.Timestamp);
        Assert.NotEqual(since[Key4620], Read(poll, Key4620).Watermark);
    }

    // ---- Against the fake ----

    [Fact]
    public async Task The_set_is_asked_with_one_wiql_query_posted_at_the_organisations_level_and_every_other_request_is_a_read()
    {
        var (ado, _, _, _) = Fake();

        await Feed(ado).PollAsync(Nothing, NoReferences, Ct);

        var basic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + FakeAdo.DefaultPat));
        Assert.All(ado.Requests, r =>
        {
            Assert.Equal(basic, r.Authorization);
            Assert.Equal("Suppress", r.FedAuthRedirect);
            Assert.Equal("https", r.Uri.Scheme);
            Assert.Equal("dev.azure.com", r.Uri.Host);
        });
        var query = Assert.Single(ado.Requests, r => r.Method != HttpMethod.Get);
        Assert.Equal(HttpMethod.Post, query.Method);
        Assert.Equal("/example/_apis/wit/wiql", query.Uri.AbsolutePath);
        Assert.Contains("api-version=7.1", query.Uri.Query, StringComparison.Ordinal);
        using var body = JsonDocument.Parse(query.Body!);
        var wiql = System.Text.RegularExpressions.Regex.Replace(body.RootElement.GetProperty("query").GetString()!, @"\s+", " ");
        Assert.Contains("[System.AssignedTo] = @Me OR [System.CreatedBy] = @Me", wiql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("State", wiql, StringComparison.OrdinalIgnoreCase);
        Assert.All(ado.RequestsTo("/_apis/wit/workitems").Where(r => IdsAsked(r).Count > 0), r =>
            Assert.Contains("errorPolicy=omit", r.Uri.Query, StringComparison.OrdinalIgnoreCase));
        Assert.All(ado.Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/comments", StringComparison.OrdinalIgnoreCase)), r =>
        {
            Assert.Contains("api-version=7.1-preview", r.Uri.Query, StringComparison.Ordinal);
            Assert.Matches("(?i)^/example/(Platform|Billing)/_apis/wit/workItems/46[0-9]0/comments$", r.Uri.AbsolutePath);
        });
    }

    [Fact]
    public async Task Work_items_are_read_by_id_two_hundred_at_a_time_and_every_one_is_answered()
    {
        var ado = new FakeAdo();
        for (var id = 5000; id < 5201; id++)
        {
            ado.WorkItem(id, "Platform", $"Task {id}", assignedTo: AdoPerson.Dario);
        }

        var poll = await Feed(ado).PollAsync(Nothing, NoReferences, Ct);

        Assert.Null(poll.Failure);
        Assert.Equal(201, poll.Sources.Count(s => s.Watermark is not null && s.Failure is null));
        Assert.Equal([200, 1], ado.RequestsTo("/_apis/wit/workitems").Select(r => IdsAsked(r).Count).Where(n => n > 0).Order().Reverse());
    }

    [Fact]
    public async Task A_revision_that_changed_neither_the_description_nor_the_comments_moves_only_the_watermark()
    {
        var (ado, wi4620, _, _) = Fake();
        var feed = Feed(ado);
        var since = After(await feed.PollAsync(Nothing, NoReferences, Ct));

        wi4620.MoveTo("Resolved", AdoWorkItemSample.At(9, 0));
        var poll = await feed.PollAsync(since, NoReferences, Ct);

        var read = Read(poll, Key4620);
        Assert.Empty(read.Excerpts);
        Assert.Null(read.Failure);
        Assert.NotEqual(since[Key4620], read.Watermark);
        Assert.Empty((await feed.PollAsync(After(poll, since), NoReferences, Ct)).Sources);
    }

    [Fact]
    public async Task A_changed_description_is_sent_alone_once_dated_by_the_poll_and_an_unchanged_one_never_again()
    {
        var (ado, wi4620, _, _) = Fake();
        var feed = Feed(ado);
        var since = After(await feed.PollAsync(Nothing, NoReferences, Ct));

        wi4620.Describe("<div>Split the export job into three stages: read, transform, write.</div>", AdoWorkItemSample.At(9, 0));
        var changed = await feed.PollAsync(since, NoReferences, Ct);
        var excerpt = Assert.Single(Excerpts(changed, Key4620));
        since = After(changed, since);

        Assert.Equal("Description of the work item:\nSplit the export job into three stages: read, transform, write.", excerpt.Text);
        Assert.Equal("Work item 4620 'Split the export job' (Task, Active) in Platform, the user is the assignee", excerpt.Context);
        Assert.Equal(_time.GetUtcNow(), excerpt.Timestamp);
        Assert.Empty((await feed.PollAsync(since, NoReferences, Ct)).Sources);
    }

    [Fact]
    public async Task An_html_comment_is_made_plain_text_and_a_markdown_one_is_kept_as_written()
    {
        var ado = new FakeAdo();
        ado.WorkItem(4700, "Platform", "Rotate the export keys", assignedTo: AdoPerson.Dario)
            .Comment(
                AdoPerson.Luca,
                AdoWorkItemSample.At(8, 0),
                "<div>First line<br>second line</div><ol><li>one</li><li>two</li></ol>"
                + "<p>See <a href=\"https://example.com/runbook\">the runbook</a>, <code>retry()</code> &amp; &lt;b&gt; &quot;quoted&quot;.</p>",
                "html")
            .Comment(AdoPerson.Anna, AdoWorkItemSample.At(8, 5), "**Done**: see [the runbook](https://example.com/runbook) and `retry()`.");

        var excerpt = Assert.Single(Excerpts(
            await Feed(ado).PollAsync(Nothing, NoReferences, Ct), AdoWorkItemFeed.SourceOf("example", "Platform", 4700)));

        Assert.Equal(
            "[2026-11-04 09:00 +01:00] Luca Moretti: First line\nsecond line\n- one\n- two\nSee the runbook, retry() & <b> \"quoted\".\n"
            + "[2026-11-04 09:05 +01:00] Anna Ferri: **Done**: see [the runbook](https://example.com/runbook) and `retry()`.",
            excerpt.Text);
    }

    [Fact]
    public async Task A_markdown_description_is_sent_as_written()
    {
        var ado = new FakeAdo();
        ado.WorkItem(4700, "Platform", "Rotate the export keys", assignedTo: AdoPerson.Dario)
            .Describe($"## To do\r\n\r\n- rotate <key>\r\n- tell @<{AdoPerson.Anna.Id}>\r\n", AdoWorkItemSample.At(8, 0), "markdown");

        var excerpt = Assert.Single(Excerpts(
            await Feed(ado).PollAsync(Nothing, NoReferences, Ct), AdoWorkItemFeed.SourceOf("example", "Platform", 4700)));

        Assert.Equal("Description of the work item:\n## To do\n\n- rotate <key>\n- tell @Anna Ferri", excerpt.Text);
    }

    [Fact]
    public async Task A_markdown_description_keeps_its_first_line_s_indentation_and_is_sent_again_when_only_its_lines_change()
    {
        var ado = new FakeAdo();
        var item = ado.WorkItem(4700, "Platform", "Rotate the export keys", assignedTo: AdoPerson.Dario)
            .Describe("\n    loom status one", AdoWorkItemSample.At(8, 0), "markdown");
        var source = AdoWorkItemFeed.SourceOf("example", "Platform", 4700);
        var feed = Feed(ado);
        var first = await feed.PollAsync(Nothing, NoReferences, Ct);
        item.Describe("\n    loom status\n    one", AdoWorkItemSample.At(9, 0), "markdown");
        var changed = await feed.PollAsync(After(first), NoReferences, Ct);

        Assert.Equal("Description of the work item:\n    loom status one", Assert.Single(Excerpts(first, source)).Text);
        Assert.Equal("Description of the work item:\n    loom status\n    one", Assert.Single(Excerpts(changed, source)).Text);
    }

    [Fact]
    public async Task A_markdown_description_an_earlier_version_read_as_html_is_not_sent_again_until_it_changes()
    {
        var ado = new FakeAdo();
        var item = ado.WorkItem(4700, "Platform", "Rotate the export keys", assignedTo: AdoPerson.Dario)
            .Describe("- one\n- two", AdoWorkItemSample.At(8, 0), "markdown");
        var source = AdoWorkItemFeed.SourceOf("example", "Platform", 4700);
        var feed = Feed(ado);

        // The hash an earlier version kept: of the description with its white space run together.
        var before = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("- one - two"u8));
        Dictionary<SourceKey, Watermark> since = new()
        {
            [source] = new Watermark($$"""{"rev":{{item.Rev}},"descriptionHash":"{{before}}","latestComment":null,"left":false}"""),
        };
        item.Touch(AdoWorkItemSample.At(8, 30));
        var touched = await feed.PollAsync(since, NoReferences, Ct);
        var after = After(touched, since);
        item.Describe("- one\n- two\n- three", AdoWorkItemSample.At(9, 0), "markdown");
        var changed = await feed.PollAsync(after, NoReferences, Ct);

        Assert.Empty(Excerpts(touched, source));
        Assert.Equal("Description of the work item:\n- one\n- two\n- three", Assert.Single(Excerpts(changed, source)).Text);
    }

    [Fact]
    public async Task A_markdown_mention_of_a_person_the_work_item_knows_is_written_with_the_name_and_any_other_as_stored()
    {
        // Sara created it and never commented; the user is its assignee; Marco has nothing to do with it.
        var ado = new FakeAdo();
        ado.WorkItem(4700, "Platform", "Rotate the export keys", createdBy: AdoPerson.Sara, assignedTo: AdoPerson.Dario)
            .Comment(AdoPerson.Luca, AdoWorkItemSample.At(8, 0), $"@<{AdoPerson.Sara.Id}> and @<{AdoPerson.Dario.Id}> please agree on it; @<{AdoPerson.Marco.Id}> FYI.");

        var excerpt = Assert.Single(Excerpts(
            await Feed(ado).PollAsync(Nothing, NoReferences, Ct), AdoWorkItemFeed.SourceOf("example", "Platform", 4700)));

        Assert.Equal(
            $"[2026-11-04 09:00 +01:00] Luca Moretti: @Sara Galli and @Dario Conti please agree on it; @<{AdoPerson.Marco.Id}> FYI.",
            excerpt.Text);
    }

    [Fact]
    public async Task A_long_discussion_is_sent_as_several_excerpts_none_over_the_budget_the_description_only_in_the_first_and_no_comment_lost()
    {
        var ado = new FakeAdo();
        var item = ado.WorkItem(4700, "Platform", "Rewrite the invoice engine", assignedTo: AdoPerson.Dario, description: "<div>Rewrites the invoice engine.</div>");
        for (var i = 0; i < 40; i++)
        {
            item.Comment(AdoPerson.Luca, AdoWorkItemSample.At(8, i), $"REMARK-{i:D2} " + new string('r', 2000));
        }

        var budget = AdoWorkItemFeed.ExcerptTokenBudget * AdoWorkItemFeed.CharactersPerToken;
        var excerpts = Excerpts(await Feed(ado).PollAsync(Nothing, NoReferences, Ct), AdoWorkItemFeed.SourceOf("example", "Platform", 4700));

        Assert.True(excerpts.Count >= 3, $"expected several excerpts, got {excerpts.Count}");
        Assert.StartsWith("Description of the work item:\nRewrites the invoice engine.", excerpts[0].Text, StringComparison.Ordinal);
        Assert.Single(excerpts, e => e.Text.Contains("Description of the work item", StringComparison.Ordinal));
        Assert.All(excerpts, e => Assert.True(e.Text.Length <= budget, $"an excerpt of {e.Text.Length} characters"));
        var remarks = excerpts.SelectMany(e => System.Text.RegularExpressions.Regex.Matches(e.Text, @"REMARK-\d\d").Select(m => m.Value)).Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(Enumerable.Range(0, 40).Select(i => $"REMARK-{i:D2}"), remarks);
    }

    [Fact]
    public async Task A_work_item_assigned_to_the_user_after_the_baseline_is_read_from_its_start()
    {
        var (ado, _, _, _) = Fake();
        var item = ado.WorkItem(4700, "Platform", "Rotate the export keys", createdBy: AdoPerson.Luca, assignedTo: AdoPerson.Anna,
            description: "<div>Rotate the export keys before the audit.</div>");
        item.Comment(AdoPerson.Luca, AdoWorkItemSample.At(8, 0), "Anna, the audit is on the 20th.");
        var feed = Feed(ado);
        var since = After(await feed.BaselineAsync(NoReferences, Ct));

        item.AssignTo(AdoPerson.Dario, AdoWorkItemSample.At(12, 30));
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, NoReferences, Ct), AdoWorkItemFeed.SourceOf("example", "Platform", 4700)));

        Assert.Equal(
            "Description of the work item:\nRotate the export keys before the audit.\n\n[2026-11-04 09:00 +01:00] Luca Moretti: Anna, the audit is on the 20th.",
            excerpt.Text);
        Assert.Equal("Work item 4700 'Rotate the export keys' (Task, Active) in Platform, the user is the assignee", excerpt.Context);
    }

    [Fact]
    public async Task A_work_item_reassigned_away_from_the_user_is_read_once_more_then_never_again()
    {
        var (ado, wi4620, _, _) = Fake();
        var feed = Feed(ado);
        var since = After(await feed.PollAsync(Nothing, NoReferences, Ct));

        // Follow-ups are often written when a work item is handed over.
        wi4620.AssignTo(AdoPerson.Anna, AdoWorkItemSample.At(12, 10))
            .Comment(AdoPerson.Anna, AdoWorkItemSample.At(12, 15), "Taking it over. Dario, please send me the retry notes.");
        var last = await feed.PollAsync(since, NoReferences, Ct);
        since = After(last, since);

        Assert.Contains("Dario, please send me the retry notes.", Assert.Single(Excerpts(last, Key4620)).Text, StringComparison.Ordinal);
        var asked = ado.Requests.Count;
        wi4620.Comment(AdoPerson.Anna, AdoWorkItemSample.At(12, 40), "AFTER-THE-LAST-READ one more thing.");
        var after = await feed.PollAsync(since, NoReferences, Ct);

        Assert.DoesNotContain(after.Sources, s => s.Source == Key4620);
        Assert.DoesNotContain(ado.Requests.Skip(asked), r => Reads(r, 4620));
    }

    [Fact]
    public async Task A_work_item_back_in_the_set_is_read_from_where_its_last_read_stopped()
    {
        var (ado, wi4620, _, _) = Fake();
        var feed = Feed(ado);
        var since = After(await feed.PollAsync(Nothing, NoReferences, Ct));
        wi4620.AssignTo(AdoPerson.Anna, AdoWorkItemSample.At(12, 10));
        since = After(await feed.PollAsync(since, NoReferences, Ct), since);
        since = After(await feed.PollAsync(since, NoReferences, Ct), since);

        wi4620.Comment(AdoPerson.Anna, AdoWorkItemSample.At(12, 20), "WHILE-AWAY the reader needs a second look.");
        wi4620.AssignTo(AdoPerson.Dario, AdoWorkItemSample.At(12, 30));
        var excerpt = Assert.Single(Excerpts(await feed.PollAsync(since, NoReferences, Ct), Key4620));

        Assert.EndsWith("[2026-11-04 13:20 +01:00] Anna Ferri: WHILE-AWAY the reader needs a second look.", excerpt.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Description of the work item", excerpt.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_work_item_that_left_the_set_and_is_gone_is_closed_with_no_excerpt_and_no_failure()
    {
        var (ado, wi4620, _, _) = Fake();
        var feed = Feed(ado);
        var since = After(await feed.PollAsync(Nothing, NoReferences, Ct));

        wi4620.AssignTo(AdoPerson.Anna, AdoWorkItemSample.At(12, 10));
        ado.DeleteWorkItem(4620);
        var last = await feed.PollAsync(since, NoReferences, Ct);
        var read = Read(last, Key4620);
        since = After(last, since);

        Assert.Null(last.Failure);
        Assert.Null(read.Failure);
        Assert.Empty(read.Excerpts);
        Assert.NotNull(read.Watermark);
        var asked = ado.Requests.Count;
        Assert.Empty((await feed.PollAsync(since, NoReferences, Ct)).Sources);
        Assert.DoesNotContain(ado.Requests.Skip(asked), r => Reads(r, 4620));
    }

    // ---- The references of open plans ----

    [Fact]
    public async Task A_work_item_an_open_plan_references_is_read_though_it_is_not_the_users_and_only_this_organisations_work_items_count()
    {
        var (ado, _, _, _) = Fake();
        ado.WorkItem(4651, "Platform", "Same number in another organisation", assignedTo: AdoPerson.Anna, description: "<div>OTHER-ORGANISATION</div>");
        ado.WorkItem(4652, "Billing", "A work item whose number a PR shares", assignedTo: AdoPerson.Anna, description: "<div>A-PR-NUMBER</div>");
        ResolvedReference[] references =
        [
            WorkItem("Billing", 4650, "Tune the pricing cache"),
            WorkItem("Platform", 4651, "Same number in another organisation", tracker: "ado:contoso"),
            new("ado:example", ReferenceKind.PullRequest, Resolved.PrLocator("Billing", "billing-service", 4652), "PR 4652", "A PR"),
            new("github:example-gh", ReferenceKind.WorkItem, """{"owner":"example-gh","repository":"planning","number":4653}""", "example-gh/planning#4653", "An issue"),
        ];

        var poll = await Feed(ado).PollAsync(Nothing, references, Ct);

        var excerpt = Assert.Single(Excerpts(poll, Key4650));
        Assert.Equal("Description of the work item:\nNOT-MINE tune the cache.", excerpt.Text);
        Assert.Equal("Work item 4650 'Tune the pricing cache' (Task, Active) in Billing, a plan of the user references it", excerpt.Context);
        Assert.Equal([Key4630.Value, Key4650.Value, Key4620.Value, Key4640.Value], poll.Sources.Select(s => s.Source.Value).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(ado.Requests, r => Reads(r, 4651) || Reads(r, 4652));
    }

    [Fact]
    public async Task A_work_item_no_longer_referenced_by_an_open_plan_is_read_once_more_then_never_again()
    {
        var (ado, _, _, _) = Fake();
        var item = ado.WorkItemById(4650);
        ResolvedReference[] referenced = [WorkItem("Billing", 4650, "Tune the pricing cache")];
        var feed = Feed(ado);
        var since = After(await feed.PollAsync(Nothing, referenced, Ct));

        item.Comment(AdoPerson.Anna, AdoWorkItemSample.At(12, 10), "LAST-WORDS the cache is tuned.");
        var last = await feed.PollAsync(since, NoReferences, Ct);
        since = After(last, since);
        Assert.Contains("LAST-WORDS", Assert.Single(Excerpts(last, Key4650)).Text, StringComparison.Ordinal);

        var asked = ado.Requests.Count;
        item.Comment(AdoPerson.Anna, AdoWorkItemSample.At(12, 40), "AFTER-THE-LAST-READ one more thing.");
        Assert.DoesNotContain((await feed.PollAsync(since, NoReferences, Ct)).Sources, s => s.Source == Key4650);
        Assert.DoesNotContain(ado.Requests.Skip(asked), r => Reads(r, 4650));
    }

    [Fact]
    public async Task A_baseline_places_the_work_items_open_plans_reference_too()
    {
        var (ado, _, _, _) = Fake();
        ResolvedReference[] referenced = [WorkItem("Billing", 4650, "Tune the pricing cache")];
        var feed = Feed(ado);

        var baseline = await feed.BaselineAsync(referenced, Ct);

        var read = Read(baseline, Key4650);
        Assert.Empty(read.Excerpts);
        Assert.NotNull(read.Watermark);
        Assert.Empty((await feed.PollAsync(After(baseline), referenced, Ct)).Sources);
    }

    // ---- A baseline that cannot read a work item, or the set ----

    [Fact]
    public async Task A_work_item_missing_at_the_baseline_is_placed_at_the_baseline_time_then_its_later_comments_are_read_and_its_description_only_once_it_changes()
    {
        var (ado, _, _, _) = Fake();
        ResolvedReference[] referenced = [WorkItem("Platform", 4700, "Rotate the export keys")];
        var feed = Feed(ado);

        var baseline = await feed.BaselineAsync(referenced, Ct);
        var placed = Read(baseline, AdoWorkItemFeed.SourceOf("example", "Platform", 4700));
        Assert.Null(baseline.Failure);
        Assert.Null(placed.Failure);
        Assert.Empty(placed.Excerpts);
        Assert.NotNull(placed.Watermark);
        var since = After(baseline);

        // Readable again (permissions granted); the baseline ran at 12:00.
        var item = ado.WorkItem(4700, "Platform", "Rotate the export keys", createdBy: AdoPerson.Luca, assignedTo: AdoPerson.Anna,
            description: "<div>OLD-DESCRIPTION rotate the keys.</div>");
        item.Comment(AdoPerson.Luca, AdoWorkItemSample.At(11, 0), "BEFORE-THE-BASELINE the audit is on the 20th.")
            .Comment(AdoPerson.Luca, AdoWorkItemSample.At(12, 30), "AFTER-THE-BASELINE the keys are in the vault.");
        var first = await feed.PollAsync(since, referenced, Ct);
        since = After(first, since);

        // The earlier comment may come before it as context; the description, unknown at the baseline, is recorded unsent.
        var later = Assert.Single(Excerpts(first, AdoWorkItemFeed.SourceOf("example", "Platform", 4700))).Text;
        Assert.EndsWith("[2026-11-04 13:30 +01:00] Luca Moretti: AFTER-THE-BASELINE the keys are in the vault.", later, StringComparison.Ordinal);
        Assert.DoesNotContain("OLD-DESCRIPTION", later, StringComparison.Ordinal);
        item.Describe("<div>NEW-DESCRIPTION rotate the keys every quarter.</div>", AdoWorkItemSample.At(13, 0));
        var changed = Assert.Single(Excerpts(await feed.PollAsync(since, referenced, Ct), AdoWorkItemFeed.SourceOf("example", "Platform", 4700)));
        Assert.Equal("Description of the work item:\nNEW-DESCRIPTION rotate the keys every quarter.", changed.Text);
    }

    [Theory]
    [InlineData("/_apis/connectionData")]
    [InlineData("/_apis/wit/wiql")]
    [InlineData("/_apis/wit/workitems")]
    public async Task A_baseline_that_cannot_know_or_read_the_set_fails_whole_and_places_none(string path)
    {
        var (ado, _, _, _) = Fake();
        ado.Fail(path, HttpStatusCode.InternalServerError);

        var baseline = await Feed(ado).BaselineAsync(NoReferences, Ct);

        Assert.Empty(baseline.Sources);
        Assert.Equal(SourceFailureKind.Unreachable, baseline.Failure?.Kind);
    }

    // ---- Failures, against the fake ----

    [Fact]
    public async Task Without_a_pat_every_read_is_not_available_and_ado_is_never_called()
    {
        var (ado, _, _, _) = Fake();
        var feed = Feed(ado, pat: null);

        var poll = await feed.PollAsync(Nothing, NoReferences, Ct);
        var baseline = await feed.BaselineAsync(NoReferences, Ct);

        Assert.Equal(SourceFailureKind.NotAvailable, poll.Failure?.Kind);
        Assert.Equal(SourceFailureKind.NotAvailable, baseline.Failure?.Kind);
        Assert.Contains("AdoPat", poll.Failure!.Detail, StringComparison.Ordinal);
        Assert.Empty(ado.Requests);
    }

    [Theory]
    [InlineData("/_apis/connectionData")]
    [InlineData("/_apis/wit/wiql")]
    [InlineData("/_apis/wit/workitems")]
    public async Task A_poll_that_cannot_know_or_read_the_set_fails_the_whole_feed(string path)
    {
        var (ado, _, _, _) = Fake();
        ado.Fail(path, HttpStatusCode.ServiceUnavailable);

        var poll = await Feed(ado).PollAsync(Nothing, NoReferences, Ct);

        Assert.Empty(poll.Sources);
        Assert.Equal(SourceFailureKind.Unreachable, poll.Failure?.Kind);
    }

    [Fact]
    public async Task A_query_the_service_cannot_read_is_format_not_understood_since_the_query_is_loom_own()
    {
        var (ado, _, _, _) = Fake();
        ado.Respond("/_apis/wit/wiql", int.MaxValue, () => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                """{"$id":"1","innerException":null,"message":"TF51005: The query references a field that does not exist.","typeName":"Microsoft.TeamFoundation.WorkItemTracking.Server.Common.QueryException","typeKey":"QueryException","errorCode":0,"eventId":3000}""",
                Encoding.UTF8,
                "application/json"),
        });

        var poll = await Feed(ado).PollAsync(Nothing, NoReferences, Ct);

        Assert.Empty(poll.Sources);
        Assert.Equal(SourceFailureKind.FormatNotUnderstood, poll.Failure?.Kind);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_query_refused_fails_the_whole_feed_on_credentials_without_the_pat_in_the_detail(HttpStatusCode status)
    {
        var (ado, _, _, _) = Fake();
        ado.Fail("/_apis/wit/wiql", status);

        var poll = await Feed(ado).PollAsync(Nothing, NoReferences, Ct);

        Assert.Empty(poll.Sources);
        Assert.Equal(SourceFailureKind.Credentials, poll.Failure?.Kind);
        Assert.DoesNotContain(FakeAdo.DefaultPat, poll.Failure!.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sign_in_page_instead_of_json_is_a_credentials_failure()
    {
        var (ado, _, _, _) = Fake();
        ado.Respond("/_apis/wit/wiql", int.MaxValue, () => new HttpResponseMessage(HttpStatusCode.NonAuthoritativeInformation)
        {
            Content = new StringContent("<html><head><title>Azure DevOps Services | Sign In</title></head></html>", Encoding.UTF8, "text/html"),
        });

        var poll = await Feed(ado).PollAsync(Nothing, NoReferences, Ct);

        Assert.Equal(SourceFailureKind.Credentials, poll.Failure?.Kind);
    }

    [Fact]
    public async Task A_wrong_pat_fails_the_whole_feed_on_credentials()
    {
        var (ado, _, _, _) = Fake();

        var poll = await Feed(ado, pat: "a-wrong-pat-1111111111111111111111111111111111111111").PollAsync(Nothing, NoReferences, Ct);

        Assert.Equal(SourceFailureKind.Credentials, poll.Failure?.Kind);
        Assert.DoesNotContain("a-wrong-pat", poll.Failure!.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, SourceFailureKind.Unreachable)]
    [InlineData(HttpStatusCode.Forbidden, SourceFailureKind.Credentials)]
    public async Task One_work_item_whose_comments_cannot_be_read_fails_alone_and_the_others_are_read(HttpStatusCode status, SourceFailureKind kind)
    {
        var (ado, _, _, _) = Fake();
        ado.Fail("/workItems/4620/comments", status);

        var poll = await Feed(ado).PollAsync(Nothing, NoReferences, Ct);

        Assert.Null(poll.Failure);
        var failed = Read(poll, Key4620);
        Assert.Equal(kind, failed.Failure?.Kind);
        Assert.Null(failed.Watermark);
        Assert.Single(Excerpts(poll, Key4630));
        Assert.Single(Excerpts(poll, Key4640));
    }

    private static IReadOnlyList<Uri> Requests(HttpMessageHandler handler) =>
        handler switch
        {
            RecordedAdo recorded => recorded.Requests,
            FakeAdo fake => [.. fake.Requests.Select(r => r.Uri)],
            _ => throw new ArgumentException("an unknown handler", nameof(handler)),
        };

    [Fact]
    public void The_web_page_of_a_work_item_this_feed_reports_is_its_azure_devops_page_and_a_key_it_did_not_write_has_none()
    {
        var feed = Feed(new FakeAdo());

        Assert.Equal("https://dev.azure.com/example/Billing/_workitems/edit/4630", feed.WebUrl(Key4630));
        Assert.Equal(
            "https://dev.azure.com/example/Architecture%20Board/_workitems/edit/4700",
            feed.WebUrl(AdoWorkItemFeed.SourceOf(AdoSample.Organization, "Architecture Board", 4700)));
        Assert.Null(feed.WebUrl(AdoWorkItemFeed.SourceOf("other", "Billing", 4630)));
        Assert.Null(feed.WebUrl(AdoPullRequestFeed.SourceOf(AdoSample.Organization, "Billing", "billing-service", 1301)));
        Assert.Null(feed.WebUrl(feed.Name));
    }

    [Fact]
    public void The_folder_of_a_work_item_this_feed_reports_is_its_project_and_a_key_it_did_not_write_has_none()
    {
        var feed = Feed(new FakeAdo());

        Assert.Equal("Billing", feed.Folder(Key4630, string.Empty));
        Assert.Equal("Architecture Board", feed.Folder(AdoWorkItemFeed.SourceOf(AdoSample.Organization, "Architecture Board", 4700), string.Empty));
        Assert.Null(feed.Folder(AdoWorkItemFeed.SourceOf("other", "Billing", 4630), string.Empty));
        Assert.Null(feed.Folder(AdoPullRequestFeed.SourceOf(AdoSample.Organization, "Billing", "billing-service", 1301), string.Empty));
        Assert.Null(feed.Folder(feed.Name, string.Empty));
    }
}
