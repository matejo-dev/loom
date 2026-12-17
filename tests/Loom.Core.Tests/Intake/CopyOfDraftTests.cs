using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Intake;

/// <summary>
/// When the user writes on
/// a PR a copy of a message a <c>send_message</c> step was to send, and that step's plan references the PR, loom asks "mark
/// this step done?" and never marks it done by itself. The copy is told by at least two lines of one of the user's
/// comments, each at least 40 characters normalised, found in the text the step was extracted from (the session that
/// drafted the message). Deterministic, no LLM. The PR feed is scripted: it reports the PR each text is on and the
/// comments the user wrote in it, as the real feeds do (their contract tests).
/// </summary>
public sealed class CopyOfDraftTests : IDisposable
{
    private const string Post = "Post the reply to Luca on PR 1301";

    private const string Line1 = "Thanks Luca, the cleanup of LEDGER_OLD moves to a separate work item.";
    private const string Line2 = "I will open it as soon as the migration is merged and link it here.";
    private const string Line3 = "The two legacy views go into the same work item.";

    /// <summary>The session that drafted the message, as a pasted text: the draft is quoted, as the assistant wrote it.</summary>
    private const string Draft =
        "USER: Draft the reply to Luca on PR 1301.\n"
        + "ASSISTANT: Here is the reply:\n"
        + "> " + Line1 + "\n"
        + "> " + Line2 + "\n"
        + "> " + Line3 + "\n"
        + "USER: Good, I will post it.";

    private static readonly SourceKey Thread = new("ado-pr:example/Billing/billing-service/1301");
    private static readonly ResolvedReference Ledger = Resolved.Pr(1301, "Migrate the ledger").Resolved!;
    private static readonly ResolvedReference Adr = Resolved.Pr(1402, "ADR-021: tenant isolation").Resolved!;

    private readonly ScriptedFeed _feed = new("ado-prs");
    private readonly FakeWorkTracker _tracker = new();
    private readonly CoreHarness _h;
    private int _reads;

    public CopyOfDraftTests()
    {
        _h = new CoreHarness(feed: _feed, workTracker: _tracker);
        _tracker.Claims("PR 1301", "pr 1301").Finds("pr 1301", Ledger);
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static ExtractedStep PostReply(ExtractedAction action = ExtractedAction.SendMessage) =>
        new(action, ExtractedTrigger.Manual, [], ["PR 1301"], null, Post);

    /// <summary>The session's plan, confirmed: its first step is the message to send.</summary>
    private async Task<Plan> DraftedAsync(string draft = Draft, params ExtractedStep[] steps)
    {
        _h.Extraction.Yields(Extracted.Plan(steps.Length > 0 ? steps : [PostReply()]));
        var pasted = await _h.App.AddSourceTextAsync(draft, Ct);
        return await _h.App.ConfirmCandidateAsync(Assert.IsType<PlanId>(pasted.Candidate), null, Ct);
    }

    /// <summary>
    /// One poll in which the PR thread has a new text holding <paramref name="comment"/>, written by the user unless
    /// <paramref name="byUser"/> is false, on <paramref name="pr"/>; the extraction reads it as <paramref name="result"/>.
    /// </summary>
    private async Task ReadCopyAsync(string comment, bool byUser = true, ResolvedReference? pr = null, ExtractionResult? result = null)
    {
        _reads++;
        var author = byUser ? "Dario Conti" : "Luca Moretti";
        var text = $"Thread on the pull request (status: Active)\n[2026-11-04 10:4{_reads} +01:00] {author}: {comment}";
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(
            Thread,
            new Watermark($"w{_reads}"),
            new SourceExcerpt(
                SourceKind.PrReview, _h.Time.GetUtcNow(), "Pull request 1301 'Migrate the ledger', author Dario Conti, the user is author", text,
                Item: pr ?? Ledger, UserComments: byUser ? [comment] : []))));
        _h.Extraction.Yields(result ?? Extracted.Nothing());
        await _h.App.RunPollAsync(Ct);
    }

    private async Task<List<Decision>> AskedAsync() =>
        [.. (await _h.App.ListDecisionsAsync(Ct)).Where(d => d.Kind == DecisionKind.MarkStepDone)];

    private Task<Decision> AnswerAsync(Decision decision, DecisionOptionKind option) =>
        _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(decision.Steps.Single(), option)], Ct);

    // ---- The question raised ----

    [Theory]
    [InlineData(StepState.Due)]
    [InlineData(StepState.Pending)]
    public async Task A_copy_the_user_wrote_on_the_pr_of_a_drafted_message_raises_one_mark_this_step_done_and_leaves_the_step_as_it_was(StepState state)
    {
        var step = state == StepState.Due
            ? PostReply()
            : new ExtractedStep(ExtractedAction.SendMessage, ExtractedTrigger.Time, [], ["PR 1301"], new DateOnly(2026, 11, 10), Post);
        var plan = await DraftedAsync(Draft, step);
        var before = await _h.StepAsync(plan.Id, plan.Steps[0].Id);
        Assert.Equal(state, before.State);

        await ReadCopyAsync(Line1 + "\n" + Line2 + "\n" + Line3);

        var asked = Assert.Single(await AskedAsync());
        Assert.Equal((plan.Id, before.Id), (asked.Plan, asked.Steps.Single()));
        Assert.Equal(
            [(before.Id, DecisionOptionKind.Yes), (before.Id, DecisionOptionKind.No)],
            asked.Options.Select(o => (o.Step, o.Kind)));
        Assert.Equal(DecisionDisposition.Deferred, asked.Disposition);
        Assert.Null(asked.NewValue);
        Assert.Equal(before, await _h.StepAsync(plan.Id, before.Id));
    }

    [Fact]
    public async Task Mark_this_step_done_raises_no_flyout_and_the_next_digest_asks_it_with_the_step()
    {
        var plan = await DraftedAsync();
        await ReadCopyAsync(Line1 + "\n" + Line2);
        var asked = Assert.Single(await AskedAsync());

        _h.Time.SetUtcNow(CoreHarness.StartOfDay(new DateOnly(2026, 11, 5)));
        var digest = Assert.IsType<FlyoutDigest>(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Digest);

        var shown = Assert.Single(digest.Decisions, d => d.Id == asked.Id);
        Assert.Contains(Post, shown.Title, StringComparison.Ordinal);
        var step = Assert.Single(shown.Steps);
        Assert.Equal(plan.Steps[0].Id, step.Id);
        Assert.Equal([DecisionOptionKind.Yes, DecisionOptionKind.No], step.Options.Select(o => o.Kind));
        Assert.All(step.Options, o => Assert.False(string.IsNullOrWhiteSpace(o.Label)));
    }

    [Fact]
    public async Task Yes_marks_the_step_done_and_the_step_waiting_on_it_becomes_due()
    {
        var plan = await DraftedAsync(Draft, PostReply(), Extracted.AfterPrevious("Open the cleanup work item"));
        await ReadCopyAsync(Line1 + "\n" + Line2);

        await AnswerAsync(Assert.Single(await AskedAsync()), DecisionOptionKind.Yes);

        var after = await _h.PlanAsync(plan.Id);
        Assert.Equal([StepState.Done, StepState.Due], after.Steps.Select(s => s.State));
        Assert.Empty(await AskedAsync());
    }

    [Fact]
    public async Task No_leaves_the_step_due()
    {
        var plan = await DraftedAsync();
        await ReadCopyAsync(Line1 + "\n" + Line2);

        var answered = await AnswerAsync(Assert.Single(await AskedAsync()), DecisionOptionKind.No);

        Assert.Equal(DecisionDisposition.Answered, answered.Disposition);
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, plan.Steps[0].Id)).State);
    }

    [Fact]
    public async Task The_draft_is_found_quoted_rewrapped_and_in_another_case_or_spacing()
    {
        // The session wrapped the draft on one line, unquoted; the user's copy changes the case and the spacing.
        await DraftedAsync("ASSISTANT: Here is the reply: " + Line1 + " " + Line2 + "\nUSER: ok");

        await ReadCopyAsync("  " + Line1.ToUpperInvariant() + "\n\n" + Line2.Replace(" ", "   ", StringComparison.Ordinal) + "\n");

        Assert.Single(await AskedAsync());
    }

    // ---- What is no copy ----

    public enum NotACopy
    {
        OneLineOnly,
        ShortLines,
        SomeoneElsesComment,
        AnotherPr,
        NotASendMessageStep,
    }

    [Theory]
    [InlineData(NotACopy.OneLineOnly)]
    [InlineData(NotACopy.ShortLines)]
    [InlineData(NotACopy.SomeoneElsesComment)]
    [InlineData(NotACopy.AnotherPr)]
    [InlineData(NotACopy.NotASendMessageStep)]
    public async Task A_comment_that_is_not_the_users_copy_of_the_draft_on_the_steps_pr_raises_nothing(NotACopy which)
    {
        var plan = await DraftedAsync(Draft, PostReply(which == NotACopy.NotASendMessageStep ? ExtractedAction.WriteDocument : ExtractedAction.SendMessage));

        switch (which)
        {
            case NotACopy.OneLineOnly:
                await ReadCopyAsync(Line1 + "\nCan you have a look before the merge?");
                break;
            case NotACopy.ShortLines:
                // Both lines are in the draft, each shorter than a short sentence.
                await ReadCopyAsync("Here is the reply:\nGood, I will post it.");
                break;
            case NotACopy.SomeoneElsesComment:
                await ReadCopyAsync(Line1 + "\n" + Line2, byUser: false);
                break;
            case NotACopy.AnotherPr:
                await ReadCopyAsync(Line1 + "\n" + Line2, pr: Adr);
                break;
            default:
                await ReadCopyAsync(Line1 + "\n" + Line2);
                break;
        }

        Assert.Empty(await AskedAsync());
        Assert.Equal(StepState.Due, (await _h.StepAsync(plan.Id, plan.Steps[0].Id)).State);
    }

    [Theory]
    [InlineData(39, false)]
    [InlineData(40, true)]
    public async Task A_line_counts_from_40_characters_once_normalised(int length, bool asked)
    {
        var first = "First line of the reply " + new string('a', length - "First line of the reply ".Length);
        var second = "Second line of the reply " + new string('b', length - "Second line of the reply ".Length);
        await DraftedAsync("ASSISTANT:\n" + first + "\n" + second);

        await ReadCopyAsync(first + "\n" + second);

        Assert.Equal(asked ? 1 : 0, (await AskedAsync()).Count);
    }

    [Theory]
    [InlineData(StepState.Done)]
    [InlineData(StepState.Dropped)]
    public async Task A_step_done_or_dropped_raises_nothing(StepState ended)
    {
        var plan = await DraftedAsync();
        _ = ended == StepState.Done ? await _h.App.MarkStepDoneAsync(plan.Steps[0].Id, Ct) : await _h.App.DropStepAsync(plan.Steps[0].Id, Ct);

        await ReadCopyAsync(Line1 + "\n" + Line2);

        Assert.Empty(await AskedAsync());
    }

    [Fact]
    public async Task A_step_whose_plan_is_still_a_candidate_raises_nothing()
    {
        _h.Extraction.Yields(Extracted.Plan(PostReply()));
        var pasted = await _h.App.AddSourceTextAsync(Draft, Ct);

        await ReadCopyAsync(Line1 + "\n" + Line2);

        Assert.Empty(await AskedAsync());
        Assert.Equal(PlanStatus.Candidate, (await _h.PlanAsync(Assert.IsType<PlanId>(pasted.Candidate))).Status);
    }

    // ---- Once, and whatever the analysis ----

    [Theory]
    [InlineData(null)]
    [InlineData(DecisionOptionKind.No)]
    public async Task A_thread_sent_again_with_a_reply_raises_no_second_question_whatever_became_of_the_first(DecisionOptionKind? answer)
    {
        await DraftedAsync();
        var copy = Line1 + "\n" + Line2;
        await ReadCopyAsync(copy);
        var first = Assert.Single(await AskedAsync());
        if (answer is { } option)
        {
            await AnswerAsync(first, option);
        }

        // ADO sends a thread again whole when someone replies in it: the user's copy is in the new text too.
        await ReadCopyAsync(copy + "\n[2026-11-04 11:00 +01:00] Luca Moretti: Thanks, works for me.");

        DecisionId[] expected = answer is null ? [first.Id] : [];
        Assert.Equal(expected, (await AskedAsync()).Select(d => d.Id));
    }

    [Fact]
    public async Task The_copys_own_follow_ups_are_extracted_as_usual_beside_the_question()
    {
        await DraftedAsync();

        await ReadCopyAsync(
            Line1 + "\n" + Line2,
            result: Extracted.Plan(new ExtractedStep(ExtractedAction.ReviewPullRequest, ExtractedTrigger.Manual, [], ["PR 1301"], null, "Re-review the ledger migration")));

        Assert.Single(await AskedAsync());
        var candidate = Assert.Single(await _h.App.ListCandidatesAsync(Ct), p => p.Source == Thread);
        Assert.Equal("Re-review the ledger migration", Assert.Single(candidate.Steps).Description);
    }

    [Fact]
    public async Task A_copy_is_recognised_when_its_text_is_read_even_when_its_analysis_then_fails()
    {
        await DraftedAsync();
        _reads++;
        var comment = Line1 + "\n" + Line2;
        _feed.Then(FeedPoll.Ok(SourcePoll.Ok(
            Thread,
            new Watermark("w-failed"),
            new SourceExcerpt(
                SourceKind.PrReview, _h.Time.GetUtcNow(), "Pull request 1301 'Migrate the ledger'", "[2026-11-04 10:45 +01:00] Dario Conti: " + comment,
                Item: Ledger, UserComments: [comment]))));
        _h.Extraction.Fails(ExtractionStatus.Malformed);

        await _h.App.RunPollAsync(Ct);

        Assert.Single(await AskedAsync());
    }
}
