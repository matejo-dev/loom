using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Loom.Core.Extraction;

namespace Loom.Eval;

/// <summary>
/// What one evaluation run leaves behind: enough to tell which corpus, code, prompt and
/// model produced the scores, for which user the prompt was written (the synthetic corpus's user is the default, another
/// corpus may need its own), and no source content, so that a result can be kept without its texts.
/// </summary>
internal sealed record ResultFile(
    string Corpus,
    string CorpusHash,
    IReadOnlyList<string> CasesRun,
    string? Commit,
    string PromptVersion,
    string User,
    string Provider,
    string Endpoint,
    string? ClaudeCodeVersion,
    string? ReasoningEffort,
    DateTimeOffset StartedAt,
    int Runs,
    Thresholds? Thresholds,
    bool? Passed,
    IReadOnlyList<ModelResult> Models)
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
    };
}

/// <summary>
/// Provisional gate on the synthetic corpus: zero false positives in any run (the worst case, because noise is
/// what costs the user most) and a mean run pass rate floor. "N cases pass every run" is reported, not gated,
/// because it moves by about one case between runs with the same prompt and deployment. These values are provisional.
/// </summary>
internal sealed record Thresholds(double MinRunPassRate, int MaxFalsePositives)
{
    public static readonly Thresholds Provisional = new(MinRunPassRate: 0.85, MaxFalsePositives: 0);
}

/// <param name="Deployment">What was called: the Foundry deployment, or the model id of the other providers.</param>
/// <param name="PinnedModelVersion">The model version every answer had to come from; null for an unpinned comparison run.</param>
/// <param name="ModelsReported">The distinct model ids the service reported, with their version.</param>
/// <param name="FalsePositives">
/// Runs of negative cases that returned at least one step; on the mention corpus, runs that answered a match not expected,
/// in any case, since a false match is a flyout.
/// </param>
/// <param name="FailedCalls">Runs whose outcome was not ok (truncated, refused, malformed, unavailable).</param>
internal sealed record ModelResult(
    string Deployment,
    string? PinnedModelVersion,
    IReadOnlyList<string> ModelsReported,
    double RunPassRate,
    int CasesPassingEveryRun,
    int Cases,
    int FalsePositives,
    int NegativeRuns,
    int FailedCalls,
    double MeanLatencyMs,
    double? MeanInputTokensNotFromCache,
    double? MeanCacheReadTokens,
    double? MeanCacheWriteTokens,
    double? MeanOutputTokens,
    double? MeanReportedCostUsd,
    bool? ThresholdsMet,
    IReadOnlyList<CaseResult> CaseResults)
{
    public static ModelResult From(string deployment, string? pin, IReadOnlyList<CaseResult> cases, Thresholds? thresholds)
    {
        var runs = cases.SelectMany(c => c.Runs).ToList();
        var passingEveryRun = cases.Count(c => c.PassedEveryRun);
        var falsePositives = runs.Count(r => r.FalsePositive);
        var reported = runs.Select(r => r.Model).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        // A single answer from another model version fails the run, whatever the pass rate: the scores would
        // not describe the model the product calls.
        var onPin = pin is null || reported.All(m => string.Equals(m, pin, StringComparison.Ordinal));
        return new ModelResult(
            deployment,
            pin,
            reported,
            PassRate(runs),
            passingEveryRun,
            cases.Count,
            falsePositives,
            cases.Where(c => c.Negative).Sum(c => c.Runs.Count),
            runs.Count(r => r.Status != "ok"),
            runs.Count == 0 ? 0 : runs.Average(r => r.LatencyMs),
            Mean(runs, u => u.InputTokens),
            Mean(runs, u => u.CacheReadTokens),
            Mean(runs, u => u.CacheWriteTokens),
            Mean(runs, u => u.OutputTokens),
            Mean(runs, u => u.CostUsd),
            thresholds is null ? null : onPin && PassRate(runs) >= thresholds.MinRunPassRate && falsePositives <= thresholds.MaxFalsePositives,
            cases);
    }

    // Per run, over the runs that reported the count; null when none did.
    private static double? Mean(List<RunResult> runs, Func<RunUsage, double?> count)
    {
        var reported = runs.Select(r => count(r.Usage)).OfType<double>().ToList();
        return reported.Count == 0 ? null : reported.Average();
    }

    private static double PassRate(List<RunResult> runs) => runs.Count == 0 ? 0 : runs.Count(r => r.Pass) / (double)runs.Count;
}

/// <param name="Tags">The tags of the case, copied from the corpus.</param>
internal sealed record CaseResult(
    string Id,
    IReadOnlyList<string> Tags,
    bool Negative,
    int ExpectedSteps,
    bool PassedEveryRun,
    IReadOnlyList<RunResult> Runs);

/// <param name="Outcome">The scorer's verdict, structural only (e.g. <c>missing:Remind/Time</c>), or the failed status.</param>
/// <param name="Decisions">
/// For a transcript case that expects decisions, how the answer did on them; reported, not
/// part of <paramref name="Pass"/>. Null for every other case and for a failed call.
/// </param>
internal sealed record RunResult(
    int Run,
    bool Pass,
    string Outcome,
    string Status,
    bool FalsePositive,
    long LatencyMs,
    RunUsage Usage,
    string? Model,
    DecisionScore? Decisions = null);

/// <summary>
/// What one run cost, summed over every provider call it made, retries included. A count or a cost no call of
/// the run reported is null, never zero.
/// </summary>
/// <param name="Calls">How many calls the run made.</param>
/// <param name="InputTokens">Input tokens not read from cache.</param>
/// <param name="CacheReadTokens">Input tokens read from cache.</param>
/// <param name="CacheWriteTokens">Input tokens written to cache.</param>
/// <param name="OutputTokens">Output tokens.</param>
/// <param name="CostUsd">The reported cost; through a plan, an API-equivalent.</param>
internal sealed record RunUsage(int Calls, int? InputTokens, int? CacheReadTokens, int? CacheWriteTokens, int? OutputTokens, double? CostUsd)
{
    public static RunUsage Of(IReadOnlyList<ProviderCall> calls) => new(
        calls.Count,
        Sum(calls.Select(c => c.InputTokens)),
        Sum(calls.Select(c => c.CacheReadTokens)),
        Sum(calls.Select(c => c.CacheWriteTokens)),
        Sum(calls.Select(c => c.OutputTokens)),
        calls.Select(c => c.CostUsd).OfType<double>().ToList() is { Count: > 0 } costs ? costs.Sum() : null);

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Calls} call(s), tokens in {Text(InputTokens)} / cache read {Text(CacheReadTokens)} / cache write {Text(CacheWriteTokens)} / out {Text(OutputTokens)}, cost {(CostUsd is { } c ? c.ToString("0.0000", CultureInfo.InvariantCulture) + " USD" : "not reported")}");

    private static int? Sum(IEnumerable<int?> counts) => counts.OfType<int>().ToList() is { Count: > 0 } reported ? reported.Sum() : null;

    private static string Text(int? count) => count?.ToString(CultureInfo.InvariantCulture) ?? "n/r";
}

internal static class Git
{
    /// <summary>The commit the evaluation ran on (<c>git rev-parse HEAD</c>), or null outside a repository.</summary>
    public static string? Head()
    {
        try
        {
            var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add("rev-parse");
            psi.ArgumentList.Add("HEAD");
            using var process = Process.Start(psi);
            if (process is null)
            {
                return null;
            }

            var sha = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode == 0 && sha.Length > 0 ? sha : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null; // git is not installed
        }
    }
}
