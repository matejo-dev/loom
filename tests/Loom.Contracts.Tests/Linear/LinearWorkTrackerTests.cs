using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Sources.Linear;

namespace Loom.Contracts.Tests.Linear;

/// <summary>
/// The Linear tracker's own rules, written once over the port both
/// routes answer, faked at the level of its meaning: the forms it claims (a team key of the workspace and a number, or an
/// issue URL of the workspace), what a resolved issue carries, a team's states with their categories, and the watched read
/// from an issue's state history, with what blocks a step. Which route answers is the routes' contract, not this class's.
/// </summary>
public sealed class LinearWorkTrackerTests
{
    private const string TeamAbc = "7a1b2c3d-0000-4000-8000-00000000a001";
    private const string TeamOps = "7a1b2c3d-0000-4000-8000-00000000a002";
    private const string Uuid12 = "5e6f7a8b-0000-4000-8000-000000000012";
    private const string Uuid14 = "5e6f7a8b-0000-4000-8000-000000000014";
    private const string Uuid99 = "5e6f7a8b-0000-4000-8000-000000000099";
    private const string Locator12 = """{"uuid":"5e6f7a8b-0000-4000-8000-000000000012"}""";
    private const string Url12 = "https://linear.example.com/example/issue/ABC-12/split-the-export-job";

    private static readonly ProviderCall Run = new("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, "claude-haiku-5-5", 21, 13900, 5100, 71, 0.006);

    // When the source the plan came from was written: 2 December, 12:00 UTC.
    private static readonly DateTimeOffset Since = At(2, 12, 0);

    private readonly FakeLinearAsker _linear = new FakeLinearAsker()
        .HasTeam(TeamAbc, "ABC", "Platform")
        .HasTeam(TeamOps, "OPS", "Operations")
        .Has(Export("In Review", "started"), ExportHistory)
        .HasStates(
            TeamAbc,
            new("9c0d1e2f-0000-4000-8000-000000000051", "In Review", "started"),
            new("9c0d1e2f-0000-4000-8000-000000000052", "Todo", "unstarted"),
            new("9c0d1e2f-0000-4000-8000-000000000053", "Canceled", "canceled"),
            new("9c0d1e2f-0000-4000-8000-000000000054", "Done", "completed"),
            new("9c0d1e2f-0000-4000-8000-000000000055", "Duplicate", "duplicate"),
            new("9c0d1e2f-0000-4000-8000-000000000056", "Backlog", "backlog"),
            new("9c0d1e2f-0000-4000-8000-000000000057", "In Progress", "started"),
            new("9c0d1e2f-0000-4000-8000-000000000058", "Triage", "triage"));

    private static readonly LinearHistoryEntry[] ExportHistory =
    [
        new("Backlog", "backlog", At(1, 9, 0)),
        new("Todo", "unstarted", At(2, 9, 0)),
        new("In Progress", "started", At(3, 10, 0)),
        new("In Review", "started", At(4, 15, 30)),
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset At(int day, int hour, int minute) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    private static LinearIssue Export(string state, string type, DateTimeOffset? archivedAt = null, string identifier = "ABC-12", string team = TeamAbc) =>
        new(Uuid12, identifier, "Split the export job", Url12, team, state, type, archivedAt);

    private LinearWorkTracker Tracker(params string[] keys)
    {
        var tracker = new LinearWorkTracker("example", _linear);
        if (keys.Length > 0)
        {
            tracker.UseTeamKeys(keys);
        }

        return tracker;
    }

    private LinearWorkTracker Keyed() => Tracker("ABC", "OPS");

    private static WatchedItem Item(string uuid, Watermark? watermark = null) =>
        new(ReferenceKind.WorkItem, $$"""{"uuid":"{{uuid}}"}""", watermark, Since);

    private static async Task<WatchedItemState> ReadAsync(LinearWorkTracker tracker, Watermark? watermark = null)
    {
        var read = await tracker.ReadWatchedAsync([Item(Uuid12, watermark)], Ct);
        Assert.Null(read.Failure);
        return Assert.Single(read.Items);
    }

    // ---- The tracker ----

    [Fact]
    public void The_tracker_is_linear_and_the_workspace_in_its_id_and_its_words_and_tracks_no_repository()
    {
        var tracker = Tracker();

        Assert.Equal(("linear:example", "Linear (example)"), (tracker.Id, tracker.DisplayName));
        Assert.False(tracker.Tracks("https://github.com/example-gh/planning"));
        Assert.False(tracker.Tracks("https://dev.azure.com/example/Platform/_git/orders"));
        Assert.False(tracker.Tracks("https://linear.app/example"));
    }

    // ---- What it claims ----

    [Fact]
    public void Before_any_team_key_is_handed_to_it_no_bare_key_is_claimed()
    {
        Assert.Null(Tracker().Claim("ABC-12", null));
    }

    [Theory]
    [InlineData("ABC-12")]
    [InlineData("see ABC-12.")]
    [InlineData("(OPS-7)")]
    [InlineData("Fix ABC-12: split the job")]
    [InlineData("ABC-12 and again ABC-12")]
    [InlineData("ABC-1200")]
    public void A_team_key_of_the_workspace_and_a_positive_number_is_claimed_anywhere(string text)
    {
        Assert.NotNull(Keyed().Claim(text, null));
    }

    // ISO-9001 and COVID-19 are never issues; case matters, as Linear writes keys in upper case; nothing glued before the
    // key; a number with a leading zero is no identifier; two different issues in one text are not claimed, as GitHub's.
    [Theory]
    [InlineData("ISO-9001")]
    [InlineData("COVID-19")]
    [InlineData("abc-12")]
    [InlineData("Abc-12")]
    [InlineData("XABC-12")]
    [InlineData("1ABC-12")]
    [InlineData("-ABC-12")]
    [InlineData("/ABC-12")]
    [InlineData("ABC-0")]
    [InlineData("ABC-012")]
    [InlineData("ABC-")]
    [InlineData("ABC 12")]
    [InlineData("ABC-12 and ABC-13")]
    [InlineData("AB#12")]
    public void Anything_else_is_not_claimed(string text)
    {
        Assert.Null(Keyed().Claim(text, null));
    }

    [Fact]
    public void The_claim_is_the_same_wherever_the_text_was_written_and_however_the_issue_is_named()
    {
        var tracker = Keyed();
        var bare = tracker.Claim("ABC-12", null);

        Assert.Equal(bare, tracker.Claim("see ABC-12.", null));
        Assert.Equal(bare, tracker.Claim("ABC-12", new GitOrigin("https://github.com/example-gh/planning", "main")));
        Assert.Equal(bare, tracker.Claim("ABC-12", new GitOrigin("https://dev.azure.com/example/Platform/_git/orders", null)));
        Assert.Equal(bare, tracker.Claim("https://linear.app/example/issue/ABC-12/split-the-export-job", null));
    }

    [Theory]
    [InlineData("https://linear.app/example/issue/ABC-12/split-the-export-job")]
    [InlineData("https://linear.app/example/issue/ABC-12")]
    [InlineData("https://linear.app/Example/issue/ABC-12/split-the-export-job?view=all#comment-1")]
    [InlineData("see https://linear.app/example/issue/ABC-12/split-the-export-job, please")]
    public void An_issue_url_of_the_workspace_is_claimed_even_before_any_team_key_is_handed(string text)
    {
        Assert.Equal(Keyed().Claim("ABC-12", null), Tracker().Claim(text, null));
        Assert.NotNull(Tracker().Claim(text, null));
    }

    [Theory]
    [InlineData("https://linear.app/other/issue/ABC-12/split-the-export-job")]
    [InlineData("https://linear.app/example/project/export-0a1b2c")]
    [InlineData("https://example.com/example/issue/ABC-12")]
    public void A_url_of_another_workspace_or_not_an_issue_is_not_claimed(string text)
    {
        Assert.Null(Keyed().Claim(text, null));
    }

    [Fact]
    public void Keys_handed_again_replace_the_earlier_ones()
    {
        var tracker = Keyed();

        tracker.UseTeamKeys(["OPS"]);

        Assert.Null(tracker.Claim("ABC-12", null));
        Assert.NotNull(tracker.Claim("OPS-7", null));
    }

    // ---- The team keys ----

    [Fact]
    public async Task The_team_keys_read_are_the_workspace_s_team_keys_with_the_calls_they_cost()
    {
        _linear.CallsPerAnswer = [Run];

        var read = await Tracker().ReadTeamKeysAsync(Ct);

        Assert.Null(read.Failure);
        Assert.Equal(["ABC", "OPS"], read.Keys);
        Assert.Equal([Run], read.Calls);
    }

    [Fact]
    public async Task A_team_keys_read_that_fails_answers_why_with_no_key_and_the_calls_it_cost()
    {
        _linear.CallsPerAnswer = [Run];
        _linear.Failing = new SourceFailure(SourceFailureKind.Unreachable, "Claude Code timed out");

        var read = await Tracker().ReadTeamKeysAsync(Ct);

        Assert.Equal((SourceFailureKind.Unreachable, "Claude Code timed out"), (read.Failure?.Kind, read.Failure?.Detail));
        Assert.Empty(read.Keys);
        Assert.Equal([Run], read.Calls);
    }

    // ---- A resolved issue ----

    // The locator is the uuid alone, so that the same issue keeps one locator when it moves to another
    // team; its page is built from the workspace and the display form.
    [Fact]
    public async Task An_issue_found_is_a_work_item_of_the_tracker_located_by_its_uuid_shown_by_its_identifier_with_its_title()
    {
        _linear.CallsPerAnswer = [Run];
        var tracker = Keyed();

        var lookup = await tracker.LookUpAsync(tracker.Claim("ABC-12", null)!, Ct);

        Assert.Null(lookup.Failure);
        Assert.Equal(new ResolvedReference("linear:example", ReferenceKind.WorkItem, Locator12, "ABC-12", "Split the export job"), Assert.Single(lookup.Found));
        Assert.Equal([Run], lookup.Calls);
        Assert.Equal(["issue ABC-12"], _linear.Asked);
    }

    [Fact]
    public async Task An_issue_that_moved_team_is_shown_by_the_identifier_linear_returns_and_keeps_its_locator()
    {
        _linear.Has(Export("In Review", "started", identifier: "OPS-3", team: TeamOps)).Names("ABC-12", Uuid12);
        var tracker = Keyed();

        var found = Assert.Single((await tracker.LookUpAsync(tracker.Claim("ABC-12", null)!, Ct)).Found);

        Assert.Equal((Locator12, "OPS-3"), (found.Locator, found.Display));
    }

    [Fact]
    public async Task An_issue_url_is_looked_up_by_its_identifier()
    {
        var tracker = Keyed();

        var found = Assert.Single((await tracker.LookUpAsync(tracker.Claim("https://linear.app/example/issue/ABC-12/split", null)!, Ct)).Found);

        Assert.Equal("ABC-12", found.Display);
    }

    [Fact]
    public async Task An_identifier_linear_does_not_have_finds_nothing_and_is_no_failure()
    {
        var tracker = Keyed();

        var lookup = await tracker.LookUpAsync(tracker.Claim("ABC-99", null)!, Ct);

        Assert.Equal((0, (string?)null), (lookup.Found.Count, lookup.Failure));
    }

    [Fact]
    public async Task A_lookup_linear_cannot_answer_could_not_ask_with_its_detail_and_the_calls_it_cost()
    {
        _linear.CallsPerAnswer = [Run];
        _linear.Failing = new SourceFailure(SourceFailureKind.NotReadOnly, "Claude Code offered tools that are not reads: save_issue");
        var tracker = Keyed();

        var lookup = await tracker.LookUpAsync(tracker.Claim("ABC-12", null)!, Ct);

        Assert.Empty(lookup.Found);
        Assert.Contains("save_issue", lookup.Failure, StringComparison.Ordinal);
        Assert.Equal([Run], lookup.Calls);
    }

    [Fact]
    public void An_issue_s_page_is_the_workspace_s_issue_page_of_its_identifier()
    {
        var reference = new ResolvedReference("linear:example", ReferenceKind.WorkItem, Locator12, "ABC-12", "Split the export job");

        Assert.Equal("https://linear.app/example/issue/ABC-12", Keyed().WebUrl(reference));
    }

    // ---- States ----

    // The team's states in the workflow's order (triage, backlog, unstarted, started, completed,
    // canceled, duplicate), Linear's order kept within a type, each with its category for the core.
    [Fact]
    public async Task A_team_s_states_come_in_workflow_order_each_with_its_category_the_completed_ones_first_preselectable()
    {
        var states = await Keyed().StatesAsync(new ResolvedReference("linear:example", ReferenceKind.WorkItem, Locator12, "ABC-12", "Split the export job"), Ct);

        Assert.Null(states.Failure);
        Assert.Equal(
            [
                new WorkItemTypeState("Triage", "Proposed"),
                new WorkItemTypeState("Backlog", "Proposed"),
                new WorkItemTypeState("Todo", "Proposed"),
                new WorkItemTypeState("In Review", "InProgress"),
                new WorkItemTypeState("In Progress", "InProgress"),
                new WorkItemTypeState("Done", "Completed"),
                new WorkItemTypeState("Canceled", "Removed"),
                new WorkItemTypeState("Duplicate", "Removed"),
            ],
            states.States);
    }

    [Fact]
    public async Task A_state_of_a_type_loom_does_not_know_keeps_the_type_as_linear_writes_it_and_comes_last()
    {
        _linear.HasStates(TeamAbc, new("9c0d1e2f-0000-4000-8000-000000000059", "Parked", "paused"), new("9c0d1e2f-0000-4000-8000-000000000054", "Done", "completed"));

        var states = await Keyed().StatesAsync(new ResolvedReference("linear:example", ReferenceKind.WorkItem, Locator12, "ABC-12", "Split the export job"), Ct);

        Assert.Equal([new WorkItemTypeState("Done", "Completed"), new WorkItemTypeState("Parked", "paused")], states.States);
    }

    // The states are the team's the issue is in now, read from the issue, never from what the lookup saw.
    [Fact]
    public async Task The_states_of_an_issue_that_moved_team_are_its_new_team_s()
    {
        _linear.Has(Export("Todo", "unstarted", identifier: "OPS-3", team: TeamOps))
            .HasStates(TeamOps, new("9c0d1e2f-0000-4000-8000-000000000061", "Open", "unstarted"), new("9c0d1e2f-0000-4000-8000-000000000062", "Shipped", "completed"));

        var states = await Keyed().StatesAsync(new ResolvedReference("linear:example", ReferenceKind.WorkItem, Locator12, "ABC-12", "Split the export job"), Ct);

        Assert.Equal(["Open", "Shipped"], states.States.Select(s => s.Name));
    }

    [Fact]
    public async Task States_linear_cannot_answer_could_not_ask_with_the_calls_they_cost()
    {
        _linear.CallsPerAnswer = [Run];
        _linear.Failing = new SourceFailure(SourceFailureKind.Unreachable, "Claude Code timed out");

        var states = await Keyed().StatesAsync(new ResolvedReference("linear:example", ReferenceKind.WorkItem, Locator12, "ABC-12", "Split the export job"), Ct);

        Assert.Empty(states.States);
        Assert.Contains("timed out", states.Failure, StringComparison.Ordinal);
        Assert.NotEmpty(states.Calls);
    }

    // ---- The watched read ----

    [Fact]
    public async Task The_first_read_reaches_the_states_entered_after_the_source_was_written_oldest_first()
    {
        var item = await ReadAsync(Keyed());

        Assert.Equal(["In Progress", "In Review"], item.Reached);
        Assert.Equal((false, (string?)null), (item.Completed, item.Blocked));
        Assert.NotNull(item.Watermark);
    }

    // The first read also reaches the state now, so that an issue already in the picked state latches.
    [Fact]
    public async Task The_first_read_of_an_issue_already_in_its_state_before_the_source_reaches_its_state_now()
    {
        _linear.Has(
            new LinearIssue(Uuid14, "ABC-14", "Rotate the export keys", "https://linear.example.com/example/issue/ABC-14/rotate", TeamAbc, "Done", "completed", null),
            new LinearHistoryEntry("Todo", "unstarted", At(1, 9, 0)),
            new LinearHistoryEntry("Done", "completed", At(1, 17, 0)));

        var read = await Keyed().ReadWatchedAsync([Item(Uuid14)], Ct);

        Assert.Equal(["Done"], Assert.Single(read.Items).Reached);
    }

    // A state reached and left between two polls still fires: the read is of the history after the watermark, not of the
    // state now.
    [Fact]
    public async Task A_later_read_reaches_only_the_states_entered_after_the_watermark_one_reached_and_left_between_two_polls_included()
    {
        var tracker = Keyed();
        var first = await ReadAsync(tracker);
        _linear.Has(
            Export("In Progress", "started"),
            [.. ExportHistory, new("Done", "completed", At(5, 10, 0)), new("In Progress", "started", At(5, 12, 0))]);

        var later = await ReadAsync(tracker, first.Watermark);
        var nothing = await ReadAsync(tracker, later.Watermark);

        Assert.Equal(["Done", "In Progress"], later.Reached);
        Assert.Empty(nothing.Reached);
        Assert.NotNull(nothing.Watermark);
    }

    [Theory]
    [InlineData("Canceled", "canceled", "was canceled")]
    [InlineData("Duplicate", "duplicate", "was marked a duplicate")]
    public async Task A_canceled_or_duplicate_issue_blocks_its_step_naming_it(string state, string type, string reason)
    {
        _linear.Has(Export(state, type), [.. ExportHistory, new(state, type, At(5, 10, 0))]);

        var item = await ReadAsync(Keyed());

        Assert.Contains("ABC-12", item.Blocked, StringComparison.Ordinal);
        Assert.Contains(reason, item.Blocked, StringComparison.Ordinal);
        Assert.False(item.Completed);
    }

    [Fact]
    public async Task An_archived_issue_blocks_its_step_and_canceled_is_named_before_archived()
    {
        _linear.Has(Export("In Review", "started", archivedAt: At(6, 9, 0)), ExportHistory);
        var archived = await ReadAsync(Keyed());
        _linear.Has(Export("Canceled", "canceled", archivedAt: At(6, 9, 0)), [.. ExportHistory, new("Canceled", "canceled", At(5, 10, 0))]);
        var both = await ReadAsync(Keyed());

        Assert.Contains("was archived", archived.Blocked, StringComparison.Ordinal);
        Assert.Contains("was canceled", both.Blocked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_issue_linear_does_not_have_blocks_its_step_as_not_found_and_is_no_failure()
    {
        var read = await Keyed().ReadWatchedAsync([Item(Uuid99)], Ct);

        Assert.Null(read.Failure);
        Assert.Contains("not found", Assert.Single(read.Items).Blocked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_issue_leaving_canceled_no_longer_blocks()
    {
        var tracker = Keyed();
        _linear.Has(Export("Canceled", "canceled"), [.. ExportHistory, new("Canceled", "canceled", At(5, 10, 0))]);
        var canceled = await ReadAsync(tracker);
        _linear.Has(Export("Todo", "unstarted"), [.. ExportHistory, new("Canceled", "canceled", At(5, 10, 0)), new("Todo", "unstarted", At(5, 11, 0))]);

        var reopened = await ReadAsync(tracker, canceled.Watermark);

        Assert.NotNull(canceled.Blocked);
        Assert.Null(reopened.Blocked);
        Assert.Equal(["Todo"], reopened.Reached);
    }

    [Fact]
    public async Task The_watched_issues_are_asked_in_one_question_and_answered_in_the_order_given_with_the_calls_it_cost()
    {
        _linear.CallsPerAnswer = [Run];
        _linear.Has(new LinearIssue(Uuid14, "ABC-14", "Rotate the export keys", "https://linear.example.com/example/issue/ABC-14/rotate", TeamAbc, "Done", "completed", null));

        var read = await Keyed().ReadWatchedAsync([Item(Uuid14), Item(Uuid99), Item(Uuid12)], Ct);

        Assert.Equal([$"issues {Uuid14},{Uuid99},{Uuid12}"], _linear.Asked);
        Assert.Equal(3, read.Items.Count);
        Assert.Contains("not found", read.Items[1].Blocked, StringComparison.Ordinal);
        Assert.Equal("In Review", read.Items[2].Reached[^1]);
        Assert.Equal([Run], read.Calls);
    }

    [Fact]
    public async Task A_watched_read_linear_cannot_answer_fails_whole_with_its_kind_and_the_calls_it_cost()
    {
        _linear.CallsPerAnswer = [Run];
        _linear.Failing = new SourceFailure(SourceFailureKind.Credentials, "Linear refused the key LinearApiKey.");

        var read = await Keyed().ReadWatchedAsync([Item(Uuid12)], Ct);

        Assert.Empty(read.Items);
        Assert.Equal(SourceFailureKind.Credentials, read.Failure?.Kind);
        Assert.Equal([Run], read.Calls);
    }
}
