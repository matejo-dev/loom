using Loom.Testing;

namespace Loom.Contracts.Tests.Ado;

/// <summary>
/// The pull requests of the PR feed's shape cases, written once for the two modes of the contract suite: seeded into the fake ADO here, and recorded as the fixtures under <c>Ado/Fixtures</c>, which hold
/// the same content in the shape of the service's responses, with the fields the feed does not read left in. All
/// times are UTC on 2026-11-04.
/// </summary>
/// <remarks>
/// PR 1301 (the user is its author): a system thread, a resolved code remark, a follow-up agreed in a general thread with
/// a deleted comment in it, a closed thread on a range of lines with two mentions, and a deleted thread. PR 1402 (the user
/// reviews it in person): one thread and a description longer than the 400 characters a listing shows. PR 1450 (the user
/// reviews it only through a group): never read.
/// </remarks>
internal static class AdoSample
{
    public const string Organization = "example";

    /// <summary>A mention of someone the sample PRs do not know: it stays as ADO stores it.</summary>
    public const string StrangerId = "f0e1d2c3-b4a5-4968-8776-655443322110";

    public const string Description1301 = "Moves LEDGER to the new schema.\n\nThe cleanup of LEDGER_OLD follows in a separate work item.";

    /// <summary>Longer than a listing shows: its last sentence is only in the PR read by id.</summary>
    public static readonly string Description1402 =
        string.Concat(Enumerable.Repeat("Tenants are isolated by schema, and every query carries the tenant id. ", 7))
        + "LAST-SENTENCE: the decision record links the threat model.";

    public static readonly AdoPerson BillingReviewers = AdoPerson.Group("Billing", "Billing Reviewers");

    public static DateTimeOffset At(int hour, int minute) => new(2026, 11, 4, hour, minute, 0, TimeSpan.Zero);

    /// <summary>Seeds the three pull requests; the ones the tests change are returned.</summary>
    public static (FakePullRequest Pr1301, FakePullRequest Pr1402, FakePullRequest Pr1450) Seed(FakeAdo ado)
    {
        var pr1301 = ado.PullRequest(1301, "Billing", "billing-service", "Migrate the ledger tables", AdoPerson.Dario, new DateTimeOffset(2026, 11, 3, 15, 0, 0, TimeSpan.Zero), Description1301)
            .Reviewer(AdoPerson.Luca)
            .GroupReviewer(BillingReviewers, userInGroup: false);
        pr1301.SystemThread(At(8, 0), "VoteUpdate", "Luca Moretti voted 5");
        pr1301.Thread(At(8, 5), "/src/Ledger/LedgerMigration.cs", 42, status: "fixed")
            .Comment(AdoPerson.Luca, At(8, 5), "Rename tmp to subtotal.")
            .Comment(AdoPerson.Dario, At(8, 20), "Done.");
        pr1301.Thread(At(8, 10))
            .Comment(AdoPerson.Luca, At(8, 10), "The cleanup of LEDGER_OLD should not be in this PR. Can you open a work item for it after the merge?")
            .DeletedComment(AdoPerson.Luca, At(8, 11), "DELETED-COMMENT never mind, wrong thread.")
            .Comment(AdoPerson.Dario, At(8, 25), "Agreed, I will open the work item once this is merged.");
        pr1301.Thread(At(8, 30), "/src/Ledger/LedgerViews.sql", 10, 12, status: "closed")
            .Comment(AdoPerson.Anna, At(8, 30), $"@<{AdoPerson.Dario.Id.ToUpperInvariant()}> please check the rollback script. @<{StrangerId}> FYI.");
        pr1301.Thread(At(8, 35))
            .Comment(AdoPerson.Luca, At(8, 35), "DELETED-THREAD drop the views too?")
            .Delete(At(8, 36));

        var pr1402 = ado.PullRequest(1402, "Platform", "platform-docs", "ADR-021: tenant isolation", AdoPerson.Anna, new DateTimeOffset(2026, 11, 2, 10, 0, 0, TimeSpan.Zero), Description1402)
            .Reviewer(AdoPerson.Dario)
            .Reviewer(AdoPerson.Luca);
        pr1402.Thread(At(8, 40))
            .Comment(AdoPerson.Anna, At(8, 40), "Dario, can you review the isolation section by Friday?")
            .Comment(AdoPerson.Dario, At(8, 45), "Yes, I will review it on Friday.");

        var pr1450 = ado.PullRequest(1450, "Billing", "billing-service", "Pricing engine", AdoPerson.Sara, new DateTimeOffset(2026, 11, 3, 9, 0, 0, TimeSpan.Zero), "GROUP-ONLY")
            .GroupReviewer(BillingReviewers, userInGroup: true);
        pr1450.Thread(At(8, 50))
            .Comment(AdoPerson.Sara, At(8, 50), "GROUP-ONLY please review the pricing rules.");

        return (pr1301, pr1402, pr1450);
    }

    /// <summary>
    /// What happens to PR 1301 after the first read: a reply in the general thread and a new thread; the other threads do
    /// not change. Recorded as <c>threads-1301-grown.json</c>.
    /// </summary>
    public static void Grow(FakePullRequest pr1301)
    {
        pr1301.Threads.Single(t => t.Id == 130103).Comment(AdoPerson.Luca, At(9, 0), "Thanks. Add the two legacy views to that work item too.");
        pr1301.Thread(At(9, 5))
            .Comment(AdoPerson.Anna, At(9, 5), "After the merge, will someone update the runbook?")
            .Comment(AdoPerson.Dario, At(9, 10), "Yes, I will update the runbook after the merge.");
    }
}
