using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Suggesting;
using Loom.Testing;
using static Loom.Core.Tests.Suggesting.SuggestionWorld;

namespace Loom.Core.Tests.Suggesting;

/// <summary>
/// Hidden types: a type is hidden when, since the later of its last acted
/// suggestion and the last time the user showed it again, as many of its suggestions were ignored as
/// <c>Suggestions:HideAfterIgnored</c> says (8 by default, read at each listing). A hidden type's open suggestions leave the
/// default view and stay open, answerable by their id; the listing names each hidden type with how many were ignored and
/// since when; "show again" restarts its count and shows it at once, and is refused for a type that is not hidden. The clock
/// starts on Wednesday 2026-11-04 at 10:30 in the test zone (+01:00); each suggestion is ignored a minute after the one before.
/// </summary>
public sealed class SuggestionHidingTests : IDisposable
{
    private const string Pasted = "pasted_text:note";

    private static readonly string[] Nine =
    [
        "A retention dashboard", "An index on the ledger", "A runbook for the export", "A cache for the rates", "A test for the parser",
        "A script for the backups", "A page for the on-call", "A check on the quotas", "A note on the rollout",
    ];

    // The setting as the daemon asks it at each read: the test changes it between reads.
    private int _hideAfter = SuggestionTypes.DefaultHideAfterIgnored;
    private readonly ScriptedFeed _feed = new("cc-sessions");
    private readonly CoreHarness _h;

    public SuggestionHidingTests()
    {
        _h = new CoreHarness(feed: _feed, settings: CoreHarness.Settings with { HideSuggestionsAfterIgnored = () => _hideAfter });
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    // A suggestion of another type: one a Claude Code session suggests.
    private async Task<SuggestionId> FromASessionAsync(string text)
    {
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(
            new SourceKey("cc-session:" + Guid.NewGuid().ToString("N")),
            new Watermark("w"),
            new SourceExcerpt(SourceKind.ClaudeSession, _h.Time.GetUtcNow(), "Claude Code session s1, project folder /work/billing-service", "USER: " + text))));
        _h.Extraction.Yields(Extracted.With(suggestions: [text]));
        await _h.App.RunPollAsync(Ct);
        return (await _h.App.ListSuggestionsAsync(SuggestionState.Open, Ct)).Suggestions.First(s => s.Text == text).Id;
    }

    [Fact]
    public async Task Eight_ignored_suggestions_of_one_type_hide_it_and_the_listing_says_how_many_and_since_when()
    {
        var pasted = await PastedAsync(_h, Nine);
        var session = await FromASessionAsync("A dashboard for the sessions");

        await IgnoredAsync(_h, pasted.Take(7));
        Assert.Empty((await DefaultAsync(_h)).Hidden);
        Assert.Contains(pasted[8], (await DefaultAsync(_h)).Suggestions.Select(s => s.Id));

        await IgnoredAsync(_h, [pasted[7]]);
        var eighthAt = _h.Time.GetUtcNow();
        _h.Time.Advance(TimeSpan.FromHours(1));

        var listing = await DefaultAsync(_h);
        Assert.Equal([session], listing.Suggestions.Select(s => s.Id));
        var hidden = Assert.Single(listing.Hidden);
        Assert.Equal(new HiddenSuggestionType(Pasted, "Pasted text · note", 8, eighthAt), hidden);
    }

    [Fact]
    public async Task A_hidden_types_open_suggestions_stay_open_and_answerable_by_their_id()
    {
        var pasted = await PastedAsync(_h, Nine);
        await IgnoredAsync(_h, pasted.Take(8));

        Assert.Contains(pasted[8], (await _h.App.ListSuggestionsAsync(SuggestionState.Open, Ct)).Suggestions.Select(s => s.Id));
        var captured = await _h.App.CaptureAsync("A note on the rollout", null, true, null, null, pasted[8], Ct);

        Assert.Equal((SuggestionState.Acted, (PlanId?)captured.Plan.Id), ((await OneAsync(_h, pasted[8])).State, (await OneAsync(_h, pasted[8])).Plan));
    }

    [Fact]
    public async Task A_suggestion_acted_on_restarts_the_count_of_its_type()
    {
        var before = await PastedAsync(_h, Nine);
        var after = await PastedAsync(_h, Nine);
        await IgnoredAsync(_h, before.Take(7));
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.App.CaptureAsync("A note on the rollout", null, true, null, null, before[8], Ct);

        await IgnoredAsync(_h, after.Take(7));
        Assert.Empty((await DefaultAsync(_h)).Hidden);

        await IgnoredAsync(_h, [after[7]]);

        var hidden = Assert.Single((await DefaultAsync(_h)).Hidden);
        Assert.Equal((Pasted, 8, _h.Time.GetUtcNow()), (hidden.Type, hidden.Ignored, hidden.Since));
    }

    [Fact]
    public async Task Show_again_shows_the_type_at_once_and_its_count_restarts_from_then()
    {
        var first = await PastedAsync(_h, Nine);
        var second = await PastedAsync(_h, Nine);
        await IgnoredAsync(_h, first.Take(8));
        _h.Time.Advance(TimeSpan.FromMinutes(1));

        var shown = await _h.App.ShowSuggestionTypeAsync(Pasted, Ct);

        Assert.Empty(shown.Hidden);
        Assert.Contains(first[8], shown.Suggestions.Select(s => s.Id));
        Assert.Equal(10, (await DefaultAsync(_h)).Suggestions.Count);

        await IgnoredAsync(_h, second.Take(7));
        Assert.Empty((await DefaultAsync(_h)).Hidden);

        await IgnoredAsync(_h, [second[7]]);
        var hidden = Assert.Single((await DefaultAsync(_h)).Hidden);
        Assert.Equal((8, _h.Time.GetUtcNow()), (hidden.Ignored, hidden.Since));
    }

    [Fact]
    public async Task Showing_a_type_that_is_not_hidden_is_refused_and_nothing_changes()
    {
        var pasted = await PastedAsync(_h, Nine);
        await IgnoredAsync(_h, pasted.Take(7));

        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.ShowSuggestionTypeAsync(Pasted, Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.ShowSuggestionTypeAsync("unheard_of", Ct));

        // The refused "show again" restarted nothing: the eighth hides the type.
        await IgnoredAsync(_h, [pasted[7]]);
        Assert.Equal(8, Assert.Single((await DefaultAsync(_h)).Hidden).Ignored);
    }

    [Fact]
    public async Task The_setting_hides_a_type_after_as_many_ignored_suggestions_as_it_says_now_read_at_each_listing()
    {
        _hideAfter = 3;
        var pasted = await PastedAsync(_h, Nine);
        await IgnoredAsync(_h, pasted.Take(3));
        Assert.Equal(3, Assert.Single((await DefaultAsync(_h)).Hidden).Ignored);

        _hideAfter = 5;
        Assert.Empty((await DefaultAsync(_h)).Hidden);
        Assert.Equal(6, (await DefaultAsync(_h)).Suggestions.Count);

        await IgnoredAsync(_h, pasted.Skip(3).Take(2));
        var hidden = Assert.Single((await DefaultAsync(_h)).Hidden);
        Assert.Equal((5, _h.Time.GetUtcNow()), (hidden.Ignored, hidden.Since));
    }

    [Fact]
    public async Task Ignoring_past_the_setting_counts_every_ignored_suggestion_and_the_type_stays_hidden_since_it_reached_it()
    {
        _hideAfter = 2;
        var pasted = await PastedAsync(_h, Nine);
        await IgnoredAsync(_h, pasted.Take(2));
        var hiddenAt = _h.Time.GetUtcNow();

        await IgnoredAsync(_h, [pasted[2]]);

        Assert.Equal(new HiddenSuggestionType(Pasted, "Pasted text · note", 3, hiddenAt), Assert.Single((await DefaultAsync(_h)).Hidden));
    }
}
