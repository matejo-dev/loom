using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// The intake stage of the poll: each feed is read from the watermarks committed for its
/// sources, and the new excerpts are committed together with the new watermark, before the analysis.
/// </summary>
public sealed class FeedIntakeTests : IDisposable
{
    private static readonly SourceKey Session = new("cc-session:s1");
    private static readonly SourceKey OtherSession = new("cc-session:s2");

    private readonly ScriptedFeed _feed = new("cc-sessions");
    private readonly CoreHarness _h;

    public FeedIntakeTests()
    {
        _h = new CoreHarness(feed: _feed);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private SourceExcerpt Text(string text) =>
        new(SourceKind.ClaudeSession, _h.Time.GetUtcNow().AddMinutes(-5), "Claude Code session s1, project folder /work/billing-service, branch main", text);

    [Fact]
    public async Task A_poll_stores_what_a_feed_read_and_analyses_it_in_the_same_poll()
    {
        var excerpt = Text("[2026-11-04 10:25 +01:00] USER: I will write the ADR by Friday.");
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"), excerpt)));
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));

        await _h.App.RunPollAsync(Ct);

        var request = Assert.Single(_h.Extraction.Requests);
        Assert.Equal(new ExtractionRequest(excerpt.Kind, excerpt.Timestamp, excerpt.Context, excerpt.Text, CoreHarness.Settings.UserName), request);
        var stored = Assert.Single(await _h.App.ListExcerptsAsync(Ct));
        Assert.Equal(Session, stored.Source);
        Assert.Equal(ExcerptStatus.Analysed, stored.Status);
        var candidate = Assert.Single(await _h.App.ListCandidatesAsync(Ct));
        Assert.Equal(Session, candidate.Source);
        Assert.Equal(stored.Id, candidate.Excerpt);
    }

    [Fact]
    public async Task Every_feed_of_a_poll_is_told_when_the_poll_started_however_long_the_feeds_before_it_took()
    {
        ScriptedFeed slow = new("slow"), after = new("after");
        using var h = new CoreHarness(feed: slow, moreFeeds: [after]);
        var start = h.Time.GetUtcNow();
        await h.PollAtAsync(start);
        slow.ThenRuns(_ =>
        {
            h.Time.Advance(TimeSpan.FromMinutes(3));
            return FeedPoll.Ok();
        });

        await h.PollAtAsync(start.AddMinutes(15));

        Assert.Equal([start.AddMinutes(15)], slow.PollStarts);
        Assert.Equal([start.AddMinutes(15)], after.PollStarts);
    }

    [Fact]
    public async Task The_next_poll_reads_from_the_watermark_committed_with_the_excerpts_even_after_a_restart()
    {
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"), Text("USER: I will write the ADR."))));
        _h.Extraction.AlwaysYields(Extracted.Nothing());

        await _h.App.RunPollAsync(Ct);
        _h.Restart();
        await _h.App.RunPollAsync(Ct);

        Assert.Equal(2, _feed.Polls.Count);
        Assert.Empty(_feed.Polls[0]);
        Assert.Equal(new Watermark("w1"), Assert.Contains(Session, _feed.Polls[1]));
    }

    [Fact]
    public async Task Content_a_feed_reads_again_after_a_crash_is_neither_stored_nor_analysed_twice()
    {
        // A crash between the read and the commit makes the next poll read the same content again.
        var excerpt = Text("USER: I will write the ADR.");
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"), excerpt)));
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        await _h.App.RunPollAsync(Ct);
        var candidate = Assert.Single(await _h.App.ListCandidatesAsync(Ct));
        await _h.App.RejectCandidateAsync(candidate.Id, RejectionReason.NotACommitment, null, Ct);

        _h.Restart();
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"), excerpt)));
        await _h.App.RunPollAsync(Ct);

        Assert.Single(_h.Extraction.Requests);
        Assert.Single(await _h.App.ListExcerptsAsync(Ct));
        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
    }

    [Fact]
    public async Task A_source_that_added_nothing_to_analyse_moves_its_watermark_without_calling_the_extraction()
    {
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"))));

        await _h.App.RunPollAsync(Ct);
        await _h.App.RunPollAsync(Ct);

        Assert.Empty(_h.Extraction.Requests);
        Assert.Empty(await _h.App.ListExcerptsAsync(Ct));
        Assert.Equal(new Watermark("w1"), Assert.Contains(Session, _feed.Polls[1]));
    }

    [Fact]
    public async Task A_feed_that_fails_changes_nothing_but_its_failure_record_and_the_first_success_clears_it()
    {
        _h.Extraction.AlwaysYields(Extracted.Nothing());
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"), Text("USER: I will write the ADR."))))
            .Then(FeedPoll.Failed(SourceFailureKind.NotFound, "the folder is gone"))
            .Then(FeedPoll.Failed(SourceFailureKind.NotFound, "the folder is gone"));
        await _h.App.RunPollAsync(Ct);
        var before = await _h.App.ListExcerptsAsync(Ct);

        await _h.App.RunPollAsync(Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(15));
        await _h.App.RunPollAsync(Ct);

        var failing = Assert.Single((await _h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.Equal(new SourceHealth(_feed.Name, SourceFailureKind.NotFound, "the folder is gone", 2, _h.Time.GetUtcNow()), failing);
        Assert.Equal(before, await _h.App.ListExcerptsAsync(Ct));

        await _h.App.RunPollAsync(Ct);

        Assert.Empty((await _h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.All(_feed.Polls.Skip(1), since => Assert.Equal(new Watermark("w1"), Assert.Contains(Session, since)));
    }

    [Fact]
    public async Task A_source_that_fails_keeps_its_watermark_while_the_other_sources_of_the_feed_are_read()
    {
        _h.Extraction.AlwaysYields(Extracted.Nothing());
        _feed.Then(FeedPoll.Ok(
                SourcePoll.Ok(Session, new Watermark("w1"), Text("USER: I will write the ADR.")),
                SourcePoll.Ok(OtherSession, new Watermark("v1"), Text("USER: I will review PR 1301."))))
            .Then(FeedPoll.Ok(
                SourcePoll.Failed(Session, SourceFailureKind.FormatNotUnderstood, "line 12 is not JSON"),
                SourcePoll.Ok(OtherSession, new Watermark("v2"), Text("USER: I will also update the runbook."))));

        await _h.App.RunPollAsync(Ct);
        await _h.App.RunPollAsync(Ct);
        await _h.App.RunPollAsync(Ct);

        Assert.Equal(3, _h.Extraction.Requests.Count);
        var failing = Assert.Single((await _h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.Equal(Session, failing.Source);
        Assert.Equal(SourceFailureKind.FormatNotUnderstood, failing.Kind);
        Assert.Equal(1, failing.ConsecutiveFailures);
        Assert.Equal(new Watermark("w1"), Assert.Contains(Session, _feed.Polls[2]));
        Assert.Equal(new Watermark("v2"), Assert.Contains(OtherSession, _feed.Polls[2]));
    }

    // ---- The first poll starts from now ----

    [Fact]
    public async Task The_first_poll_of_a_store_asks_the_feed_for_a_baseline_and_the_next_poll_reads_from_the_positions_it_gave()
    {
        _h.Extraction.AlwaysYields(Extracted.Nothing());
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("end-of-s1")), SourcePoll.Ok(OtherSession, new Watermark("end-of-s2"))))
            .Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w2"), Text("USER: I will also update the runbook tomorrow."))));

        await _h.App.RunPollAsync(Ct);
        await _h.App.RunPollAsync(Ct);

        Assert.Equal([0], _feed.Baselines);
        Assert.Equal(new Watermark("end-of-s1"), Assert.Contains(Session, _feed.Polls[1]));
        Assert.Equal(new Watermark("end-of-s2"), Assert.Contains(OtherSession, _feed.Polls[1]));
        Assert.EndsWith("I will also update the runbook tomorrow.", Assert.Single(_h.Extraction.Requests).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restart_is_not_a_first_poll()
    {
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("end-of-s1"))));
        await _h.App.RunPollAsync(Ct);

        _h.Restart();
        await _h.App.RunPollAsync(Ct);

        Assert.Equal([0], _feed.Baselines);
        Assert.Equal(new Watermark("end-of-s1"), Assert.Contains(Session, _feed.Polls[1]));
    }

    [Fact]
    public async Task A_first_poll_that_found_no_source_still_counts_so_a_source_that_appears_later_is_polled_from_its_start()
    {
        // Claude Code's folder is there but holds no session yet.
        await _h.App.RunPollAsync(Ct);
        _h.Restart();
        await _h.App.RunPollAsync(Ct);
        await _h.App.RunPollAsync(Ct);

        Assert.Equal([0], _feed.Baselines);
        Assert.Equal(3, _feed.Polls.Count);
    }

    [Fact]
    public async Task A_first_poll_that_failed_does_not_count_and_the_next_poll_asks_for_the_baseline_again()
    {
        _feed.Then(FeedPoll.Failed(SourceFailureKind.NotFound, "the folder is missing"))
            .Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("end-of-s1"))));

        await _h.App.RunPollAsync(Ct);
        await _h.App.RunPollAsync(Ct);
        await _h.App.RunPollAsync(Ct);

        Assert.Equal([0, 1], _feed.Baselines);
        Assert.Equal(new Watermark("end-of-s1"), Assert.Contains(Session, _feed.Polls[2]));
        Assert.Empty((await _h.App.GetStatusAsync(Ct)).FailingSources);
    }

    [Fact]
    public async Task A_feed_that_fails_after_a_first_poll_that_found_no_source_is_not_asked_for_a_baseline_again()
    {
        _feed.Then(FeedPoll.Ok())
            .Then(FeedPoll.Failed(SourceFailureKind.NotFound, "the folder is missing"));

        await _h.App.RunPollAsync(Ct);
        await _h.App.RunPollAsync(Ct);
        _h.Restart();
        await _h.App.RunPollAsync(Ct);

        Assert.Equal([0], _feed.Baselines);
        Assert.Equal(3, _feed.Polls.Count);
        Assert.Empty((await _h.App.GetStatusAsync(Ct)).FailingSources);
    }

    // ---- An error a feed did not foresee fails that feed alone ----

    private static readonly SourceKey BrokenSource = new("broken:s1");

    /// <summary>The message .NET gives a JSON string holding bytes that are not UTF-8, the case the review found.</summary>
    private const string NotUtf8 = "Cannot transcode invalid UTF-8 JSON text to UTF-16 string.";

    [Fact]
    public async Task A_feed_that_throws_an_error_it_did_not_foresee_fails_alone_in_the_status_and_the_feed_after_it_is_read_in_the_same_poll()
    {
        var broken = new ScriptedFeed("broken-feed");
        var next = new ScriptedFeed("cc-sessions");
        using var h = new CoreHarness(feed: broken, moreFeeds: [next]);
        h.Extraction.AlwaysYields(Extracted.Nothing());
        await h.App.RunPollAsync(Ct);
        broken.ThenRuns(_ => throw new InvalidOperationException(NotUtf8));
        next.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"), new SourceExcerpt(
            SourceKind.ClaudeSession, h.Time.GetUtcNow().AddMinutes(-5), "Claude Code session s1", "USER: I will write the ADR."))));

        await h.App.RunPollAsync(Ct);

        var failing = Assert.Single((await h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.Equal((broken.Name, SourceFailureKind.FormatNotUnderstood, 1), (failing.Source, failing.Kind, failing.ConsecutiveFailures));
        Assert.Contains("InvalidOperationException", failing.Detail, StringComparison.Ordinal);
        Assert.Contains(NotUtf8, failing.Detail, StringComparison.Ordinal);
        Assert.Equal(2, next.Polls.Count);
        Assert.Single(h.Extraction.Requests);
        Assert.Equal(ExcerptStatus.Analysed, Assert.Single(await h.App.ListExcerptsAsync(Ct)).Status);
    }

    [Fact]
    public async Task A_feed_that_throws_at_three_polls_in_a_row_keeps_its_watermarks_gets_one_notice_and_its_first_success_clears_it()
    {
        var broken = new ScriptedFeed("broken-feed");
        var next = new ScriptedFeed("cc-sessions");
        using var h = new CoreHarness(feed: broken, moreFeeds: [next]);
        broken.Then(FeedPoll.Ok(SourcePoll.Ok(BrokenSource, new Watermark("b1"))));
        await h.App.RunPollAsync(Ct);
        for (var i = 0; i < 3; i++)
        {
            broken.ThenRuns(_ => throw new InvalidOperationException(NotUtf8));
            await h.App.RunPollAsync(Ct);
        }

        var notice = Assert.Single(await h.App.ListDecisionsAsync(Ct), d => d.Kind == DecisionKind.SourceUnreachable);
        Assert.Equal(broken.Name, notice.Source);
        Assert.Equal(3, Assert.Single((await h.App.GetStatusAsync(Ct)).FailingSources).ConsecutiveFailures);

        await h.App.RunPollAsync(Ct);

        Assert.Empty((await h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.Equal(5, broken.Polls.Count);
        Assert.All(broken.Polls.Skip(1), since => Assert.Equal(new Watermark("b1"), Assert.Contains(BrokenSource, since)));
        Assert.Equal(5, next.Polls.Count);
    }

    // A timeout inside an adapter that the adapter did not catch, while the daemon goes on: not the poll's own cancellation.
    [Fact]
    public async Task A_cancellation_the_poll_did_not_ask_for_fails_its_feed_alone_and_a_baseline_that_threw_is_asked_again()
    {
        var broken = new ScriptedFeed("broken-feed");
        var next = new ScriptedFeed("cc-sessions");
        using var h = new CoreHarness(feed: broken, moreFeeds: [next]);
        broken.ThenRuns(_ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."));

        await h.App.RunPollAsync(Ct);

        var failing = Assert.Single((await h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.Equal((broken.Name, SourceFailureKind.FormatNotUnderstood), (failing.Source, failing.Kind));
        Assert.Single(next.Polls);

        await h.App.RunPollAsync(Ct);

        Assert.Equal([0, 1], broken.Baselines);
        Assert.Equal([0], next.Baselines);
        Assert.Empty((await h.App.GetStatusAsync(Ct)).FailingSources);
    }

    // Guard: the daemon stopping still ends the poll, and is no failure of the feed it stopped in.
    [Fact]
    public async Task The_polls_own_cancellation_thrown_by_a_feed_ends_the_poll_with_no_failure_recorded_and_the_feed_after_it_is_not_read()
    {
        var broken = new ScriptedFeed("broken-feed");
        var next = new ScriptedFeed("cc-sessions");
        using var h = new CoreHarness(feed: broken, moreFeeds: [next]);
        await h.App.RunPollAsync(Ct);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        broken.ThenRuns(token =>
        {
            stopping.Cancel();
            token.ThrowIfCancellationRequested();
            return FeedPoll.Ok();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.App.RunPollAsync(stopping.Token));

        Assert.Empty((await h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.Equal(2, broken.Polls.Count);
        Assert.Single(next.Polls);
    }
}
