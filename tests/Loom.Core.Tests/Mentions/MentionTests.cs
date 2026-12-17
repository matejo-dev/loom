using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Mentions;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Mentions;

/// <summary>
/// A condition bound to mentions stays asserted by the user;
/// every mention a PR feed reports is kept, at no cost; a condition bound to mentions is checked against the mentions
/// written after its plan's source, each condition and mention once, in one call per poll that covers everything left to
/// check; the outcomes are those tested below; a match opens one <c>mention_match</c> decision per condition, a flyout, answered
/// yes (the condition latches), no (never proposed again) or later. The PR feed is scripted: it reports with each text
/// the comments that mention the user, as the real feeds do (their contract tests). The match operation is stubbed at
/// the level of its meaning: its id and quote checks are the operation's, tested in its contract tests.
/// </summary>
public sealed class MentionTests : IDisposable
{
    private const string Files = "Files 04, 05 and 22 are in PR 1301";
    private const string Review = "Review the migration files";
    private const string Added = "@Dario Conti added the three files, 04, 05 and 22.";
    private const string Quote = "added the three files";
    private const string LedgerSource = "PR 1301 \"Migrate the ledger tables\"";
    private const string Context = "Pull request 1301 'Migrate the ledger tables' in Billing/billing-service, author Dario Conti, the user is author";

    private static readonly SourceKey Thread = new("ado-pr:example/Billing/billing-service/1301");
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger tables").Resolved!;

    private readonly ScriptedFeed _feed = new("ado-prs");
    private readonly CoreHarness _h;
    private int _reads;
    private int _comments;

    public MentionTests()
    {
        _h = new CoreHarness(feed: _feed);
        _h.Extraction.AlwaysYields(Extracted.Nothing());
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    /// <summary>A pasted plan whose one step waits on <paramref name="condition"/>, confirmed with it bound to mentions.</summary>
    private async Task<Plan> BoundAsync(string condition = Files, string description = Review, DateTimeOffset? at = null)
    {
        var candidate = await _h.CandidateAsync(Extracted.OnConditions(description, condition));
        return await _h.App.ConfirmCandidateAsync(
            candidate.Id, new CandidateEdit([], [], [new ConditionBinding(candidate.Steps[0].Id, condition, At: at, Mentions: true)]), Ct);
    }

    /// <summary>A comment on PR 1301 that mentions the user, written <paramref name="minutesAfter"/> minutes after now.</summary>
    private ReportedMention Mention(string text, int minutesAfter = 5, string author = "Luca Moretti") =>
        new($"130104/{++_comments}", author, _h.Time.GetUtcNow().AddMinutes(minutesAfter), text);

    /// <summary>One poll, fifteen minutes on, in which PR 1301's thread has a new text reporting <paramref name="mentions"/>.</summary>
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

    /// <summary>One poll, fifteen minutes on, with nothing new in any source.</summary>
    private Task PollAsync() => _h.PollAtAsync(_h.Time.GetUtcNow().AddMinutes(15));

    private async Task<List<Decision>> MatchesAsync() =>
        [.. (await _h.App.ListDecisionsAsync(Ct)).Where(d => d.Kind == DecisionKind.MentionMatch)];

    private async Task<Decision> AskedAsync(StepId step) =>
        Assert.Single(await _h.DecisionsAboutAsync(step), d => d.Kind == DecisionKind.ConditionHappened);

    private Task<Decision> AnswerAsync(Decision decision, DecisionOptionKind option) =>
        _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(decision.Steps.Single(), option)], Ct);

    private static UserAssertedTrigger Condition(Step step, string text = Files) =>
        Assert.Single(step.Triggers.OfType<UserAssertedTrigger>(), t => t.Text == text);

    // ---- Binding ----

    [Fact]
    public async Task A_condition_bound_to_mentions_at_confirmation_stays_asserted_by_the_user_and_watches_mentions()
    {
        var plan = await BoundAsync();

        var step = Assert.Single(plan.Steps);
        var trigger = Assert.IsType<UserAssertedTrigger>(Assert.Single(step.Triggers));
        Assert.Equal((Files, true, (DateTimeOffset?)null), (trigger.Text, trigger.Mentions, trigger.LatchedAt));
        Assert.Equal(StepState.Pending, step.State);
        Assert.False(plan.Edited);
    }

    [Fact]
    public async Task Bind_condition_binds_a_confirmed_steps_condition_to_mentions_and_binding_it_with_nothing_makes_it_i_will_tell_you_again()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnConditions(Review, Files));
        var step = plan.Steps[0].Id;
        Assert.False(Condition(plan.Steps[0]).Mentions);

        var bound = await _h.App.BindConditionAsync(new ConditionBinding(step, Files, Mentions: true), Ct);

        Assert.True(Condition(bound.Steps[0]).Mentions);
        var back = await _h.App.BindConditionAsync(new ConditionBinding(step, Files), Ct);
        Assert.False(Condition(back.Steps[0]).Mentions);
        Assert.Equal(StepState.Pending, back.Steps[0].State);
    }

    [Fact]
    public async Task Mentions_and_a_date_bound_together_are_two_triggers_and_the_step_is_due_only_when_both_hold()
    {
        var friday = CoreHarness.StartOfDay(new DateOnly(2026, 11, 6));
        var plan = await BoundAsync(at: friday);
        var step = plan.Steps[0];
        Assert.Collection(
            step.Triggers,
            t => Assert.Equal((friday, Files), (Assert.IsType<TimeTrigger>(t).At, t.Condition)),
            t => Assert.True(Assert.IsType<UserAssertedTrigger>(t).Mentions));
        _h.MentionMatch.Pairs(Files, "added the three files");

        await PollWithAsync(Mention(Added));
        await AnswerAsync(Assert.Single(await MatchesAsync()), DecisionOptionKind.Yes);

        Assert.Equal(StepState.Pending, (await _h.StepAsync(plan.Id, step.Id)).State);
        await _h.PollAtAsync(friday);
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, step.Id)).State);
    }

    [Fact]
    public async Task It_happened_still_latches_a_condition_bound_to_mentions_by_hand_and_withdraws_its_mention_match()
    {
        var plan = await BoundAsync();
        var step = plan.Steps[0].Id;
        Assert.True(Condition(plan.Steps[0]).Mentions);
        var question = await AskedAsync(step);
        _h.MentionMatch.Pairs(Files, "added the three files");
        await PollWithAsync(Mention(Added));
        Assert.Single(await MatchesAsync());

        await AnswerAsync(question, DecisionOptionKind.ItHappened);

        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, step)).State);
        Assert.Empty(await MatchesAsync());
    }

    // ---- Kept ----

    [Fact]
    public async Task Every_mention_a_feed_reports_is_kept_with_what_it_says_and_nothing_is_called_when_no_condition_is_bound_to_mentions()
    {
        // A condition the user will tell about is not bound to mentions: no mention is checked against it.
        await _h.ConfirmedAsync(Extracted.OnConditions(Review, Files));
        var mention = Mention(Added);

        await PollWithAsync(mention);

        var kept = Assert.Single((await _h.App.ListMentionsAsync(Ct)).Mentions);
        Assert.Equal(
            (Thread, mention.CommentId, "Luca Moretti", mention.WrittenAt, Added, Context, (ResolvedReference?)Ledger, MentionStatus.Kept, (string?)null),
            (kept.Source, kept.CommentId, kept.Author, kept.WrittenAt, kept.Text, kept.Context, kept.Item, kept.Status, kept.Detail));
        Assert.Equal(_h.Time.GetUtcNow(), kept.KeptAt);
        Assert.Empty(_h.MentionMatch.Requests);
        Assert.Empty((await _h.App.ListMentionsAsync(Ct)).ProviderCalls);
    }

    [Fact]
    public async Task A_comment_reported_again_is_kept_once_and_the_mentions_kept_survive_a_restart()
    {
        var mention = Mention(Added);
        await PollWithAsync(mention);

        // The same comment of the same PR, reported by a later read (a poll that read it again before its commit).
        await PollWithAsync(mention);
        _h.Restart();

        var kept = Assert.Single((await _h.App.ListMentionsAsync(Ct)).Mentions);
        Assert.Equal((mention.CommentId, Added), (kept.CommentId, kept.Text));
    }

    // ---- Checked ----

    [Fact]
    public async Task A_mention_written_after_the_plans_source_is_checked_in_one_call_with_the_condition_its_step_and_source_and_the_mention_its_author_time_and_pr()
    {
        await BoundAsync();
        var mention = Mention(Added);

        await PollWithAsync(mention);

        var request = Assert.Single(_h.MentionMatch.Requests);
        var condition = Assert.Single(request.Conditions);
        Assert.Equal((Files, Review, "Text pasted by the user"), (condition.Text, condition.Step, condition.Source));
        var sent = Assert.Single(request.Mentions);
        Assert.Equal(("Luca Moretti", mention.WrittenAt, Added, LedgerSource), (sent.Author, sent.WrittenAt, sent.Text, sent.Source));
        Assert.False(string.IsNullOrWhiteSpace(condition.Id));
        Assert.False(string.IsNullOrWhiteSpace(sent.Id));
    }

    [Fact]
    public async Task A_mention_written_before_the_plans_source_was_written_is_never_checked_against_its_condition()
    {
        var plan = await BoundAsync();
        var before = Mention("@Dario Conti the files are on their way.", minutesAfter: -60);
        var after = Mention(Added);
        Assert.True(before.WrittenAt < plan.SourceTimestamp);

        await PollWithAsync(before, after);

        var request = Assert.Single(_h.MentionMatch.Requests);
        Assert.Equal([Added], request.Mentions.Select(m => m.Text));
        Assert.Equal(2, (await _h.App.ListMentionsAsync(Ct)).Mentions.Count);
    }

    [Fact]
    public async Task A_mention_kept_between_the_source_and_the_confirmation_is_checked_at_the_first_poll_after_the_binding()
    {
        var candidate = await _h.CandidateAsync(Extracted.OnConditions(Review, Files));
        await PollWithAsync(Mention(Added));
        Assert.Empty(_h.MentionMatch.Requests);

        await _h.App.ConfirmCandidateAsync(
            candidate.Id, new CandidateEdit([], [], [new ConditionBinding(candidate.Steps[0].Id, Files, Mentions: true)]), Ct);
        await PollAsync();

        var request = Assert.Single(_h.MentionMatch.Requests);
        Assert.Equal([Files], request.Conditions.Select(c => c.Text));
        Assert.Equal([Added], request.Mentions.Select(m => m.Text));
    }

    [Fact]
    public async Task Each_condition_and_mention_are_checked_together_once_and_a_poll_with_nothing_left_to_check_makes_no_call()
    {
        var plan = await BoundAsync();
        await PollWithAsync(Mention("@Dario Conti I am still on file 04."));
        Assert.Single(_h.MentionMatch.Requests);

        await PollAsync();
        Assert.Single(_h.MentionMatch.Requests);
        await PollWithAsync(Mention("@Dario Conti file 05 is in."));

        Assert.Equal(2, _h.MentionMatch.Requests.Count);
        Assert.Equal(["@Dario Conti file 05 is in."], _h.MentionMatch.Requests[1].Mentions.Select(m => m.Text));
        var checks = (await _h.App.ListMentionsAsync(Ct)).Checks;
        Assert.Equal(
            [(plan.Steps[0].Id, Files, false), (plan.Steps[0].Id, Files, false)],
            checks.Select(c => (c.Step, c.Condition, c.Matched)));
        Assert.Equal(2, checks.Select(c => c.Mention).Distinct().Count());
    }

    [Fact]
    public async Task One_call_covers_every_condition_and_every_mention_left_to_check()
    {
        await BoundAsync();
        await BoundAsync("The ADR is approved", "Start the tenant migration");

        await PollWithAsync(Mention(Added), Mention("@Dario Conti the ADR is approved, go ahead.", author: "Anna Ferri"));

        var request = Assert.Single(_h.MentionMatch.Requests);
        Assert.Equal([Files, "The ADR is approved"], request.Conditions.Select(c => c.Text).Order(StringComparer.Ordinal));
        Assert.Equal(2, request.Mentions.Count);
        Assert.Equal(4, (await _h.App.ListMentionsAsync(Ct)).Checks.Count);
    }

    public enum Over
    {
        ItHappened,
        Done,
        Dropped,
        BoundToADate,
    }

    [Theory]
    [InlineData(Over.ItHappened)]
    [InlineData(Over.Done)]
    [InlineData(Over.Dropped)]
    [InlineData(Over.BoundToADate)]
    public async Task A_condition_that_held_or_whose_step_ended_or_that_was_bound_to_something_else_is_no_longer_checked(Over how)
    {
        var plan = await BoundAsync();
        var step = plan.Steps[0].Id;
        await PollWithAsync(Mention("@Dario Conti I am still on file 04."));
        Assert.Single(_h.MentionMatch.Requests);

        switch (how)
        {
            case Over.ItHappened:
                await AnswerAsync(await AskedAsync(step), DecisionOptionKind.ItHappened);
                break;
            case Over.Done:
                await _h.App.MarkStepDoneAsync(step, Ct);
                break;
            case Over.Dropped:
                await _h.App.DropStepAsync(step, Ct);
                break;
            case Over.BoundToADate:
                await _h.App.BindConditionAsync(new ConditionBinding(step, Files, At: CoreHarness.StartOfDay(new DateOnly(2026, 11, 20))), Ct);
                break;
        }

        await PollWithAsync(Mention(Added));

        Assert.Single(_h.MentionMatch.Requests);
        Assert.Equal(2, (await _h.App.ListMentionsAsync(Ct)).Mentions.Count);
    }

    [Fact]
    public async Task A_match_on_a_condition_and_a_mention_already_checked_together_is_dropped()
    {
        // The first condition is checked against the first mention and does not match. The second condition, bound later,
        // brings that mention back into a call, with the first condition there for the new mention: the operation's match
        // of the first pair is dropped. The second plan's source is written before the first mention, so that the mention
        // is one its condition is checked against (a condition is checked against the mentions written after its source).
        var adrCandidate = await _h.CandidateAsync(Extracted.OnConditions("Start the tenant migration", "The ADR is approved"));
        await BoundAsync();
        await PollWithAsync(Mention(Added));
        Assert.Empty(await MatchesAsync());
        var adr = await _h.App.ConfirmCandidateAsync(
            adrCandidate.Id,
            new CandidateEdit([], [], [new ConditionBinding(adrCandidate.Steps[0].Id, "The ADR is approved", Mentions: true)]),
            Ct);
        _h.MentionMatch.Pairs(Files, "added the three files").Pairs("The ADR is approved", "added the three files");

        await PollWithAsync(Mention("@Dario Conti see my last comment.", author: "Anna Ferri"));

        Assert.Equal(2, _h.MentionMatch.Requests.Count);
        var request = _h.MentionMatch.Requests[1];
        Assert.Equal(2, request.Conditions.Count);
        Assert.Equal(2, request.Mentions.Count);
        var match = Assert.Single(await MatchesAsync());
        Assert.Equal(adr.Steps[0].Id, match.Steps.Single());
    }

    // ---- The outcomes ----

    [Fact]
    public async Task A_provider_that_cannot_be_reached_changes_nothing_and_the_next_poll_checks_the_same_again()
    {
        await BoundAsync();
        _h.MentionMatch.Fails(ExtractionStatus.Unavailable).Pairs(Files, "added the three files");
        await PollWithAsync(Mention(Added));

        var after = await _h.App.ListMentionsAsync(Ct);
        Assert.Empty(after.Checks);
        Assert.Equal(MentionStatus.Kept, Assert.Single(after.Mentions).Status);
        Assert.Equal(0, (await _h.App.GetStatusAsync(Ct)).MentionsNotAnalysed);
        await PollAsync();

        Assert.Equal(2, _h.MentionMatch.Requests.Count);
        Assert.Equal(_h.MentionMatch.Requests[0].Mentions.Select(m => m.Text), _h.MentionMatch.Requests[1].Mentions.Select(m => m.Text));
        Assert.Single(await MatchesAsync());
    }

    [Fact]
    public async Task Polls_with_the_match_unable_to_reach_the_provider_count_as_the_providers_failures_and_raise_its_notice()
    {
        await BoundAsync();
        _h.MentionMatch.Fails(ExtractionStatus.Unavailable).Fails(ExtractionStatus.Unavailable).Fails(ExtractionStatus.Unavailable);
        await PollWithAsync(Mention(Added));
        await PollAsync();
        Assert.DoesNotContain(await _h.App.ListDecisionsAsync(Ct), d => d.Kind == DecisionKind.ProviderUnavailable);

        await PollAsync();

        Assert.Single(await _h.App.ListDecisionsAsync(Ct), d => d.Kind == DecisionKind.ProviderUnavailable);
        await PollAsync();
        Assert.DoesNotContain(await _h.App.ListDecisionsAsync(Ct), d => d.Kind == DecisionKind.ProviderUnavailable);
    }

    [Theory]
    [InlineData(ExtractionStatus.Truncated)]
    [InlineData(ExtractionStatus.Refused)]
    [InlineData(ExtractionStatus.Malformed)]
    public async Task Bad_output_after_the_retries_leaves_the_mentions_not_analysed_counted_by_get_status_and_no_poll_sends_them_again(ExtractionStatus bad)
    {
        await BoundAsync();
        _h.MentionMatch.Fails(bad);

        await PollWithAsync(Mention(Added));

        var mention = Assert.Single((await _h.App.ListMentionsAsync(Ct)).Mentions);
        Assert.Equal(MentionStatus.NotAnalysed, mention.Status);
        Assert.Contains(bad.ToString(), mention.Detail, StringComparison.Ordinal);
        Assert.Equal(1, (await _h.App.GetStatusAsync(Ct)).MentionsNotAnalysed);
        Assert.Empty((await _h.App.ListMentionsAsync(Ct)).Checks);
        await PollAsync();
        Assert.Single(_h.MentionMatch.Requests);
    }

    [Fact]
    public async Task Retry_mentions_checks_the_mentions_not_analysed_at_once_in_one_call()
    {
        var plan = await BoundAsync();
        _h.MentionMatch.Fails(ExtractionStatus.Malformed);
        await PollWithAsync(Mention(Added));
        _h.MentionMatch.Pairs(Files, "added the three files");

        var retried = await _h.App.RetryMentionsAsync(Ct);

        Assert.Equal([MentionStatus.Kept], retried.Select(m => m.Status));
        Assert.Equal(2, _h.MentionMatch.Requests.Count);
        Assert.Equal(plan.Steps[0].Id, Assert.Single(await MatchesAsync()).Steps.Single());
        Assert.Equal(0, (await _h.App.GetStatusAsync(Ct)).MentionsNotAnalysed);
    }

    [Fact]
    public async Task Retry_mentions_with_no_mention_not_analysed_is_refused_and_calls_nothing()
    {
        await BoundAsync();
        await PollWithAsync(Mention(Added));

        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.RetryMentionsAsync(Ct));

        Assert.Single(_h.MentionMatch.Requests);
    }

    [Fact]
    public async Task Every_call_of_the_match_operation_is_recorded_as_match_mentions_whatever_its_outcome()
    {
        await BoundAsync();
        await PollWithAsync(Mention("@Dario Conti I am still on file 04."));
        _h.MentionMatch.Fails(ExtractionStatus.Malformed);
        await PollWithAsync(Mention("@Dario Conti file 05 is in."));
        _h.MentionMatch.Fails(ExtractionStatus.Unavailable);
        await PollWithAsync(Mention(Added));

        var calls = (await _h.App.ListMentionsAsync(Ct)).ProviderCalls;

        Assert.Equal(
            [ExtractionStatus.Ok, ExtractionStatus.Malformed, ExtractionStatus.Malformed, ExtractionStatus.Malformed, ExtractionStatus.Unavailable],
            calls.Select(c => c.Call.Outcome));
        Assert.All(calls, c => Assert.Equal((LlmOperation.MatchMentions, (ExcerptId?)null), (c.Operation, c.Excerpt)));
        var totals = Assert.Single((await _h.App.GetStatusAsync(Ct)).ProviderCalls.Last7Days, t => t.Provider == StubExtraction.Provider);

        // The pasted text and every text the feed reported were also analysed, one extraction call each.
        Assert.Equal(5 + 4, totals.Calls);
    }

    // ---- The decision ----

    [Fact]
    public async Task A_match_opens_one_mention_match_flyout_that_quotes_the_evidence_and_meets_nothing_without_the_users_yes()
    {
        var plan = await BoundAsync();
        var step = plan.Steps[0];
        var mention = Mention(Added);
        _h.MentionMatch.Pairs(Files, "added the three files");

        await PollWithAsync(mention);

        var match = Assert.Single(await MatchesAsync());
        Assert.Equal((plan.Id, step.Id, DecisionDisposition.Open), (match.Plan, match.Steps.Single(), match.Disposition));
        var trigger = Assert.IsType<UserAssertedTrigger>(match.Trigger);
        Assert.Equal((Files, true), (trigger.Text, trigger.Mentions));
        Assert.Equal(
            [new DecisionOption(step.Id, DecisionOptionKind.Yes), new DecisionOption(step.Id, DecisionOptionKind.No)],
            match.Options);
        var kept = Assert.Single((await _h.App.ListMentionsAsync(Ct)).Mentions);
        var evidence = Assert.Single(match.Evidence ?? []);
        Assert.Equal(new MentionEvidence(kept.Id, Quote, "Luca Moretti", LedgerSource, mention.WrittenAt), evidence);
        Assert.True(Assert.Single((await _h.App.ListMentionsAsync(Ct)).Checks).Matched);

        var after = await _h.StepAsync(plan.Id, step.Id);
        Assert.Equal(StepState.Pending, after.State);
        Assert.Null(Condition(after).LatchedAt);

        var shown = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions, d => d.Id == match.Id);
        Assert.Equal(DecisionKind.MentionMatch, shown.Kind);
        Assert.Equal($"This looks like '{Files}' happened: '{Quote}' (Luca Moretti, {LedgerSource}). Is it?", shown.Title);
        Assert.Contains(Quote, shown.DeepDive, StringComparison.Ordinal);
        Assert.Equal([("Yes", true), ("No", true)], Assert.Single(shown.Steps).Options.Select(o => (o.Label, o.Available)));
    }

    [Fact]
    public async Task A_matchs_card_names_its_plans_source_on_one_line_and_keeps_behind_details_only_the_evidence()
    {
        await BoundAsync();
        _h.MentionMatch.Pairs(Files, "added the three files");

        await PollWithAsync(Mention(Added));

        // The plan's source, pasted text, is the line under the title; "Details" holds what does not
        // fit it, the mention's evidence, and no longer the source.
        var shown = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions, d => d.Kind == DecisionKind.MentionMatch);
        Assert.Equal("pasted text, Wed 4 Nov, 10:30", shown.SourceLine);
        Assert.Contains(Quote, shown.DeepDive, StringComparison.Ordinal);
        Assert.Contains("Luca Moretti", shown.DeepDive, StringComparison.Ordinal);
        Assert.DoesNotContain("Text pasted by the user", shown.DeepDive, StringComparison.Ordinal);
        Assert.DoesNotContain("pasted text", shown.DeepDive, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Yes_latches_the_condition_and_the_step_becomes_due_in_the_same_command()
    {
        var plan = await BoundAsync();
        var step = plan.Steps[0].Id;
        var question = await AskedAsync(step);
        _h.MentionMatch.Pairs(Files, "added the three files");
        await PollWithAsync(Mention(Added));

        var answered = await AnswerAsync(Assert.Single(await MatchesAsync()), DecisionOptionKind.Yes);

        Assert.Equal(DecisionDisposition.Answered, answered.Disposition);
        var after = await _h.StepAsync(plan.Id, step);
        Assert.Equal(StepState.Due, after.State);
        Assert.Equal(_h.Time.GetUtcNow(), Condition(after).LatchedAt);
        var due = Assert.Single(await _h.DecisionsAboutAsync(step), d => d.Kind == DecisionKind.StepsDue);
        Assert.Equal(DecisionDisposition.Open, due.Disposition);
        Assert.DoesNotContain(await _h.App.ListDecisionsAsync(Ct), d => d.Id == question.Id);
    }

    [Fact]
    public async Task No_declines_the_match_and_its_mention_is_never_proposed_again_for_that_condition()
    {
        var plan = await BoundAsync();
        var step = plan.Steps[0].Id;
        _h.MentionMatch.Pairs(Files, "added the three files");
        await PollWithAsync(Mention(Added));

        await AnswerAsync(Assert.Single(await MatchesAsync()), DecisionOptionKind.No);

        var after = await _h.StepAsync(plan.Id, step);
        Assert.Equal(StepState.Pending, after.State);
        Assert.True(Condition(after).Mentions);
        await PollWithAsync(Mention("@Dario Conti file 05 is in."));
        Assert.Equal(["@Dario Conti file 05 is in."], _h.MentionMatch.Requests[1].Mentions.Select(m => m.Text));
        Assert.Empty(await MatchesAsync());

        // Other evidence is proposed as usual.
        await PollWithAsync(Mention("@Dario Conti I have now added the three files you asked for."));
        Assert.Single(await MatchesAsync());
    }

    [Fact]
    public async Task Later_defers_the_match_to_the_digest_and_it_stays_answerable()
    {
        var plan = await BoundAsync();
        _h.MentionMatch.Pairs(Files, "added the three files");
        await PollWithAsync(Mention(Added));
        var match = Assert.Single(await MatchesAsync());

        var deferred = await _h.App.DeferDecisionAsync(match.Id, Ct);

        Assert.Equal(DecisionDisposition.Deferred, deferred.Disposition);
        _h.Time.SetUtcNow(CoreHarness.StartOfDay(new DateOnly(2026, 11, 5)));
        var digest = Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);
        Assert.Contains(digest.Decisions, d => d.Id == match.Id && d.Kind == DecisionKind.MentionMatch);
        await AnswerAsync(match, DecisionOptionKind.Yes);
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, plan.Steps[0].Id)).State);
    }

    [Fact]
    public async Task A_second_match_before_the_answer_adds_its_evidence_to_the_same_decision_and_no_covers_both()
    {
        var plan = await BoundAsync();
        _h.MentionMatch.Pairs(Files, "added the three files").Pairs(Files, "all three are in", "all three are in");
        await PollWithAsync(Mention(Added));
        var first = Assert.Single(await MatchesAsync());

        await PollWithAsync(Mention("@Dario Conti all three are in now.", author: "Anna Ferri"));

        var match = Assert.Single(await MatchesAsync());
        Assert.Equal(first.Id, match.Id);
        Assert.Equal([(Quote, "Luca Moretti"), ("all three are in", "Anna Ferri")], (match.Evidence ?? []).Select(e => (e.Quote, e.Author)));
        var shown = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions, d => d.Id == match.Id);
        Assert.Contains("all three are in", shown.DeepDive, StringComparison.Ordinal);
        await AnswerAsync(match, DecisionOptionKind.No);
        await PollAsync();
        Assert.Empty(await MatchesAsync());
        Assert.Equal(StepState.Pending, (await _h.StepAsync(plan.Id, plan.Steps[0].Id)).State);
    }

    [Fact]
    public async Task A_match_on_a_condition_whose_match_was_deferred_adds_its_evidence_and_leaves_it_deferred()
    {
        await BoundAsync();
        _h.MentionMatch.Pairs(Files, "added the three files").Pairs(Files, "all three are in");
        await PollWithAsync(Mention(Added));
        var first = await _h.App.DeferDecisionAsync(Assert.Single(await MatchesAsync()).Id, Ct);

        await PollWithAsync(Mention("@Dario Conti all three are in now."));

        var match = Assert.Single(await MatchesAsync());
        Assert.Equal((first.Id, DecisionDisposition.Deferred, first.DeferredAt), (match.Id, match.Disposition, match.DeferredAt));
        Assert.Equal(2, (match.Evidence ?? []).Count);
    }

    [Theory]
    [InlineData(Over.Done)]
    [InlineData(Over.Dropped)]
    [InlineData(Over.BoundToADate)]
    public async Task A_step_done_or_dropped_or_its_condition_bound_to_something_else_withdraws_its_mention_match(Over how)
    {
        var plan = await BoundAsync();
        var step = plan.Steps[0].Id;
        _h.MentionMatch.Pairs(Files, "added the three files");
        await PollWithAsync(Mention(Added));
        var match = Assert.Single(await MatchesAsync());

        switch (how)
        {
            case Over.Done:
                await _h.App.MarkStepDoneAsync(step, Ct);
                break;
            case Over.Dropped:
                await _h.App.DropStepAsync(step, Ct);
                break;
            default:
                await _h.App.BindConditionAsync(new ConditionBinding(step, Files, At: CoreHarness.StartOfDay(new DateOnly(2026, 11, 20))), Ct);
                break;
        }

        Assert.Empty(await MatchesAsync());
        await Assert.ThrowsAsync<LoomCommandException>(() => AnswerAsync(match, DecisionOptionKind.Yes));
    }

    [Fact]
    public async Task One_mention_that_says_two_conditions_happened_opens_one_decision_per_condition()
    {
        var files = await BoundAsync();
        var adr = await BoundAsync("The ADR is approved", "Start the tenant migration");
        _h.MentionMatch.Pairs(Files, "added the three files").Pairs("The ADR is approved", "the ADR is approved");

        await PollWithAsync(Mention("@Dario Conti added the three files, and the ADR is approved."));

        var matches = await MatchesAsync();
        Assert.Equal(2, matches.Count);
        Assert.Equal(
            new HashSet<StepId> { files.Steps[0].Id, adr.Steps[0].Id },
            matches.Select(m => m.Steps.Single()).ToHashSet());
        Assert.Single(_h.MentionMatch.Requests);
    }

    [Fact]
    public async Task A_mention_match_with_its_evidence_and_the_binding_survive_a_restart()
    {
        var plan = await BoundAsync();
        _h.MentionMatch.Pairs(Files, "added the three files");
        await PollWithAsync(Mention(Added));
        var match = Assert.Single(await MatchesAsync());

        _h.Restart();

        var again = Assert.Single(await MatchesAsync());
        Assert.Equal((match.Id, match.Evidence!.Single()), (again.Id, again.Evidence!.Single()));
        Assert.True(Condition(await _h.StepAsync(plan.Id, plan.Steps[0].Id)).Mentions);
        await PollAsync();
        Assert.Single(_h.MentionMatch.Requests);
    }
}
