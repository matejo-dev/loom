using Loom.Core.Intake;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// A feed switched off and on again (the Claude Code sessions): while the application runs with the feed
/// switched off, the feed's record is marked switched off; when it runs with the feed on again and the mark is set, the
/// feed's next read is its baseline, every source read to its end, and the mark is cleared. Nothing else ever skips what a
/// source got: a feed that stayed on is read from its watermarks however long the application was stopped (nothing is
/// lost).
/// </summary>
public sealed class FeedCatchUpTests : IDisposable
{
    private static readonly SourceKey Sessions = new("cc-sessions");
    private static readonly SourceKey Session = new("cc-session:s1");

    private readonly ScriptedFeed _feed = new("cc-sessions");
    private readonly CoreHarness _h;
    private readonly DateTimeOffset _t0;

    public FeedCatchUpTests()
    {
        _h = new CoreHarness(feed: _feed);
        _t0 = _h.Time.GetUtcNow();
    }

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task A_feed_that_stayed_on_is_read_from_its_watermarks_after_two_days_stopped_and_nothing_is_skipped()
    {
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"))));
        await _h.PollAtAsync(_t0);

        _h.Restart();
        await _h.PollAtAsync(_t0.AddDays(2));

        Assert.Equal([0], _feed.Baselines);
        Assert.Equal(new Watermark("w1"), Assert.Contains(Session, _feed.Polls[1]));
        Assert.Null(SwitchedOffAt());
    }

    [Fact]
    public async Task A_feed_switched_off_and_on_again_is_asked_for_its_baseline_once_then_polled_from_it()
    {
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"))));
        await _h.PollAtAsync(_t0);

        SwitchOff();
        await _h.PollAtAsync(_t0.AddHours(1));
        await _h.PollAtAsync(_t0.AddHours(2));
        Assert.Equal(_t0.AddHours(1), SwitchedOffAt());

        SwitchOn();
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w9"))));
        await _h.PollAtAsync(_t0.AddHours(3));
        await _h.PollAtAsync(_t0.AddHours(4));

        Assert.Equal([0, 1], _feed.Baselines);
        Assert.Equal(new Watermark("w9"), Assert.Contains(Session, _feed.Polls[2]));
        Assert.Null(SwitchedOffAt());
    }

    [Fact]
    public async Task A_feed_switched_off_from_the_first_start_is_asked_for_its_baseline_when_it_is_first_switched_on()
    {
        SwitchOff();
        await _h.PollAtAsync(_t0);

        SwitchOn();
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"))));
        await _h.PollAtAsync(_t0.AddHours(1));
        await _h.PollAtAsync(_t0.AddHours(2));

        Assert.Equal([0], _feed.Baselines);
        Assert.Equal(new Watermark("w1"), Assert.Contains(Session, _feed.Polls[1]));
        Assert.Null(SwitchedOffAt());
    }

    [Fact]
    public async Task A_feed_on_across_restarts_is_never_marked_switched_off()
    {
        await _h.PollAtAsync(_t0);
        for (var day = 1; day <= 3; day++)
        {
            _h.Restart();
            await _h.PollAtAsync(_t0.AddDays(day));
            Assert.Null(SwitchedOffAt());
        }

        Assert.Equal([0], _feed.Baselines);
    }

    [Fact]
    public async Task A_baseline_that_failed_after_the_feed_was_switched_on_keeps_the_mark_and_is_asked_again()
    {
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"))));
        await _h.PollAtAsync(_t0);
        SwitchOff();
        await _h.PollAtAsync(_t0.AddHours(1));

        SwitchOn();
        _feed.Then(FeedPoll.Failed(SourceFailureKind.NotAvailable, "The projects folder is missing."));
        await _h.PollAtAsync(_t0.AddHours(2));
        Assert.Equal(_t0.AddHours(1), SwitchedOffAt());
        await _h.PollAtAsync(_t0.AddHours(3));

        Assert.Equal([0, 1, 2], _feed.Baselines);
        Assert.Null(SwitchedOffAt());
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

    private DateTimeOffset? SwitchedOffAt()
    {
        using var owner = _h.Store.ForOwner(_h.Owner);
        using var tx = owner.Begin();
        return tx.Sources.Get(Sessions)?.SwitchedOffAt;
    }
}
