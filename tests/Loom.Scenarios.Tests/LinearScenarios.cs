using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Host;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Linear as a work tracker through the daemon, on the key
/// route against <see cref="FakeLinearApi"/>: the first poll reads the workspace's team keys, after which a pasted text naming
/// <c>ABC-12</c> resolves on <c>linear:example</c> and MCP shows it; the route set with no key is one notice at the first poll,
/// and nothing is asked of Linear. The GraphQL answers are written from Linear's documentation.
/// </summary>
public sealed class LinearScenarios : IDisposable
{
    private const string Key = "lin_api_fake-key-for-tests";

    private const string Teams = """
        {"data":{"teams":{"nodes":[
          {"id":"7a1b2c3d-0000-4000-8000-00000000a001","key":"ABC","name":"Platform"},
          {"id":"7a1b2c3d-0000-4000-8000-00000000a002","key":"OPS","name":"Operations"}],
          "pageInfo":{"hasNextPage":false}}}}
        """;

    private const string Issue = """
        {"data":{"issue":{"id":"5e6f7a8b-0000-4000-8000-000000000012","identifier":"ABC-12","title":"Split the export job",
          "url":"https://linear.example.com/example/issue/ABC-12/split-the-export-job","archivedAt":null,
          "team":{"id":"7a1b2c3d-0000-4000-8000-00000000a001"},"state":{"name":"In Review","type":"started"}}}}
        """;

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static Dictionary<string, string?> Settings(bool key) => new()
    {
        [LinearSettings.RouteKey] = "key",
        [LinearSettings.WorkspaceKey] = "example",
        [LinearSettings.ApiKeySecret] = key ? Key : null,
    };

    private static Task PollEndedAsync(LoomMcp mcp, DateTimeOffset at) =>
        Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("lastPollAt") is { ValueKind: JsonValueKind.String } ended
                && ended.GetDateTimeOffset() == at,
            $"the poll of {at:O} ended");

    [Fact]
    public async Task On_the_key_route_after_the_first_poll_a_bare_issue_key_resolves_on_linear_and_mcp_shows_the_tracker()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: Settings(key: true));
        daemon.LinearApi.Answers("Teams", Teams).Answers("Issue", Issue);
        await using var mcp = await daemon.ConnectAsync();
        await PollEndedAsync(mcp, daemon.Time.GetUtcNow());

        daemon.Extraction.Yields(Extracted.Plan(Extracted.Manual("Follow up on the export split", ExtractedAction.Remind, "ABC-12")));
        await mcp.CallAsync("add_source_text", new { text = "Text " + Guid.NewGuid().ToString("N") });

        var candidate = Assert.Single((await mcp.CallAsync("list_candidates")).EnumerateArray());
        var reference = Assert.Single(Assert.Single(candidate.GetProperty("steps").EnumerateArray()).GetProperty("references").EnumerateArray());
        var resolved = reference.GetProperty("resolved");
        Assert.Equal(JsonValueKind.Object, resolved.ValueKind);
        Assert.Equal(
            ("linear:example", "work_item", "ABC-12", "Split the export job"),
            (resolved.GetProperty("tracker").GetString(), resolved.GetProperty("kind").GetString(), resolved.GetProperty("display").GetString(), resolved.GetProperty("title").GetString()));
        // The tracker's own requests; the feed of watched issues asks its own beside them.
        Assert.Equal(["Teams", "Issue"], daemon.LinearApi.Requests.Select(r => r.Operation).Where(o => o is "Teams" or "Issue"));
        Assert.All(daemon.LinearApi.Requests, r => Assert.Equal(Key, r.Authorization));
    }

    [Fact]
    public async Task On_the_key_route_with_no_key_the_first_poll_raises_one_notice_naming_the_missing_key_and_nothing_is_asked_of_linear()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: Settings(key: false));
        await using var mcp = await daemon.ConnectAsync();
        await PollEndedAsync(mcp, daemon.Time.GetUtcNow());

        var notice = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal(("source_unreachable", "linear:example"), (notice.GetProperty("kind").GetString(), notice.GetProperty("source").GetString()));
        var failing = Assert.Single((await mcp.CallAsync("get_status")).GetProperty("failingSources").EnumerateArray());
        Assert.Equal(("linear:example", "not_available"), (failing.GetProperty("source").GetString(), failing.GetProperty("kind").GetString()));
        Assert.Contains(LinearSettings.ApiKeySecret, failing.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Empty(daemon.LinearApi.Requests);
    }
}
