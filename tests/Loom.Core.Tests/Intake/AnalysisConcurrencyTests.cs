using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// The LLM call of an analysis runs outside the application's one-at-a-time section: commands and
/// queries go on while an extraction is in progress, and an excerpt being analysed is never analysed twice.
/// </summary>
public sealed class AnalysisConcurrencyTests : IDisposable
{
    // Bounds every wait on work that must not block; a test that hits it has found a read stuck behind the LLM.
    private static readonly TimeSpan NotBlocked = TimeSpan.FromSeconds(10);

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    [Fact]
    public async Task Queries_answer_while_an_extraction_is_in_progress_and_show_the_text_pending()
    {
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var held = _h.Extraction.HoldNext();
        var paste = _h.App.AddSourceTextAsync("I will write the ADR.", Ct);
        await held.Arrived.WaitAsync(NotBlocked, Ct);

        var excerpts = await _h.App.ListExcerptsAsync(Ct).WaitAsync(NotBlocked, Ct);
        var status = await _h.App.GetStatusAsync(Ct).WaitAsync(NotBlocked, Ct);

        Assert.Equal(ExcerptStatus.Pending, Assert.Single(excerpts).Status);
        Assert.Equal(1, status.ExcerptsPending);
        held.Release();
        Assert.Equal(ExcerptStatus.Analysed, (await paste).Status);
    }

    [Fact]
    public async Task A_candidate_can_be_confirmed_while_another_text_is_being_analysed()
    {
        var first = await _h.CandidateAsync(Extracted.Manual("Write the ADR"));
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Book the room")));
        var held = _h.Extraction.HoldNext();
        var paste = _h.App.AddSourceTextAsync("I will book the room.", Ct);
        await held.Arrived.WaitAsync(NotBlocked, Ct);

        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct).WaitAsync(NotBlocked, Ct);

        held.Release();
        await paste;
        Assert.Single(await _h.App.ListPlansAsync(Ct));
        Assert.Single(await _h.App.ListCandidatesAsync(Ct));
    }

    [Fact]
    public async Task A_poll_skips_a_text_being_analysed_so_it_is_analysed_once()
    {
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var held = _h.Extraction.HoldNext();
        var paste = _h.App.AddSourceTextAsync("I will write the ADR.", Ct);
        await held.Arrived.WaitAsync(NotBlocked, Ct);

        await _h.App.RunPollAsync(Ct).WaitAsync(NotBlocked, Ct);

        held.Release();
        await paste;
        Assert.Single(_h.Extraction.Requests);
        Assert.Single(await _h.App.ListCandidatesAsync(Ct));
    }

    [Fact]
    public async Task Retrying_a_text_being_analysed_is_refused_and_changes_nothing()
    {
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var held = _h.Extraction.HoldNext();
        var paste = _h.App.AddSourceTextAsync("I will write the ADR.", Ct);
        await held.Arrived.WaitAsync(NotBlocked, Ct);
        var excerpt = Assert.Single(await _h.App.ListExcerptsAsync(Ct).WaitAsync(NotBlocked, Ct));

        var ex = await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.RetryExcerptAsync(excerpt.Id, Ct).WaitAsync(NotBlocked, Ct));

        Assert.Contains("being analysed", ex.Message, StringComparison.Ordinal);
        held.Release();
        await paste;
        Assert.Single(_h.Extraction.Requests);
    }

    [Fact]
    public async Task Pasting_the_same_text_while_it_is_being_analysed_reports_it_already_seen()
    {
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var held = _h.Extraction.HoldNext();
        var paste = _h.App.AddSourceTextAsync("I will write the ADR.", Ct);
        await held.Arrived.WaitAsync(NotBlocked, Ct);

        var again = await _h.App.AddSourceTextAsync("I will write the ADR.", Ct).WaitAsync(NotBlocked, Ct);

        Assert.True(again.AlreadySeen);
        Assert.Equal(ExcerptStatus.Pending, again.Status);
        held.Release();
        await paste;
        Assert.Single(_h.Extraction.Requests);
    }

    [Fact]
    public async Task An_analysis_cancelled_during_the_extraction_leaves_the_text_pending_for_the_next_poll()
    {
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var held = _h.Extraction.HoldNext();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var paste = _h.App.AddSourceTextAsync("I will write the ADR.", cancel.Token);
        await held.Arrived.WaitAsync(NotBlocked, Ct);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => paste);

        Assert.Equal(ExcerptStatus.Pending, Assert.Single(await _h.App.ListExcerptsAsync(Ct)).Status);
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        await _h.App.RunPollAsync(Ct);
        Assert.Equal(ExcerptStatus.Analysed, Assert.Single(await _h.App.ListExcerptsAsync(Ct)).Status);
        Assert.Single(await _h.App.ListCandidatesAsync(Ct));
    }
}
