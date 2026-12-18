using Loom.Core.Extraction;
using Loom.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Loom.Scenarios.Tests;

/// <summary>The daemon's own poll and the extraction it builds from its configuration.</summary>
public sealed class PollScenarios : IDisposable
{
    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task The_first_poll_runs_at_start_and_analyses_what_an_earlier_run_left_pending()
    {
        using (var first = new DaemonFactory(_root.Path))
        {
            first.Extraction.Fails(ExtractionStatus.Unavailable);
            await using var mcp = await first.ConnectAsync();
            var intake = await mcp.CallAsync("add_source_text", new { text = "I will write the ADR." });
            Assert.Equal("pending", intake.GetProperty("status").GetString());
        }

        using var second = new DaemonFactory(_root.Path);
        second.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        await using var again = await second.ConnectAsync();

        await Eventually.HoldsAsync(
            async () => (await again.CallAsync("list_candidates")).GetArrayLength() == 1,
            "the poll at start analysed the pending text");

        // The candidate is made halfway through the poll; lastPollAt is written when the whole poll has ended.
        await Eventually.HoldsAsync(
            async () => (await again.CallAsync("get_status")).GetProperty("lastPollAt").ValueKind != System.Text.Json.JsonValueKind.Null,
            "the poll at start ended");
        var status = await again.CallAsync("get_status");
        Assert.Equal(0, status.GetProperty("excerptsPending").GetInt32());
        Assert.Equal(second.Time.GetUtcNow(), status.GetProperty("lastPollAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task A_text_left_pending_by_an_unreachable_provider_is_analysed_by_the_poll_once_the_interval_has_elapsed()
    {
        using var daemon = new DaemonFactory(_root.Path);
        daemon.Extraction.Fails(ExtractionStatus.Unavailable).Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        await using var mcp = await daemon.ConnectAsync();
        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("lastPollAt").ValueKind != System.Text.Json.JsonValueKind.Null,
            "the poll at start ended");
        var intake = await mcp.CallAsync("add_source_text", new { text = "I will write the ADR." });
        Assert.Equal("pending", intake.GetProperty("status").GetString());

        daemon.Time.Advance(TimeSpan.FromMinutes(15));

        await Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("list_candidates")).GetArrayLength() == 1,
            "the poll after 15 minutes analysed the pending text");
        Assert.Equal(2, daemon.Extraction.Requests.Count);
    }

    [Fact]
    public void The_shipped_configuration_pins_the_deployment_and_the_model_version_the_evaluation_measured()
    {
        using var daemon = new DaemonFactory(_root.Path);

        var configuration = daemon.Services.GetRequiredService<IConfiguration>();

        Assert.Equal("Foundry", configuration["Extraction:Provider"]);
        Assert.Equal("gpt-6.1-terra", configuration["Extraction:Foundry:Deployment"]);
        Assert.Equal("gpt-6.1-terra-2026-10-26", configuration["Extraction:Foundry:ModelVersion"]);
        Assert.Equal("none", configuration["Extraction:Foundry:ReasoningEffort"]);
        Assert.Equal("claude-sonnet-5-5", configuration["Extraction:Anthropic:Model"]);
        Assert.Equal("claude-sonnet-5-5", configuration["Extraction:ClaudeSubscription:Model"]);
        Assert.Equal("grok-4.7-high", configuration["Extraction:Cursor:Model"]);
        Assert.Equal("Grok 4.7 256K High", configuration["Extraction:Cursor:ModelName"]);
        Assert.Equal("2026.11.05-86047df", configuration["Extraction:Cursor:Version"]);
    }

    [Fact]
    public async Task Until_the_provider_is_configured_a_pasted_text_stays_pending_and_says_what_to_configure()
    {
        using var daemon = new DaemonFactory(_root.Path, stubExtraction: false);
        await using var mcp = await daemon.ConnectAsync();

        var intake = await mcp.CallAsync("add_source_text", new { text = "I will write the ADR." });

        Assert.Equal("pending", intake.GetProperty("status").GetString());
        var excerpt = Assert.Single((await mcp.CallAsync("list_excerpts")).EnumerateArray());
        Assert.Contains("Extraction:Foundry:Endpoint", excerpt.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }
}
