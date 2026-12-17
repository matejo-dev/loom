using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// A feed whose first read reads the past of its sources, as the Codex sessions'
/// is: with no record in the store, its first read is a poll handed no read positions, whose answer is analysed and committed
/// as a baseline is; switched off and on again, it is asked for its baseline, which reads only what comes after. A feed that does not read its past keeps its baseline at the first read (FeedIntakeTests).
/// </summary>
public sealed class FeedReadingItsPastTests : IDisposable
{
    private static readonly SourceKey Sessions = new("codex-sessions:/home/dario/.codex/sessions");
    private static readonly SourceKey Session = new("codex-session:s1");

    private readonly ScriptedFeed _feed = new(Sessions.Value) { ReadsItsPast = true };
    private readonly CoreHarness _h;
    private readonly DateTimeOffset _t0;

    public FeedReadingItsPastTests()
    {
        _h = new CoreHarness(feed: _feed);
        _t0 = _h.Time.GetUtcNow();
    }

    public void Dispose() => _h.Dispose();

    private SourceExcerpt Text(string text) =>
        new(SourceKind.CodexSession, _h.Time.GetUtcNow().AddMinutes(-5), "Codex session s1, project folder /work/billing-service, branch main", text);

    [Fact]
    public async Task The_first_read_is_a_poll_with_no_read_positions_whose_excerpts_are_analysed_and_whose_positions_are_kept()
    {
        _h.Extraction.AlwaysYields(Extracted.Nothing());
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"), Text("[2026-11-02 10:25 +01:00] USER: I will write the ADR by Friday."))));

        await _h.PollAtAsync(_t0);
        await _h.PollAtAsync(_t0.AddMinutes(15));

        Assert.Empty(_feed.Baselines);
        Assert.Empty(_feed.Polls[0]);
        Assert.Equal(new Watermark("w1"), Assert.Contains(Session, _feed.Polls[1]));
        Assert.EndsWith("I will write the ADR by Friday.", Assert.Single(_h.Extraction.Requests).Text, StringComparison.Ordinal);
    }

    // Committed as a baseline is: a first read that found nothing still counts, so a restart is not a first read.
    [Fact]
    public async Task A_first_read_that_found_nothing_still_counts_and_a_restart_is_not_a_first_read()
    {
        await _h.PollAtAsync(_t0);
        _h.Restart();
        await _h.PollAtAsync(_t0.AddDays(1));

        Assert.Empty(_feed.Baselines);
        Assert.Equal(2, _feed.Polls.Count);
        Assert.NotNull(BaselinedAt());
    }

    [Fact]
    public async Task A_first_read_that_failed_does_not_count_and_the_next_read_is_again_a_poll_with_no_read_positions()
    {
        _feed.Then(FeedPoll.Failed(SourceFailureKind.NotFound, "the folder is missing"))
            .Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"))));

        await _h.PollAtAsync(_t0);
        await _h.PollAtAsync(_t0.AddMinutes(15));
        await _h.PollAtAsync(_t0.AddMinutes(30));

        Assert.Empty(_feed.Baselines);
        Assert.Empty(_feed.Polls[1]);
        Assert.Equal(new Watermark("w1"), Assert.Contains(Session, _feed.Polls[2]));
    }

    [Fact]
    public async Task Switched_off_and_on_again_the_feed_is_asked_for_its_baseline_once_then_polled_from_it()
    {
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"))));
        await _h.PollAtAsync(_t0);

        SwitchOff();
        await _h.PollAtAsync(_t0.AddHours(1));

        SwitchOn();
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w9"))));
        await _h.PollAtAsync(_t0.AddHours(2));
        await _h.PollAtAsync(_t0.AddHours(3));

        Assert.Equal([1], _feed.Baselines);
        Assert.Equal(new Watermark("w9"), Assert.Contains(Session, _feed.Polls[2]));
    }

    // The mark a switched-off start leaves must not make the first read a baseline, or the past is lost.
    [Fact]
    public async Task Switched_off_from_the_first_start_the_feed_reads_its_past_when_it_is_first_switched_on()
    {
        SwitchOff();
        await _h.PollAtAsync(_t0);

        SwitchOn();
        _h.Extraction.AlwaysYields(Extracted.Nothing());
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"), Text("[2026-11-02 10:25 +01:00] USER: I will write the ADR by Friday."))));
        await _h.PollAtAsync(_t0.AddHours(1));
        await _h.PollAtAsync(_t0.AddHours(2));

        Assert.Empty(_feed.Baselines);
        Assert.Empty(_feed.Polls[0]);
        Assert.Equal(new Watermark("w1"), Assert.Contains(Session, _feed.Polls[1]));
        Assert.Single(_h.Extraction.Requests);
    }

    // The application started again with the feed not registered and switched off, as the daemon with Enabled false.
    private void SwitchOff()
    {
        _h.Feed = null;
        _h.SwitchedOff = [Sessions];
        _h.Restart();
    }

    private void SwitchOn()
    {
        _h.Feed = _feed;
        _h.SwitchedOff = [];
        _h.Restart();
    }

    private DateTimeOffset? BaselinedAt()
    {
        using var owner = _h.Store.ForOwner(_h.Owner);
        using var tx = owner.Begin();
        return tx.Sources.Get(Sessions)?.BaselinedAt;
    }
}
