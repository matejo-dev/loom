using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Core.Mentions;
using Loom.Llm;
using Loom.Llm.Operations.MatchMentions;

namespace Loom.Eval;

/// <summary>What the runner settled before choosing the corpus, handed to the mention run.</summary>
internal sealed record MentionRunSetup(
    Options Options,
    string Endpoint,
    string? ClaudeCodeVersion,
    string? ReasoningEffort,
    ProductPin? Pin,
    Thresholds? Thresholds,
    IReadOnlyList<(string Deployment, string? ModelVersion)> Targets,
    Func<string, string?, IStructuredCompletionProvider> CreateProvider,
    DateTimeOffset StartedAt,
    string OutDir);

/// <summary>
/// The evaluation of mention matching: every case of the mention corpus N times per
/// model through the product's match operation, scored by <see cref="MentionScorer"/>, written as the extraction's result
/// file is. A run with a match not expected counts as a false positive, in any case; the threshold is the extraction's,
/// at least 85 % of runs passed and no false match, evaluated on the whole corpus on the product's pin only.
/// </summary>
internal static class MentionRun
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task<int> RunAsync(MentionRunSetup setup)
    {
        var options = setup.Options;
        var corpus = options.CasesFile is { } file
            ? MentionCorpus.Load(file, file)
            : MentionCorpus.Load("mentions", Path.Combine(AppContext.BaseDirectory, "corpus", "mentions", "cases.json"));
        var cases = options.Filter is { } filter ? corpus.Cases.Where(c => filter.Contains(c.Id)).ToList() : corpus.Cases.ToList();

        var modelResults = new List<ModelResult>();
        foreach (var (deployment, modelVersion) in setup.Targets)
        {
            var provider = new RecordingProvider(setup.CreateProvider(deployment, modelVersion));
            var match = new MatchMentionsOperation(provider);
            var caseResults = new List<CaseResult>();
            Console.WriteLine($"== mentions, {options.Provider} {deployment} ({(modelVersion is null ? "unpinned" : "pinned to " + modelVersion)}): {cases.Count} cases x {options.Runs} runs");
            foreach (var c in cases)
            {
                var request = new MentionMatchRequest(
                    [.. c.Conditions.Select(x => new MentionCondition(x.Id, x.Text, x.Step, x.Source))],
                    [.. c.Mentions.Select(m => new MentionToCheck(m.Id, m.Author, m.Time, m.Text, m.Source))]);
                var runs = new List<RunResult>();
                for (var run = 1; run <= options.Runs; run++)
                {
                    var sw = Stopwatch.StartNew();
                    var outcome = await match.MatchAsync(request, CancellationToken.None);
                    sw.Stop();

                    var raw = provider.Last;
                    var callName = $"{deployment}-{c.Id}-{run}";
                    if (raw?.Json is { } json)
                    {
                        await File.WriteAllTextAsync(Path.Combine(setup.OutDir, callName + ".json"), json, Utf8);
                    }

                    if (outcome.Status != ExtractionStatus.Ok)
                    {
                        await File.WriteAllTextAsync(Path.Combine(setup.OutDir, callName + ".error.txt"), $"{outcome.Status}: {outcome.Detail}\n", Utf8);
                    }

                    var status = Snake(outcome.Status.ToString());
                    var (pass, scored) = outcome.Matches is { } matches ? MentionScorer.Score(c.Expected, matches) : (false, status);
                    var falseMatch = scored.Contains("false_match:", StringComparison.Ordinal);
                    var usage = RunUsage.Of(outcome.Calls);
                    runs.Add(new RunResult(run, pass, scored, status, falseMatch, sw.ElapsedMilliseconds, usage, raw?.Model));
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"  {c.Id} run {run}: {(pass ? "PASS" : "FAIL")} {scored} ({sw.ElapsedMilliseconds} ms, {usage}, {raw?.Model})"));
                }

                caseResults.Add(new CaseResult(c.Id, c.Tags ?? [], c.IsNegative, c.Expected.Matches.Count, runs.All(r => r.Pass), runs));
            }

            modelResults.Add(ModelResult.From(deployment, modelVersion, caseResults, setup.Thresholds));
        }

        var resultFile = new ResultFile(
            Corpus: corpus.Label,
            CorpusHash: corpus.Hash,
            CasesRun: [.. cases.Select(c => c.Id)],
            Commit: Git.Head(),
            PromptVersion: MatchMentionsOperation.PromptVersion,
            User: options.UserName,
            Provider: options.Provider.ToString(),
            Endpoint: setup.Endpoint,
            ClaudeCodeVersion: setup.ClaudeCodeVersion,
            ReasoningEffort: setup.ReasoningEffort,
            StartedAt: setup.StartedAt,
            Runs: options.Runs,
            Thresholds: setup.Thresholds,
            Passed: setup.Thresholds is null ? null : modelResults.All(m => m.ThresholdsMet == true),
            Models: modelResults);
        var resultPath = Path.Combine(setup.OutDir, "result.json");
        await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(resultFile, ResultFile.Json) + "\n", Utf8);

        Console.WriteLine();
        Console.WriteLine("| Model | Reported model | Run pass rate | Cases passing every run | Runs with a false match | Failed calls | Mean latency |");
        Console.WriteLine("|---|---|---|---|---|---|---|");
        foreach (var m in modelResults)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"| {m.Deployment} | {string.Join(", ", m.ModelsReported)} | {m.RunPassRate:P0} | {m.CasesPassingEveryRun}/{m.Cases} | {m.FalsePositives} | {m.FailedCalls} | {m.MeanLatencyMs / 1000:F1} s |"));
            var failing = m.CaseResults.Where(c => !c.PassedEveryRun)
                .Select(c => $"{c.Id} {c.Runs.Count(r => !r.Pass)}/{c.Runs.Count} [{string.Join(", ", c.Runs.Where(r => !r.Pass).Select(r => r.Outcome).Distinct())}]");
            Console.WriteLine($"{m.Deployment} failing cases: {(m.CasesPassingEveryRun == m.Cases ? "none" : string.Join("; ", failing))}");
        }

        Console.WriteLine($"Prompt version: {MatchMentionsOperation.PromptVersion}");
        Console.WriteLine($"Result file: {resultPath}");
        if (setup.Thresholds is not { } thresholds)
        {
            Console.WriteLine("Thresholds: not evaluated (they are defined on the whole mention corpus, on the product's pin only).");
            return 0;
        }

        Console.WriteLine(resultFile.Passed == true
            ? $"Thresholds met: run pass rate at least {thresholds.MinRunPassRate:P0}, no run with a false match."
            : $"THRESHOLDS NOT MET: run pass rate must be at least {thresholds.MinRunPassRate:P0}, no run with a false match, every answer from {setup.Pin!.Model}.");
        return resultFile.Passed == true ? 0 : 1;
    }

    private static string Snake(string name) => JsonNamingPolicy.SnakeCaseLower.ConvertName(name);
}
