using System.Text.Json;
using Loom.Core;
using Loom.Core.Application;
using Loom.Core.Extraction;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Intake of pasted text, end to end through MCP.
/// JSON is camelCase; enum values are snake_case strings; ids are strings.
/// </summary>
public sealed class PastedTextScenarios : IDisposable
{
    private readonly DaemonFactory _daemon = new();

    public void Dispose() => _daemon.Dispose();

    [Fact]
    public async Task Pasted_notes_become_a_candidate_which_one_call_confirms()
    {
        _daemon.Extraction.Yields(Extracted.Plan(
            Extracted.Manual("Open the item for the export split", ExtractedAction.CreateWorkItem, "PR 1234"),
            Extracted.AfterPrevious("Tell Luca the item is open")));
        await using var mcp = await _daemon.ConnectAsync();

        var intake = await mcp.CallAsync("add_source_text", new { text = "Call with Luca: I open the item for the export split, then tell him." });
        var planId = intake.GetProperty("candidate").GetString();

        Assert.Equal("analysed", intake.GetProperty("status").GetString());
        var candidate = Assert.Single((await mcp.CallAsync("list_candidates")).EnumerateArray());
        Assert.Equal(planId, candidate.GetProperty("id").GetString());
        Assert.Equal("candidate", candidate.GetProperty("status").GetString());
        Assert.Equal(
            ["Open the item for the export split", "Tell Luca the item is open"],
            candidate.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("description").GetString()));

        await mcp.CallAsync("confirm_candidate", new { planId });

        var plan = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan");
        Assert.Equal("confirmed", plan.GetProperty("status").GetString());
        Assert.False(plan.GetProperty("edited").GetBoolean());
        Assert.Empty((await mcp.CallAsync("list_candidates")).EnumerateArray());
        Assert.Equal(planId, Assert.Single((await mcp.CallAsync("list_plans")).EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_pasted_text_with_nothing_for_the_user_shows_afterwards_what_the_extraction_answered_and_which_model()
    {
        _daemon.Extraction.Yields(Extracted.With(
            suggestions: ["A retention dashboard"],
            commitmentsByOthers: [new CommitmentByOther("Luca Moretti", "reruns the load test on Friday")]));
        await using var mcp = await _daemon.ConnectAsync();
        var intake = await mcp.CallAsync("add_source_text", new { text = "Luca reruns the load test on Friday; a retention dashboard would help." });
        Assert.Equal(JsonValueKind.Null, intake.GetProperty("candidate").ValueKind);

        var analyses = await mcp.CallAsync("list_analyses", new { excerptId = intake.GetProperty("excerpt").GetString() });

        var analysis = Assert.Single(analyses.GetProperty("analyses").EnumerateArray());
        Assert.Equal(StubExtraction.PromptVersion, analysis.GetProperty("promptVersion").GetString());
        Assert.Equal(StubExtraction.Model, analysis.GetProperty("model").GetString());
        var result = analysis.GetProperty("result");
        Assert.Empty(result.GetProperty("steps").EnumerateArray());
        Assert.Equal("A retention dashboard", Assert.Single(result.GetProperty("suggestions").EnumerateArray()).GetProperty("text").GetString());
        var other = Assert.Single(result.GetProperty("commitmentsByOthers").EnumerateArray());
        Assert.Equal("Luca Moretti", other.GetProperty("person").GetString());
        Assert.Empty(analysis.GetProperty("dropped").EnumerateArray());
    }

    [Fact]
    public async Task Asking_for_the_analyses_of_an_excerpt_loom_does_not_hold_is_refused()
    {
        await using var mcp = await _daemon.ConnectAsync();

        var error = await mcp.CallFailingAsync("list_analyses", new { excerptId = Guid.NewGuid().ToString() });

        Assert.Contains("no excerpt", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_analyses_of_a_pasted_text_list_every_provider_call_made_for_it_in_order_with_what_the_service_reported()
    {
        var truncated = new ProviderCall("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Truncated, "claude-haiku-5-5", 6, 687, null, 32000, 0.41);
        var answered = new ProviderCall("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, "claude-haiku-5-5", 6, 687, 1452, 876, 0.0313485);
        _daemon.Extraction.Returns(
            new ExtractionOutcome(ExtractionStatus.Ok, Extracted.Plan(Extracted.Manual("Write the ADR")), StubExtraction.PromptVersion, null, "claude-haiku-5-5")
            {
                Calls = [truncated, answered],
            });
        await using var mcp = await _daemon.ConnectAsync();
        var excerptId = (await mcp.CallAsync("add_source_text", new { text = "I will write the ADR." })).GetProperty("excerpt").GetString();

        var analyses = await mcp.CallAsync("list_analyses", new { excerptId });

        Assert.Single(analyses.GetProperty("analyses").EnumerateArray());
        var calls = analyses.GetProperty("providerCalls").EnumerateArray().ToList();
        Assert.Equal(2, calls.Count);
        foreach (var call in calls)
        {
            Assert.Equal(_daemon.Time.GetUtcNow(), call.GetProperty("at").GetDateTimeOffset());
            Assert.Equal("extract", call.GetProperty("operation").GetString());
            Assert.Equal("ClaudeSubscription", call.GetProperty("call").GetProperty("provider").GetString());
            Assert.Equal("plan", call.GetProperty("call").GetProperty("billing").GetString());
            Assert.Equal("claude-haiku-5-5", call.GetProperty("call").GetProperty("model").GetString());
        }

        var first = calls[0].GetProperty("call");
        Assert.Equal("truncated", first.GetProperty("outcome").GetString());
        Assert.Equal((6, 687, 32000), (first.GetProperty("inputTokens").GetInt32(), first.GetProperty("cacheReadTokens").GetInt32(), first.GetProperty("outputTokens").GetInt32()));
        Assert.Equal(JsonValueKind.Null, first.GetProperty("cacheWriteTokens").ValueKind);
        Assert.Equal(0.41, first.GetProperty("costUsd").GetDouble(), 9);
        var second = calls[1].GetProperty("call");
        Assert.Equal("ok", second.GetProperty("outcome").GetString());
        Assert.Equal(1452, second.GetProperty("cacheWriteTokens").GetInt32());
    }

    [Fact]
    public async Task A_candidate_is_edited_then_confirmed_and_the_plan_shows_the_edits()
    {
        _daemon.Extraction.Yields(Extracted.Plan(Extracted.Manual("Draft"), Extracted.AfterPrevious("Review"), Extracted.AfterPrevious("Publish")));
        await using var mcp = await _daemon.ConnectAsync();
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Draft, review, publish the ADR." })).GetProperty("candidate").GetString();
        var steps = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps").EnumerateArray()
            .Select(s => s.GetProperty("id").GetString()).ToList();

        await mcp.CallAsync("edit_candidate", new
        {
            planId,
            changes = new[] { new { stepId = steps[0], description = "Draft the retention ADR" } },
            removedSteps = new[] { steps[1] },
        });
        await mcp.CallAsync("confirm_candidate", new { planId });

        var detail = await mcp.CallAsync("get_plan", new { planId });
        var plan = detail.GetProperty("plan");
        Assert.True(plan.GetProperty("edited").GetBoolean());
        Assert.Equal(
            ["Draft the retention ADR", "Publish"],
            plan.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("description").GetString()));
        Assert.Equal(
            ["proposed", "edited", "confirmed", "step_due"],
            detail.GetProperty("history").EnumerateArray().Select(e => e.GetProperty("kind").GetString()));
    }

    [Fact]
    public async Task A_rejected_candidate_disappears_and_pasting_the_same_text_does_not_bring_it_back()
    {
        _daemon.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        await using var mcp = await _daemon.ConnectAsync();
        var planId = (await mcp.CallAsync("add_source_text", new { text = "I will write the ADR." })).GetProperty("candidate").GetString();

        await mcp.CallAsync("reject_candidate", new { planId, reason = "not_a_commitment", note = "just thinking aloud" });
        var again = await mcp.CallAsync("add_source_text", new { text = "I will write the ADR." });

        Assert.True(again.GetProperty("alreadySeen").GetBoolean());
        Assert.Empty((await mcp.CallAsync("list_candidates")).EnumerateArray());
        Assert.Single(_daemon.Extraction.Requests);
    }

    [Fact]
    public async Task Work_done_before_the_answer_is_confirmed_as_already_done_and_counted_apart_from_the_rejections()
    {
        _daemon.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR"), Extracted.AfterPrevious("Share it with Luca")));
        await using var mcp = await _daemon.ConnectAsync();
        var planId = (await mcp.CallAsync("add_source_text", new { text = "I will write the ADR, then share it with Luca." }))
            .GetProperty("candidate").GetString();
        await mcp.CallAsync("list_candidates");

        await mcp.CallAsync("confirm_candidate", new { planId, alreadyDone = true, note = "shared this morning" });

        var detail = await mcp.CallAsync("get_plan", new { planId });
        var plan = detail.GetProperty("plan");
        Assert.Equal("confirmed", plan.GetProperty("status").GetString());
        Assert.All(plan.GetProperty("steps").EnumerateArray(), s => Assert.Equal("done", s.GetProperty("state").GetString()));
        var answer = detail.GetProperty("history").EnumerateArray().Last();
        Assert.Equal(
            ("confirmed", "already_done", "shared this morning"),
            (answer.GetProperty("kind").GetString(), answer.GetProperty("reason").GetString(), answer.GetProperty("note").GetString()));
        var noise = (await mcp.CallAsync("get_status")).GetProperty("noise").GetProperty("last7Days");
        Assert.Equal(
            (1, 0, 0, 1, 0),
            (Count("presented"), Count("confirmedUnedited"), Count("confirmedEdited"), Count("confirmedAlreadyDone"), Count("rejectedAlreadyDone")));

        int Count(string name) => noise.GetProperty(name).GetInt32();
    }

    [Fact]
    public async Task Text_the_extraction_cannot_read_is_shown_as_not_analysed_and_the_retry_tool_analyses_it_again()
    {
        _daemon.Extraction.Fails(ExtractionStatus.Malformed).Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        await using var mcp = await _daemon.ConnectAsync();

        var intake = await mcp.CallAsync("add_source_text", new { text = "I will write the ADR." });
        var excerptId = intake.GetProperty("excerpt").GetString();
        Assert.Equal("not_analysed", intake.GetProperty("status").GetString());
        Assert.Equal(1, (await mcp.CallAsync("get_status")).GetProperty("excerptsNotAnalysed").GetInt32());
        var listed = Assert.Single((await mcp.CallAsync("list_excerpts")).EnumerateArray());
        Assert.Equal("not_analysed", listed.GetProperty("status").GetString());

        var retried = await mcp.CallAsync("retry_excerpt", new { excerptId });

        Assert.Equal("analysed", retried.GetProperty("status").GetString());
        Assert.Single((await mcp.CallAsync("list_candidates")).EnumerateArray());
    }

    [Fact]
    public async Task A_command_that_cannot_run_answers_with_an_error_the_user_can_read()
    {
        await using var mcp = await _daemon.ConnectAsync();

        var message = await mcp.CallFailingAsync("confirm_candidate", new { planId = Guid.NewGuid().ToString() });

        Assert.Contains("plan", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task get_status_reports_the_noise_counts_of_the_last_7_and_30_days()
    {
        _daemon.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        await using var mcp = await _daemon.ConnectAsync();
        var planId = (await mcp.CallAsync("add_source_text", new { text = "I will write the ADR." })).GetProperty("candidate").GetString();
        await mcp.CallAsync("list_candidates");
        await mcp.CallAsync("reject_candidate", new { planId, reason = "duplicate" });

        var noise = (await mcp.CallAsync("get_status")).GetProperty("noise");

        foreach (var window in new[] { "last7Days", "last30Days" })
        {
            Assert.Equal(1, noise.GetProperty(window).GetProperty("presented").GetInt32());
            Assert.Equal(1, noise.GetProperty(window).GetProperty("rejectedDuplicate").GetInt32());
        }
    }

    [Fact]
    public async Task get_status_reports_the_provider_calls_of_the_last_7_and_30_days_per_provider_and_model_with_how_the_provider_is_billed()
    {
        _daemon.Extraction.Returns(
            new ExtractionOutcome(ExtractionStatus.Ok, Extracted.Plan(Extracted.Manual("Write the ADR")), StubExtraction.PromptVersion, null, "claude-haiku-5-5")
            {
                Calls = [new ProviderCall("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, "claude-haiku-5-5", 6, 687, 1452, 876, 0.0313485)],
            });
        await using var mcp = await _daemon.ConnectAsync();
        await mcp.CallAsync("add_source_text", new { text = "I will write the ADR." });

        var calls = (await mcp.CallAsync("get_status")).GetProperty("providerCalls");

        foreach (var window in new[] { "last7Days", "last30Days" })
        {
            var totals = Assert.Single(calls.GetProperty(window).EnumerateArray());
            Assert.Equal("ClaudeSubscription", totals.GetProperty("provider").GetString());
            Assert.Equal("plan", totals.GetProperty("billing").GetString());
            Assert.Equal("claude-haiku-5-5", totals.GetProperty("model").GetString());
            Assert.Equal(0, totals.GetProperty("callsWithNoReportedTokens").GetInt32());
            Assert.Equal(
                (1L, 6L, 687L, 1452L, 876L),
                (Count(totals, "calls"), Count(totals, "inputTokens"), Count(totals, "cacheReadTokens"), Count(totals, "cacheWriteTokens"), Count(totals, "outputTokens")));
            Assert.Equal(0.0313485, totals.GetProperty("costUsd").GetDouble(), 9);
        }
    }

    [Fact]
    public async Task A_call_in_file_mode_that_finds_no_recorded_answer_is_counted_as_not_billed_and_the_text_stays_pending()
    {
        // The real extraction over the file mode, on an empty folder of recordings: the operation and the provider are loom's own.
        using var recordings = new TempFolder();
        using var daemon = new DaemonFactory(
            settings: new Dictionary<string, string?> { ["Extraction:Provider"] = "File", ["Extraction:File:Folder"] = recordings.Path },
            stubExtraction: false);
        await using var mcp = await daemon.ConnectAsync();

        // The poll at start analyses every pending excerpt: if it read the list after the paste, it would call the provider
        // a second time for the same text. Waiting for it to end leaves the paste the only call.
        await Polls.StartedAsync(mcp);

        var intake = await mcp.CallAsync("add_source_text", new { text = "I will write the ADR." });

        Assert.Equal("pending", intake.GetProperty("status").GetString());
        var totals = Assert.Single((await mcp.CallAsync("get_status")).GetProperty("providerCalls").GetProperty("last7Days").EnumerateArray());
        Assert.Equal("File", totals.GetProperty("provider").GetString());
        Assert.Equal("none", totals.GetProperty("billing").GetString());
        Assert.Equal(JsonValueKind.Null, totals.GetProperty("model").ValueKind);
        Assert.Equal((1, 1), (totals.GetProperty("calls").GetInt32(), totals.GetProperty("callsWithNoReportedTokens").GetInt32()));
        foreach (var notReported in new[] { "inputTokens", "cacheReadTokens", "cacheWriteTokens", "outputTokens", "costUsd" })
        {
            Assert.Equal(JsonValueKind.Null, totals.GetProperty(notReported).ValueKind);
        }
    }

    [Fact]
    public async Task The_server_serves_its_owner_only_even_on_a_store_shared_with_another_owner()
    {
        // Another owner's data, written straight into the file the daemon will open.
        string annasPlan;
        Directory.CreateDirectory(_daemon.DataDir);
        var store = SqliteStore.Open(Path.Combine(_daemon.DataDir, "loom.db"));
        var stub = new StubExtraction().Yields(Extracted.Plan(Extracted.Manual("Anna's private follow-up")));
        using (var anna = LoomApp.Open(
            new OwnerId("anna"),
            new LoomPorts(store, stub, new FakeTimeProvider(_daemon.Time.GetUtcNow())),
            new LoomSettings("Anna Ferri", TimeZoneInfo.Utc, new TimeOnly(9, 0))))
        {
            annasPlan = (await anna.AddSourceTextAsync("Anna: I follow up with legal.", TestContext.Current.CancellationToken)).Candidate.ToString()!;
        }

        await using var mcp = await _daemon.ConnectAsync();

        Assert.Empty((await mcp.CallAsync("list_candidates")).EnumerateArray());
        Assert.Empty((await mcp.CallAsync("list_excerpts")).EnumerateArray());
        await mcp.CallFailingAsync("get_plan", new { planId = annasPlan });
        await mcp.CallFailingAsync("confirm_candidate", new { planId = annasPlan });
    }

    private static long Count(JsonElement totals, string property) => totals.GetProperty(property).GetInt64();
}
