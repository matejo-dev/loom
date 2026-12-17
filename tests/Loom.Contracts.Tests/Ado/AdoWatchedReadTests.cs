using System.Net;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Sources.Ado;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.Ado;

/// <summary>
/// The contract of the Azure DevOps tracker's watched reads: a PR by its
/// repository route, completed or abandoned; the watched work items in one batch of <c>System.State</c> and
/// <c>System.Rev</c> for up to 200 ids, then the revisions of each item that moved past its watermark, or on its first
/// read every revision changed after the source was written; a work item type's states with their category. The shape
/// cases run recorded and against the fake ADO; the recorded fixtures of these reads were written from Microsoft Learn's
/// documented shapes (see <see cref="RecordedAdo"/>). No case calls ADO.
/// </summary>
public sealed class AdoWatchedReadTests
{
    private static readonly DateTimeOffset Nov3 = new(2026, 11, 3, 9, 0, 0, TimeSpan.Zero);

    private static readonly string Pr1301 = Resolved.PrLocator("Billing", "billing-service", 1301);
    private static readonly string Item4512 = Resolved.WorkItemLocator("Platform", 4512);
    private static readonly string Item4513 = Resolved.WorkItemLocator("Platform", 4513);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));

    public enum Mode
    {
        Recorded,
        Fake,
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AdoWorkTracker Tracker(HttpMessageHandler handler, string? pat = FakeAdo.DefaultPat) =>
        new(new AdoPullRequestOptions(AdoSample.Organization, pat, TimeZoneInfo.Utc), () => new HttpClient(handler, disposeHandler: false), _time);

    /// <summary>
    /// The world of a shape case: PR 1301 active, and work item 4512, a bug created New on 2026-10-01, Active on 2026-11-02,
    /// Resolved and then Closed on 2026-11-04 (revisions 1 to 4); 4513 does not exist. Completing PR 1301 is the second
    /// value.
    /// </summary>
    private static (HttpMessageHandler Handler, Action Complete) World(Mode mode)
    {
        if (mode == Mode.Recorded)
        {
            var recorded = new RecordedAdo();
            return (recorded, () => recorded.Use("pull-request-1301.json", "pull-request-1301-completed.json"));
        }

        var ado = Seeded();
        return (ado, () => ado.PullRequestById(1301).Status = "completed");
    }

    private static FakeAdo Seeded()
    {
        var ado = new FakeAdo();
        AdoSample.Seed(ado);
        ado.WorkItem(4512, "Platform", "Split the export job", "Bug", "New", new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero))
            .MoveTo("Active", new DateTimeOffset(2026, 11, 2, 9, 0, 0, 500, TimeSpan.Zero))
            .MoveTo("Resolved", new DateTimeOffset(2026, 11, 4, 10, 0, 0, 120, TimeSpan.Zero))
            .MoveTo("Closed", new DateTimeOffset(2026, 11, 4, 11, 0, 0, TimeSpan.Zero));
        return ado;
    }

    private static WatchedItem Pr(string locator, Watermark? watermark = null) => new(ReferenceKind.PullRequest, locator, watermark, Nov3);

    private static WatchedItem WorkItem(string locator, Watermark? watermark = null, DateTimeOffset? since = null) =>
        new(ReferenceKind.WorkItem, locator, watermark, since ?? Nov3);

    private static ResolvedReference Export => Resolved.WorkItem(4512, "Split the export job").Resolved!;

    // ---- Shape cases, recorded and against the fake ----

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task A_pr_read_active_has_reached_nothing_and_read_completed_is_completed(Mode mode)
    {
        var (handler, complete) = World(mode);
        var tracker = Tracker(handler);

        var active = await tracker.ReadWatchedAsync([Pr(Pr1301)], Ct);
        complete();
        var completed = await tracker.ReadWatchedAsync([Pr(Pr1301)], Ct);

        Assert.Null(active.Failure);
        Assert.Equal((false, (string?)null), (Assert.Single(active.Items).Completed, active.Items[0].Blocked));
        Assert.Equal((true, (string?)null), (Assert.Single(completed.Items).Completed, completed.Items[0].Blocked));
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task The_first_read_of_a_work_item_takes_the_states_reached_after_its_source_was_written_and_the_revision_it_reached(Mode mode)
    {
        var (handler, _) = World(mode);

        var read = await Tracker(handler).ReadWatchedAsync([WorkItem(Item4512)], Ct);

        var item = Assert.Single(read.Items);
        Assert.Equal(["Resolved", "Closed"], item.Reached);
        Assert.Equal((false, (string?)null, (Watermark?)new Watermark("4")), (item.Completed, item.Blocked, item.Watermark));
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task The_first_read_of_a_work_item_that_has_not_moved_since_its_source_was_written_reached_its_state_now(Mode mode)
    {
        var (handler, _) = World(mode);

        var read = await Tracker(handler).ReadWatchedAsync([WorkItem(Item4512, since: new DateTimeOffset(2026, 11, 4, 11, 30, 0, TimeSpan.Zero))], Ct);

        Assert.Equal(["Closed"], Assert.Single(read.Items).Reached);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task A_work_item_the_organisation_does_not_have_blocks_its_steps_and_the_others_are_read_as_usual(Mode mode)
    {
        var (handler, _) = World(mode);

        var read = await Tracker(handler).ReadWatchedAsync([WorkItem(Item4512), WorkItem(Item4513)], Ct);

        Assert.Null(read.Failure);
        Assert.Equal(["Resolved", "Closed"], read.Items[0].Reached);
        Assert.Null(read.Items[0].Blocked);
        Assert.Contains("4513", read.Items[1].Blocked, StringComparison.Ordinal);
        Assert.Contains("not found", read.Items[1].Blocked, StringComparison.Ordinal);
        Assert.Empty(read.Items[1].Reached);
    }

    [Theory]
    [InlineData(Mode.Recorded)]
    [InlineData(Mode.Fake)]
    public async Task The_states_of_a_work_items_type_are_read_in_the_types_order_with_their_categories(Mode mode)
    {
        var (handler, _) = World(mode);

        var states = await Tracker(handler).StatesAsync(Export, Ct);

        Assert.Null(states.Failure);
        Assert.Equal(TypeStates.Bug, states.States);
    }

    // ---- Against the fake: later reads, cost and failures ----

    [Fact]
    public async Task A_later_read_takes_only_the_revisions_after_its_watermark_and_an_item_that_did_not_move_costs_no_revisions_call()
    {
        var ado = Seeded();
        ado.WorkItem(4600, "Platform", "Archive the old exports", "Task", "Active");
        ado.WorkItemById(4512).MoveTo("Active", _time.GetUtcNow()).MoveTo("Resolved", _time.GetUtcNow().AddMinutes(5));
        var tracker = Tracker(ado);

        var read = await tracker.ReadWatchedAsync(
            [WorkItem(Item4512, new Watermark("4")), WorkItem(Resolved.WorkItemLocator("Platform", 4600), new Watermark("1"))], Ct);

        Assert.Equal(["Active", "Resolved"], read.Items[0].Reached);
        Assert.Equal(new Watermark("6"), read.Items[0].Watermark);
        Assert.Equal((0, (Watermark?)new Watermark("1")), (read.Items[1].Reached.Count, read.Items[1].Watermark));
        Assert.Single(ado.RequestsTo("/workItems/4512/revisions"));
        Assert.Empty(ado.RequestsTo("/workItems/4600/revisions"));
    }

    [Fact]
    public async Task Revisions_beyond_one_answer_are_read_page_after_page_up_to_the_revision_the_batch_reported()
    {
        var ado = Seeded();
        var item = ado.WorkItemById(4512);
        for (var i = 0; i < 250; i++)
        {
            item.Touch(_time.GetUtcNow().AddMinutes(i));
        }

        item.MoveTo("Active", _time.GetUtcNow().AddHours(5));

        var read = await Tracker(ado).ReadWatchedAsync([WorkItem(Item4512, new Watermark("4"))], Ct);

        Assert.Equal("Active", Assert.Single(read.Items).Reached[^1]);
        Assert.Equal(new Watermark("255"), read.Items[0].Watermark);
        Assert.True(ado.RequestsTo("/workItems/4512/revisions").Count >= 2);
    }

    [Fact]
    public async Task Every_watched_work_item_is_read_in_batches_of_at_most_200_ids_and_every_pr_in_one_call_of_its_own()
    {
        var ado = Seeded();
        List<WatchedItem> items = [Pr(Pr1301), Pr(Resolved.PrLocator("Platform", "platform-docs", 1402))];
        for (var id = 5000; id < 5201; id++)
        {
            ado.WorkItem(id, "Platform", "Item " + id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            items.Add(WorkItem(Resolved.WorkItemLocator("Platform", id), new Watermark("1")));
        }

        var read = await Tracker(ado).ReadWatchedAsync(items, Ct);

        Assert.Equal(items.Count, read.Items.Count);
        Assert.Equal(2, ado.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("/_apis/wit/workitems", StringComparison.OrdinalIgnoreCase)));
        Assert.Single(ado.RequestsTo("/pullRequests/1301"));
        Assert.Single(ado.RequestsTo("/pullRequests/1402"));
        Assert.Empty(ado.RequestsTo("/revisions"));
    }

    [Theory]
    [InlineData("abandoned")]
    public async Task An_abandoned_pr_blocks_its_steps_with_the_reason_and_is_not_completed(string status)
    {
        var ado = Seeded();
        ado.PullRequestById(1301).Status = status;

        var item = Assert.Single((await Tracker(ado).ReadWatchedAsync([Pr(Pr1301)], Ct)).Items);

        Assert.False(item.Completed);
        Assert.Contains("1301", item.Blocked, StringComparison.Ordinal);
        Assert.Contains("abandoned", item.Blocked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pr_the_organisation_does_not_have_blocks_its_steps_and_is_no_failure()
    {
        var read = await Tracker(Seeded()).ReadWatchedAsync([Pr(Resolved.PrLocator("Billing", "billing-service", 9999))], Ct);

        Assert.Null(read.Failure);
        Assert.Contains("not found", Assert.Single(read.Items).Blocked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_pat_fails_the_whole_read_on_credentials_without_the_pat_in_the_detail()
    {
        var ado = Seeded();
        ado.Pat = "another-pat";

        var read = await Tracker(ado).ReadWatchedAsync([Pr(Pr1301), WorkItem(Item4512)], Ct);

        Assert.Empty(read.Items);
        Assert.Equal(SourceFailureKind.Credentials, read.Failure!.Kind);
        Assert.DoesNotContain(FakeAdo.DefaultPat, read.Failure.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_pat_the_read_fails_as_not_available_and_makes_no_call()
    {
        var ado = Seeded();

        var read = await Tracker(ado, pat: null).ReadWatchedAsync([Pr(Pr1301)], Ct);

        Assert.Equal(SourceFailureKind.NotAvailable, read.Failure!.Kind);
        Assert.Contains("AdoPat", read.Failure.Detail, StringComparison.Ordinal);
        Assert.Empty(ado.Requests);
    }

    [Fact]
    public async Task A_service_failing_twice_fails_the_whole_read_as_unreachable()
    {
        var ado = Seeded();
        ado.Fail("/_apis/wit/workitems", HttpStatusCode.ServiceUnavailable);

        var read = await Tracker(ado).ReadWatchedAsync([Pr(Pr1301), WorkItem(Item4512)], Ct);

        Assert.Empty(read.Items);
        Assert.Equal(SourceFailureKind.Unreachable, read.Failure!.Kind);
    }

    [Fact]
    public async Task The_states_of_a_work_item_that_is_not_found_cannot_be_asked()
    {
        var states = await Tracker(Seeded()).StatesAsync(Resolved.WorkItem(4513, "Gone").Resolved!, Ct);

        Assert.Empty(states.States);
        Assert.Contains("4513", states.Failure, StringComparison.Ordinal);
    }
}
