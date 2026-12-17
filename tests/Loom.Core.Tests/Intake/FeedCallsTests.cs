using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// What the core does with the calls a feed's read cost: a
/// feed that reads through a connector, the Linear issue feed on the connector route, answers each read with the calls it
/// cost, and the core records them under <c>read_linear</c>, as it records the Linear tracker's, at the
/// read's time and serving no excerpt, whether the read was the baseline, a poll, or a read that failed. The feed is scripted.
/// </summary>
public sealed class FeedCallsTests : IDisposable
{
    private static readonly SourceKey Issue = new("linear-issue:example/5e6f7a8b-0000-4000-8000-000000000012");

    private static readonly ProviderCall Call =
        new("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, "claude-haiku-5-5", 21, 13900, 5100, 71, 0.009);

    private readonly ScriptedFeed _feed = new("linear-issues:example", "Linear issues of example");
    private readonly CoreHarness _h;
    private readonly DateTimeOffset _t0;

    public FeedCallsTests()
    {
        _h = new CoreHarness(feed: _feed);
        _t0 = _h.Time.GetUtcNow();
    }

    public void Dispose() => _h.Dispose();

    private IReadOnlyList<ProviderCallRecord> CallsOf(LlmOperation operation)
    {
        using var store = _h.Store.ForOwner(_h.Owner);
        using var tx = store.Begin();
        return tx.ProviderCalls.Of(operation);
    }

    [Fact]
    public async Task The_calls_of_the_baseline_and_of_a_poll_are_recorded_under_read_linear_at_each_read_serving_no_excerpt()
    {
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Issue, new Watermark("w1"))) with { Calls = [Call] });
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Issue, new Watermark("w2"))) with { Calls = [Call, Call] });

        await _h.PollAtAsync(_t0);
        await _h.PollAtAsync(_t0.AddMinutes(15));

        Assert.Equal([0], _feed.Baselines);
        var calls = CallsOf(LlmOperation.ReadLinear);
        Assert.Equal([_t0, _t0.AddMinutes(15), _t0.AddMinutes(15)], calls.Select(c => c.At));
        Assert.All(calls, c => Assert.Equal((Call, (ExcerptId?)null), (c.Call, c.Excerpt)));
    }

    [Fact]
    public async Task The_calls_of_a_read_that_failed_are_recorded_too()
    {
        _feed.Then(FeedPoll.Ok());
        _feed.Then(FeedPoll.Failed(SourceFailureKind.Unreachable, "Linear could not be asked.") with { Calls = [Call] });

        await _h.PollAtAsync(_t0);
        await _h.PollAtAsync(_t0.AddMinutes(15));

        var call = Assert.Single(CallsOf(LlmOperation.ReadLinear));
        Assert.Equal((Call, _t0.AddMinutes(15), (ExcerptId?)null), (call.Call, call.At, call.Excerpt));
    }

    [Fact]
    public async Task A_read_that_cost_nothing_records_nothing()
    {
        // A feed that makes no provider call answers no calls, and nothing is recorded for it.
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Issue, new Watermark("w1"))));

        await _h.PollAtAsync(_t0);

        Assert.Empty(CallsOf(LlmOperation.ReadLinear));
    }
}
