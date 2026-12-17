using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Presenting;

/// <summary>
/// The flyout through the application: present runs when the tray reads, not
/// in the poll; a decision is presented only when the tray reports the flyout shown; the grouping window holds what
/// becomes due after a flyout; "later" and closing the window defer; the flyout carries every text the tray shows, in the
/// words: the kind of work in plain words, the source as one line, "was due" only where it says
/// something the title does not.
/// </summary>
public sealed class FlyoutTests : IDisposable
{
    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly CoreHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static DateTimeOffset Due => CoreHarness.StartOfDay(Thursday);

    [Fact]
    public async Task A_reminder_is_on_the_flyout_from_the_poll_that_makes_it_due_and_not_before()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the retention ADR", Thursday));
        Assert.Null(await _h.FlyoutAsync());

        await _h.PollAtAsync(Due.AddMinutes(-1));
        Assert.Null(await _h.FlyoutAsync());
        await _h.PollAtAsync(Due);

        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        var shown = Assert.Single(flyout.Decisions);
        Assert.Equal(DecisionKind.StepsDue, shown.Kind);
        Assert.Equal([plan.Steps[0].Id], shown.Steps.Select(s => s.Id));
        Assert.Null(flyout.Digest);
    }

    [Fact]
    public async Task Steps_due_at_confirmation_conditions_to_confirm_candidates_and_suggestions_raise_no_flyout()
    {
        await _h.ConfirmedAsync(Extracted.Manual("Write the ADR"), Extracted.OnConditions("Review it", "Anna is back"));
        _h.Extraction.Yields(Extracted.With(steps: [Extracted.Manual("Book the room")], suggestions: ["A retention dashboard"]));
        await _h.App.AddSourceTextAsync("Text with a commitment and a suggestion", Ct);

        await _h.PollAtAsync(_h.Time.GetUtcNow().AddMinutes(15));

        Assert.Equal(2, (await _h.App.ListDecisionsAsync(Ct)).Count);
        Assert.Single(await _h.App.ListCandidatesAsync(Ct));
        Assert.Single((await _h.App.ListSuggestionsAsync(null, Ct)).Suggestions);
        Assert.Null(await _h.FlyoutAsync());
    }

    [Fact]
    public async Task A_decision_is_presented_only_when_the_tray_reports_the_flyout_shown_and_reading_the_flyout_changes_nothing()
    {
        await _h.ConfirmedAsync(Extracted.OnDate("Send the retention ADR", Thursday));
        await _h.PollAtAsync(Due);

        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.IsType<Flyout>(await _h.FlyoutAsync());
        var read = Assert.Single(await _h.App.ListDecisionsAsync(Ct));
        Assert.Equal((DecisionDisposition.Open, (DateTimeOffset?)null), (read.Disposition, read.PresentedAt));

        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(flyout), Ct);

        var shown = Assert.Single(await _h.App.ListDecisionsAsync(Ct));
        Assert.Equal((DecisionDisposition.Presented, (DateTimeOffset?)Due.AddMinutes(1)), (shown.Disposition, shown.PresentedAt));
    }

    [Fact]
    public async Task The_first_item_due_is_shown_at_once_and_items_due_within_the_window_are_held_then_shown_together_when_it_ends_without_a_poll()
    {
        var first = await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));
        var second = await _h.ConfirmedAsync(Extracted.OnDate("Book the retro", Thursday));
        var third = await _h.ConfirmedAsync(Extracted.OnDate("Chase Luca for the load test", Thursday));
        await _h.App.EditStepAsync(second.Steps[0].Id, new StepEdit(DueAt: Due.AddMinutes(20)), Ct);
        await _h.App.EditStepAsync(third.Steps[0].Id, new StepEdit(DueAt: Due.AddMinutes(40)), Ct);
        await _h.PollAtAsync(Due);
        var shown = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.Equal([first.Steps[0].Id], StepsOf(shown));
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(shown), Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.App.FlyoutLaterAsync(CoreHarness.ReportOf(shown), Ct);

        await _h.PollAtAsync(Due.AddMinutes(20));
        Assert.Null(await _h.FlyoutAsync());
        await _h.PollAtAsync(Due.AddMinutes(40));
        _h.Time.SetUtcNow(Due.AddMinutes(59));
        Assert.Null(await _h.FlyoutAsync());

        // The window ends between two polls: present runs on the tray's read, so the held items need no poll to show.
        _h.Time.SetUtcNow(Due.AddMinutes(60));
        var together = Assert.IsType<Flyout>(await _h.FlyoutAsync());

        Assert.Equal(2, together.Decisions.Count);
        Assert.Equal(new HashSet<StepId> { second.Steps[0].Id, third.Steps[0].Id }, StepsOf(together).ToHashSet());
    }

    [Fact]
    public async Task A_presented_decision_stays_on_the_flyout_until_answered_and_what_became_due_meanwhile_joins_it_when_the_window_ends()
    {
        var first = await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));
        var second = await _h.ConfirmedAsync(Extracted.OnDate("Book the retro", Thursday));
        await _h.App.EditStepAsync(second.Steps[0].Id, new StepEdit(DueAt: Due.AddMinutes(20)), Ct);
        await _h.PollAtAsync(Due);
        var shown = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(shown), Ct);

        await _h.PollAtAsync(Due.AddMinutes(20));
        var still = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        _h.Time.SetUtcNow(Due.AddMinutes(60));
        var grown = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(grown), Ct);
        var answered = shown.Decisions[0];
        await _h.App.AnswerDecisionAsync(answered.Id, [new StepAnswer(first.Steps[0].Id, DecisionOptionKind.Done)], Ct);
        var left = Assert.IsType<Flyout>(await _h.FlyoutAsync());

        Assert.Equal([first.Steps[0].Id], StepsOf(still));
        Assert.Equal(new HashSet<StepId> { first.Steps[0].Id, second.Steps[0].Id }, StepsOf(grown).ToHashSet());
        Assert.Equal([second.Steps[0].Id], StepsOf(left));
    }

    [Fact]
    public async Task A_presented_decision_whose_step_is_marked_done_by_command_leaves_the_flyout()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));
        await _h.PollAtAsync(Due);
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(Assert.IsType<Flyout>(await _h.FlyoutAsync())), Ct);

        await _h.App.MarkStepDoneAsync(plan.Steps[0].Id, Ct);

        Assert.Null(await _h.FlyoutAsync());
    }

    [Fact]
    public async Task Later_defers_every_decision_of_the_flyout_in_one_click_and_none_comes_back_at_the_next_poll()
    {
        await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));
        await _h.ConfirmedAsync(Extracted.OnDate("Book the retro", Thursday));
        await _h.PollAtAsync(Due);
        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.Equal(2, flyout.Decisions.Count);
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(flyout), Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(1));

        await _h.App.FlyoutLaterAsync(CoreHarness.ReportOf(flyout), Ct);

        var decisions = await _h.App.ListDecisionsAsync(Ct);
        Assert.All(decisions, d => Assert.Equal((DecisionDisposition.Deferred, (DateTimeOffset?)Due.AddMinutes(1)), (d.Disposition, d.DeferredAt)));
        await _h.PollAtAsync(Due.AddMinutes(15));
        Assert.Null(await _h.FlyoutAsync());
        await _h.PollAtAsync(Due.AddHours(3));
        Assert.Null(await _h.FlyoutAsync());
    }

    [Fact]
    public async Task Closing_the_flyout_defers_like_later_and_the_noise_log_counts_flyouts_shown_later_and_dismissed()
    {
        await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));
        var second = await _h.ConfirmedAsync(Extracted.OnDate("Book the retro", Thursday));
        await _h.App.EditStepAsync(second.Steps[0].Id, new StepEdit(DueAt: Due.AddHours(2)), Ct);
        await _h.PollAtAsync(Due);
        var first = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(first), Ct);

        // Shown again, as a tray redrawing the window does: nothing new, so not a second flyout.
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(first), Ct);
        _h.Time.Advance(TimeSpan.FromMinutes(1));
        await _h.App.FlyoutDismissedAsync(CoreHarness.ReportOf(first), Ct);
        Assert.Equal(DecisionDisposition.Deferred, Assert.Single(await _h.App.ListDecisionsAsync(Ct)).Disposition);
        await _h.PollAtAsync(Due.AddHours(2));
        var next = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        await _h.App.FlyoutShownAsync(CoreHarness.ReportOf(next), Ct);
        await _h.App.FlyoutLaterAsync(CoreHarness.ReportOf(next), Ct);

        var noise = (await _h.App.GetStatusAsync(Ct)).Noise;
        Assert.Equal((2, 1, 1), (noise.Last7Days.FlyoutsShown, noise.Last7Days.FlyoutsLater, noise.Last7Days.FlyoutsDismissed));
        Assert.Equal((2, 1, 1), (noise.Last30Days.FlyoutsShown, noise.Last30Days.FlyoutsLater, noise.Last30Days.FlyoutsDismissed));
    }

    [Fact]
    public async Task The_flyout_names_the_trigger_lists_the_steps_due_on_it_and_carries_every_label_option_deep_dive_and_the_later_choice()
    {
        var plan = await _h.ConfirmedAsync(
            Extracted.OnDate("Review stream A", Thursday),
            Extracted.OnDate("Open the cleanup item", Thursday, ExtractedAction.CreateWorkItem));
        await _h.PollAtAsync(Due);

        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());

        var decision = Assert.Single(flyout.Decisions);
        var asked = Assert.Single(await _h.App.ListDecisionsAsync(Ct));
        Assert.Equal(asked.Id, decision.Id);
        Assert.Contains("09:00", decision.Title, StringComparison.Ordinal);
        // Where it came from is one line under the title; "Details" is left for what does not fit it.
        Assert.Equal("pasted text, Wed 4 Nov, 10:30", decision.SourceLine);
        Assert.Null(decision.DeepDive);
        Assert.Null(decision.Acknowledge);
        Assert.Null(decision.Since);
        Assert.False(decision.Stale);
        Assert.Equal([plan.Steps[0].Id, plan.Steps[1].Id], decision.Steps.Select(s => s.Id));
        Assert.Equal(["Review stream A", "Open the cleanup item"], decision.Steps.Select(s => s.Description));
        Assert.Equal([StepAction.Remind, StepAction.CreateWorkItem], decision.Steps.Select(s => s.Action));
        foreach (var step in decision.Steps)
        {
            Assert.Equal(
                asked.Options.Where(o => o.Step == step.Id).Select(o => (o.Kind, true)),
                step.Options.Select(o => (o.Kind, o.Available)));
            Assert.All(step.Options, o => Assert.False(string.IsNullOrWhiteSpace(o.Label)));
            Assert.Equal(step.Options.Count, step.Options.Select(o => o.Label).Distinct(StringComparer.Ordinal).Count());
            Assert.Null(step.Late);
            Assert.Null(step.LateLabel);
        }

        Assert.False(string.IsNullOrWhiteSpace(flyout.Later));
        Assert.True(flyout.MeetingHoldInactive);
        Assert.Null(flyout.Digest);
    }

    [Fact]
    public async Task A_step_due_after_another_is_on_the_flyout_named_by_the_step_done()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Draft the ADR", Thursday), Extracted.AfterPrevious("Ask Anna to review it"));

        await _h.App.MarkStepDoneAsync(plan.Steps[0].Id, Ct);

        var decision = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);
        Assert.Contains("Draft the ADR", decision.Title, StringComparison.Ordinal);
        Assert.Equal([plan.Steps[1].Id], decision.Steps.Select(s => s.Id));
    }

    [Fact]
    public async Task Steps_due_while_the_pc_was_off_are_shown_late_with_their_original_time_in_one_flyout_at_the_first_read_after_start()
    {
        var thursday = await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));
        var friday = await _h.ConfirmedAsync(Extracted.OnDate("Book the retro", Thursday.AddDays(1)));
        var saturday = await _h.ConfirmedAsync(Extracted.OnDate("Chase Luca for the load test", Thursday.AddDays(2)));
        _h.Restart();

        await _h.PollAtAsync(CoreHarness.StartOfDay(Thursday.AddDays(4)).AddMinutes(90));

        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        Assert.Equal(3, flyout.Decisions.Count);
        var steps = flyout.Decisions.SelectMany(d => d.Steps).ToDictionary(s => s.Id);
        Assert.Equal(
            [(thursday.Steps[0].Id, Due), (friday.Steps[0].Id, Due.AddDays(1)), (saturday.Steps[0].Id, Due.AddDays(2))],
            new[] { thursday, friday, saturday }.Select(p => (p.Steps[0].Id, steps[p.Steps[0].Id].Late!.Value)));

        // Each card's title names the original time, so "was due" would only repeat it.
        Assert.Equal(
            ["Due Thu 5 Nov, 09:00", "Due Fri 6 Nov, 09:00", "Due Sat 7 Nov, 09:00"],
            new[] { thursday, friday, saturday }.Select(p => flyout.Decisions.Single(d => d.Steps.Any(s => s.Id == p.Steps[0].Id)).Title));
        Assert.All(steps.Values, s => Assert.Null(s.LateLabel));
        Assert.Null(flyout.Digest);
    }

    [Fact]
    public async Task Without_a_calendar_the_meeting_rule_is_inactive_get_status_says_so_and_every_flyout_carries_the_mark()
    {
        await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));
        Assert.False((await _h.App.GetStatusAsync(Ct)).MeetingHoldActive);

        await _h.PollAtAsync(Due);

        Assert.True(Assert.IsType<Flyout>(await _h.FlyoutAsync()).MeetingHoldInactive);
    }

    // ---- What each card says ----

    /// <summary>The kind of work of each action, in the plain words the tray shows.</summary>
    private static readonly IReadOnlyDictionary<StepAction, string> Words = new Dictionary<StepAction, string>
    {
        [StepAction.CreateWorkItem] = "new work item",
        [StepAction.UpdateWorkItem] = "work item update",
        [StepAction.PrepareMeeting] = "meeting to prepare",
        [StepAction.Remind] = "reminder",
        [StepAction.RequestFromUser] = "request to you",
        [StepAction.SendMessage] = "message",
        [StepAction.WriteDocument] = "document",
        [StepAction.ChangeCode] = "code change",
        [StepAction.ReviewPullRequest] = "PR review",
        [StepAction.Decide] = "decision",
        [StepAction.Investigate] = "to look into",
    };

    public static TheoryData<StepAction, string> ActionWords()
    {
        var data = new TheoryData<StepAction, string>();
        foreach (var (action, words) in Words)
        {
            data.Add(action, words);
        }

        return data;
    }

    [Fact]
    public void The_action_words_name_every_action_a_step_can_have()
    {
        Assert.Equal(Enum.GetValues<StepAction>().ToHashSet(), Words.Keys.ToHashSet());
    }

    [Theory]
    [MemberData(nameof(ActionWords))]
    public async Task Each_step_on_a_card_carries_its_kind_of_work_in_plain_words_beside_its_action(StepAction action, string words)
    {
        await _h.ConfirmedAsync(Extracted.OnDate("Look at the retention policy", Thursday, Enum.Parse<ExtractedAction>(action.ToString())));
        await _h.PollAtAsync(Due);

        var step = Assert.Single(Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions).Steps);

        Assert.Equal((action, words), (step.Action, step.ActionLabel));
    }

    [Fact]
    public async Task A_card_from_a_feeds_text_has_the_context_the_feed_wrote_and_when_as_its_source_line_and_no_details()
    {
        const string Context = "Pull request 1301 'Migrate the ledger tables' in Billing/billing-service, author Luca Moretti, the user is reviewer";
        var feed = new ScriptedFeed("ado-prs");
        using var h = new CoreHarness(feed: feed);
        var written = h.Time.GetUtcNow().AddMinutes(-5);
        feed.Then(FeedPoll.Ok(SourcePoll.Ok(
            new SourceKey("ado-pr:example/Billing/billing-service/1301"),
            new Watermark("w1"),
            new SourceExcerpt(SourceKind.PrReview, written, Context, "Thread on the pull request (status: Active)\n[2026-11-04 10:25 +01:00] Luca Moretti: @Dario Conti can you review it on Thursday?"))));
        h.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Review the ledger migration", Thursday, ExtractedAction.ReviewPullRequest)));
        await h.PollAtAsync(h.Time.GetUtcNow());
        await h.App.ConfirmCandidateAsync(Assert.Single(await h.App.ListCandidatesAsync(Ct)).Id, null, Ct);

        await h.PollAtAsync(Due);

        var decision = Assert.Single(Assert.IsType<Flyout>(await h.FlyoutAsync()).Decisions);

        // The context as the feed wrote it, then the time; the
        // shell cuts it to one line and shows the whole on hover.
        Assert.Equal(Context + ", Wed 4 Nov, 10:25", decision.SourceLine);
        Assert.Null(decision.DeepDive);
    }

    [Fact]
    public async Task A_late_step_asked_again_after_a_snooze_says_was_due_since_its_cards_title_no_longer_names_that_time()
    {
        var plan = await _h.ConfirmedAsync(Extracted.OnDate("Send the minutes", Thursday));
        await _h.PollAtAsync(Due.AddMinutes(90));
        var first = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);
        Assert.Equal("Due Thu 5 Nov, 09:00", first.Title);
        await _h.App.AnswerDecisionAsync(first.Id, [new StepAnswer(plan.Steps[0].Id, DecisionOptionKind.SnoozeOneHour)], Ct);

        await _h.PollAtAsync(Due.AddMinutes(150));

        var again = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);
        Assert.NotEqual(first.Id, again.Id);
        Assert.Equal("Still to do", again.Title);
        var step = Assert.Single(again.Steps);
        Assert.Equal(((DateTimeOffset?)Due, "was due Thu 5 Nov, 09:00"), (step.Late, step.LateLabel));
    }

    private static List<StepId> StepsOf(Flyout flyout) => [.. flyout.Decisions.SelectMany(d => d.Steps).Select(s => s.Id)];
}
