using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Loom.Core;
using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;
using Loom.Llm;
using Loom.Llm.Operations.AnswerRecall;
using Loom.Llm.Operations.RewriteQuestion;
using Loom.Store.Sqlite;

namespace Loom.Eval;

/// <summary>What the runner settled before choosing the corpus, handed to the recall run.</summary>
internal sealed record RecallRunSetup(
    Options Options,
    string Endpoint,
    string? ClaudeCodeVersion,
    string? ReasoningEffort,
    Func<string, string?, IStructuredCompletionProvider> CreateProvider,
    DateTimeOffset StartedAt,
    string OutDir);

/// <summary>
/// The evaluation of recall: the set's
/// meetings are read into a fresh SQLite store through <see cref="LoomApp.AddTranscriptAsync(string, string, DateTimeOffset, DateTimeOffset?, IReadOnlyList{string}?, CancellationToken)"/>,
/// with an extraction that answers each meeting's decisions from the set, so that the reader, the quote check, the store,
/// its FTS5 index and the search are the daemon's; then each question N times through <see cref="LoomApp.RecallAsync"/> with
/// the product's operations on the provider measured, per model: the Rewrite question, whose terms the search adds to the
/// question's own, and the Answer recall. Retrieval and generation are scored apart
/// (<see cref="RecallScorer"/>) and reported per case, in total and, for the cases that state it, per language. No threshold:
/// the numbers are what the recall thresholds are set from.
/// </summary>
internal static class RecallRun
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task<int> RunAsync(RecallRunSetup setup)
    {
        var options = setup.Options;
        var corpus = options.CasesFile is { } file
            ? RecallCorpus.Load(file, file)
            : RecallCorpus.Load("recall", Path.Combine(AppContext.BaseDirectory, "corpus", "recall", "cases.json"));
        var cases = options.Filter is { } filter ? corpus.Cases.Where(c => filter.Contains(c.Id)).ToList() : corpus.Cases.ToList();

        // Without --models the run measures what recall and the rewrite of its question run on in the product; with them, each
        // model named for both operations, unpinned, a model being measured as a whole.
        IReadOnlyList<(Target Recall, Target Rewrite)> targets = options.Models is null
            ? [(Target.Of(ProductPin.ForRecall(options.Provider)), Target.Of(ProductPin.ForRewrite(options.Provider)))]
            : [.. options.Models.Select(m => (new Target(m, null), new Target(m, null)))];

        var models = new List<RecallModelResult>();
        foreach (var (target, rewriteTarget) in targets)
        {
            var provider = new RecordingProvider(setup.CreateProvider(target.Name, target.Pin));
            var operation = new LastOutcome(new AnswerRecallOperation(provider));
            var rewriteProvider = new RecordingProvider(setup.CreateProvider(rewriteTarget.Name, rewriteTarget.Pin));
            var rewriteOperation = new LastRewrite(new RewriteQuestionOperation(rewriteProvider));
            Console.WriteLine($"== recall, {options.Provider} {target} with the rewrite on {rewriteTarget}: {cases.Count} cases x {options.Runs} runs, {corpus.Meetings.Count} meetings");
            using var memory = await MeetingMemoryAsync(corpus, operation, rewriteOperation, options.UserName);
            var rewriteCalls = new List<ProviderCall>();

            var caseResults = new List<RecallCaseResult>();
            foreach (var c in cases)
            {
                var runs = new List<RecallRunResult>();
                for (var run = 1; run <= options.Runs; run++)
                {
                    operation.Last = null;
                    rewriteOperation.Last = null;
                    var sw = Stopwatch.StartNew();
                    var answer = await memory.App.RecallAsync(c.Question, CancellationToken.None);
                    sw.Stop();

                    var raw = provider.Last;
                    var callName = $"{target.Name}-{c.Id}-{run}";
                    if (operation.Last is not null && raw?.Json is { } json)
                    {
                        await File.WriteAllTextAsync(Path.Combine(setup.OutDir, callName + ".json"), json, Utf8);
                    }

                    if (rewriteOperation.Last is not null && rewriteProvider.Last?.Json is { } rewriteJson)
                    {
                        await File.WriteAllTextAsync(Path.Combine(setup.OutDir, callName + ".rewrite.json"), rewriteJson, Utf8);
                    }

                    if (answer.Status != ExtractionStatus.Ok)
                    {
                        await File.WriteAllTextAsync(Path.Combine(setup.OutDir, callName + ".error.txt"), $"{answer.Status}: {answer.Detail}\n", Utf8);
                    }

                    var score = RecallScorer.Score(c, memory.Names, answer);

                    // The run's calls are both operations'; the rewrite's are also shown apart.
                    IReadOnlyList<ProviderCall> rewritten = rewriteOperation.Last?.Calls ?? [];
                    rewriteCalls.AddRange(rewritten);
                    var usage = RunUsage.Of([.. rewritten, .. operation.Last?.Calls ?? []]);
                    var model = operation.Last is null ? null : raw?.Model;
                    var rewrite = RecallRunRewrite.Of(answer);
                    runs.Add(new RecallRunResult(run, Snake(answer.Status.ToString()), score, sw.ElapsedMilliseconds, usage, model, rewrite));
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"  {c.Id} run {run}: retrieval {Verdict(score.Retrieved)} ({score.AnswersRetrieved}/{score.Answers}), generation {Verdict(score.Generated)}, {score.Outcome}{(score.ExtraFindings > 0 ? $", {score.ExtraFindings} extra finding(s)" : "")} ({sw.ElapsedMilliseconds} ms, {usage}, {model ?? "no call"})"));
                    Console.WriteLine($"    rewrite {rewrite?.Status ?? "not asked"}: {(rewrite is { Terms.Count: > 0 } ? string.Join(" | ", rewrite.Terms) : "no term added")} ({RunUsage.Of(rewritten)})");
                }

                caseResults.Add(new RecallCaseResult(c.Id, c.Tags ?? [], Snake(c.Kind.ToString()), runs, c.Language));
            }

            models.Add(RecallModelResult.From(target.Name, target.Pin, caseResults) with
            {
                RewriteTarget = rewriteTarget.Name,
                RewritePinnedModel = rewriteTarget.Pin,
                RewriteUsage = RunUsage.Of(rewriteCalls),
            });
        }

        var resultFile = new RecallResultFile(
            Corpus: corpus.Label,
            CorpusHash: corpus.Hash,
            CasesRun: [.. cases.Select(c => c.Id)],
            Commit: Git.Head(),
            PromptVersion: AnswerRecallOperation.PromptVersion,
            RewritePromptVersion: RewriteQuestionOperation.PromptVersion,
            Provider: options.Provider.ToString(),
            Endpoint: setup.Endpoint,
            ClaudeCodeVersion: setup.ClaudeCodeVersion,
            ReasoningEffort: setup.ReasoningEffort,
            StartedAt: setup.StartedAt,
            Runs: options.Runs,
            Models: models);
        var resultPath = Path.Combine(setup.OutDir, "result.json");
        await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(resultFile, ResultFile.Json) + "\n", Utf8);

        Console.WriteLine();
        Console.WriteLine("| Model | Reported model | Retrieval: cases | Retrieval: findings | Generation: runs | Covered right | Findings cited | Superseded wrong | Extra findings | Failed runs | Mean latency | Total reported cost |");
        Console.WriteLine("|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var m in models)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"| {m.Target} | {string.Join(", ", m.ModelsReported)} | {m.CasesRetrieved}/{m.CasesScoredOnRetrieval} | {m.FindingsRetrieved}/{m.Findings} | {m.RunsGenerated}/{m.RunsScoredOnGeneration} | {m.RunsCoveredRight}/{m.RunsTotal} | {m.FindingsCited}/{m.FindingsRetrievedInRuns} | {m.SupersededWrong} | {m.ExtraFindings} | {m.FailedRuns} | {m.MeanLatencyMs / 1000:F1} s | {(m.TotalReportedCostUsd is { } cost ? cost.ToString("0.0000", CultureInfo.InvariantCulture) + " USD" : "not reported")} |"));
            var failing = m.CaseResults
                .Where(c => c.Runs.Any(r => r.Score.Outcome != "ok"))
                .Select(c => $"{c.Id} [{string.Join(", ", c.Runs.Select(r => r.Score.Outcome).Where(o => o != "ok").Distinct())}]");
            Console.WriteLine($"{m.Target} cases with a problem: {(failing.Any() ? string.Join("; ", failing) : "none")}");
            Console.WriteLine($"{m.Target} rewrite on {m.RewriteTarget}: {m.RewriteUsage}, counted in the totals above");
            foreach (var language in m.ByLanguage)
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{m.Target} {language.Language} ({language.Cases} cases): retrieval {language.CasesRetrieved}/{language.CasesScoredOnRetrieval} cases, {language.FindingsRetrieved}/{language.Findings} findings; generation {language.RunsGenerated}/{language.RunsScoredOnGeneration} runs"));
            }
        }

        Console.WriteLine($"Prompt version: {AnswerRecallOperation.PromptVersion}, rewrite {RewriteQuestionOperation.PromptVersion}");
        Console.WriteLine($"Result file: {resultPath}");
        Console.WriteLine("Thresholds: none yet.");
        return 0;
    }

    // The set's meetings in a fresh store of their own, given as add_transcript gives them, each answered by the extraction
    // with its decisions from the set; a decision the core drops (its quote not found) stops the run, since the loader
    // already checked every quote.
    private static async Task<MeetingMemory> MeetingMemoryAsync(
        RecallCorpus corpus, IAnswerRecallOperation operation, IRewriteQuestionOperation rewrite, string userName)
    {
        var folder = Path.Combine(Path.GetTempPath(), "loom-eval-recall-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var extraction = new SetDecisions();
        var app = LoomApp.Open(
            new OwnerId("eval"),
            new LoomPorts(SqliteStore.Open(Path.Combine(folder, "loom.db")), extraction, TimeProvider.System, AnswerRecall: operation, RewriteQuestion: rewrite),
            new LoomSettings(userName, TimeZoneInfo.Utc, new TimeOnly(9, 0)));
        var memory = new MeetingMemory(app, folder);
        try
        {
            foreach (var loaded in corpus.Meetings)
            {
                var meeting = loaded.Meeting;
                var decisions = meeting.Decisions ?? [];
                extraction.Next = new ExtractionResult([], [], [])
                {
                    Decisions = [.. decisions.Select(d => new ExtractedDecision(d.Text, d.Quote))],
                };
                var intake = await app.AddTranscriptAsync(
                    loaded.Text, meeting.Subject, meeting.Start, meeting.End, meeting.Attendees, CancellationToken.None);
                if (intake.Decisions != decisions.Count)
                {
                    throw new InvalidOperationException(
                        $"Meeting {meeting.Id}: meeting memory kept {intake.Decisions} of its {decisions.Count} decisions.");
                }

                memory.Names[intake.Meeting] = meeting.Id;
            }

            return memory;
        }
        catch
        {
            memory.Dispose();
            throw;
        }
    }

    private static string Verdict(bool? value) => value switch
    {
        true => "ok",
        false => "MISS",
        null => "not scored",
    };

    private static string Snake(string name) => JsonNamingPolicy.SnakeCaseLower.ConvertName(name);

    /// <summary>The application over the run's store, and the set's name of each meeting it holds; deleted with its folder.</summary>
    private sealed class MeetingMemory(LoomApp app, string folder) : IDisposable
    {
        public LoomApp App { get; } = app;

        public Dictionary<MeetingId, string> Names { get; } = [];

        public void Dispose()
        {
            App.Dispose();
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
                // A file still held open is left in the temp folder; it holds only the committed or given set.
            }
        }
    }

    // The extraction of the recall run: it answers the decisions the set gives for the meeting being added, no step, so that
    // the run measures recall apart from the extraction.
    private sealed class SetDecisions : IExtractOperation
    {
        public ExtractionResult Next { get; set; } = new([], [], []);

        public Task<ExtractionOutcome> ExtractAsync(ExtractionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new ExtractionOutcome(ExtractionStatus.Ok, Next, "recall-set", null));
    }

    // The operation's last outcome, for the run's calls and cost; null when the run made no call (nothing found).
    private sealed class LastOutcome(IAnswerRecallOperation inner) : IAnswerRecallOperation
    {
        public RecallOutcome? Last { get; set; }

        public async Task<RecallOutcome> AnswerAsync(RecallRequest request, CancellationToken cancellationToken)
        {
            Last = await inner.AnswerAsync(request, cancellationToken).ConfigureAwait(false);
            return Last;
        }
    }

    // The rewrite's last outcome, for the run's calls and cost; null when the run asked none (a blank question).
    private sealed class LastRewrite(IRewriteQuestionOperation inner) : IRewriteQuestionOperation
    {
        public RewriteOutcome? Last { get; set; }

        public async Task<RewriteOutcome> RewriteAsync(RewriteRequest request, CancellationToken cancellationToken)
        {
            Last = await inner.RewriteAsync(request, cancellationToken).ConfigureAwait(false);
            return Last;
        }
    }

    // What one operation is measured on: the model or deployment called, and the model it is pinned to, null when unpinned.
    private sealed record Target(string Name, string? Pin)
    {
        public static Target Of(ProductPin pin) => new(pin.Target, pin.Model);

        public override string ToString() => $"{Name} ({(Pin is null ? "unpinned" : "pinned to " + Pin)})";
    }
}

/// <summary>What one recall run leaves behind, as the extraction's result file does: no source content.</summary>
internal sealed record RecallResultFile(
    string Corpus,
    string CorpusHash,
    IReadOnlyList<string> CasesRun,
    string? Commit,
    string PromptVersion,
    string RewritePromptVersion,
    string Provider,
    string Endpoint,
    string? ClaudeCodeVersion,
    string? ReasoningEffort,
    DateTimeOffset StartedAt,
    int Runs,
    IReadOnlyList<RecallModelResult> Models);

/// <summary>
/// One model's recall numbers, retrieval and generation apart. Retrieval is the search's, the
/// same on every run, so it is counted once per case, on the first run; generation is counted per run.
/// </summary>
/// <param name="CasesScoredOnRetrieval">The covered cases (a case not covered is not scored on retrieval).</param>
/// <param name="CasesRetrieved">Of those, the cases every expected finding of which the search found.</param>
/// <param name="Findings">The expected findings of the covered cases.</param>
/// <param name="FindingsRetrieved">Of those, the ones with a passage among those found.</param>
/// <param name="RunsScoredOnGeneration">The runs scored on generation (not those of a covered case the search missed entirely).</param>
/// <param name="RunsGenerated">Of those, the runs that answered covered rightly, cited every finding retrieved and marked each rightly.</param>
/// <param name="RunsCoveredRight">The runs whose covered was the case's, out of every run.</param>
/// <param name="FindingsRetrievedInRuns">The expected findings retrieved, summed over the runs scored on generation.</param>
/// <param name="FindingsCited">Of those, the ones a finding of the run cited.</param>
/// <param name="SupersededWrong">Findings cited with the wrong superseded mark, over every run.</param>
/// <param name="ExtraFindings">Findings citing no expected passage, over every run: reported, never failing.</param>
/// <param name="FailedRuns">Runs whose operation did not answer ok.</param>
/// <param name="TotalReportedCostUsd">The cost every call reported, summed; null when none did.</param>
internal sealed record RecallModelResult(
    string Target,
    string? PinnedModel,
    IReadOnlyList<string> ModelsReported,
    int CasesScoredOnRetrieval,
    int CasesRetrieved,
    int Findings,
    int FindingsRetrieved,
    int RunsTotal,
    int RunsScoredOnGeneration,
    int RunsGenerated,
    int RunsCoveredRight,
    int FindingsRetrievedInRuns,
    int FindingsCited,
    int SupersededWrong,
    int ExtraFindings,
    int FailedRuns,
    double MeanLatencyMs,
    int Calls,
    int? InputTokens,
    int? CacheReadTokens,
    int? CacheWriteTokens,
    int? OutputTokens,
    double? TotalReportedCostUsd,
    IReadOnlyList<RecallCaseResult> CaseResults)
{
    /// <summary>
    /// The same numbers, retrieval and generation apart, for the cases of each language the set states, English first, then
    /// Italian; none when no case states one.
    /// </summary>
    public IReadOnlyList<RecallLanguageResult> ByLanguage { get; init; } = [];

    /// <summary>What the rewrite of the questions was called on; null when not set.</summary>
    public string? RewriteTarget { get; init; }

    /// <summary>The model the rewrite was pinned to, or null when unpinned.</summary>
    public string? RewritePinnedModel { get; init; }

    /// <summary>The rewrite's calls, tokens and cost over every run, also counted in the totals of both operations.</summary>
    public RunUsage? RewriteUsage { get; init; }

    public static RecallModelResult From(string target, string? pin, IReadOnlyList<RecallCaseResult> cases)
    {
        var runs = cases.SelectMany(c => c.Runs).ToList();
        var first = FirstRetrievalScores(cases);
        var generated = runs.Where(r => r.Score.Generated is not null).ToList();
        IReadOnlyList<RecallLanguageResult> byLanguage =
        [
            .. new[] { RecallLanguage.English, RecallLanguage.Italian }
                .Select(language => (Language: language, Cases: cases.Where(c => c.Language == language).ToList()))
                .Where(stated => stated.Cases.Count > 0)
                .Select(stated => RecallLanguageResult.Of(stated.Language, stated.Cases)),
        ];
        return new RecallModelResult(
            target,
            pin,
            [.. runs.Select(r => r.Model).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            first.Count,
            first.Count(s => s.Retrieved == true),
            first.Sum(s => s.Answers),
            first.Sum(s => s.AnswersRetrieved),
            runs.Count,
            generated.Count,
            generated.Count(r => r.Score.Generated == true),
            runs.Count(r => r.Score.CoveredRight),
            generated.Sum(r => r.Score.AnswersRetrieved),
            generated.Sum(r => r.Score.AnswersCited),
            runs.Sum(r => r.Score.SupersededWrong),
            runs.Sum(r => r.Score.ExtraFindings),
            runs.Count(r => r.Status != "ok"),
            runs.Count == 0 ? 0 : runs.Average(r => r.LatencyMs),
            runs.Sum(r => r.Usage.Calls),
            Sum(runs.Select(r => r.Usage.InputTokens)),
            Sum(runs.Select(r => r.Usage.CacheReadTokens)),
            Sum(runs.Select(r => r.Usage.CacheWriteTokens)),
            Sum(runs.Select(r => r.Usage.OutputTokens)),
            runs.Select(r => r.Usage.CostUsd).OfType<double>().ToList() is { Count: > 0 } costs ? costs.Sum() : null,
            cases)
        {
            ByLanguage = byLanguage,
        };
    }

    // Retrieval is the search's, the same on every run: each case's first run, when the case is scored on retrieval.
    internal static List<RecallScore> FirstRetrievalScores(IEnumerable<RecallCaseResult> cases) =>
        [.. cases.Where(c => c.Runs.Count > 0).Select(c => c.Runs[0].Score).Where(s => s.Retrieved is not null)];

    private static int? Sum(IEnumerable<int?> counts) => counts.OfType<int>().ToList() is { Count: > 0 } reported ? reported.Sum() : null;
}

/// <summary>The recall numbers of the cases of one language, counted as <see cref="RecallModelResult"/> counts them.</summary>
/// <param name="Language">The language, as the set writes it: <c>en</c> or <c>it</c>.</param>
internal sealed record RecallLanguageResult(
    string Language,
    int Cases,
    int CasesScoredOnRetrieval,
    int CasesRetrieved,
    int Findings,
    int FindingsRetrieved,
    int RunsScoredOnGeneration,
    int RunsGenerated)
{
    /// <summary>The numbers of <paramref name="cases"/>, all of <paramref name="language"/>, counted as for the whole set.</summary>
    public static RecallLanguageResult Of(RecallLanguage language, IReadOnlyList<RecallCaseResult> cases)
    {
        var first = RecallModelResult.FirstRetrievalScores(cases);
        var generated = cases.SelectMany(c => c.Runs).Where(r => r.Score.Generated is not null).ToList();
        return new RecallLanguageResult(
            language == RecallLanguage.English ? "en" : "it",
            cases.Count,
            first.Count,
            first.Count(s => s.Retrieved == true),
            first.Sum(s => s.Answers),
            first.Sum(s => s.AnswersRetrieved),
            generated.Count,
            generated.Count(r => r.Score.Generated == true));
    }
}

/// <param name="Kind">The case's kind, snake_case.</param>
/// <param name="Language">The language the case states for its question, or null.</param>
internal sealed record RecallCaseResult(
    string Id,
    IReadOnlyList<string> Tags,
    string Kind,
    IReadOnlyList<RecallRunResult> Runs,
    RecallLanguage? Language = null);

/// <param name="Status">How recall answered, snake_case: ok when the search found nothing too.</param>
/// <param name="Model">The model the service reported, or null when the run made no call.</param>
/// <param name="Rewrite">What the rewrite of the question gave the run's search, or null when none was asked.</param>
internal sealed record RecallRunResult(int Run, string Status, RecallScore Score, long LatencyMs, RunUsage Usage, string? Model, RecallRunRewrite? Rewrite = null);

/// <summary>
/// The rewrite of one run's question, written in the result file: how it ended and the terms it
/// added to the search; the terms are words of the question's subject, never a passage.
/// </summary>
/// <param name="Status">How the rewrite ended, snake_case.</param>
/// <param name="Terms">The terms it added to the search, as <c>recall</c> answers them; empty when it failed.</param>
internal sealed record RecallRunRewrite(string Status, IReadOnlyList<string> Terms)
{
    /// <summary>The rewrite <paramref name="answer"/> reports, or null when no rewrite was asked.</summary>
    public static RecallRunRewrite? Of(RecallAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        return answer.Rewrite is { } rewrite
            ? new RecallRunRewrite(JsonNamingPolicy.SnakeCaseLower.ConvertName(rewrite.Status.ToString()), [.. rewrite.Terms])
            : null;
    }
}
