using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Mentions;
using Loom.Core.Plans;
using Loom.Testing;

namespace Loom.Core.Tests.Mentions;

/// <summary>
/// Which conditions bound to mentions a call sends:
/// none of a step whose owner is not stated, none
/// of a plan confirmed in shadow mode, since neither is evaluated yet; a match on a condition and a mention already checked
/// together, brought back into a call by another condition whose plan's source came before the mention, is dropped; and a
/// retry of mentions not analysed that no condition is left to check keeps them again without a call.
/// </summary>
public sealed class MentionScopeTests : IDisposable
{
    private const string Files = "Files 04, 05 and 22 are in PR 1301";
    private const string Review = "Review the migration files";
    private const string Adr = "The ADR is approved";
    private const string Added = "@Dario Conti added the three files, 04, 05 and 22.";
    private const string Context = "Pull request 1301 'Migrate the ledger tables' in Billing/billing-service, author Dario Conti, the user is author";

    private static readonly SourceKey Thread = new("ado-pr:example/Billing/billing-service/1301");
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger tables").Resolved!;

    private readonly ScriptedFeed _feed = new("ado-prs");
    private readonly CoreHarness _h;
    private int _reads;
    private int _comments;

    public MentionScopeTests()
    {
        _h = new CoreHarness(feed: _feed);
        _h.Extraction.AlwaysYields(Extracted.Nothing());
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private ReportedMention Mention(string text, int minutesAfter = 5) =>
        new($"130104/{++_comments}", "Luca Moretti", _h.Time.GetUtcNow().AddMinutes(minutesAfter), text);

    private async Task PollWithAsync(params ReportedMention[] mentions)
    {
        _reads++;
        var at = _h.Time.GetUtcNow().AddMinutes(15);
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(
            Thread,
            new Watermark($"w{_reads}"),
            new SourceExcerpt(SourceKind.PrReview, at, Context, $"Thread on the pull request, read {_reads}", Item: Ledger, Mentions: mentions))));
        await _h.PollAtAsync(at);
    }

    private Task PollAsync() => _h.PollAtAsync(_h.Time.GetUtcNow().AddMinutes(15));

    private Task<Plan> ConfirmBoundAsync(Plan candidate, string condition) =>
        _h.App.ConfirmCandidateAsync(
            candidate.Id, new CandidateEdit([], [], [new ConditionBinding(candidate.Steps[0].Id, condition, Mentions: true)]), Ct);

    [Fact]
    public async Task A_step_whose_owner_is_not_stated_sends_no_condition_until_the_user_says_it_is_theirs()
    {
        var candidate = await _h.CandidateAsync(Extracted.OnConditions(Review, Files) with { OwnerStated = false });
        var plan = await ConfirmBoundAsync(candidate, Files);
        Assert.True(plan.Steps[0].OwnerNotStated);
        Assert.True(Assert.IsType<UserAssertedTrigger>(Assert.Single(plan.Steps[0].Triggers)).Mentions);

        await PollWithAsync(Mention(Added));
        Assert.Empty(_h.MentionMatch.Requests);

        var whose = Assert.Single(await _h.DecisionsAboutAsync(plan.Steps[0].Id), d => d.Kind == DecisionKind.OwnerNotStated);
        await _h.App.AnswerDecisionAsync(whose.Id, [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.Mine)], Ct);
        await PollAsync();

        var request = Assert.Single(_h.MentionMatch.Requests);
        Assert.Equal(Files, Assert.Single(request.Conditions).Text);
        Assert.Equal(Added, Assert.Single(request.Mentions).Text);
    }

    [Fact]
    public async Task A_plan_confirmed_in_shadow_mode_sends_no_condition_until_the_user_confirms_it_again()
    {
        var candidate = await _h.CandidateAsync(Extracted.OnConditions(Review, Files));
        var shadow = candidate with
        {
            Status = PlanStatus.Confirmed,
            ConfirmedInShadowMode = true,
            Steps = [candidate.Steps[0] with { Triggers = [new UserAssertedTrigger(Files) { Mentions = true }] }],
        };
        using (var store = _h.Store.ForOwner(_h.Owner))
        using (var tx = store.Begin())
        {
            tx.Plans.Update(shadow, new PlanEvent(candidate.Id, _h.Time.GetUtcNow(), PlanEventKind.Confirmed, null, null));
            tx.Commit();
        }

        await PollWithAsync(Mention(Added));
        Assert.Empty(_h.MentionMatch.Requests);

        await _h.App.ConfirmCandidateAsync(shadow.Id, null, Ct);
        await PollAsync();

        var request = Assert.Single(_h.MentionMatch.Requests);
        Assert.Equal(Files, Assert.Single(request.Conditions).Text);
        Assert.Equal(Added, Assert.Single(request.Mentions).Text);
    }

    [Fact]
    public async Task A_match_on_a_condition_and_a_mention_checked_together_before_is_dropped_when_another_condition_brings_the_mention_back()
    {
        // Both plans' sources come before the first mention; only the first condition is bound when it is read, and it does
        // not match. The second condition, bound later, is checked against that mention in the next call, where the first
        // condition is also sent for the new mention: the operation's match of the first pair is dropped.
        var files = await _h.CandidateAsync(Extracted.OnConditions(Review, Files));
        var adr = await _h.CandidateAsync(Extracted.OnConditions("Start the tenant migration", Adr));
        await ConfirmBoundAsync(files, Files);
        await PollWithAsync(Mention(Added));
        await ConfirmBoundAsync(adr, Adr);
        _h.MentionMatch.Pairs(Files, "added the three files").Pairs(Adr, "added the three files");

        await PollWithAsync(Mention("@Dario Conti see my last comment."));

        var request = _h.MentionMatch.Requests[1];
        Assert.Equal((2, 2), (request.Conditions.Count, request.Mentions.Count));
        var match = Assert.Single(await _h.App.ListDecisionsAsync(Ct), d => d.Kind == DecisionKind.MentionMatch);
        Assert.Equal(adr.Steps[0].Id, match.Steps.Single());
        var checks = (await _h.App.ListMentionsAsync(Ct)).Checks;
        Assert.Equal(
            [(Files, false), (Files, false), (Adr, true), (Adr, false)],
            checks.Select(c => (c.Condition, c.Matched)));
    }

    [Fact]
    public async Task A_retry_with_no_condition_left_to_check_the_mentions_not_analysed_keeps_them_again_without_a_call()
    {
        var candidate = await _h.CandidateAsync(Extracted.OnConditions(Review, Files));
        var plan = await ConfirmBoundAsync(candidate, Files);
        _h.MentionMatch.Fails(ExtractionStatus.Refused);
        await PollWithAsync(Mention(Added));
        var asked = Assert.Single(await _h.DecisionsAboutAsync(plan.Steps[0].Id), d => d.Kind == DecisionKind.ConditionHappened);
        await _h.App.AnswerDecisionAsync(asked.Id, [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.ItHappened)], Ct);

        var retried = await _h.App.RetryMentionsAsync(Ct);

        Assert.Equal([(MentionStatus.Kept, (string?)null)], retried.Select(m => (m.Status, m.Detail)));
        Assert.Single(_h.MentionMatch.Requests);
        Assert.Equal(0, (await _h.App.GetStatusAsync(Ct)).MentionsNotAnalysed);
    }
}
