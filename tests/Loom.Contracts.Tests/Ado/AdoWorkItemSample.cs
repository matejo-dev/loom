using Loom.Testing;

namespace Loom.Contracts.Tests.Ado;

/// <summary>
/// The work items of the work item feed's shape cases, written once for the two modes of the contract suite: seeded into the fake ADO here, and recorded as the fixtures under
/// <c>Ado/Fixtures</c> (<c>wiql.json</c>, <c>work-items-watched*.json</c>, <c>work-item-46*-comments*.json</c>), which hold
/// the same content in the shape of the service's responses, with the fields the feed does not read left
/// in. All times are UTC on 2026-11-04, as in <see cref="AdoSample"/>.
/// </summary>
/// <remarks>
/// Work item 4620 (assigned to the user, created by Anna): an HTML description with a list, a link and entities; an HTML
/// comment that mentions the user with the anchor ADO writes, the user's own markdown reply, a markdown comment that
/// mentions Anna and a stranger by id, and a deleted comment. Work item 4630 (created by the user, assigned to Sara, in
/// another project): no description, one HTML comment that names the user as plain text only. Work item 4640 (created by
/// the user, unassigned, closed): a markdown comment that mentions the user by an upper-case id, and the user's reply;
/// its comments come on two pages in the recorded mode. Work item 4650 (neither the user's): never read unless a plan
/// references it.
/// </remarks>
internal static class AdoWorkItemSample
{
    public const string Description4620 =
        "<div>Split the export job into a reader and a writer.</div><ul><li>The reader pages the ledger.</li><li>The writer retries on 429.</li></ul>"
        + "<div>See <a href=\"https://example.com/wiki/export-runbook\">the export runbook</a> &amp; the &quot;retry&quot; notes.</div>";

    /// <summary><see cref="Description4620"/> as the feed writes it: plain text.</summary>
    public const string Description4620Text =
        "Split the export job into a reader and a writer.\n- The reader pages the ledger.\n- The writer retries on 429.\nSee the export runbook & the \"retry\" notes.";

    public const string Description4640 = "<div>Publish ADR-021 on the wiki once it is merged.</div>";

    public static DateTimeOffset At(int hour, int minute) => AdoSample.At(hour, minute);

    /// <summary>Seeds the four work items; the ones the tests change are returned.</summary>
    public static (FakeWorkItem Wi4620, FakeWorkItem Wi4630, FakeWorkItem Wi4640) Seed(FakeAdo ado)
    {
        var wi4620 = ado.WorkItem(
            4620, "Platform", "Split the export job", "Task", "Active", new DateTimeOffset(2026, 11, 2, 9, 0, 0, TimeSpan.Zero),
            createdBy: AdoPerson.Anna, assignedTo: AdoPerson.Dario, description: Description4620);
        wi4620.Comment(
                AdoPerson.Anna,
                At(8, 0),
                $"<div>The writer needs the new retry policy. {FakeWorkItem.HtmlMention(AdoPerson.Dario)} can you take it once PR 1301 is merged?</div>",
                "html")
            .Comment(AdoPerson.Dario, At(8, 20), "Yes, I will add the retry policy once PR 1301 is merged.")
            .Comment(AdoPerson.Luca, At(8, 30), $"@<{AdoPerson.Anna.Id}> the reader is done. @<{AdoSample.StrangerId}> FYI.")
            .DeletedComment(AdoPerson.Luca, At(8, 35), "DELETED-COMMENT wrong work item.");

        var wi4630 = ado.WorkItem(
            4630, "Billing", "Ledger totals off by one cent", "Bug", "Active", new DateTimeOffset(2026, 11, 3, 10, 0, 0, TimeSpan.Zero),
            createdBy: AdoPerson.Dario, assignedTo: AdoPerson.Sara);
        wi4630.Comment(
            AdoPerson.Sara,
            At(8, 40),
            "<p>Reproduced on the staging ledger.</p><p>The fix is in review; <b>Dario</b>, can you confirm the rounding rule?</p>",
            "html");

        var wi4640 = ado.WorkItem(
            4640, "Platform", "Publish the ledger ADR", "User Story", "Closed", new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero),
            createdBy: AdoPerson.Dario, description: Description4640);
        wi4640.Comment(AdoPerson.Marco, At(8, 50), $"@<{AdoPerson.Dario.Id.ToUpperInvariant()}> the ADR is merged, please close the follow-up.")
            .Comment(AdoPerson.Dario, At(8, 55), "Thanks, closing it.");

        ado.WorkItem(
            4650, "Billing", "Tune the pricing cache", "Task", "Active", new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero),
            createdBy: AdoPerson.Luca, assignedTo: AdoPerson.Anna, description: "<div>NOT-MINE tune the cache.</div>");

        return (wi4620, wi4630, wi4640);
    }

    /// <summary>
    /// What happens to work item 4620 after the first read: Luca's new comment, which mentions the user. Recorded as
    /// <c>work-items-watched-grown.json</c> and <c>work-item-4620-comments-grown.json</c>.
    /// </summary>
    public static void Grow(FakeWorkItem wi4620) =>
        wi4620.Comment(AdoPerson.Luca, At(9, 0), $"@<{AdoPerson.Dario.Id}> the retry policy PR is up: PR 1510.");
}
