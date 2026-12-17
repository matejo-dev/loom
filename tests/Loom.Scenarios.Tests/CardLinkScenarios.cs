using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Links on the cards end to end: a candidate read from an Azure DevOps PR thread, whose
/// step names that PR and a work item, comes to the tray and the panel with the PR's and the work item's pages, written by
/// the Azure DevOps registration from what it resolved, and the PR as the card's source. Azure DevOps is the fake the
/// contract tests use; no call is made to build a URL.
/// </summary>
public sealed class CardLinkScenarios : IDisposable
{
    private const string Pr1301 = "https://dev.azure.com/example/Billing/_git/billing-service/pullrequest/1301";
    private const string Item4512 = "https://dev.azure.com/example/Billing/_workitems/edit/4512";

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task A_candidate_from_a_pr_thread_links_its_source_and_the_pr_and_work_item_its_step_names()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?>
        {
            ["Sources:Ado:Organization"] = "example",
            ["AdoPat"] = FakeAdo.DefaultPat,
        });
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);
        daemon.Ado.WorkItem(4512, "Billing", "Split the export job");
        daemon.Ado.PullRequest(1301, "Billing", "billing-service", "Migrate the ledger tables", AdoPerson.Dario, t0, "Moves LEDGER to the new schema.")
            .Reviewer(AdoPerson.Luca)
            .Thread(t0.AddMinutes(1))
            .Comment(AdoPerson.Luca, t0.AddMinutes(1), "Drop LEDGER_OLD after the merge, and tell work item 4512?")
            .Comment(AdoPerson.Dario, t0.AddMinutes(2), "Agreed, I will drop it once this is merged.");
        daemon.Extraction.Yields(Extracted.Plan(Extracted.Manual("Drop LEDGER_OLD", ExtractedAction.ChangeCode, "PR 1301", "work item 4512", "Luca Moretti")));

        await Polls.AtAsync(daemon, mcp, t0.AddMinutes(15));

        using var http = daemon.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", daemon.Token);
        using var response = await http.GetAsync(new Uri("/tray/panel", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var panel = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var card = Assert.Single(panel.RootElement.GetProperty("candidates").EnumerateArray());
        Assert.Equal(Pr1301, card.GetProperty("sourceUrl").GetString());
        Assert.Equal(JsonValueKind.Null, card.GetProperty("deepDive").ValueKind);
        var step = Assert.Single(card.GetProperty("steps").EnumerateArray());
        Assert.Equal(
            [("PR 1301", Pr1301), ("work item 4512", Item4512)],
            step.GetProperty("links").EnumerateArray().Select(l => (l.GetProperty("text").GetString(), l.GetProperty("url").GetString())));
    }
}
