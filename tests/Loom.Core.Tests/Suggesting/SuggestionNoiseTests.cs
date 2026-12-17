using Loom.Core.Intake;
using Loom.Core.Noise;
using Loom.Core.Suggesting;
using static Loom.Core.Tests.Suggesting.SuggestionWorld;

namespace Loom.Core.Tests.Suggesting;

/// <summary>
/// Suggestions in the noise log, and nowhere a flyout looks:
/// a suggestion counts as shown, once, when the panel reports it shown on the selected Suggestions tab of a visible page
/// and never for a listing; acted on and ignored, it counts in the windows of 7 and 30 days; the counts give the types hidden now. A suggestion never raises
/// a flyout, is never in the digest and is never a decision. Its state, answer and plan, and a type shown again, survive a
/// restart. The clock starts on Wednesday 2026-11-04 at 10:30 in the test zone (+01:00).
/// </summary>
public sealed class SuggestionNoiseTests : IDisposable
{
    private readonly CoreHarness _h = new(settings: CoreHarness.Settings with { HideSuggestionsAfterIgnored = () => 2 });

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private async Task<NoiseCounts> NoiseAsync() => (await _h.App.GetStatusAsync(Ct)).Noise;

    [Fact]
    public async Task A_suggestion_counts_as_shown_once_when_the_panel_reports_it_shown_and_never_for_a_listing()
    {
        var ids = await PastedAsync(_h, "A retention dashboard", "An index on the ledger");

        await _h.App.ListSuggestionsAsync(null, Ct);
        await _h.App.ListSuggestionsAsync(SuggestionState.Open, Ct);
        Assert.Equal(0, (await NoiseAsync()).Last7Days.SuggestionsShown);

        await _h.App.SuggestionsShownAsync(ids, Ct);
        await _h.App.SuggestionsShownAsync(ids, Ct);
        Assert.Equal(2, (await NoiseAsync()).Last7Days.SuggestionsShown);

        var third = await OnePastedAsync(_h, "A runbook for the export");
        await _h.App.SuggestionsShownAsync([.. ids, third], Ct);

        Assert.Equal(3, (await NoiseAsync()).Last7Days.SuggestionsShown);
    }

    [Fact]
    public async Task A_report_logs_only_the_users_open_suggestions_and_leaves_an_answered_unknown_or_foreign_one_unlogged()
    {
        var ids = await PastedAsync(_h, "A retention dashboard", "An index on the ledger");
        await _h.App.IgnoreSuggestionAsync(ids[0], Ct);
        using var anna = Loom.Core.Application.LoomApp.Open(
            new OwnerId("anna"), new Loom.Core.Application.LoomPorts(_h.Store, _h.Extraction, _h.Time), CoreHarness.Settings);

        await _h.App.SuggestionsShownAsync([ids[0], SuggestionId.New()], Ct);
        await anna.SuggestionsShownAsync([ids[1]], Ct);

        Assert.Equal(0, (await NoiseAsync()).Last7Days.SuggestionsShown);
        Assert.Equal(0, (await anna.GetStatusAsync(Ct)).Noise.Last7Days.SuggestionsShown);
    }

    [Fact]
    public async Task Acted_and_ignored_suggestions_are_counted_in_the_windows_of_7_and_30_days()
    {
        var ids = await PastedAsync(_h, "A retention dashboard", "An index on the ledger", "A runbook for the export");
        await _h.App.IgnoreSuggestionAsync(ids[0], Ct);
        await _h.App.CaptureAsync("An index on the ledger", null, true, null, null, ids[1], Ct);
        _h.Time.Advance(TimeSpan.FromDays(8));
        await _h.App.IgnoreSuggestionAsync(ids[2], Ct);

        var noise = await NoiseAsync();

        Assert.Equal((0, 1), (noise.Last7Days.SuggestionsActed, noise.Last7Days.SuggestionsIgnored));
        Assert.Equal((1, 2), (noise.Last30Days.SuggestionsActed, noise.Last30Days.SuggestionsIgnored));
    }

    [Fact]
    public async Task The_counts_give_the_number_of_types_hidden_now()
    {
        var ids = await PastedAsync(_h, "A retention dashboard", "An index on the ledger");
        Assert.Equal(0, (await NoiseAsync()).SuggestionTypesHidden);

        await IgnoredAsync(_h, ids);
        Assert.Equal(1, (await NoiseAsync()).SuggestionTypesHidden);

        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.App.ShowSuggestionTypeAsync("pasted_text:note", Ct);
        Assert.Equal(0, (await NoiseAsync()).SuggestionTypesHidden);
    }

    [Fact]
    public async Task A_suggestion_never_raises_a_flyout_is_never_in_the_digest_and_is_never_a_decision()
    {
        await PastedAsync(_h, "A retention dashboard", "An index on the ledger");

        // Past the digest of 14:00 (the default digest times are the start of day and 14:00).
        await _h.PollAtAsync(new DateTimeOffset(2026, 11, 4, 13, 15, 0, TimeSpan.Zero));
        await _h.PollAtAsync(new DateTimeOffset(2026, 11, 5, 8, 15, 0, TimeSpan.Zero));

        Assert.Null(await _h.FlyoutAsync());
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));
        var panel = await _h.App.GetPanelAsync(Ct);
        Assert.Null(panel.Now);
        Assert.Equal(2, (await DefaultAsync(_h)).Suggestions.Count);
    }

    [Fact]
    public async Task A_suggestions_state_answer_and_plan_and_a_type_shown_again_survive_a_restart()
    {
        var ids = await PastedAsync(_h, "A retention dashboard", "An index on the ledger", "A runbook for the export", "A cache for the rates");
        await IgnoredAsync(_h, ids.Take(2));
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.App.ShowSuggestionTypeAsync("pasted_text:note", Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        var plan = (await _h.App.CaptureAsync("A runbook for the export", null, true, null, null, ids[2], Ct)).Plan.Id;
        var before = (await _h.App.ListSuggestionsAsync(SuggestionState.Ignored, Ct), await _h.App.ListSuggestionsAsync(SuggestionState.Acted, Ct));

        _h.Restart();

        Assert.Equal(before.Item1.Suggestions, (await _h.App.ListSuggestionsAsync(SuggestionState.Ignored, Ct)).Suggestions);
        Assert.Equal(before.Item2.Suggestions, (await _h.App.ListSuggestionsAsync(SuggestionState.Acted, Ct)).Suggestions);
        Assert.Equal(plan, (await OneAsync(_h, ids[2])).Plan);

        // Shown again before the restart: one more ignored does not hide the type.
        await IgnoredAsync(_h, [ids[3]]);
        Assert.Empty((await DefaultAsync(_h)).Hidden);
    }
}
