// Loom.Eval: evaluation of the extraction. Runs every case of a corpus N times
// per model through the product's extract operation on one provider (Foundry, the Anthropic API or the Claude
// subscription), scores the typed result deterministically, and writes a result file. By default it measures
// the provider's pin in the product, and an answer from any other model fails the run. Exit code 1 when the
// thresholds of the synthetic corpus are not met. With --corpus mentions it evaluates mention matching instead, through
// the product's match operation (MentionRun); with --corpus recall it evaluates recall over meeting memory, through
// the product's search and Answer recall operation (RecallRun).

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Loom.Cli;
using Loom.Cli.ClaudeCode;
using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;
using Loom.Eval;
using Loom.Llm;
using Loom.Llm.AnthropicApi;
using Loom.Llm.ClaudeCode;
using Loom.Llm.Cursor;
using Loom.Llm.Foundry;
using Loom.Llm.Operations.Extract;

var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

var options = Options.Parse(args);
var endpoint = options.Provider switch
{
    EvalProvider.Foundry => options.Endpoint ?? NonEmpty(Environment.GetEnvironmentVariable("LOOM_FOUNDRY_ENDPOINT"))
        ?? throw new ArgumentException("Foundry needs its resource URL: pass --endpoint or set LOOM_FOUNDRY_ENDPOINT, e.g. https://my-resource.cognitiveservices.azure.com/."),
    EvalProvider.Anthropic => "https://api.anthropic.com/",
    EvalProvider.Cursor => "cursor-agent (Cursor CLI)",
    _ => "claude -p (Claude subscription)",
};
var claudeCli = ClaudeCodeCli.FromSetting(options.ClaudeCli);
// The Claude Code CLI version is recorded, not pinned: it explains a change in quality after an update.
var claudeCodeVersion = options.Provider == EvalProvider.ClaudeSubscription ? await ClaudeCodeVersionAsync(claudeCli) : null;

// The thresholds are defined on the whole corpus, measured on the product's pin; a comparison of other deployments
// (--models) is reported but never gates.
var pin = options.Models is null ? ProductPin.Read(options.Provider) : null;
var thresholds = options.CasesFile is null && options.Filter is null && pin is not null ? Thresholds.Provisional : null;
// The pin's reasoning effort is part of what the product runs, so measuring the pin sends it too.
var reasoningEffort = options.ReasoningEffort ?? pin?.ReasoningEffort;
var createProvider = ProviderFactory(options.Provider, endpoint, claudeCli, reasoningEffort);
IReadOnlyList<(string Deployment, string? ModelVersion)> targets = pin is not null
    ? [(pin.Target, pin.Model)]
    : [.. options.Models!.Select(m => (m, (string?)null))];

var startedAt = TimeProvider.System.GetUtcNow();
var outDir = Path.Combine(options.OutRoot, startedAt.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
Directory.CreateDirectory(outDir);

// The recall run: the recall set read into a fresh store, the search and the Answer recall operation, retrieval
// and generation scored apart, no threshold.
if (options.Corpus == EvalCorpus.Recall)
{
    return await RecallRun.RunAsync(new RecallRunSetup(options, endpoint, claudeCodeVersion, reasoningEffort, createProvider, startedAt, outDir));
}

if (options.Corpus == EvalCorpus.Mentions)
{
    return await MentionRun.RunAsync(
        new MentionRunSetup(options, endpoint, claudeCodeVersion, reasoningEffort, pin, thresholds, targets, createProvider, startedAt, outDir));
}

var corpus = options.CasesFile is { } file
    ? Corpus.Load(file, file)
    : Corpus.Load("synthetic", Path.Combine(AppContext.BaseDirectory, "corpus", "synthetic", "cases.json"));
var cases = options.Filter is { } filter ? corpus.Cases.Where(c => filter.Contains(c.Id)).ToList() : corpus.Cases.ToList();

var modelResults = new List<ModelResult>();
foreach (var (deployment, modelVersion) in targets)
{
    var provider = new RecordingProvider(createProvider(deployment, modelVersion));
    var extract = new ExtractOperation(provider);
    var caseResults = new List<CaseResult>();
    var pinText = (modelVersion is null ? "unpinned" : "pinned to " + modelVersion)
        + (reasoningEffort is { } effort ? ", reasoning effort " + effort : "");
    Console.WriteLine($"== {options.Provider} {deployment} ({pinText}): {cases.Count} cases x {options.Runs} runs, user {options.UserName}");
// Every token mean is per run, a run summing all its attempts, over the runs whose calls reported that count.
    foreach (var c in cases)
    {
        var runs = new List<RunResult>();
        for (var run = 1; run <= options.Runs; run++)
        {
            var sw = Stopwatch.StartNew();
            var outcome = await extract.ExtractAsync(new ExtractionRequest(c.Source, c.Timestamp, c.Context, c.Text, options.UserName), CancellationToken.None);
            sw.Stop();

            var raw = provider.Last;
            var callName = $"{deployment}-{c.Id}-{run}";
            if (raw?.Json is { } json)
            {
                await File.WriteAllTextAsync(Path.Combine(outDir, callName + ".json"), json, utf8);
            }

            if (outcome.Status != ExtractionStatus.Ok)
            {
                await File.WriteAllTextAsync(Path.Combine(outDir, callName + ".error.txt"), $"{outcome.Status}: {outcome.Detail}\n", utf8);
            }

            var (pass, scored) = outcome.Result is { } result ? Scorer.Score(c.Expected, result) : (false, Snake(outcome.Status.ToString()));
            var falsePositive = c.IsNegative && outcome.Result is { Steps.Count: > 0 };
            // Every attempt of the run, retries included, as the extraction recorded it.
            var usage = RunUsage.Of(outcome.Calls);
            // A transcript's decisions are checked against the passages the daemon would keep.
            var decisions = outcome.Result is { } answered && c.Expected.Decisions is not null
                ? Scorer.Decisions(c.Expected, answered, TranscriptPassages.Read(c.Input ?? c.Text))
                : null;
            runs.Add(new RunResult(run, pass, scored, Snake(outcome.Status.ToString()), falsePositive, sw.ElapsedMilliseconds, usage, raw?.Model, decisions));
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  {c.Id} run {run}: {(pass ? "PASS" : "FAIL")} {scored}{(decisions is null ? "" : $", {decisions}")} ({sw.ElapsedMilliseconds} ms, {usage}, {raw?.Model})"));
        }

        caseResults.Add(new CaseResult(c.Id, c.Tags ?? [], c.IsNegative, c.Expected.Steps.Count, runs.All(r => r.Pass), runs));
    }

    modelResults.Add(ModelResult.From(deployment, modelVersion, caseResults, thresholds));
}

var resultFile = new ResultFile(
    Corpus: corpus.Label,
    CorpusHash: corpus.Hash,
    CasesRun: cases.Select(c => c.Id).ToList(),
    Commit: Git.Head(),
    PromptVersion: ExtractOperation.PromptVersion,
    User: options.UserName,
    Provider: options.Provider.ToString(),
    Endpoint: endpoint,
    ClaudeCodeVersion: claudeCodeVersion,
    ReasoningEffort: reasoningEffort,
    StartedAt: startedAt,
    Runs: options.Runs,
    Thresholds: thresholds,
    Passed: thresholds is null ? null : modelResults.All(m => m.ThresholdsMet == true),
    Models: modelResults);
var resultPath = Path.Combine(outDir, "result.json");
await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(resultFile, ResultFile.Json) + "\n", utf8);

Console.WriteLine();
Console.WriteLine("| Model | Reported model | Run pass rate | Cases passing every run | False positives (negative runs) | Failed calls | Mean latency | Mean input not from cache | Mean cache read | Mean cache write | Mean output | Mean reported cost |");
Console.WriteLine("|---|---|---|---|---|---|---|---|---|---|---|");
foreach (var m in modelResults)
{
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"| {m.Deployment} | {string.Join(", ", m.ModelsReported)} | {m.RunPassRate:P0} | {m.CasesPassingEveryRun}/{m.Cases} | {m.FalsePositives}/{m.NegativeRuns} | {m.FailedCalls} | {m.MeanLatencyMs / 1000:F1} s | {Mean(m.MeanInputTokensNotFromCache)} | {Mean(m.MeanCacheReadTokens)} | {Mean(m.MeanCacheWriteTokens)} | {Mean(m.MeanOutputTokens)} | {(m.MeanReportedCostUsd is { } cost ? cost.ToString("0.0000", CultureInfo.InvariantCulture) + " USD" : "not reported")} |"));
}

Console.WriteLine();
foreach (var m in modelResults)
{
    var failing = m.CaseResults.Where(c => !c.PassedEveryRun)
        .Select(c => $"{c.Id} {c.Runs.Count(r => !r.Pass)}/{c.Runs.Count} [{string.Join(", ", c.Runs.Where(r => !r.Pass).Select(r => r.Outcome).Distinct())}]");
    Console.WriteLine($"{m.Deployment} failing cases: {(m.CasesPassingEveryRun == m.Cases ? "none" : string.Join("; ", failing))}");

    // Reported, not gated sets the recall thresholds.
    var decided = m.CaseResults.SelectMany(c => c.Runs).Select(r => r.Decisions).OfType<DecisionScore>().ToList();
    if (decided.Count > 0)
    {
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{m.Deployment} decisions over {decided.Count} run(s): found {decided.Sum(d => d.Found)}/{decided.Sum(d => d.Expected)}, extra {decided.Sum(d => d.Extra)}, dropped {decided.Sum(d => d.Dropped)} (reported, not gated)"));
    }
}

Console.WriteLine($"Prompt version: {ExtractOperation.PromptVersion}");
Console.WriteLine($"Result file: {resultPath}");
if (thresholds is null)
{
    Console.WriteLine("Thresholds: not evaluated (they are defined on the whole synthetic corpus, on the product's pin only).");
    return 0;
}

Console.WriteLine(resultFile.Passed == true
    ? $"Thresholds met: run pass rate at least {thresholds.MinRunPassRate:P0}, at most {thresholds.MaxFalsePositives} false positives."
    : $"THRESHOLDS NOT MET: run pass rate must be at least {thresholds.MinRunPassRate:P0}, at most {thresholds.MaxFalsePositives} false positives, every answer from {pin!.Model}.");
return resultFile.Passed == true ? 0 : 1;

// One provider per target (a deployment or a model), pinned to the model given, or unpinned when it is null.
static Func<string, string?, IStructuredCompletionProvider> ProviderFactory(
    EvalProvider provider, string endpoint, ClaudeCodeCli cli, string? reasoningEffort)
{
    switch (provider)
    {
        case EvalProvider.Foundry:
            var foundryKey = Keys.Foundry()
                ?? throw new InvalidOperationException("Set LOOM_FOUNDRY_KEY, or FoundryApiKey in loom's secrets.json.");
            return (deployment, pin) => new FoundryProvider(new Uri(endpoint), deployment, foundryKey, pin, reasoningEffort);
        case EvalProvider.Anthropic:
            var anthropicKey = Keys.Anthropic()
                ?? throw new InvalidOperationException("Set LOOM_ANTHROPIC_KEY, or AnthropicApiKey in loom's secrets.json.");
            return (model, pin) => new AnthropicProvider(model, anthropicKey, pin);
        case EvalProvider.Cursor:
            var cursorKey = Keys.Cursor()
                ?? throw new InvalidOperationException("Set LOOM_CURSOR_KEY, or CursorApiKey in loom's secrets.json.");
            var install = CursorInstall.OnThisMachine(ProductPin.CursorVersion());
            return (model, pin) => new CursorProvider(new CliProcess(), install, cursorKey, model, pin, TimeSpan.FromMinutes(5));
        default:
            // One runner for the whole run: calls are one at a time, as in the daemon.
            var runner = new ClaudeCodeRunner(
                new CliProcess(), cli, TimeSpan.FromMinutes(5), Environment.GetEnvironmentVariable(ClaudeCodeRunner.ConfigDirVariable));
            return (model, pin) => new ClaudeSubscriptionProvider(runner, model, pin);
    }
}

static async Task<string?> ClaudeCodeVersionAsync(ClaudeCodeCli cli)
{
    var result = await new CliProcess().RunAsync(
        new CliInvocation(cli.FileName, [.. cli.LeadingArguments, "--version"], null, ClaudeCodeRunner.AlwaysRemoved,
            new Dictionary<string, string>(), TimeSpan.FromMinutes(1)),
        CancellationToken.None);
    return result.ExitCode == 0 ? result.StandardOutput.Trim() : null;
}

static string Snake(string name) => JsonNamingPolicy.SnakeCaseLower.ConvertName(name);

static string Mean(double? tokens) => tokens is { } t ? t.ToString("F0", CultureInfo.InvariantCulture) : "not reported";

static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
