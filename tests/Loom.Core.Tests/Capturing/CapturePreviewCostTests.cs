using Loom.Core.Capturing;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Capturing;

/// <summary>
/// The capture's preview and a tracker whose lookups cost a Claude Code run: the preview, computed while the user types, asks no such tracker, so a reference it claims stays as
/// written there and costs nothing; saving the line looks it up and resolves it, and the calls of a Linear lookup made for a
/// saved line are recorded under <c>read_linear</c>, serving no excerpt. A tracker whose lookups are HTTP requests is still
/// asked in the preview. The capture reading takes a Linear key, <c>ABC-12</c>, as a reference only when a tracker claims
/// it. The trackers are faked at the level of their meaning.
/// </summary>
public sealed class CapturePreviewCostTests : IDisposable
{
    private const string ExportUuid = "5e6f7a8b-0000-4000-8000-000000000012";

    private static readonly ResolvedReference Ledger = Resolved.Pr(7101, "Migrate the ledger").Resolved!;
    private static readonly ResolvedReference ExportJob = Resolved.WorkItem(4512, "Split the export job").Resolved!;
    private static readonly ResolvedReference LinearExport = FakeLinearTracker.Issue("ABC-12", ExportUuid, "Split the export job").Resolved!;

    private static readonly ProviderCall Call =
        new("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, "claude-haiku-5-5", 9, 7400, 0, 61, 0.006);

    private readonly FakeWorkTracker _ado = new();
    private readonly FakeLinearTracker _linear = new();
    private readonly CoreHarness _h;

    public CapturePreviewCostTests()
    {
        _h = new CoreHarness(workTracker: _ado, linear: _linear);
        _ado.Claims("PR 7101", "pr 7101").Finds("pr 7101", Ledger);
        _linear.HasTeamKeys("ABC");
        _linear.Tracker.Claims("ABC-12", "ABC-12").Finds("ABC-12", LinearExport).HasStates(LinearExport, LinearStates.Default);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    // The first poll reads the team keys, so that the Linear tracker claims ABC-12.
    private Task KeysReadAsync() => _h.PollAtAsync(_h.Time.GetUtcNow());

    [Fact]
    public async Task A_linear_key_on_the_connector_route_costs_no_lookup_in_the_preview_and_is_resolved_when_the_line_is_saved()
    {
        const string Line = "Rilascia l'export quando ABC-12 è chiuso";
        await KeysReadAsync();

        var preview = await _h.App.PreviewCaptureAsync(Line, null, false, Ct);

        Assert.Empty(_linear.Tracker.Lookups);
        Assert.Empty(_linear.Tracker.StatesAsked);
        Assert.Empty(preview.Links);
        Assert.Contains("ABC-12", preview.Reading, StringComparison.Ordinal);
        Assert.DoesNotContain("condition", preview.Reading, StringComparison.Ordinal);

        var captured = await _h.App.CaptureAsync(Line, null, false, Ct);

        Assert.Equal(["ABC-12"], _linear.Tracker.Lookups);
        Assert.Equal("when ABC-12 reaches Done", captured.Reading);
        var step = Assert.Single(captured.Plan.Steps);
        Assert.Equal([new StepReference("ABC-12", LinearExport)], step.References);
        Assert.Equal(
            [new WorkItemStateTrigger(LinearExport, "Done", [.. LinearStates.Default.Select(s => s.Name)]) { Condition = "quando ABC-12 è chiuso" }],
            step.Triggers);
    }

    [Fact]
    public async Task On_the_key_route_a_linear_key_is_looked_up_in_the_preview_as_any_tracker_whose_lookups_are_requests()
    {
        _linear.LookupsCostARun = false;
        await KeysReadAsync();

        var preview = await _h.App.PreviewCaptureAsync("Rilascia l'export quando ABC-12 è chiuso", null, false, Ct);

        Assert.Equal(["ABC-12"], _linear.Tracker.Lookups);
        Assert.Equal("when ABC-12 reaches Done", preview.Reading);
    }

    [Fact]
    public async Task A_tracker_whose_lookups_are_requests_is_still_asked_in_the_preview_beside_one_whose_lookups_cost_a_run()
    {
        // Green on purpose today, as the preview asks every tracker: it pins that leaving the costly one out keeps the other.
        await KeysReadAsync();

        var preview = await _h.App.PreviewCaptureAsync("Aggiorna la wiki quando la PR 7101 è mergiata", null, false, Ct);

        Assert.Equal(["pr 7101"], _ado.Lookups);
        Assert.Equal("when PR 7101 is completed", preview.Reading);
        Assert.Empty(_linear.Tracker.Lookups);
    }

    [Fact]
    public async Task Any_tracker_whose_lookups_cost_a_run_is_left_out_of_the_preview_not_only_linear()
    {
        // The default tracker id: the references it finds carry it, as the tracker port requires.
        var costly = new FakeWorkTracker { LookupsCostARun = true };
        costly.Claims("bug 4512", "wi 4512").Finds("wi 4512", ExportJob).HasStates(ExportJob, TypeStates.Bug);
        using var h = new CoreHarness(workTracker: costly);
        const string Line = "Chiudi lo sprint quando il bug 4512 è chiuso";

        var preview = await h.App.PreviewCaptureAsync(Line, null, false, Ct);

        Assert.Empty(costly.Lookups);
        Assert.Contains("bug 4512", preview.Reading, StringComparison.Ordinal);
        Assert.DoesNotContain("condition", preview.Reading, StringComparison.Ordinal);

        var captured = await h.App.CaptureAsync(Line, null, false, Ct);

        Assert.Equal("when work item 4512 reaches Closed", captured.Reading);
        Assert.Equal([new StepReference("bug 4512", ExportJob)], Assert.Single(captured.Plan.Steps).References);
    }

    [Fact]
    public async Task The_calls_of_a_linear_lookup_and_states_for_a_saved_line_are_recorded_as_read_linear_serving_no_excerpt()
    {
        await KeysReadAsync();
        _linear.Tracker.CallsPerAnswer = [Call];

        await _h.App.PreviewCaptureAsync("Rilascia l'export quando ABC-12 è chiuso", null, false, Ct);
        await _h.App.CaptureAsync("Rilascia l'export quando ABC-12 è chiuso", null, false, Ct);

        using var store = _h.Store.ForOwner(_h.Owner);
        using var tx = store.Begin();
        var calls = tx.ProviderCalls.Of(LlmOperation.ReadLinear);
        // The lookup and the team's states, both of the save: the preview cost nothing.
        Assert.Equal([Call, Call], calls.Select(c => c.Call));
        Assert.All(calls, c => Assert.Null(c.Excerpt));
    }

    [Theory]
    [InlineData("Rinnova la ISO-9001 domani")]
    [InlineData("Rilascia l'export quando OPS-7 è chiuso")]
    public async Task A_key_form_no_tracker_claims_is_plain_text_not_a_reference(string line)
    {
        // Green on purpose today, as the capture reading has no key form: it pins that adding one keeps unclaimed text out.
        await KeysReadAsync();

        var captured = await _h.App.CaptureAsync(line, null, false, Ct);

        Assert.Empty(Assert.Single(captured.Plan.Steps).References);
    }
}
