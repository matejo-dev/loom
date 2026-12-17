using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Through the daemon: a session working on a branch with one active PR in Azure DevOps yields a
/// candidate whose PR reference is resolved to that PR, and a reference loom cannot resolve is shown as unresolved. The
/// session runs in a repository laid out on disk by hand; Azure DevOps is the fake the PR scenarios use.
/// </summary>
public sealed class SessionReferenceScenarios : IDisposable
{
    private const string SessionId = "3f2a9c1e-5b7d-4e8a-9c0f-1a2b3c4d5e6f";
    private const string Branch = "feature/migrate-ledger";
    private const string OrdersRemote = "https://dev.azure.com/example/Platform/_git/orders";

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static Dictionary<string, string?> WithAdo() => new()
    {
        ["Sources:Ado:Organization"] = "example",
        ["AdoPat"] = FakeAdo.DefaultPat,
    };

    private static Task PollEndedAsync(LoomMcp mcp, DateTimeOffset at) =>
        Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("lastPollAt") is { ValueKind: JsonValueKind.String } ended
                && ended.GetDateTimeOffset() == at,
            $"the poll of {at:O} ended");

    /// <summary>
    /// Starts the daemon, waits for its first poll, then writes a session in the orders repository on the migration
    /// branch, and waits for the poll that reads it; returns the one candidate's steps.
    /// </summary>
    private async Task<JsonElement[]> S02StepsAsync(DaemonFactory daemon)
    {
        var t0 = daemon.Time.GetUtcNow();
        Directory.CreateDirectory(daemon.ProjectsDir);
        await using var mcp = await daemon.ConnectAsync();
        await PollEndedAsync(mcp, t0);

        var repo = GitFolder.Repository(Path.Combine(_root.Path, "repos", "orders"), OrdersRemote);
        new ClaudeSessionFile(daemon.ProjectsDir, SessionId, repo, Branch)
            .User(t0.AddMinutes(1), "After the migration PR is merged, create a work item for the cleanup, and remind me on Friday to check the dashboard with Luca.")
            .Claude(t0.AddMinutes(2), "Agreed.")
            .Write(t0.AddMinutes(2));
        daemon.Extraction.Yields(Extracted.Plan(
            Extracted.When(ExtractedTrigger.PrCompleted, "Create a work item for the cleanup", "the migration PR"),
            new ExtractedStep(ExtractedAction.Remind, ExtractedTrigger.Time, [], ["Luca Moretti"], new DateOnly(2026, 11, 6), "Check the dashboard")));

        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));
        var candidate = Assert.Single((await mcp.CallAsync("list_candidates")).EnumerateArray());
        return [.. candidate.GetProperty("steps").EnumerateArray()];
    }

    private static JsonElement OnlyReference(JsonElement step) => Assert.Single(step.GetProperty("references").EnumerateArray());

    [Fact]
    public async Task The_pr_a_session_names_without_a_number_is_resolved_to_the_active_pr_of_its_branch_with_its_id_and_title()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: WithAdo());
        daemon.Ado.PullRequest(1301, "Platform", "orders", "Migrate the ledger", AdoPerson.Luca, daemon.Time.GetUtcNow().AddDays(-1))
            .SourceBranch = Branch;

        var steps = await S02StepsAsync(daemon);

        var reference = OnlyReference(steps[0]);
        Assert.Equal("the migration PR", reference.GetProperty("text").GetString());
        var resolved = reference.GetProperty("resolved");
        Assert.Equal(JsonValueKind.Object, resolved.ValueKind);
        Assert.Equal(
            ("ado:example", "pull_request", "PR 1301", "Migrate the ledger"),
            (resolved.GetProperty("tracker").GetString(), resolved.GetProperty("kind").GetString(),
                resolved.GetProperty("display").GetString(), resolved.GetProperty("title").GetString()));
    }

    [Fact]
    public async Task A_resolved_reference_shows_its_tracker_and_display_form_on_mcp_and_keeps_the_trackers_locator_to_itself()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: WithAdo());
        daemon.Ado.PullRequest(1301, "Platform", "orders", "Migrate the ledger", AdoPerson.Luca, daemon.Time.GetUtcNow().AddDays(-1))
            .SourceBranch = Branch;

        var steps = await S02StepsAsync(daemon);

        var resolved = OnlyReference(steps[0]).GetProperty("resolved");
        Assert.Equal(JsonValueKind.Object, resolved.ValueKind);
        Assert.Equal(
            ["display", "kind", "title", "tracker"],
            resolved.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_reference_loom_cannot_resolve_keeps_its_text_and_is_shown_unresolved()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: WithAdo());
        daemon.Ado.PullRequest(1301, "Platform", "orders", "Migrate the ledger", AdoPerson.Luca, daemon.Time.GetUtcNow().AddDays(-1))
            .SourceBranch = Branch;

        var steps = await S02StepsAsync(daemon);

        var reference = OnlyReference(steps[1]);
        Assert.Equal("Luca Moretti", reference.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, reference.GetProperty("resolved").ValueKind);
    }

    [Fact]
    public async Task Without_an_organisation_nothing_is_resolved_and_azure_devops_is_never_called()
    {
        using var daemon = new DaemonFactory(_root.Path);
        daemon.Ado.PullRequest(1301, "Platform", "orders", "Migrate the ledger", AdoPerson.Luca, daemon.Time.GetUtcNow().AddDays(-1))
            .SourceBranch = Branch;

        var steps = await S02StepsAsync(daemon);

        Assert.Equal(JsonValueKind.Null, OnlyReference(steps[0]).GetProperty("resolved").ValueKind);
        Assert.Empty(daemon.Ado.Requests);
    }
}
