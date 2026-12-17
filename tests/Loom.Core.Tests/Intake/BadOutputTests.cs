using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// What the core does with an extraction that failed. The bounded retry itself lives in the operation
/// layer and is covered there; here the operation has already given up.
/// </summary>
public sealed class BadOutputTests : IDisposable
{
    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    [Theory]
    [InlineData(ExtractionStatus.Truncated)]
    [InlineData(ExtractionStatus.Malformed)]
    [InlineData(ExtractionStatus.Refused)]
    public async Task Bad_output_builds_no_candidate_and_leaves_the_excerpt_not_analysed_with_the_reason(ExtractionStatus status)
    {
        _h.Extraction.Fails(status);

        var result = await _h.App.AddSourceTextAsync("I will write the ADR.", Ct);

        Assert.Equal(ExcerptStatus.NotAnalysed, result.Status);
        Assert.Null(result.Candidate);
        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
        var excerpt = Assert.Single(await _h.App.ListExcerptsAsync(Ct));
        Assert.Equal(ExcerptStatus.NotAnalysed, excerpt.Status);
        Assert.False(string.IsNullOrWhiteSpace(excerpt.Detail));
        Assert.Equal(1, (await _h.App.GetStatusAsync(Ct)).ExcerptsNotAnalysed);
    }

    [Fact]
    public async Task A_not_analysed_excerpt_waits_for_the_users_retry_and_is_not_retried_by_the_poll()
    {
        _h.Extraction.Fails(ExtractionStatus.Malformed);
        await _h.App.AddSourceTextAsync("I will write the ADR.", Ct);

        await _h.App.RunPollAsync(Ct);

        Assert.Single(_h.Extraction.Requests);
    }

    [Fact]
    public async Task Retrying_a_not_analysed_excerpt_analyses_the_same_text_again()
    {
        _h.Extraction.Fails(ExtractionStatus.Truncated).Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var failed = await _h.App.AddSourceTextAsync("I will write the ADR.", Ct);

        var retried = await _h.App.RetryExcerptAsync(failed.Excerpt, Ct);

        Assert.Equal(ExcerptStatus.Analysed, retried.Status);
        Assert.NotNull(retried.Candidate);
        Assert.Equal(_h.Extraction.Requests[0], _h.Extraction.Requests[1]);
        Assert.Null(Assert.Single(await _h.App.ListExcerptsAsync(Ct)).Detail);
    }

    [Fact]
    public async Task Retrying_an_analysed_excerpt_is_refused()
    {
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var analysed = await _h.App.AddSourceTextAsync("I will write the ADR.", Ct);

        await Assert.ThrowsAsync<Application.LoomCommandException>(() => _h.App.RetryExcerptAsync(analysed.Excerpt, Ct));
        Assert.Single(_h.Extraction.Requests);
    }

    [Fact]
    public async Task An_unreachable_provider_is_not_bad_output_the_excerpt_stays_pending_and_the_next_poll_analyses_it()
    {
        _h.Extraction.Fails(ExtractionStatus.Unavailable).Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));

        var first = await _h.App.AddSourceTextAsync("I will write the ADR.", Ct);
        var status = await _h.App.GetStatusAsync(Ct);
        Assert.Equal(ExcerptStatus.Pending, first.Status);
        Assert.Equal((1, 0), (status.ExcerptsPending, status.ExcerptsNotAnalysed));

        await _h.App.RunPollAsync(Ct);

        var excerpt = Assert.Single(await _h.App.ListExcerptsAsync(Ct));
        Assert.Equal(ExcerptStatus.Analysed, excerpt.Status);
        Assert.Equal(excerpt.Candidate, Assert.Single(await _h.App.ListCandidatesAsync(Ct)).Id);
    }

    [Fact]
    public async Task A_poll_never_analyses_an_analysed_excerpt_again()
    {
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        await _h.App.AddSourceTextAsync("I will write the ADR.", Ct);

        await _h.App.RunPollAsync(Ct);
        await _h.App.RunPollAsync(Ct);

        Assert.Single(_h.Extraction.Requests);
    }

    [Fact]
    public async Task Pasted_text_reaches_the_extraction_verbatim_as_pasted_text_with_the_users_name_and_the_paste_time()
    {
        const string text = "ok so\n- luca: load test\nme -> ADR by fri?? also  maybe dashboard\n";
        _h.Extraction.Yields(Extracted.Nothing());

        await _h.App.AddSourceTextAsync(text, Ct);

        // Line endings become LF and outer whitespace is trimmed, so that the same text pasted twice is one excerpt.
        var request = Assert.Single(_h.Extraction.Requests);
        Assert.Equal(SourceKind.PastedText, request.SourceKind);
        Assert.Equal(text.TrimEnd('\n'), request.Text);
        Assert.Equal(CoreHarness.Settings.UserName, request.UserName);
        Assert.Equal(_h.Time.GetUtcNow(), request.Timestamp);
    }

    [Fact]
    public async Task Excerpts_are_listed_oldest_first_whatever_their_status()
    {
        _h.Extraction.Fails(ExtractionStatus.Malformed).Fails(ExtractionStatus.Unavailable).Yields(Extracted.Nothing());
        var notAnalysed = await _h.App.AddSourceTextAsync("first", Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        var pending = await _h.App.AddSourceTextAsync("second", Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        var analysed = await _h.App.AddSourceTextAsync("third", Ct);

        var listed = await _h.App.ListExcerptsAsync(Ct);

        Assert.Equal([notAnalysed.Excerpt, pending.Excerpt, analysed.Excerpt], listed.Select(e => e.Id));
    }

    [Fact]
    public async Task The_excerpt_keeps_the_analysed_text_and_points_to_its_candidate()
    {
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));

        var result = await _h.App.AddSourceTextAsync("I will write the ADR.", Ct);

        var excerpt = Assert.Single(await _h.App.ListExcerptsAsync(Ct));
        Assert.Equal((result.Excerpt, "I will write the ADR.", SourceKind.PastedText), (excerpt.Id, excerpt.Text, excerpt.Kind));
        Assert.Equal(result.Candidate, excerpt.Candidate);
        Assert.StartsWith("pasted:", excerpt.Source.Value, StringComparison.Ordinal);
        Assert.Equal(PlanStatus.Candidate, Assert.Single(await _h.App.ListCandidatesAsync(Ct)).Status);
    }
}
