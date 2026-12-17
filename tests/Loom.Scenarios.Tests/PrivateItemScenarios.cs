using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// End to end through MCP: a private item added with <c>add_private_item</c> is a confirmed
/// plan flagged private, kept in the local store, and reminds at its time on the daemon's own poll with the options of a
/// reminder; no extraction is called for it. Polls run on the fake clock and the scenario waits for each.
/// </summary>
public sealed class PrivateItemScenarios : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task A_private_item_is_a_confirmed_private_plan_that_reminds_at_its_time_and_survives_a_restart()
    {
        var at = T0.AddHours(5);
        using (var first = new DaemonFactory(_root.Path))
        {
            await using var mcp = await first.ConnectAsync();
            await Polls.StartedAsync(mcp);

            var plan = await mcp.CallAsync("add_private_item", new { text = "Prepare the feedback for Marco's review", dueAt = at });

            Assert.Equal(("confirmed", true), (plan.GetProperty("status").GetString(), plan.GetProperty("private").GetBoolean()));
            var step = Assert.Single(plan.GetProperty("steps").EnumerateArray());
            Assert.Equal(("remind", "Prepare the feedback for Marco's review", "pending"),
                (step.GetProperty("action").GetString(), step.GetProperty("description").GetString(), step.GetProperty("state").GetString()));
            Assert.Empty((await mcp.CallAsync("list_candidates")).EnumerateArray());
            Assert.Empty(first.Extraction.Requests);

            await Polls.AtAsync(first, mcp, at);

            var due = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
            Assert.Equal("steps_due", due.GetProperty("kind").GetString());
            Assert.Equal(
                ["done", "drop", "snooze_one_hour", "snooze_until_start_of_day", "postpone"],
                due.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("kind").GetString()));
        }

        using var again = new DaemonFactory(_root.Path);
        again.Time.SetUtcNow(at.AddMinutes(1));
        await using var after = await again.ConnectAsync();
        var listed = Assert.Single((await after.CallAsync("list_plans")).EnumerateArray());
        Assert.True(listed.GetProperty("private").GetBoolean());
        Assert.Equal("due", listed.GetProperty("steps")[0].GetProperty("state").GetString());
    }
}
