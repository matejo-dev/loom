using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// The analysis record: every ok answer of the extraction is kept beside the excerpt it
/// analysed, with when it came, the prompt version, the model the service reported, the result exactly as returned and
/// the steps same-source deduplication did not propose; an answer that is not ok leaves nothing beside the excerpt's
/// status. It is what a commitment the user expected and never saw is diagnosed from afterwards.
/// </summary>
public sealed class AnalysisRecordTests : IDisposable
{
    private static readonly SourceKey Session = new("cc-session:s1");

    private readonly ScriptedFeed _feed = new("cc-sessions");
    private readonly CoreHarness _h;
    private int _reads;

    public AnalysisRecordTests()
    {
        _h = new CoreHarness(feed: _feed);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static ExtractedStep Cleanup() =>
        new(ExtractedAction.CreateWorkItem, ExtractedTrigger.PrCompleted, [], ["PR 1301"], null, "Create the work item to drop LEDGER_OLD");

    private static ExtractedStep Runbook() => Extracted.Manual("Update the runbook", ExtractedAction.WriteDocument, "runbook");

    // Records with list members compare their lists by reference; their JSON compares them by content.
    private static void AssertSame<T>(T expected, T actual) =>
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));

    private async Task<IReadOnlyList<Analysis>> AnalysesAsync(ExcerptId excerpt) =>
        Assert.IsType<ExcerptAnalyses>(await _h.App.ListAnalysesAsync(excerpt, Ct)).Analyses;

    /// <summary>One poll in which the session grew and its new excerpt yields <paramref name="result"/>; returns that excerpt.</summary>
    private async Task<Excerpt> ReadAsync(ExtractionResult result)
    {
        _reads++;
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(
            Session,
            new Watermark($"w{_reads}"),
            new SourceExcerpt(SourceKind.ClaudeSession, _h.Time.GetUtcNow(), "Claude Code session", $"USER: part {_reads} of the session"))));
        _h.Extraction.Yields(result);
        await _h.App.RunPollAsync(Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(15));
        return (await _h.App.ListExcerptsAsync(Ct))[^1];
    }

    [Fact]
    public async Task An_answer_with_nothing_for_the_user_is_kept_with_its_excerpt_prompt_version_model_and_whole_result()
    {
        var answer = Extracted.With(
            suggestions: ["A retention dashboard"],
            commitmentsByOthers: [new CommitmentByOther("Luca Moretti", "reruns the load test on Friday")]);
        _h.Extraction.Yields(answer);
        var at = _h.Time.GetUtcNow();

        var intake = await _h.App.AddSourceTextAsync("Luca reruns the load test on Friday; a retention dashboard would help.", Ct);

        Assert.Null(intake.Candidate);
        var analysis = Assert.Single(await AnalysesAsync(intake.Excerpt));
        Assert.Equal(intake.Excerpt, analysis.Excerpt);
        Assert.Equal(at, analysis.At);
        Assert.Equal(StubExtraction.PromptVersion, analysis.PromptVersion);
        Assert.Equal(StubExtraction.Model, analysis.Model);
        AssertSame(answer, analysis.Result);
        Assert.Empty(analysis.Dropped);
    }

    [Fact]
    public async Task An_answer_with_steps_is_kept_beside_the_candidate_it_became()
    {
        var answer = Extracted.Plan(Extracted.Manual("Write the ADR"), Extracted.AfterPrevious("Share it"));
        _h.Extraction.Yields(answer);

        var intake = await _h.App.AddSourceTextAsync("I will write the ADR and then share it.", Ct);

        Assert.NotNull(intake.Candidate);
        AssertSame(answer, Assert.Single(await AnalysesAsync(intake.Excerpt)).Result);
    }

    [Fact]
    public async Task A_step_not_proposed_again_from_the_same_source_is_kept_in_the_analysis_with_the_step_it_repeats()
    {
        await ReadAsync(Extracted.Plan(Cleanup()));
        var first = Assert.Single(await _h.App.ListCandidatesAsync(Ct));
        await _h.App.ConfirmCandidateAsync(first.Id, null, Ct);
        var answer = Extracted.Plan(Cleanup(), Runbook());

        var excerpt = await ReadAsync(answer);

        var candidate = Assert.Single(await _h.App.ListCandidatesAsync(Ct));
        Assert.Equal("Update the runbook", Assert.Single(candidate.Steps).Description);
        var analysis = Assert.Single(await AnalysesAsync(excerpt.Id));
        AssertSame(answer, analysis.Result);
        var dropped = Assert.Single(analysis.Dropped);
        AssertSame(Cleanup(), dropped.Step);
        Assert.Equal(first.Id, dropped.Plan);
        Assert.Equal(Assert.Single(first.Steps).Id, dropped.Repeats);
    }

    [Fact]
    public async Task A_step_marked_as_a_possible_duplicate_is_proposed_so_the_analysis_lists_no_drop()
    {
        await ReadAsync(Extracted.Plan(Cleanup()));

        var excerpt = await ReadAsync(Extracted.Plan(Cleanup() with { Description = "Open the work item that removes LEDGER_OLD" }));

        Assert.Equal(2, (await _h.App.ListCandidatesAsync(Ct)).Count);
        Assert.Empty(Assert.Single(await AnalysesAsync(excerpt.Id)).Dropped);
    }

    [Fact]
    public async Task A_step_kept_because_the_next_step_waits_on_it_is_proposed_so_the_analysis_lists_no_drop()
    {
        await ReadAsync(Extracted.Plan(Cleanup()));

        var excerpt = await ReadAsync(Extracted.Plan(Cleanup(), Extracted.AfterPrevious("Tell Luca the item is open")));

        Assert.Equal(2, (await _h.App.ListCandidatesAsync(Ct)).Count);
        Assert.Empty(Assert.Single(await AnalysesAsync(excerpt.Id)).Dropped);
    }

    [Theory]
    [InlineData(ExtractionStatus.Truncated)]
    [InlineData(ExtractionStatus.Refused)]
    [InlineData(ExtractionStatus.Malformed)]
    [InlineData(ExtractionStatus.Unavailable)]
    public async Task An_answer_that_is_not_ok_leaves_no_analysis(ExtractionStatus status)
    {
        _h.Extraction.Fails(status);

        var intake = await _h.App.AddSourceTextAsync("I will write the ADR.", Ct);

        Assert.Empty(await AnalysesAsync(intake.Excerpt));
    }

    [Fact]
    public async Task An_excerpt_retried_after_bad_output_keeps_only_the_ok_answer()
    {
        _h.Extraction.Fails(ExtractionStatus.Malformed).Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var intake = await _h.App.AddSourceTextAsync("I will write the ADR.", Ct);

        await _h.App.RetryExcerptAsync(intake.Excerpt, Ct);

        Assert.Equal("Write the ADR", Assert.Single(Assert.Single(await AnalysesAsync(intake.Excerpt)).Result.Steps).Description);
    }

    [Fact]
    public async Task Analyses_survive_a_restart()
    {
        await ReadAsync(Extracted.Plan(Cleanup()));
        var excerpt = await ReadAsync(Extracted.Plan(Cleanup(), Runbook()));
        var before = await AnalysesAsync(excerpt.Id);

        _h.Restart();

        var after = await AnalysesAsync(excerpt.Id);
        Assert.NotEmpty(after);
        AssertSame(before, after);
    }

    [Fact]
    public async Task An_excerpt_loom_does_not_hold_has_no_analyses_to_list()
    {
        Assert.Null(await _h.App.ListAnalysesAsync(ExcerptId.New(), Ct));
    }
}
