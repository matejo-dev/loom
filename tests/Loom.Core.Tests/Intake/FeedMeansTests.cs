using Loom.Core.Decisions;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// A feed that reads through another source's means, the Linear issue feed through the Linear tracker's key or connector:
/// a failure saying the means are missing is the tracker's cause, so
/// it is recorded on the tracker's record and noticed at once, and one cause gives one notice, as the Teams chats' does on the
/// calendar's record. Any other failure stays the feed's own. The feed is scripted.
/// </summary>
public sealed class FeedMeansTests : IDisposable
{
    private static readonly SourceKey Tracker = new("linear:example");
    private static readonly SourceKey Feed = new("linear-issues:example");
    private static readonly SourceKey Issue = new("linear-issue:example/5e6f7a8b-0000-4000-8000-000000000012");

    private readonly ScriptedFeed _feed = new(Feed.Value, "Linear issues of example") { MeansRecord = Tracker };
    private readonly CoreHarness _h;
    private readonly DateTimeOffset _t0;

    public FeedMeansTests()
    {
        _h = new CoreHarness(feed: _feed);
        _t0 = _h.Time.GetUtcNow();
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<List<Decision>> NoticesAsync() =>
        [.. (await _h.App.ListDecisionsAsync(Ct)).Where(d => d.Kind == DecisionKind.SourceUnreachable)];

    private async Task<IReadOnlyList<SourceHealth>> FailingAsync() => (await _h.App.GetStatusAsync(Ct)).FailingSources;

    [Theory]
    [InlineData(SourceFailureKind.NotAvailable)]
    [InlineData(SourceFailureKind.NotReadOnly)]
    public async Task The_means_missing_is_recorded_on_the_record_of_the_source_whose_means_they_are_noticed_once_at_once(SourceFailureKind kind)
    {
        _feed.Then(FeedPoll.Failed(kind, "Linear's key is not in secrets.json"));
        _feed.Then(FeedPoll.Failed(kind, "Linear's key is not in secrets.json"));

        await _h.PollAtAsync(_t0);
        await _h.PollAtAsync(_t0.AddMinutes(15));

        Assert.Equal((SourceKey?)Tracker, Assert.Single(await NoticesAsync()).Source);
        var failing = Assert.Single(await FailingAsync());
        Assert.Equal((Tracker, kind, 1), (failing.Source, failing.Kind, failing.ConsecutiveFailures));
    }

    [Fact]
    public async Task The_feed_answering_again_ends_the_means_failure_and_withdraws_its_notice()
    {
        _feed.Then(FeedPoll.Failed(SourceFailureKind.NotAvailable, "Linear's key is not in secrets.json"));
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Issue, new Watermark("w1"))));

        await _h.PollAtAsync(_t0);
        Assert.Equal(DecisionDisposition.Open, Assert.Single(await NoticesAsync()).Disposition);
        await _h.PollAtAsync(_t0.AddMinutes(15));

        Assert.Empty(await FailingAsync());
        Assert.DoesNotContain(await NoticesAsync(), d => d.Disposition == DecisionDisposition.Open);
    }

    [Fact]
    public async Task Any_other_failure_stays_the_feed_s_own_noticed_after_three_in_a_row()
    {
        for (var i = 0; i < 3; i++)
        {
            _feed.Then(FeedPoll.Failed(SourceFailureKind.Unreachable, "Linear could not be asked."));
        }

        await _h.PollAtAsync(_t0);
        await _h.PollAtAsync(_t0.AddMinutes(15));
        Assert.Empty(await NoticesAsync());
        await _h.PollAtAsync(_t0.AddMinutes(30));

        Assert.Equal((SourceKey?)Feed, Assert.Single(await NoticesAsync()).Source);
        Assert.Equal(Feed, Assert.Single(await FailingAsync()).Source);
    }
}
