using Loom.Core;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Mentions;
using Loom.Core.Plans;
using Loom.Store.Sqlite;
using Loom.Testing;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// What is stored on the real SQLite engine: the mentions kept, with their status, found by
/// their source and comment; the checks of each condition and mention; a condition bound to mentions; a mention match with
/// its evidence; the match operation's calls, which serve no excerpt; every one scoped to its owner. A restart is
/// opening the same file again.
/// </summary>
public sealed class MentionStoreTests : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly OwnerId Anna = new("anna");
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);
    private static readonly SourceKey Thread = new("ado-pr:example/Billing/billing-service/1301");
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger tables").Resolved!;

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    public void Dispose() => _folder.Dispose();

    private static Mention AMention(string commentId = "130104/1", MentionStatus status = MentionStatus.Kept, string? detail = null) => new(
        MentionId.New(), Thread, commentId, "Luca Moretti", T0.AddMinutes(5), "@Dario Conti added the three files.",
        "Pull request 1301 'Migrate the ledger tables' in Billing/billing-service, author Dario Conti, the user is author", Ledger,
        T0.AddMinutes(15), status, detail);

    [Fact]
    public void Mentions_with_their_status_and_the_checks_read_back_after_a_restart_and_a_comment_is_found_by_its_source_and_id()
    {
        var kept = AMention();
        var failed = AMention("130105/2", MentionStatus.NotAnalysed, "Malformed: a quote is not in its mention");
        var step = StepId.New();
        var check = new MentionCheck(step, "Files 04, 05 and 22 are in PR 1301", kept.Id, T0.AddMinutes(15), Matched: true);
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Mentions.Insert(kept);
            tx.Mentions.Insert(failed);
            tx.Mentions.AddCheck(check);
            tx.Commit();
        }

        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            Assert.Equal([kept, failed], tx.Mentions.List());
            Assert.Equal(kept, tx.Mentions.Find(Thread, "130104/1"));
            Assert.Null(tx.Mentions.Find(Thread, "130104/9"));
            Assert.Null(tx.Mentions.Find(new SourceKey("ado-pr:example/Billing/billing-service/1402"), "130104/1"));
            Assert.Equal([check], tx.Mentions.Checks());
            tx.Mentions.Update(failed with { Status = MentionStatus.Kept, Detail = null });
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal(failed with { Status = MentionStatus.Kept, Detail = null }, read.Mentions.Get(failed.Id));
    }

    [Fact]
    public void A_condition_bound_to_mentions_and_a_mention_match_with_its_evidence_read_back_equal_after_a_restart()
    {
        var step = new Step(
            StepId.New(), StepAction.ReviewPullRequest, "Review the migration files", [],
            [new TimeTrigger(T0.AddDays(2)) { Condition = "Files 04, 05 and 22 are in PR 1301" }, new UserAssertedTrigger("Files 04, 05 and 22 are in PR 1301") { Mentions = true }],
            StepState.Pending);
        var excerpt = new Excerpt(
            ExcerptId.New(), new SourceKey("pasted:0123456789abcdef"), SourceKind.PastedText, T0, "Text pasted by the user", "Review the files once they are in.",
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", ExcerptStatus.Analysed, null, T0, null);
        var plan = new Plan(PlanId.New(), PlanStatus.Confirmed, excerpt.Id, excerpt.Source, T0, T0, [step], [], "prompt-v1", false, T0);
        var first = AMention();
        var second = AMention("130104/2");
        var match = new Decision(
            DecisionId.New(), DecisionKind.MentionMatch, plan.Id, [step.Id], step.Triggers[1],
            [new DecisionOption(step.Id, DecisionOptionKind.Yes), new DecisionOption(step.Id, DecisionOptionKind.No)],
            DecisionDisposition.Open, T0.AddMinutes(15), null, null, null, [],
            Evidence:
            [
                new MentionEvidence(first.Id, "added the three files", "Luca Moretti", "PR 1301 \"Migrate the ledger tables\"", first.WrittenAt),
                new MentionEvidence(second.Id, "all three are in", "Anna Ferri", "PR 1301 \"Migrate the ledger tables\"", second.WrittenAt),
            ]);
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Excerpts.Insert(excerpt);
            tx.Plans.Insert(plan, new PlanEvent(plan.Id, T0, PlanEventKind.Confirmed, null, null));
            tx.Mentions.Insert(first);
            tx.Mentions.Insert(second);
            tx.Decisions.Insert(match);
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal(plan, read.Plans.Get(plan.Id));
        Assert.True(Assert.IsType<UserAssertedTrigger>(read.Plans.Get(plan.Id)!.Steps[0].Triggers[1]).Mentions);
        var back = read.Decisions.Get(match.Id)!;
        Assert.Equal(match.Evidence, back.Evidence);
        Assert.Equal(
            (DecisionKind.MentionMatch, match.Trigger, DecisionDisposition.Open),
            (back.Kind, back.Trigger, back.Disposition));
        Assert.Equal(match.Options, back.Options);
    }

    [Fact]
    public void A_call_of_the_match_operation_serving_no_excerpt_reads_back_by_its_operation_and_counts_in_the_totals()
    {
        var ok = new ProviderCallRecord(null, T0, LlmOperation.MatchMentions,
            new ProviderCall("Foundry", ProviderBilling.PerToken, ExtractionStatus.Ok, "gpt-6.1-terra", 400, 100, null, 30, null));
        var malformed = ok with { At = T0.AddMinutes(15), Call = ok.Call with { Outcome = ExtractionStatus.Malformed } };
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.ProviderCalls.Add(ok);
            tx.ProviderCalls.Add(malformed);
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal([ok, malformed], read.ProviderCalls.Of(LlmOperation.MatchMentions));
        Assert.Empty(read.ProviderCalls.Of(LlmOperation.Extract));
        var totals = Assert.Single(read.ProviderCalls.TotalsSince(T0.AddDays(-7)));
        Assert.Equal(("Foundry", 2, 800L, 60L), (totals.Provider, totals.Calls, totals.InputTokens, totals.OutputTokens));
    }

    [Fact]
    public void One_owner_reads_none_of_another_owners_mentions_checks_or_match_calls()
    {
        var mention = AMention();
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Mentions.Insert(mention);
            tx.Mentions.AddCheck(new MentionCheck(StepId.New(), "Files 04, 05 and 22 are in PR 1301", mention.Id, T0, Matched: false));
            tx.ProviderCalls.Add(new ProviderCallRecord(null, T0, LlmOperation.MatchMentions,
                new ProviderCall("Foundry", ProviderBilling.PerToken, ExtractionStatus.Ok, "gpt-6.1-terra", 1, null, null, 1, null)));
            tx.Commit();
        }

        using var other = SqliteStore.Open(DbPath).ForOwner(Anna);
        using var read = other.Begin();
        Assert.Empty(read.Mentions.List());
        Assert.Empty(read.Mentions.Checks());
        Assert.Null(read.Mentions.Get(mention.Id));
        Assert.Null(read.Mentions.Find(Thread, mention.CommentId));
        Assert.Empty(read.ProviderCalls.Of(LlmOperation.MatchMentions));

        // The same comment reported to another owner is that owner's own mention.
        var hers = AMention() with { Id = MentionId.New() };
        read.Mentions.Insert(hers);
        Assert.Equal(hers, read.Mentions.Find(Thread, mention.CommentId));
    }
}
