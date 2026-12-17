using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Presenting;

/// <summary>
/// Notices: a source, a feed or the provider that fails at three polls in a row
/// is told to the user once, in a flyout, with since when; it is not told again while it keeps failing, and its first
/// success withdraws the notice.
/// </summary>
public sealed class NoticeTests : IDisposable
{
    private static readonly SourceKey Session = new("cc-session:s1");
    private static readonly SourceKey OtherSession = new("cc-session:s2");

    // The feed's name and its name in plain words, as the Claude Code session feed's.
    private readonly ScriptedFeed _feed = new("cc-sessions", "Claude Code sessions");
    private readonly CoreHarness _h;
    private readonly DateTimeOffset _t0;

    public NoticeTests()
    {
        _h = new CoreHarness(feed: _feed);
        _t0 = _h.Time.GetUtcNow();
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    [Fact]
    public async Task A_feed_whose_third_consecutive_read_fails_raises_one_notice_naming_it_and_since_when_and_no_other_while_it_keeps_failing()
    {
        _feed.Then(FeedPoll.Ok());
        await _h.PollAtAsync(_t0);
        await FailingPollsAsync(1, 2);
        Assert.Empty(await NoticesAsync());

        await FailingPollsAsync(3, 3);

        var notice = Assert.Single(await NoticesAsync());
        Assert.Equal(
            (DecisionKind.SourceUnreachable, DecisionDisposition.Open, (PlanId?)null, (SourceKey?)_feed.Name),
            (notice.Kind, notice.Disposition, notice.Plan, notice.Source));
        Assert.Empty(notice.Steps);
        Assert.Empty(notice.Options);
        var shown = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);
        Assert.Equal((notice.Id, DecisionKind.SourceUnreachable), (shown.Id, shown.Kind));
        Assert.Contains("Claude Code sessions", shown.Title, StringComparison.Ordinal);
        Assert.Equal(_t0.AddMinutes(15), shown.Since);
        Assert.Contains("the folder cannot be read", shown.DeepDive, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(shown.Acknowledge));
        Assert.Empty(shown.Steps);

        await FailingPollsAsync(4, 5);

        Assert.Equal([notice.Id], (await NoticesAsync()).Select(d => d.Id));
    }

    [Fact]
    public async Task A_notice_is_answered_in_one_click_with_no_step_answer_and_is_not_raised_again_while_the_source_keeps_failing()
    {
        _feed.Then(FeedPoll.Ok());
        await _h.PollAtAsync(_t0);
        await FailingPollsAsync(1, 3);
        var notice = Assert.Single(await NoticesAsync());

        var answered = await _h.App.AnswerDecisionAsync(notice.Id, [], Ct);

        Assert.Equal(DecisionDisposition.Answered, answered.Disposition);
        await FailingPollsAsync(4, 6);
        Assert.Empty(await NoticesAsync());
        Assert.Null(await _h.FlyoutAsync());
    }

    [Fact]
    public async Task On_recovery_the_notice_is_withdrawn_what_the_source_wrote_meanwhile_is_read_once_and_new_consecutive_failures_raise_a_new_notice()
    {
        _h.Extraction.AlwaysYields(Extracted.Nothing());
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1"))));
        await _h.PollAtAsync(_t0);
        await FailingPollsAsync(1, 3);
        var first = Assert.Single(await NoticesAsync());

        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w2"), Text("USER: I will write the ADR while the folder was away."))));
        await _h.PollAtAsync(_t0.AddMinutes(60));

        Assert.Empty(await NoticesAsync());
        Assert.Null(await _h.FlyoutAsync());
        Assert.Equal(new Watermark("w1"), Assert.Contains(Session, _feed.Polls[^1]));
        Assert.Single(await _h.App.ListExcerptsAsync(Ct));
        Assert.Single(_h.Extraction.Requests);
        await _h.PollAtAsync(_t0.AddMinutes(75));
        Assert.Single(_h.Extraction.Requests);

        await FailingPollsAsync(6, 8);
        var second = Assert.Single(await NoticesAsync());
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(_t0.AddMinutes(90), Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions).Since);
    }

    [Fact]
    public async Task A_session_failing_on_its_own_raises_a_notice_naming_it_while_the_other_sessions_are_read()
    {
        _h.Extraction.AlwaysYields(Extracted.Nothing());
        _feed.Then(FeedPoll.Ok());
        await _h.PollAtAsync(_t0);
        for (var i = 1; i <= 3; i++)
        {
            _feed.Then(FeedPoll.Ok(
                SourcePoll.Failed(Session, SourceFailureKind.FormatNotUnderstood, "line 12 is not JSON"),
                SourcePoll.Ok(OtherSession, new Watermark("v" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
            await _h.PollAtAsync(_t0.AddMinutes(15 * i));
        }

        var notice = Assert.Single(await NoticesAsync());
        Assert.Equal((DecisionKind.SourceUnreachable, (SourceKey?)Session), (notice.Kind, notice.Source));
        Assert.Contains("line 12 is not JSON", Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions).DeepDive, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_provider_unreachable_at_three_polls_in_a_row_raises_one_notice_and_its_first_answer_withdraws_it()
    {
        _feed.Then(FeedPoll.Ok());
        _h.Extraction.Fails(ExtractionStatus.Unavailable);

        // A paste the provider cannot answer stays pending; only polls count towards the notice.
        var pasted = await _h.App.AddSourceTextAsync("I will write the ADR by Friday.", Ct);
        Assert.Equal(ExcerptStatus.Pending, pasted.Status);
        _h.Extraction.Fails(ExtractionStatus.Unavailable).Fails(ExtractionStatus.Unavailable);
        await _h.PollAtAsync(_t0.AddMinutes(15));
        await _h.PollAtAsync(_t0.AddMinutes(30));
        Assert.Empty(await NoticesAsync());

        _h.Extraction.Fails(ExtractionStatus.Unavailable);
        await _h.PollAtAsync(_t0.AddMinutes(45));

        var notice = Assert.Single(await NoticesAsync());
        Assert.Equal((DecisionKind.ProviderUnavailable, (PlanId?)null), (notice.Kind, notice.Plan));
        var shown = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);
        Assert.Equal((notice.Id, (DateTimeOffset?)_t0.AddMinutes(15)), (shown.Id, shown.Since));
        _h.Extraction.Fails(ExtractionStatus.Unavailable);
        await _h.PollAtAsync(_t0.AddMinutes(60));
        Assert.Equal([notice.Id], (await NoticesAsync()).Select(d => d.Id));

        _h.Extraction.Yields(Extracted.Nothing());
        await _h.PollAtAsync(_t0.AddMinutes(75));

        Assert.Empty(await NoticesAsync());
        Assert.Equal(ExcerptStatus.Analysed, Assert.Single(await _h.App.ListExcerptsAsync(Ct)).Status);
        Assert.Equal(0, (await _h.App.GetStatusAsync(Ct)).ExcerptsNotAnalysed);
    }

    // ---- A notice's card ----

    [Fact]
    public async Task A_feed_notices_card_names_the_feed_in_plain_words_and_since_when_in_its_title_keeps_its_key_and_the_technical_detail_behind_details_and_has_no_source_line()
    {
        _feed.Then(FeedPoll.Ok());
        await _h.PollAtAsync(_t0);
        await FailingPollsAsync(1, 3);

        var shown = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);

        // The feed's words in the title, its key behind "Details".
        Assert.Equal("Claude Code sessions cannot be read since Wed 4 Nov, 10:45", shown.Title);
        Assert.Contains("cc-sessions", shown.DeepDive, StringComparison.Ordinal);
        Assert.Contains("the folder cannot be read", shown.DeepDive, StringComparison.Ordinal);
        Assert.Null(shown.SourceLine);
    }

    [Fact]
    public async Task A_notice_about_one_source_names_it_in_the_words_its_feed_last_gave_and_keeps_its_key_and_the_detail_behind_details()
    {
        // The feed names the session while it can read it; failing, it names it no more, and the core keeps the earlier words.
        const string Words = "A Claude Code session in /work/billing-service";
        _h.Extraction.AlwaysYields(Extracted.Nothing());
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(Session, new Watermark("w1")) with { DisplayName = Words }));
        await _h.PollAtAsync(_t0);
        for (var n = 1; n <= 3; n++)
        {
            _feed.Then(FeedPoll.Ok(SourcePoll.Failed(Session, SourceFailureKind.FormatNotUnderstood, "line 12 is not JSON")));
            await _h.PollAtAsync(_t0.AddMinutes(15 * n));
        }

        var shown = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);

        Assert.Equal(Words + " cannot be read since Wed 4 Nov, 10:45", shown.Title);
        Assert.Contains("cc-session:s1", shown.DeepDive, StringComparison.Ordinal);
        Assert.Contains("line 12 is not JSON", shown.DeepDive, StringComparison.Ordinal);
        Assert.Null(shown.SourceLine);
    }

    [Fact]
    public async Task The_provider_notices_card_says_in_plain_words_that_the_provider_cannot_be_reached_and_keeps_the_technical_detail_behind_details()
    {
        _feed.Then(FeedPoll.Ok());
        await _h.PollAtAsync(_t0);
        _h.Extraction.Fails(ExtractionStatus.Unavailable);
        await _h.App.AddSourceTextAsync("I will write the ADR by Friday.", Ct);
        for (var n = 1; n <= 3; n++)
        {
            _h.Extraction.Fails(ExtractionStatus.Unavailable);
            await _h.PollAtAsync(_t0.AddMinutes(15 * n));
        }

        var shown = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);

        Assert.Equal(DecisionKind.ProviderUnavailable, shown.Kind);
        Assert.Equal("The LLM provider cannot be reached since Wed 4 Nov, 10:45", shown.Title);
        Assert.Contains("stubbed Unavailable", shown.DeepDive, StringComparison.Ordinal);
        Assert.Null(shown.SourceLine);
    }

    private SourceExcerpt Text(string text) =>
        new(SourceKind.ClaudeSession, _h.Time.GetUtcNow().AddMinutes(-5), "Claude Code session s1, project folder /work/billing-service, branch main", text);

    // Polls number first to last, 15 minutes apart after the first poll, each with the whole feed failing.
    private async Task FailingPollsAsync(int first, int last)
    {
        for (var n = first; n <= last; n++)
        {
            _feed.Then(FeedPoll.Failed(SourceFailureKind.Unreachable, "the folder cannot be read"));
            await _h.PollAtAsync(_t0.AddMinutes(15 * n));
        }
    }

    private async Task<List<Decision>> NoticesAsync() =>
        [.. (await _h.App.ListDecisionsAsync(Ct)).Where(d => d.Kind is DecisionKind.SourceUnreachable or DecisionKind.ProviderUnavailable)];
}
