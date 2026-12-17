using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// What the core does for a Linear tracker: it reads the workspace's team keys at the first poll after start and at the first poll from each start of day, keeps
/// the last keys read in the store and hands them to the tracker at open, before any text is claimed, so that a restart claims
/// a bare key at once; a failed read keeps the last keys, is retried at the next poll and counts on the tracker's record. The
/// calls each Linear answer cost are recorded under <c>read_linear</c>, serving the excerpt whose analysis asked them. A step
/// on an issue preselects the team's first Completed state, latches on it and blocks as any watched work item. The tracker is
/// faked at the level of its meaning: which texts it claims once it has keys, and how it reads a state history, are its
/// adapter's tests.
/// </summary>
public sealed class LinearTrackerTests : IDisposable
{
    private const string ExportUuid = "5e6f7a8b-0000-4000-8000-000000000012";
    private static readonly SourceKey LinearRecord = new(FakeLinearTracker.TrackerId);
    private static readonly SourceKey Session = new("cc-session:s1");

    private static readonly ProviderCall Call =
        new("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, "claude-haiku-5-5", 9, 7400, 0, 61, 0.006);

    private static readonly ResolvedReference ExportJob = FakeLinearTracker.Issue("ABC-12", ExportUuid, "Split the export job").Resolved!;

    private readonly FakeLinearTracker _linear = new();
    private readonly ScriptedFeed _feed = new("cc-sessions");
    private readonly CoreHarness _h;
    private readonly DateTimeOffset _t0;

    public LinearTrackerTests()
    {
        _h = new CoreHarness(feed: _feed, linear: _linear);
        _t0 = _h.Time.GetUtcNow();
        _linear.HasTeamKeys("ABC", "OPS");
        _linear.Tracker.Claims("ABC-12", "ABC-12").Finds("ABC-12", ExportJob).HasStates(ExportJob, LinearStates.Default);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    /// <summary>The harness's next day, Thursday 2026-11-05, at the user's start of day (09:00 at +01:00, 08:00 UTC).</summary>
    private static DateTimeOffset NextStartOfDay => CoreHarness.StartOfDay(new DateOnly(2026, 11, 5));

    private Task PollAsync(int minutes) => _h.PollAtAsync(_t0.AddMinutes(minutes));

    private Task<Plan> PastedAsync(string reference) =>
        _h.CandidateAsync(Extracted.Manual("Follow up", ExtractedAction.Remind, reference));

    private Task<Plan> ConfirmedOnExportJobAsync() =>
        _h.ConfirmedAsync(Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "ABC-12"));

    private async Task<List<Decision>> NoticesAsync() =>
        [.. (await _h.App.ListDecisionsAsync(Ct)).Where(d => d.Kind == DecisionKind.SourceUnreachable)];

    private async Task<SourceHealth?> LinearHealthAsync() =>
        (await _h.App.GetStatusAsync(Ct)).FailingSources.SingleOrDefault(s => s.Source == LinearRecord);

    private IReadOnlyList<ProviderCallRecord> CallsOf(LlmOperation operation)
    {
        using var store = _h.Store.ForOwner(_h.Owner);
        using var tx = store.Begin();
        return tx.ProviderCalls.Of(operation);
    }

    private IReadOnlyList<ProviderCallRecord> CallsOf(ExcerptId excerpt)
    {
        using var store = _h.Store.ForOwner(_h.Owner);
        using var tx = store.Begin();
        return tx.ProviderCalls.Of(excerpt);
    }

    // ---- The team keys ----

    [Fact]
    public async Task Before_the_first_read_of_the_team_keys_a_bare_key_stays_unresolved_and_nothing_is_asked_of_linear()
    {
        // Green on purpose: the fake claims nothing without keys, and no keys were ever read or stored.
        var plan = await PastedAsync("ABC-12");

        Assert.Equal(new StepReference("ABC-12"), Assert.Single(Assert.Single(plan.Steps).References));
        Assert.Empty(_linear.Tracker.Lookups);
    }

    [Fact]
    public async Task The_first_poll_reads_the_team_keys_before_its_intake_and_hands_them_so_a_bare_key_in_that_poll_resolves()
    {
        var excerpt = new SourceExcerpt(
            SourceKind.ClaudeSession, _t0.AddMinutes(-5), "Claude Code session s1", "[2026-11-04 10:25 +01:00] USER: release ABC-12", null);
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"), excerpt)));
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Follow up", ExtractedAction.Remind, "ABC-12")));

        await PollAsync(0);

        Assert.Equal(1, _linear.KeyReads);
        Assert.Equal(["ABC", "OPS"], Assert.Single(_linear.KeysHanded));
        var candidate = Assert.Single(await _h.App.ListCandidatesAsync(Ct));
        Assert.Equal(ExportJob, Assert.Single(Assert.Single(candidate.Steps).References).Resolved);
    }

    [Fact]
    public async Task The_keys_are_read_again_at_the_first_poll_from_the_next_start_of_day_and_not_before()
    {
        await PollAsync(0);
        await PollAsync(15);
        await _h.PollAtAsync(NextStartOfDay.AddMinutes(-1));
        Assert.Equal(1, _linear.KeyReads);

        await _h.PollAtAsync(NextStartOfDay.AddMinutes(4));
        await _h.PollAtAsync(NextStartOfDay.AddMinutes(19));

        Assert.Equal(2, _linear.KeyReads);
    }

    [Fact]
    public async Task A_restart_hands_the_stored_keys_before_any_poll_so_a_bare_key_resolves_at_once_even_when_the_next_read_fails()
    {
        await PollAsync(0);
        _linear.KeysReadFails(SourceFailureKind.Unreachable, "Linear cannot be reached");

        _h.Restart();

        Assert.Equal(["ABC", "OPS"], _linear.KeysHanded[^1]);
        var plan = await PastedAsync("ABC-12");
        Assert.Equal(ExportJob, Assert.Single(Assert.Single(plan.Steps).References).Resolved);
        await PollAsync(15);
        Assert.Equal(2, _linear.KeyReads);
        Assert.Equal(["ABC", "OPS"], _linear.KeysHanded[^1]);
    }

    [Fact]
    public async Task A_restart_reads_the_keys_again_at_its_first_poll_and_the_new_keys_replace_the_old()
    {
        await PollAsync(0);
        _linear.HasTeamKeys("OPS");

        _h.Restart();
        await PollAsync(15);
        await PollAsync(30);

        Assert.Equal(2, _linear.KeyReads);
        Assert.Equal(["OPS"], _linear.KeysHanded[^1]);
        Assert.Equal(new StepReference("ABC-12"), Assert.Single(Assert.Single((await PastedAsync("ABC-12")).Steps).References));
    }

    [Fact]
    public async Task A_failed_read_keeps_the_last_keys_is_retried_at_the_next_poll_and_its_success_ends_the_failure()
    {
        await PollAsync(0);
        _linear.KeysReadFails(SourceFailureKind.Unreachable, "Linear cannot be reached");

        await _h.PollAtAsync(NextStartOfDay);

        Assert.Equal(["ABC", "OPS"], _linear.KeysHanded[^1]);
        Assert.Equal((SourceFailureKind.Unreachable, 1), (await LinearHealthAsync()) is { } h ? (h.Kind, h.ConsecutiveFailures) : default);
        Assert.Equal(ExportJob, Assert.Single(Assert.Single((await PastedAsync("ABC-12")).Steps).References).Resolved);

        _linear.HasTeamKeys("ABC");
        await _h.PollAtAsync(NextStartOfDay.AddMinutes(15));
        await _h.PollAtAsync(NextStartOfDay.AddMinutes(30));

        Assert.Equal(3, _linear.KeyReads);
        Assert.Equal(["ABC"], _linear.KeysHanded[^1]);
        Assert.Null(await LinearHealthAsync());
    }

    [Fact]
    public async Task A_key_read_that_cannot_reach_linear_raises_one_notice_naming_the_tracker_at_its_third_consecutive_failure()
    {
        _linear.KeysReadFails(SourceFailureKind.Unreachable, "Linear cannot be reached");

        await PollAsync(0);
        await PollAsync(15);
        Assert.Empty(await NoticesAsync());
        await PollAsync(30);
        await PollAsync(45);

        Assert.Equal(4, _linear.KeyReads);
        var notice = Assert.Single(await NoticesAsync());
        Assert.Equal((SourceKey?)LinearRecord, notice.Source);
        Assert.Equal((SourceFailureKind.Unreachable, 4), (await LinearHealthAsync()) is { } h ? (h.Kind, h.ConsecutiveFailures) : default);
    }

    [Theory]
    [InlineData(SourceFailureKind.NotAvailable)]
    [InlineData(SourceFailureKind.NotReadOnly)]
    public async Task A_key_read_whose_route_has_no_means_or_is_not_read_only_is_noticed_at_its_first_failure(SourceFailureKind kind)
    {
        _linear.KeysReadFails(kind, "connect Linear");

        await PollAsync(0);

        var notice = Assert.Single(await NoticesAsync());
        Assert.Equal((SourceKey?)LinearRecord, notice.Source);
        Assert.Equal(kind, (await LinearHealthAsync())?.Kind);
    }

    [Fact]
    public async Task A_watched_read_with_no_means_is_noticed_at_its_first_failure_too()
    {
        await PollAsync(0);
        await ConfirmedOnExportJobAsync();
        _linear.Tracker.ReadFailing = new SourceFailure(SourceFailureKind.NotAvailable, "Linear's key is not in secrets.json");

        await PollAsync(15);

        Assert.Equal((SourceKey?)LinearRecord, Assert.Single(await NoticesAsync()).Source);
    }

    // The rule is the core's, by the failure's kind, so it holds for every tracker: an Azure DevOps or GitHub tracker whose
    // read answers NotAvailable is noticed at once too.
    [Fact]
    public async Task Any_trackers_watched_read_with_no_means_is_noticed_at_its_first_failure()
    {
        var ado = new FakeWorkTracker();
        var pr = Resolved.Pr(1301, "Migrate the ledger").Resolved!;
        ado.Claims("PR 1301", "pr 1301").Finds("pr 1301", pr);
        using var h = new CoreHarness(workTracker: ado);
        await h.ConfirmedAsync(Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301"));
        ado.ReadFailing = new SourceFailure(SourceFailureKind.NotAvailable, "Azure DevOps has no PAT in secrets.json");

        await h.PollAtAsync(_t0.AddMinutes(15));

        var notice = Assert.Single(await h.App.ListDecisionsAsync(Ct), d => d.Kind == DecisionKind.SourceUnreachable);
        Assert.Equal((SourceKey?)new SourceKey(FakeWorkTracker.TrackerId), notice.Source);
    }

    [Fact]
    public async Task A_key_read_failing_while_the_watched_read_succeeds_keeps_the_tracker_failing_counted_once_per_poll()
    {
        await PollAsync(0);
        await ConfirmedOnExportJobAsync();
        _linear.Tracker.Answers(ExportJob, new WatchedItemState(false, [], null, null));
        _linear.KeysReadFails(SourceFailureKind.Unreachable, "Linear cannot be reached");

        await _h.PollAtAsync(NextStartOfDay);
        await _h.PollAtAsync(NextStartOfDay.AddMinutes(15));

        Assert.Equal(2, _linear.Tracker.Reads.Count);
        Assert.Equal((SourceFailureKind.Unreachable, 2), (await LinearHealthAsync()) is { } h ? (h.Kind, h.ConsecutiveFailures) : default);
        Assert.Empty(await NoticesAsync());
    }

    // A key read that throws an error it did not foresee fails the
    // tracker alone, as one that answers "could not ask" does, and the rest of the poll goes on.
    [Fact]
    public async Task A_key_read_that_throws_an_error_it_did_not_foresee_fails_the_tracker_alone_and_the_feeds_are_read()
    {
        _linear.KeysReadThrows(new InvalidOperationException("an error the adapter did not foresee"));

        await PollAsync(0);

        var health = await LinearHealthAsync();
        Assert.Equal(SourceFailureKind.FormatNotUnderstood, health?.Kind);
        Assert.Contains("an error the adapter did not foresee", health!.Detail, StringComparison.Ordinal);
        Assert.Single(_feed.Polls);
    }

    // ---- The states and the watched read ----

    [Fact]
    public async Task A_step_waiting_on_an_issue_preselects_the_teams_first_completed_state_and_offers_the_others()
    {
        await PollAsync(0);

        var plan = await _h.CandidateAsync(Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "ABC-12"));

        var trigger = Assert.IsType<WorkItemStateTrigger>(Assert.Single(Assert.Single(plan.Steps).Triggers));
        Assert.Equal(ExportJob, trigger.Reference);
        Assert.Equal("Done", trigger.State);
        Assert.Equal(LinearStates.Default.Select(s => s.Name), trigger.States);
    }

    [Fact]
    public async Task The_step_becomes_due_when_a_read_finds_the_picked_state_among_those_entered_and_a_canceled_issue_blocks_it()
    {
        await PollAsync(0);
        var plan = await ConfirmedOnExportJobAsync();
        _linear.Tracker.Blocks(ExportJob, "ABC-12 was canceled");

        await PollAsync(15);

        var blocked = Assert.Single((await _h.PlanAsync(plan.Id)).Steps);
        Assert.Equal((StepState.Pending, "ABC-12 was canceled"), (blocked.State, blocked.Blocked));

        _linear.Tracker.Answers(ExportJob, new WatchedItemState(false, ["Todo", "Done"], null, new Watermark("2026-11-04T10:40:00.0000000+00:00")));
        await PollAsync(30);

        var step = Assert.Single((await _h.PlanAsync(plan.Id)).Steps);
        Assert.Equal((StepState.Due, (string?)null), (step.State, step.Blocked));
        Assert.Equal("Done", Assert.IsType<WorkItemStateTrigger>(Assert.Single(await _h.DecisionsAboutAsync(step.Id)).Trigger).State);
    }

    [Fact]
    public async Task A_picked_state_entered_while_loom_was_off_still_fires_though_the_issue_was_canceled_since()
    {
        // A state reached and left between two polls still fires. A read can carry both the picked
        // state among those entered and a block on the issue's current state (Done, then canceled, during an outage); the
        // reached state wins, as it does for every tracker.
        await PollAsync(0);
        var plan = await ConfirmedOnExportJobAsync();
        _linear.Tracker.Answers(ExportJob, new WatchedItemState(false, ["Done", "Canceled"], "ABC-12 was canceled.", new Watermark("2026-11-04T10:40:00.0000000+00:00")));

        await PollAsync(15);

        var step = Assert.Single((await _h.PlanAsync(plan.Id)).Steps);
        Assert.Equal((StepState.Due, (string?)null), (step.State, step.Blocked));
    }

    // ---- The calls ----

    [Fact]
    public async Task The_calls_of_the_lookup_and_the_states_asked_for_an_excerpt_are_recorded_as_read_linear_serving_that_excerpt()
    {
        await PollAsync(0);
        _linear.Tracker.CallsPerAnswer = [Call];

        await _h.CandidateAsync(Extracted.When(ExtractedTrigger.WorkItemState, "Release the export", "ABC-12"));

        var excerpt = Assert.Single(await _h.App.ListExcerptsAsync(Ct));
        var linear = CallsOf(excerpt.Id).Where(c => c.Operation == LlmOperation.ReadLinear).ToList();
        Assert.Equal([Call, Call], linear.Select(c => c.Call));
        Assert.All(linear, c => Assert.Equal(excerpt.Id, c.Excerpt));
    }

    [Fact]
    public async Task The_calls_of_the_key_reads_and_the_watched_reads_serve_no_excerpt_and_are_recorded_when_the_read_failed()
    {
        _linear.Tracker.CallsPerAnswer = [Call];
        await PollAsync(0);
        _linear.Tracker.CallsPerAnswer = [];
        await ConfirmedOnExportJobAsync();
        _linear.Tracker.CallsPerAnswer = [Call];
        _linear.Tracker.Answers(ExportJob, new WatchedItemState(false, [], null, null));
        await PollAsync(15);
        _linear.Tracker.ReadFailing = new SourceFailure(SourceFailureKind.Unreachable, "Linear cannot be reached");
        _linear.KeysReadFails(SourceFailureKind.Unreachable, "Linear cannot be reached");
        await _h.PollAtAsync(NextStartOfDay);

        var calls = CallsOf(LlmOperation.ReadLinear).Where(c => c.Excerpt is null).ToList();
        // The first key read, the watched read at 15', then both failed reads of the next day's first poll.
        Assert.Equal(4, calls.Count);
        Assert.All(calls, c => Assert.Equal(Call, c.Call));
        Assert.Equal([_t0, _t0.AddMinutes(15), NextStartOfDay, NextStartOfDay], calls.Select(c => c.At));
    }
}
