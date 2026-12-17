using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Mentions;
using Loom.Core.Plans;
using Loom.Core.Storage;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// The provider calls: every call loom makes to the LLM provider is recorded with the
/// excerpt it served, whatever its outcome, retries included, in the transaction that records what the outcome changed;
/// a call cancelled before the provider answered leaves none; the status totals the calls of the last 7 and 30 days per
/// provider and model. The extraction is stubbed with the calls each outcome reports; the calls of one excerpt are read back
/// with its analyses.
/// </summary>
public sealed class ProviderCallRecordTests : IDisposable
{
    // Bounds every wait on work that must not block.
    private static readonly TimeSpan NotBlocked = TimeSpan.FromSeconds(10);

    private static readonly ProviderCall SubscriptionOk =
        new("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, "claude-haiku-5-5", 6, 687, 1452, 876, 0.0313485);

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    // Foundry reports its cached input but no cache write, and no cost.
    private static ProviderCall Foundry(ExtractionStatus outcome, int input = 300, int output = 20) =>
        new("Foundry", ProviderBilling.PerToken, outcome, "gpt-5.4-2026-03-05", input, 600, null, output, null);

    // A provider that could not be reached reports neither a model nor tokens.
    private static readonly ProviderCall AnthropicUnreachable =
        new("Anthropic", ProviderBilling.PerToken, ExtractionStatus.Unavailable, null, null, null, null, null, null);

    /// <summary>An outcome of <paramref name="status"/> made of <paramref name="calls"/>; an ok one yields one step.</summary>
    private static ExtractionOutcome Outcome(ExtractionStatus status, params ProviderCall[] calls) =>
        status == ExtractionStatus.Ok
            ? new ExtractionOutcome(status, Extracted.Plan(Extracted.Manual("Write the ADR")), StubExtraction.PromptVersion, null, calls[^1].Model) { Calls = calls }
            : new ExtractionOutcome(status, null, StubExtraction.PromptVersion, $"stubbed {status}") { Calls = calls };

    private Task<IntakeResult> AnalyseAsync(string text, ExtractionOutcome outcome)
    {
        _h.Extraction.Returns(outcome);
        return _h.App.AddSourceTextAsync(text, Ct);
    }

    private async Task<IReadOnlyList<ProviderCallRecord>> CallsOfAsync(ExcerptId excerpt) =>
        Assert.IsType<ExcerptAnalyses>(await _h.App.ListAnalysesAsync(excerpt, Ct)).ProviderCalls;

    [Fact]
    public async Task The_call_of_an_analysis_is_recorded_with_its_excerpt_the_operation_when_and_what_the_provider_reported()
    {
        var at = _h.Time.GetUtcNow();

        var intake = await AnalyseAsync("I will write the ADR.", Outcome(ExtractionStatus.Ok, SubscriptionOk));

        Assert.NotNull(intake.Candidate);
        Assert.Equal([new ProviderCallRecord(intake.Excerpt, at, LlmOperation.Extract, SubscriptionOk)], await CallsOfAsync(intake.Excerpt));
    }

    [Fact]
    public async Task A_bad_answer_retried_by_the_operation_leaves_one_record_per_attempt_in_order_each_with_its_own_outcome_model_and_tokens()
    {
        ProviderCall[] attempts =
        [
            Foundry(ExtractionStatus.Truncated, output: 16000),
            Foundry(ExtractionStatus.Malformed, output: 40) with { Model = "gpt-5.4-mini-2026-03-05" },
            Foundry(ExtractionStatus.Ok, output: 35),
        ];

        var intake = await AnalyseAsync("I will write the ADR.", Outcome(ExtractionStatus.Ok, attempts));

        var recorded = await CallsOfAsync(intake.Excerpt);
        Assert.Equal(attempts, recorded.Select(r => r.Call));
        Assert.All(recorded, r => Assert.Equal((intake.Excerpt, LlmOperation.Extract), (r.Excerpt, r.Operation)));
    }

    [Theory]
    [InlineData(ExtractionStatus.Malformed, ExcerptStatus.NotAnalysed)]
    [InlineData(ExtractionStatus.Unavailable, ExcerptStatus.Pending)]
    public async Task An_analysis_that_is_not_ok_records_its_calls_beside_the_new_status_of_its_excerpt(ExtractionStatus status, ExcerptStatus expected)
    {
        // Bad output was asked three times; an unreachable provider once, and it reported neither a model nor tokens.
        ProviderCall[] attempts = status == ExtractionStatus.Unavailable
            ? [AnthropicUnreachable]
            : [Foundry(ExtractionStatus.Refused), Foundry(ExtractionStatus.Malformed), Foundry(ExtractionStatus.Malformed)];

        var intake = await AnalyseAsync("I will write the ADR.", Outcome(status, attempts));

        Assert.Equal(expected, intake.Status);
        Assert.Equal(attempts, (await CallsOfAsync(intake.Excerpt)).Select(r => r.Call));
    }

    [Fact]
    public async Task A_retry_by_the_user_adds_its_calls_to_those_of_the_first_analysis()
    {
        _h.Extraction.Fails(ExtractionStatus.Malformed).Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var intake = await _h.App.AddSourceTextAsync("I will write the ADR.", Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(5));
        var retriedAt = _h.Time.GetUtcNow();

        await _h.App.RetryExcerptAsync(intake.Excerpt, Ct);

        var recorded = await CallsOfAsync(intake.Excerpt);
        Assert.Equal([StubExtraction.Call(ExtractionStatus.Malformed), StubExtraction.Call(ExtractionStatus.Ok)], recorded.Select(r => r.Call));
        Assert.Equal(retriedAt, recorded[^1].At);
    }

    [Fact]
    public async Task A_call_cancelled_before_the_provider_answered_leaves_no_record_and_the_next_analysis_records_its_own()
    {
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        var held = _h.Extraction.HoldNext();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var paste = _h.App.AddSourceTextAsync("I will write the ADR.", cancel.Token);
        await held.Arrived.WaitAsync(NotBlocked, Ct);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => paste);
        var excerpt = Assert.Single(await _h.App.ListExcerptsAsync(Ct));
        Assert.Empty(await CallsOfAsync(excerpt.Id));

        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        await _h.App.RunPollAsync(Ct);

        Assert.Equal([StubExtraction.Call(ExtractionStatus.Ok)], (await CallsOfAsync(excerpt.Id)).Select(r => r.Call));
    }

    [Theory]
    [InlineData(FailingStore.ExcerptUpdate)]
    [InlineData(FailingStore.ProviderCallAdd)]
    public async Task Calls_are_never_stored_without_the_outcome_they_belong_to_nor_an_outcome_without_its_calls(string failingWrite)
    {
        // A second application over the same file, whose store fails on one write of the analysis' recording.
        using var app = LoomApp.Open(_h.Owner, new LoomPorts(new FailingStore(_h.Store, failingWrite), _h.Extraction, _h.Time), CoreHarness.Settings);
        _h.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => app.AddSourceTextAsync("I will write the ADR.", Ct));

        Assert.Equal(FailingStore.Message, failure.Message);
        var excerpt = Assert.Single(await _h.App.ListExcerptsAsync(Ct));
        Assert.Equal(ExcerptStatus.Pending, excerpt.Status);
        Assert.Empty(await _h.App.ListCandidatesAsync(Ct));
        var analysed = Assert.IsType<ExcerptAnalyses>(await _h.App.ListAnalysesAsync(excerpt.Id, Ct));
        Assert.Empty(analysed.Analyses);
        Assert.Empty(analysed.ProviderCalls);
    }

    [Fact]
    public async Task A_call_counts_in_the_totals_of_the_last_7_and_30_days_while_it_is_that_recent_whatever_its_outcome()
    {
        await AnalyseAsync("text 1", Outcome(ExtractionStatus.Ok, Foundry(ExtractionStatus.Ok, input: 1)));
        _h.Time.Advance(TimeSpan.FromDays(25));
        await AnalyseAsync("text 2", Outcome(ExtractionStatus.Refused, Foundry(ExtractionStatus.Refused, input: 10)));
        _h.Time.Advance(TimeSpan.FromDays(8));
        await AnalyseAsync("text 3", Outcome(ExtractionStatus.Ok, Foundry(ExtractionStatus.Ok, input: 100)));

        // Now: text 1 was 33 days ago, text 2 8 days ago, text 3 just now.
        var calls = (await _h.App.GetStatusAsync(Ct)).ProviderCalls;

        var week = Assert.Single(calls.Last7Days);
        Assert.Equal((1, (long?)100), (week.Calls, week.InputTokens));
        var month = Assert.Single(calls.Last30Days);
        Assert.Equal((2, (long?)110), (month.Calls, month.InputTokens));
    }

    [Fact]
    public async Task The_totals_are_per_provider_and_model_with_the_billing_the_four_token_sums_and_the_reported_cost()
    {
        var gpt = Foundry(ExtractionStatus.Ok);
        var mini = gpt with { Model = "gpt-5.4-mini-2026-03-05", OutputTokens = 7 };
        var haikuWithoutTokens = SubscriptionOk with
        {
            Outcome = ExtractionStatus.Unavailable, InputTokens = null, CacheReadTokens = null, CacheWriteTokens = null, OutputTokens = null, CostUsd = null,
        };
        await AnalyseAsync("text 1", Outcome(ExtractionStatus.Ok, gpt with { Outcome = ExtractionStatus.Truncated }, gpt));
        await AnalyseAsync("text 2", Outcome(ExtractionStatus.Ok, mini));
        await AnalyseAsync("text 3", Outcome(ExtractionStatus.Ok, SubscriptionOk));
        await AnalyseAsync("text 4", Outcome(ExtractionStatus.Ok, haikuWithoutTokens, SubscriptionOk with { CostUsd = 0.02 }));
        await AnalyseAsync("text 5", Outcome(ExtractionStatus.Unavailable, AnthropicUnreachable));

        var calls = (await _h.App.GetStatusAsync(Ct)).ProviderCalls;

        // Only reported counts are summed; a count no call reported stays not reported, and the calls that reported no
        // token at all are counted apart.
        var week = calls.Last7Days;
        Assert.Equal(4, week.Count);
        Assert.Equal(
            new ProviderCallTotals("Foundry", ProviderBilling.PerToken, "gpt-5.4-2026-03-05", 2, 0, 600, 1200, null, 40, null),
            Totals(week, "Foundry", "gpt-5.4-2026-03-05"));
        Assert.Equal(
            new ProviderCallTotals("Foundry", ProviderBilling.PerToken, "gpt-5.4-mini-2026-03-05", 1, 0, 300, 600, null, 7, null),
            Totals(week, "Foundry", "gpt-5.4-mini-2026-03-05"));
        Assert.Equal(
            new ProviderCallTotals("Anthropic", ProviderBilling.PerToken, null, 1, 1, null, null, null, null, null),
            Totals(week, "Anthropic", null));
        var plan = Totals(week, "ClaudeSubscription", "claude-haiku-5-5");
        Assert.Equal(
            (ProviderBilling.Plan, 3, 1, (long?)12, (long?)1374, (long?)2904, (long?)1752),
            (plan.Billing, plan.Calls, plan.CallsWithNoReportedTokens, plan.InputTokens, plan.CacheReadTokens, plan.CacheWriteTokens, plan.OutputTokens));
        Assert.Equal(0.0513485, plan.CostUsd ?? double.NaN, 9);
        Assert.Equal(week, calls.Last30Days);
    }

    private static ProviderCallTotals Totals(IReadOnlyList<ProviderCallTotals> window, string provider, string? model) =>
        Assert.Single(window, t => t.Provider == provider && t.Model == model);

    /// <summary>
    /// The real store, except that one write of an analysis' recording fails: the excerpt's new status, or the provider
    /// call. Every other read and write goes to the real store.
    /// </summary>
    private sealed class FailingStore(IStore inner, string failingWrite) : IStore
    {
        public const string ExcerptUpdate = "the excerpt's status";
        public const string ProviderCallAdd = "the provider call";
        public const string Message = "injected failure of a store write";

        public IOwnerStore ForOwner(OwnerId owner) => new Owner(inner.ForOwner(owner), failingWrite);

        private sealed class Owner(IOwnerStore inner, string failingWrite) : IOwnerStore
        {
            public IStoreTransaction Begin() => new Transaction(inner.Begin(), failingWrite);

            public IImageFiles ImageFiles => inner.ImageFiles;

            public void Dispose() => inner.Dispose();
        }

        private sealed class Transaction(IStoreTransaction inner, string failingWrite) : IStoreTransaction
        {
            public IPlanRepository Plans => inner.Plans;

            public IExcerptRepository Excerpts =>
                failingWrite == ExcerptUpdate ? new FailingExcerpts(inner.Excerpts) : inner.Excerpts;

            public ISuggestionRepository Suggestions => inner.Suggestions;

            public INoiseLog Noise => inner.Noise;

            public ISourceRecordRepository Sources => inner.Sources;

            public IProposedStepRepository ProposedSteps => inner.ProposedSteps;

            public IAnalysisRepository Analyses => inner.Analyses;

            public IProviderCallRepository ProviderCalls =>
                failingWrite == ProviderCallAdd ? new FailingCalls(inner.ProviderCalls) : inner.ProviderCalls;

            public IDecisionRepository Decisions => inner.Decisions;

            public ICalendarRepository Calendar => inner.Calendar;

            public IMentionRepository Mentions => inner.Mentions;

            public IAnswerRepository Answers => inner.Answers;

            public IStepImageRepository Images => inner.Images;

            public IPersonRepository People => inner.People;

            public IMeetingRepository Meetings => inner.Meetings;

            public ITranscriptWatchRepository TranscriptWatches => inner.TranscriptWatches;

            public ITeamKeysRepository TeamKeys => inner.TeamKeys;

            public void Commit() => inner.Commit();

            public void Dispose() => inner.Dispose();
        }

        // Only an analysis' recording updates an excerpt; inserting one, at intake, still works.
        private sealed class FailingExcerpts(IExcerptRepository inner) : IExcerptRepository
        {
            public Excerpt? Get(ExcerptId id) => inner.Get(id);

            public Excerpt? Find(SourceKey source, string contentHash) => inner.Find(source, contentHash);

            public IReadOnlyList<Excerpt> List(ExcerptStatus status) => inner.List(status);

            public void Insert(Excerpt excerpt) => inner.Insert(excerpt);

            public void Update(Excerpt excerpt) => throw new InvalidOperationException(Message);
        }

        private sealed class FailingCalls(IProviderCallRepository inner) : IProviderCallRepository
        {
            public void Add(ProviderCallRecord call) => throw new InvalidOperationException(Message);

            public IReadOnlyList<ProviderCallRecord> Of(ExcerptId excerpt) => inner.Of(excerpt);

            public IReadOnlyList<ProviderCallRecord> Of(LlmOperation operation) => inner.Of(operation);

            public IReadOnlyList<ProviderCallTotals> TotalsSince(DateTimeOffset since) => inner.TotalsSince(since);
        }
    }
}
