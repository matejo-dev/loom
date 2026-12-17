using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Through the daemon: a session in a GitHub repository names an issue of that repository as
/// <c>#14</c> and an Azure DevOps PR as <c>PR 7101</c>; each resolves on its own tracker, and MCP shows which. Any
/// combination of trackers is configured on its own. The repository is laid out on disk by hand; GitHub and
/// Azure DevOps are the fakes the contract tests use.
/// </summary>
public sealed class GitHubReferenceScenarios : IDisposable
{
    private const string SessionId = "7c1d2e3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string Branch = "main";
    private const string Owner = "example-gh";
    private const string PlanningRemote = "https://github.com/example-gh/planning.git";

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static Dictionary<string, string?> Settings(bool ado, bool github, bool githubToken = true)
    {
        var settings = new Dictionary<string, string?>();
        if (ado)
        {
            settings["Sources:Ado:Organization"] = "example";
            settings["AdoPat"] = FakeAdo.DefaultPat;
        }

        if (github)
        {
            settings["Sources:GitHub:Organizations:0"] = Owner;
            if (githubToken)
            {
                settings["GitHubTokens:" + Owner] = FakeGitHub.DefaultToken;
            }
        }

        return settings;
    }

    private static Task PollEndedAsync(LoomMcp mcp, DateTimeOffset at) =>
        Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("lastPollAt") is { ValueKind: JsonValueKind.String } ended
                && ended.GetDateTimeOffset() == at,
            $"the poll of {at:O} ended");

    /// <summary>
    /// Starts the daemon, waits for its first poll, then writes a session in the planning repository, and
    /// waits for the poll that reads it; returns the references of the candidate's one step.
    /// </summary>
    private async Task<JsonElement[]> S38ReferencesAsync(DaemonFactory daemon)
    {
        var planning = daemon.GitHub.Repository(Owner, "planning");
        planning.Issue(14, "Plan the Q1 study");
        daemon.Ado.PullRequest(7101, "Platform", "orders", "Retry the export writer", AdoPerson.Anna, daemon.Time.GetUtcNow().AddDays(-1));

        var t0 = daemon.Time.GetUtcNow();
        Directory.CreateDirectory(daemon.ProjectsDir);
        await using var mcp = await daemon.ConnectAsync();
        await PollEndedAsync(mcp, t0);

        var repo = GitFolder.Repository(Path.Combine(_root.Path, "repos", "planning"), PlanningRemote);
        new ClaudeSessionFile(daemon.ProjectsDir, SessionId, repo, Branch)
            .User(t0.AddMinutes(1), "Once PR 7101 is merged, update #14 with the retry numbers.")
            .Claude(t0.AddMinutes(2), "Agreed.")
            .Write(t0.AddMinutes(2));
        daemon.Extraction.Yields(Extracted.Plan(
            Extracted.When(ExtractedTrigger.PrCompleted, "Update the study issue with the retry numbers", "PR 7101", "#14")));

        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));
        var candidate = Assert.Single((await mcp.CallAsync("list_candidates")).EnumerateArray());
        var step = Assert.Single(candidate.GetProperty("steps").EnumerateArray());
        return [.. step.GetProperty("references").EnumerateArray()];
    }

    private static (string? Tracker, string? Kind, string? Display, string? Title)? Resolved(JsonElement reference) =>
        reference.GetProperty("resolved") is { ValueKind: JsonValueKind.Object } r
            ? (r.GetProperty("tracker").GetString(), r.GetProperty("kind").GetString(), r.GetProperty("display").GetString(), r.GetProperty("title").GetString())
            : null;

    [Fact]
    public async Task With_both_trackers_a_number_sign_resolves_on_github_and_a_pr_named_in_full_on_azure_devops()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: Settings(ado: true, github: true));

        var references = await S38ReferencesAsync(daemon);

        Assert.Equal(
            [("ado:example", "pull_request", "PR 7101", "Retry the export writer"), ("github:example-gh", "work_item", "example-gh/planning#14", "Plan the Q1 study")],
            references.Select(Resolved));
    }

    [Fact]
    public async Task With_github_alone_the_issue_resolves_and_the_azure_devops_pr_stays_text()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: Settings(ado: false, github: true));

        var references = await S38ReferencesAsync(daemon);

        Assert.Equal(
            [null, ("github:example-gh", "work_item", "example-gh/planning#14", "Plan the Q1 study")],
            references.Select(Resolved));
        Assert.Empty(daemon.Ado.Requests);
    }

    [Fact]
    public async Task With_azure_devops_alone_the_pr_resolves_the_number_sign_stays_text_and_github_is_never_called()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: Settings(ado: true, github: false));

        var references = await S38ReferencesAsync(daemon);

        Assert.Equal(
            [("ado:example", "pull_request", "PR 7101", "Retry the export writer"), null],
            references.Select(Resolved));
        Assert.Empty(daemon.GitHub.Requests);
    }

    [Fact]
    public async Task With_neither_tracker_nothing_resolves_and_neither_service_is_called()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: Settings(ado: false, github: false));

        var references = await S38ReferencesAsync(daemon);

        Assert.All(references, r => Assert.Null(Resolved(r)));
        Assert.Empty(daemon.Ado.Requests);
        Assert.Empty(daemon.GitHub.Requests);
    }

    [Fact]
    public async Task A_github_owner_with_no_token_leaves_its_repositorys_references_unresolved_without_calling_github()
    {
        // The planning repository's tracker could not be asked: by rule 3 not even Azure DevOps's PR 7101 is bound,
        // because the repository might hold a PR or issue 7101 of its own.
        using var daemon = new DaemonFactory(_root.Path, settings: Settings(ado: true, github: true, githubToken: false));

        var references = await S38ReferencesAsync(daemon);

        Assert.All(references, r => Assert.Null(Resolved(r)));
        Assert.Empty(daemon.GitHub.Requests);
    }
}
