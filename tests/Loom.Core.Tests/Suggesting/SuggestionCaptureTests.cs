using Loom.Core.Application;
using Loom.Core.Capturing;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Testing;
using static Loom.Core.Tests.Suggesting.SuggestionWorld;

namespace Loom.Core.Tests.Suggesting;

/// <summary>
/// Acting on a suggestion: the capture takes the suggestion it writes down; saved, in
/// the same transaction as the step, the suggestion is acted on, pointing to the plan of the private item made. A suggestion
/// not open, or unknown, is refused and nothing is saved; a capture refused or cancelled leaves the suggestion open. The clock
/// starts on Wednesday 2026-11-04 at 10:30 in the test zone (+01:00).
/// </summary>
public sealed class SuggestionCaptureTests : IDisposable
{
    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    [Fact]
    public async Task Writing_a_suggestion_down_saves_its_private_item_and_makes_it_acted_pointing_to_the_plan_made()
    {
        var id = await OnePastedAsync(_h, "A retention dashboard");
        _h.Time.Advance(TimeSpan.FromMinutes(3));

        var captured = await _h.App.CaptureAsync("A retention dashboard tomorrow at 10", null, false, null, null, id, Ct);

        var plan = Assert.Single(await _h.App.ListPlansAsync(Ct));
        Assert.Equal(captured.Plan.Id, plan.Id);
        Assert.True(plan.Private);
        Assert.Equal("A retention dashboard tomorrow at 10", Assert.Single(plan.Steps).Description);
        var acted = await OneAsync(_h, id);
        Assert.Equal((SuggestionState.Acted, (DateTimeOffset?)_h.Time.GetUtcNow(), (PlanId?)plan.Id), (acted.State, acted.AnsweredAt, acted.Plan));
        Assert.Empty((await DefaultAsync(_h)).Suggestions);
    }

    // The box's "Undo" puts the suggestion back.
    [Fact]
    public async Task Undoing_the_boxs_save_drops_its_step_and_reopens_the_suggestion_it_acted_on()
    {
        var id = await OnePastedAsync(_h, "A retention dashboard");
        var captured = await _h.App.CaptureAsync("A retention dashboard tomorrow", null, false, null, null, id, Ct);
        _h.Time.Advance(TimeSpan.FromSeconds(3));

        await _h.App.UndoCaptureAsync(captured.Step, Ct);

        Assert.Equal(Loom.Core.Plans.StepState.Dropped, (await _h.StepAsync(captured.Plan.Id, captured.Step)).State);
        var reopened = await OneAsync(_h, id);
        Assert.Equal((SuggestionState.Open, (DateTimeOffset?)null, (PlanId?)null), (reopened.State, reopened.AnsweredAt, reopened.Plan));
        Assert.Equal([id], (await DefaultAsync(_h)).Suggestions.Select(s => s.Id));

        // The noise log is append-only: the act stays logged, and nothing logs a capture undone.
        Assert.Equal(1, (await _h.App.GetStatusAsync(Ct)).Noise.Last7Days.SuggestionsActed);
    }

    [Fact]
    public async Task Undoing_a_boxs_save_with_no_suggestion_only_drops_its_step()
    {
        var id = await OnePastedAsync(_h, "A retention dashboard");
        var captured = await _h.App.CaptureAsync("Comprare il latte", null, true, null, null, suggestion: null, Ct);

        await _h.App.UndoCaptureAsync(captured.Step, Ct);

        Assert.Equal(Loom.Core.Plans.StepState.Dropped, (await _h.StepAsync(captured.Plan.Id, captured.Step)).State);
        Assert.Equal(SuggestionState.Open, (await OneAsync(_h, id)).State);
    }

    [Fact]
    public async Task Dropping_the_step_of_a_suggestion_acted_on_leaves_the_suggestion_acted_on()
    {
        var id = await OnePastedAsync(_h, "A retention dashboard");
        var captured = await _h.App.CaptureAsync("A retention dashboard tomorrow", null, false, null, null, id, Ct);

        await _h.App.DropStepAsync(captured.Step, Ct);

        Assert.Equal((SuggestionState.Acted, (PlanId?)captured.Plan.Id), ((await OneAsync(_h, id)).State, (await OneAsync(_h, id)).Plan));
    }

    [Fact]
    public async Task A_line_written_down_with_no_suggestion_answers_none()
    {
        var id = await OnePastedAsync(_h, "A retention dashboard");

        await _h.App.CaptureAsync("A retention dashboard", null, true, null, null, suggestion: null, Ct);

        Assert.Equal(SuggestionState.Open, (await OneAsync(_h, id)).State);
    }

    [Theory]
    [InlineData("ignored")]
    [InlineData("acted")]
    [InlineData("unknown")]
    public async Task A_suggestion_not_open_or_unknown_is_refused_and_nothing_is_saved(string which)
    {
        var id = await OnePastedAsync(_h, "A retention dashboard");
        switch (which)
        {
            case "ignored":
                await _h.App.IgnoreSuggestionAsync(id, Ct);
                break;
            case "acted":
                await _h.App.CaptureAsync("A retention dashboard", null, true, null, null, id, Ct);
                break;
            default:
                id = SuggestionId.New();
                break;
        }

        var plansBefore = (await _h.App.ListPlansAsync(Ct)).Count;

        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.CaptureAsync("A retention dashboard again", null, true, null, null, id, Ct));

        Assert.Equal(plansBefore, (await _h.App.ListPlansAsync(Ct)).Count);
        Assert.DoesNotContain(await _h.App.ListExcerptsAsync(Ct), e => e.Text == "A retention dashboard again");
    }

    [Fact]
    public async Task A_capture_refused_leaves_the_suggestion_open_and_saves_nothing()
    {
        using var asking = new CoreHarness(settings: CoreHarness.Settings with { NoDate = NoDate.Ask });
        var id = await OnePastedAsync(asking, "A retention dashboard");

        await Assert.ThrowsAsync<LoomCommandException>(() => asking.App.CaptureAsync("A retention dashboard", null, false, null, null, id, Ct));

        Assert.Empty(await asking.App.ListPlansAsync(Ct));
        Assert.Equal(SuggestionState.Open, (await OneAsync(asking, id)).State);
    }

    [Fact]
    public async Task A_capture_cancelled_leaves_the_suggestion_open_and_saves_nothing()
    {
        var id = await OnePastedAsync(_h, "A retention dashboard");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _h.App.CaptureAsync("A retention dashboard", null, true, null, null, id, cancelled.Token));

        Assert.Empty(await _h.App.ListPlansAsync(Ct));
        Assert.Equal(SuggestionState.Open, (await OneAsync(_h, id)).State);
    }

    [Fact]
    public async Task A_suggestion_written_down_with_an_image_is_refused_whole_when_it_is_not_open_and_no_image_file_is_left()
    {
        var id = await OnePastedAsync(_h, "A retention dashboard");
        await _h.App.IgnoreSuggestionAsync(id, Ct);

        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.CaptureAsync("A retention dashboard", null, true, TestImages.Png, null, id, Ct));

        Assert.Empty(await _h.App.ListPlansAsync(Ct));
        Assert.False(Directory.Exists(_h.Store.ImagesFolder) && Directory.EnumerateFiles(_h.Store.ImagesFolder).Any(), "no image file is left");
    }
}
