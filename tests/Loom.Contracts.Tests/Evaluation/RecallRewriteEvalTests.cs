using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;
using Loom.Eval;

namespace Loom.Contracts.Tests.Evaluation;

/// <summary>
/// The recall run's share: without
/// <c>--models</c> the rewrite runs on what the product runs it on, read from the shipped <c>appsettings.json</c>; each run's
/// rewrite, its status and the terms it added, is written in the result file; the cases of each language a set states are
/// reported apart, retrieval and generation apart as for the whole set. No provider is called.
/// </summary>
public class RecallRewriteEvalTests
{
    [Fact]
    public void On_the_subscription_the_rewrite_is_measured_on_its_own_shipped_model_haiku()
    {
        Assert.Equal(new ProductPin("claude-haiku-5-5", "claude-haiku-5-5"), ProductPin.ForRewrite(EvalProvider.ClaudeSubscription));
    }

    [Theory]
    [InlineData("Foundry")]
    [InlineData("Anthropic")]
    [InlineData("Cursor")]
    public void On_a_provider_billed_per_token_the_rewrite_is_measured_on_that_providers_pin(string name)
    {
        var provider = Enum.Parse<EvalProvider>(name);

        Assert.Equal(ProductPin.Read(provider), ProductPin.ForRewrite(provider));
    }

    private static RecallAnswer Answered(RecallRewrite? rewrite) =>
        new(ExtractionStatus.Ok, false, [], new MeetingSearchResult(["retention"], []), null, rewrite);

    [Fact]
    public void A_runs_rewrite_is_written_with_its_status_and_the_terms_it_added_and_nothing_when_none_was_asked()
    {
        var ok = RecallRunRewrite.Of(Answered(new RecallRewrite(ExtractionStatus.Ok, ["data retention", "conservazione"], null)));
        var failed = RecallRunRewrite.Of(Answered(new RecallRewrite(ExtractionStatus.Unavailable, [], "stubbed Unavailable")));

        Assert.Equal(("ok", "data retention|conservazione"), (ok!.Status, string.Join('|', ok.Terms)));
        Assert.Equal(("unavailable", ""), (failed!.Status, string.Join('|', failed.Terms)));
        Assert.Null(RecallRunRewrite.Of(Answered(null)));
    }

    [Fact]
    public void The_result_file_holds_each_runs_rewrite_under_rewrite()
    {
        var score = new RecallScore(null, 0, 0, true, true, 0, 0, 0, "ok");
        var run = new RecallRunResult(1, "ok", score, 10, new RunUsage(1, null, null, null, null, null), "stub-model", new RecallRunRewrite("ok", ["data retention"]));

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(run, ResultFile.Json));

        var rewrite = json.RootElement.GetProperty("rewrite");
        Assert.Equal("ok", rewrite.GetProperty("status").GetString());
        Assert.Equal(["data retention"], rewrite.GetProperty("terms").EnumerateArray().Select(t => t.GetString()));
    }

    private static RecallRunResult Run(int run, bool? retrieved, int answers, int answersRetrieved, bool? generated) =>
        new(run, "ok", new RecallScore(retrieved, answersRetrieved, answers, generated, generated == true, 0, 0, 0, "ok"), 10, new RunUsage(1, null, null, null, null, null), "stub-model");

    [Fact]
    public void The_cases_of_each_language_stated_are_counted_apart_english_first_and_a_case_stating_none_only_in_the_whole()
    {
        RecallCaseResult[] cases =
        [
            // English, covered and retrieved; generated right on its first run only. Retrieval counts once per case.
            new("Q01", [], "one_meeting", [Run(1, true, 2, 2, true), Run(2, true, 2, 2, false)], RecallLanguage.English),

            // Italian, covered and missed by the search: not scored on generation.
            new("Q02", [], "one_meeting", [Run(1, false, 1, 0, null)], RecallLanguage.Italian),

            // Italian, not covered: not scored on retrieval, generated right.
            new("Q03", [], "not_covered", [Run(1, null, 0, 0, true)], RecallLanguage.Italian),

            // No language stated.
            new("Q04", [], "one_meeting", [Run(1, true, 1, 1, true)]),
        ];

        var result = RecallModelResult.From("claude-sonnet-5-5", null, cases);

        Assert.Equal(
            [
                new RecallLanguageResult("en", Cases: 1, CasesScoredOnRetrieval: 1, CasesRetrieved: 1, Findings: 2, FindingsRetrieved: 2, RunsScoredOnGeneration: 2, RunsGenerated: 1),
                new RecallLanguageResult("it", Cases: 2, CasesScoredOnRetrieval: 1, CasesRetrieved: 0, Findings: 1, FindingsRetrieved: 0, RunsScoredOnGeneration: 1, RunsGenerated: 1),
            ],
            result.ByLanguage);
        Assert.Equal((3, 2), (result.CasesScoredOnRetrieval, result.CasesRetrieved));
    }

    [Fact]
    public void A_set_whose_cases_state_no_language_reports_none_apart()
    {
        var result = RecallModelResult.From("claude-sonnet-5-5", null, [new("Q01", [], "one_meeting", [Run(1, true, 1, 1, true)])]);

        Assert.Empty(result.ByLanguage);
    }
}
