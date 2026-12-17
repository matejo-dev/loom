using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Suggesting;
using Loom.Testing;
using static Loom.Core.Tests.Suggesting.SuggestionWorld;

namespace Loom.Core.Tests.Suggesting;

/// <summary>
/// Suggestions as a thing the user sees: every suggestion the extraction returns
/// is open, typed by the kind of its source (<c>&lt;source kind&gt;:note</c>) and labelled in words; the default view lists
/// the open ones of the last 14 days, newest first, with their source line written as a candidate's; one older than 14 days
/// is expired, listed nowhere by default and still answerable by its id; ignoring answers an open suggestion once, the
/// user's own only; the answered ones are listed by their state. The clock starts on Wednesday 2026-11-04 at 10:30
/// in the test zone (+01:00).
/// </summary>
public sealed class SuggestionTests : IDisposable
{
    private static readonly SourceKey Session = new("cc-session:s1");

    private readonly ScriptedFeed _feed = new("cc-sessions");
    private readonly CoreHarness _h;

    public SuggestionTests()
    {
        _h = new CoreHarness(feed: _feed);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    [Fact]
    public async Task A_suggestion_of_a_pasted_text_is_open_and_typed_by_its_source_kind_as_the_extraction_is_told_it_then_note()
    {
        var id = await OnePastedAsync(_h, "A retention dashboard");

        var shown = Assert.Single((await DefaultAsync(_h)).Suggestions);

        Assert.Equal(id, shown.Id);
        Assert.Equal(("pasted_text:note", "Pasted text · note", "A retention dashboard"), (shown.Type, shown.Label, shown.Text));
        Assert.Equal((SuggestionState.Open, (DateTimeOffset?)null, (PlanId?)null), (shown.State, shown.AnsweredAt, shown.Plan));
    }

    // The labels of the source kinds in words are loom's own wording.
    [Theory]
    [InlineData(SourceKind.ClaudeSession, "claude_session:note", "Claude session · note")]
    [InlineData(SourceKind.PrReview, "pr_review:note", "PR review · note")]
    [InlineData(SourceKind.WorkItem, "work_item:note", "Work item · note")]
    [InlineData(SourceKind.Transcript, "transcript:note", "Transcript · note")]
    public async Task A_suggestion_read_from_a_feed_takes_its_type_and_label_from_the_kind_of_its_source(SourceKind kind, string type, string label)
    {
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(
            Session, new Watermark("w1"), new SourceExcerpt(kind, _h.Time.GetUtcNow().AddMinutes(-5), "Claude Code session s1, project folder /work/billing-service", "USER: a dashboard would help."))));
        _h.Extraction.Yields(Extracted.With(suggestions: ["A retention dashboard"]));

        await _h.App.RunPollAsync(Ct);

        var shown = Assert.Single((await DefaultAsync(_h)).Suggestions);
        Assert.Equal((type, label), (shown.Type, shown.Label));
    }

    // The suggestion list names the kind "Codex session".
    [Fact]
    public void A_suggestion_read_from_a_codex_session_is_labelled_as_one() =>
        Assert.Equal("Codex session · note", SuggestionTypes.Label(SuggestionTypes.Note(SourceKind.CodexSession)));

    [Theory]
    [InlineData("pasted_text:note", "Pasted text · note")]
    [InlineData("pr_review:send_message", "PR review · message")]
    [InlineData("work_item:review_pull_request", "Work item · PR review")]
    [InlineData("unheard_of", "unheard_of")]
    public void A_type_in_words_is_its_source_kind_in_words_a_middle_dot_then_note_or_the_kind_of_work_and_an_unknown_one_is_shown_as_it_is(string type, string label)
    {
        Assert.Equal(label, SuggestionTypes.Label(type));
    }

    [Fact]
    public async Task The_default_view_lists_the_open_suggestions_newest_first_each_with_its_source_line_written_as_a_candidates()
    {
        var first = await OnePastedAsync(_h, "A retention dashboard");
        _h.Time.Advance(TimeSpan.FromHours(2));
        var second = await OnePastedAsync(_h, "An index on the ledger");

        var listing = await DefaultAsync(_h);

        Assert.Equal([second, first], listing.Suggestions.Select(s => s.Id));
        Assert.Equal(["pasted text, Wed 4 Nov, 12:30", "pasted text, Wed 4 Nov, 10:30"], listing.Suggestions.Select(s => s.SourceLine));
        Assert.Equal(_h.Time.GetUtcNow(), listing.Suggestions[0].CreatedAt);
        Assert.Empty(listing.Hidden);
    }

    [Fact]
    public async Task An_open_suggestion_older_than_14_days_is_listed_nowhere_by_default_but_listed_open_and_answerable_by_its_id()
    {
        var old = await OnePastedAsync(_h, "A retention dashboard");

        _h.Time.Advance(TimeSpan.FromDays(14));
        Assert.Equal([old], (await DefaultAsync(_h)).Suggestions.Select(s => s.Id));

        _h.Time.Advance(TimeSpan.FromMinutes(1));
        var fresh = await OnePastedAsync(_h, "An index on the ledger");

        Assert.Equal([fresh], (await DefaultAsync(_h)).Suggestions.Select(s => s.Id));
        Assert.Equal([fresh, old], (await _h.App.ListSuggestionsAsync(SuggestionState.Open, Ct)).Suggestions.Select(s => s.Id));

        await _h.App.IgnoreSuggestionAsync(old, Ct);

        Assert.Equal(SuggestionState.Ignored, (await OneAsync(_h, old)).State);
    }

    [Fact]
    public async Task Ignoring_an_open_suggestion_makes_it_ignored_now_and_it_moves_from_the_default_view_to_the_ignored_ones()
    {
        var kept = await OnePastedAsync(_h, "A retention dashboard");
        var ignored = await OnePastedAsync(_h, "An index on the ledger");
        _h.Time.Advance(TimeSpan.FromMinutes(5));

        var after = await _h.App.IgnoreSuggestionAsync(ignored, Ct);

        Assert.Equal([kept], after.Suggestions.Select(s => s.Id));
        Assert.Equal([kept], (await DefaultAsync(_h)).Suggestions.Select(s => s.Id));
        var listed = Assert.Single((await _h.App.ListSuggestionsAsync(SuggestionState.Ignored, Ct)).Suggestions);
        Assert.Equal((ignored, SuggestionState.Ignored, (DateTimeOffset?)_h.Time.GetUtcNow(), (PlanId?)null), (listed.Id, listed.State, listed.AnsweredAt, listed.Plan));
    }

    [Fact]
    public async Task A_suggestion_already_ignored_or_acted_on_or_unknown_is_refused_and_nothing_changes()
    {
        var ignored = await OnePastedAsync(_h, "A retention dashboard");
        var acted = await OnePastedAsync(_h, "An index on the ledger");
        await _h.App.IgnoreSuggestionAsync(ignored, Ct);
        var captured = await _h.App.CaptureAsync("An index on the ledger", null, noReminder: true, image: null, meeting: null, acted, Ct);
        var answeredAt = _h.Time.GetUtcNow();
        _h.Time.Advance(TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.IgnoreSuggestionAsync(ignored, Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.IgnoreSuggestionAsync(acted, Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.IgnoreSuggestionAsync(SuggestionId.New(), Ct));

        Assert.Equal((SuggestionState.Ignored, (DateTimeOffset?)answeredAt), ((await OneAsync(_h, ignored)).State, (await OneAsync(_h, ignored)).AnsweredAt));
        Assert.Equal((SuggestionState.Acted, (PlanId?)captured.Plan.Id), ((await OneAsync(_h, acted)).State, (await OneAsync(_h, acted)).Plan));
    }

    [Fact]
    public async Task Another_owner_can_neither_read_nor_ignore_nor_act_on_the_users_suggestion_which_stays_open()
    {
        var mine = await OnePastedAsync(_h, "A retention dashboard");
        using var anna = LoomApp.Open(new OwnerId("anna"), new LoomPorts(_h.Store, _h.Extraction, _h.Time), CoreHarness.Settings);

        Assert.Empty((await anna.ListSuggestionsAsync(null, Ct)).Suggestions);
        Assert.Empty((await anna.ListSuggestionsAsync(SuggestionState.Open, Ct)).Suggestions);
        await Assert.ThrowsAsync<LoomCommandException>(() => anna.IgnoreSuggestionAsync(mine, Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => anna.CaptureAsync("A retention dashboard", null, true, null, null, mine, Ct));

        Assert.Empty(await anna.ListPlansAsync(Ct));
        Assert.Equal(SuggestionState.Open, (await OneAsync(_h, mine)).State);
    }

    [Fact]
    public async Task The_answered_suggestions_are_listed_by_their_state_newest_answer_first_an_acted_one_with_its_plan()
    {
        var ids = await PastedAsync(_h, "A retention dashboard", "An index on the ledger", "A runbook for the export", "A cache for the rates");
        await IgnoredAsync(_h, [ids[0], ids[2]]);
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        var firstPlan = (await _h.App.CaptureAsync("An index on the ledger", null, true, null, null, ids[1], Ct)).Plan.Id;
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        var secondPlan = (await _h.App.CaptureAsync("A cache for the rates", null, true, null, null, ids[3], Ct)).Plan.Id;

        var ignored = await _h.App.ListSuggestionsAsync(SuggestionState.Ignored, Ct);
        var acted = await _h.App.ListSuggestionsAsync(SuggestionState.Acted, Ct);

        Assert.Equal([ids[2], ids[0]], ignored.Suggestions.Select(s => s.Id));
        Assert.Equal([ids[3], ids[1]], acted.Suggestions.Select(s => s.Id));
        Assert.Equal([(PlanId?)secondPlan, firstPlan], acted.Suggestions.Select(s => s.Plan));
        Assert.Empty((await DefaultAsync(_h)).Suggestions);
    }
}
