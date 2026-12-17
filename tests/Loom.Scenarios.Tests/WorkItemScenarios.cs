using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Work items read by the daemon's own poll, from the fake Azure
/// DevOps on the daemon's fake clock: the work items assigned to the user or created by the user, and those an open plan
/// references, their description and comments analysed when they change and their mentions checked against the
/// conditions bound to mentions. The daemon's first poll records the work items read then at their current position,
/// so a scenario changes its work items after that poll. The extraction and the match operation are stubbed
/// at the level of their meaning; each scenario waits for the poll at start before it changes anything.
/// </summary>
public sealed class WorkItemScenarios : IDisposable
{
    private const string Decided = "the retention period is decided";
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    /// <summary>A daemon that reads the fake ADO's organisation with the PAT the fake accepts.</summary>
    private DaemonFactory Daemon(string? pat = FakeAdo.DefaultPat) =>
        new(_root.Path, settings: new Dictionary<string, string?>
        {
            ["Sources:Ado:Organization"] = "example",
            ["AdoPat"] = pat,
        });

    /// <summary>Work item 4620, assigned to the user, created before the daemon starts.</summary>
    private static FakeWorkItem ExportJob(DaemonFactory daemon) =>
        daemon.Ado.WorkItem(4620, "Platform", "Split the export job", "Task", "Active", T0.AddDays(-2),
            createdBy: AdoPerson.Anna, assignedTo: AdoPerson.Dario, description: "<div>Split the export job into a reader and a writer.</div>");

    private static async Task<JsonElement[]> CandidatesAsync(LoomMcp mcp) =>
        [.. (await mcp.CallAsync("list_candidates")).EnumerateArray()];

    private static async Task<JsonElement[]> FailingSourcesAsync(LoomMcp mcp) =>
        [.. (await mcp.CallAsync("get_status")).GetProperty("failingSources").EnumerateArray()];

    [Fact]
    public async Task A_work_item_assigned_to_the_user_whose_description_changes_becomes_a_candidate_whose_plan_source_is_the_work_item()
    {
        using var daemon = Daemon();
        var item = ExportJob(daemon);
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);

        item.Describe("<div>Split the export job.</div><div>Once PR 1301 is merged I will update the export runbook.</div>", T0.AddMinutes(5));
        daemon.Extraction.Yields(Extracted.Plan(Extracted.When(ExtractedTrigger.PrCompleted, "Update the export runbook", "PR 1301")));
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));

        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.Equal(SourceKind.WorkItem, request.SourceKind);
        Assert.Equal("Work item 4620 'Split the export job' (Task, Active) in Platform, the user is the assignee", request.Context);
        Assert.Equal("Description of the work item:\nSplit the export job.\nOnce PR 1301 is merged I will update the export runbook.", request.Text);
        var candidate = Assert.Single(await CandidatesAsync(mcp));
        Assert.Equal(item.SourceKeyIn("example"), candidate.GetProperty("source").GetString());
    }

    [Fact]
    public async Task A_new_comment_naming_the_user_on_a_work_item_is_proposed_as_the_condition_met_with_the_work_item_as_its_source()
    {
        using var daemon = Daemon();
        var item = ExportJob(daemon);
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(Extracted.OnConditions("Configure the event store retention", Decided)));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "Once the retention period is decided, I configure the event store." }))
            .GetProperty("candidate").GetString()!;
        var stepId = (await mcp.CallAsync("get_plan", new { planId })).GetProperty("plan").GetProperty("steps")[0].GetProperty("id").GetString()!;
        await mcp.CallAsync("confirm_candidate", new { planId, bindings = new[] { new { stepId, condition = Decided, mentions = true } } });

        // Two hours later Luca writes on the work item, naming the user.
        item.Comment(AdoPerson.Luca, T0.AddHours(2), $"@<{AdoPerson.Dario.Id}> the retention period is decided: 90 days.");
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        daemon.MentionMatch.Pairs(Decided, "the retention period is decided: 90 days");
        await Polls.AtAsync(daemon, mcp, T0.AddHours(2).AddMinutes(15));

        var match = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray(), d => d.GetProperty("kind").GetString() == "mention_match");
        var evidence = Assert.Single(match.GetProperty("evidence").EnumerateArray());
        Assert.Equal(
            ("Luca Moretti", "work item 4620 \"Split the export job\""),
            (evidence.GetProperty("author").GetString(), evidence.GetProperty("source").GetString()));
        var mention = Assert.Single((await mcp.CallAsync("list_mentions")).GetProperty("mentions").EnumerateArray());
        Assert.Equal("@Dario Conti the retention period is decided: 90 days.", mention.GetProperty("text").GetString());
    }

    [Fact]
    public async Task A_work_item_with_nothing_new_costs_no_extraction_call_nor_does_a_change_of_its_state()
    {
        using var daemon = Daemon();
        var item = ExportJob(daemon);
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        item.Comment(AdoPerson.Anna, T0.AddMinutes(5), "The writer needs the new retry policy.");
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));
        Assert.Contains("Anna Ferri: The writer needs the new retry policy.", Assert.Single(daemon.Extraction.Requests).Text, StringComparison.Ordinal);

        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(30));
        item.MoveTo("Closed", T0.AddMinutes(35));
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(45));

        Assert.Single(daemon.Extraction.Requests);
    }

    [Fact]
    public async Task A_work_item_a_confirmed_plan_references_is_read_though_it_is_neither_assigned_to_nor_created_by_the_user()
    {
        using var daemon = Daemon();
        var cache = daemon.Ado.WorkItem(4650, "Billing", "Tune the pricing cache", "Task", "Active", T0.AddDays(-5),
            createdBy: AdoPerson.Luca, assignedTo: AdoPerson.Anna);
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        daemon.Extraction.Yields(Extracted.Plan(new ExtractedStep(
            ExtractedAction.Remind, ExtractedTrigger.Condition, ["Anna is back"], ["work item 4650"], null, "Ask Anna about the pricing cache")));
        var planId = (await mcp.CallAsync("add_source_text", new { text = "When Anna is back I ask her about work item 4650." }))
            .GetProperty("candidate").GetString()!;
        await mcp.CallAsync("confirm_candidate", new { planId });
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));

        cache.Comment(AdoPerson.Anna, T0.AddMinutes(20), "The cache is tuned; Dario, the numbers are in the wiki.");
        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(30));

        var request = Assert.Single(daemon.Extraction.Requests, r => r.SourceKind == SourceKind.WorkItem);
        Assert.Equal("Work item 4650 'Tune the pricing cache' (Task, Active) in Billing, a plan of the user references it", request.Context);
        Assert.Contains("Anna Ferri: The cache is tuned; Dario, the numbers are in the wiki.", request.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_pat_the_work_item_feed_is_listed_as_not_available()
    {
        using var daemon = Daemon(pat: null);
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);

        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));

        var failing = Assert.Single(await FailingSourcesAsync(mcp), f => f.GetProperty("source").GetString() == "ado-work-items");
        Assert.Equal("not_available", failing.GetProperty("kind").GetString());
        Assert.Contains("AdoPat", failing.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Empty(daemon.Ado.Requests);
    }

    [Fact]
    public async Task Without_an_organisation_the_work_item_feed_is_not_registered_and_no_work_item_is_read()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["AdoPat"] = FakeAdo.DefaultPat });
        ExportJob(daemon).Comment(AdoPerson.Anna, T0.AddMinutes(5), "The writer needs the new retry policy.");
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);

        await Polls.AtAsync(daemon, mcp, T0.AddMinutes(15));

        Assert.Empty(daemon.Ado.Requests);
        Assert.Empty(await FailingSourcesAsync(mcp));
        Assert.DoesNotContain(daemon.Extraction.Requests, r => r.SourceKind == SourceKind.WorkItem);
    }
}
