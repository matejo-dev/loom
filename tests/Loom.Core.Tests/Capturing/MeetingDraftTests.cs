using Loom.Core.Application;
using Loom.Core.Capturing;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Plans;
using Loom.Core.Presenting;
using Loom.Testing;

namespace Loom.Core.Tests.Capturing;

/// <summary>
/// Through the application: a meeting to set up. A line that sets up a meeting with someone is a <c>prepare_meeting</c>
/// step that reminds as a line with no date (<c>QuickAdd:NoDate</c>), or at the quick time picked: the day and time it gives
/// are the meeting's. Its preview, its card and its row in *Your list* carry "Open the draft", a meeting draft in Outlook on the web with the subject,
/// the slot the line gives (its time and the meeting length, or its day alone, or none), the attendee when the person is one
/// of the user's people, and the line as its body; the card's "Done" reads "Sent". An extracted
/// <c>prepare_meeting</c> step whose person resolves through People gets the link too, with the step's words as its subject
/// and the plan's other steps as its body. loom proposes no free slot and sends nothing. It is Wednesday 4 November 2026,
/// 10:30 in the user's zone (+01:00), and the day starts at 09:00.
/// </summary>
public sealed class MeetingDraftTests : IDisposable
{
    private const string SaraAddress = "sara.galli@example.com";
    private const string Line = "Fissare una call con Sara sul budget giovedì alle 10";

    private static readonly DateOnly Thursday = new(2026, 11, 5);

    private readonly CoreHarness _h;

    public MeetingDraftTests() => _h = new CoreHarness();

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static DateTimeOffset ThursdayNine => CoreHarness.StartOfDay(Thursday);

    private async Task AddSaraAsync() => await _h.App.AddPersonAsync("Sara", "Sara Galli", SaraAddress, Ct);

    // The draft's link, its words checked; null when there is none.
    private static string Url(FlyoutLink? draft)
    {
        Assert.NotNull(draft);
        Assert.Equal("Open the draft", draft.Text);
        return draft.Url;
    }

    // The card the poll at Thursday 09:00 raised about the step: a line saved with the quick time "Tomorrow".
    private async Task<FlyoutStep> CardStepAsync(StepId step)
    {
        await _h.PollAtAsync(ThursdayNine);
        var flyout = Assert.IsType<Flyout>(await _h.FlyoutAsync());
        return flyout.Decisions.SelectMany(d => d.Steps).Single(s => s.Id == step);
    }

    [Fact]
    public async Task The_preview_of_a_line_that_sets_up_a_meeting_carries_the_draft_with_subject_slot_attendee_and_body_and_saves_nothing()
    {
        await AddSaraAsync();

        var preview = await _h.App.PreviewCaptureAsync(Line, null, false, Ct);

        Assert.Equal(
            [
                ("subject", "sul budget"),
                ("startdt", "2026-11-05T10:00:00"),
                ("enddt", "2026-11-05T10:30:00"),
                ("to", SaraAddress),
                ("body", Line),
            ],
            DraftLinks.Parameters(Url(preview.Draft)));
        Assert.Equal("no date: in the next digest", preview.Reading);
        Assert.True(preview.Saveable);
        Assert.Empty(await _h.App.ListPlansAsync(Ct));
    }

    // The day and time the line gives are the meeting's; the step reminds as a line with
    // no date, as the user's setting QuickAdd:NoDate says.
    [Theory]
    [InlineData(NoDate.Digest, false, "no date: in the next digest")]
    [InlineData(NoDate.List, true, "no date: on your list")]
    public async Task Saving_makes_one_prepare_meeting_step_that_reminds_as_a_line_with_no_date_whatever_day_it_gives(NoDate noDate, bool noPrompt, string reading)
    {
        using var h = new CoreHarness(settings: CoreHarness.Settings with { NoDate = noDate });
        await h.App.AddPersonAsync("Sara", "Sara Galli", SaraAddress, Ct);

        var preview = await h.App.PreviewCaptureAsync(Line, null, false, Ct);
        var captured = await h.App.CaptureAsync(Line, null, false, Ct);

        var step = Assert.Single(captured.Plan.Steps);
        Assert.Equal((StepAction.PrepareMeeting, Line), (step.Action, step.Description));
        Assert.Empty(step.Triggers);
        Assert.Equal(noPrompt, step.NoPrompt);
        Assert.True(captured.Plan.Private);
        Assert.Equal((reading, reading), (preview.Reading, captured.Reading));
        Assert.Equal("2026-11-05T10:00:00", DraftLinks.Query(Url(preview.Draft))["startdt"]);
    }

    // The encoding is the link's own, whatever the machine: RFC 3986 percent-encoding of UTF-8, spaces as %20, the
    // parameters in a fixed order.
    [Fact]
    public async Task The_link_is_percent_encoded_as_utf_8_with_its_parameters_in_one_order()
    {
        await AddSaraAsync();

        var preview = await _h.App.PreviewCaptureAsync("Fissare una call con Sara su Q&A + budget giovedì alle 10", null, false, Ct);

        Assert.Equal(
            "https://outlook.office.com/calendar/0/deeplink/compose"
            + "?subject=su%20Q%26A%20%2B%20budget"
            + "&startdt=2026-11-05T10%3A00%3A00"
            + "&enddt=2026-11-05T10%3A30%3A00"
            + "&to=sara.galli%40example.com"
            + "&body=Fissare%20una%20call%20con%20Sara%20su%20Q%26A%20%2B%20budget%20gioved%C3%AC%20alle%2010",
            Url(preview.Draft));
    }

    [Fact]
    public async Task A_day_with_no_time_opens_the_draft_on_that_day_with_no_end_and_nothing_left_of_the_line_gives_meeting_with_the_name()
    {
        await AddSaraAsync();

        var preview = await _h.App.PreviewCaptureAsync("Fissare una call con Sara giovedì", null, false, Ct);

        Assert.Equal(
            [("subject", "Meeting with Sara"), ("startdt", "2026-11-05"), ("to", SaraAddress), ("body", "Fissare una call con Sara giovedì")],
            DraftLinks.Parameters(Url(preview.Draft)));
    }

    // No day in the line, so the step falls due as any line with no date (QuickAdd:NoDate) and the draft opens on
    // Outlook's own default.
    [Fact]
    public async Task With_no_day_the_draft_has_no_slot_and_the_step_falls_due_as_a_line_with_no_date()
    {
        await AddSaraAsync();

        var preview = await _h.App.PreviewCaptureAsync("Organizzare la riunione con Sara", null, false, Ct);
        var captured = await _h.App.CaptureAsync("Organizzare la riunione con Sara", null, false, Ct);

        Assert.Equal(
            [("subject", "Meeting with Sara"), ("to", SaraAddress), ("body", "Organizzare la riunione con Sara")],
            DraftLinks.Parameters(Url(preview.Draft)));
        Assert.Equal("no date: in the next digest", preview.Reading);
        var step = Assert.Single(captured.Plan.Steps);
        Assert.Equal(StepAction.PrepareMeeting, step.Action);
        Assert.Empty(step.Triggers);
    }

    // An attendee only for a known person, and no extra call to find one.
    [Fact]
    public async Task A_name_that_is_not_in_people_leaves_the_draft_with_no_attendee_and_the_preview_says_to_add_them()
    {
        var preview = await _h.App.PreviewCaptureAsync("Fissare una call con Luca sul layout giovedì", null, false, Ct);

        Assert.Equal(
            [("subject", "sul layout"), ("startdt", "2026-11-05"), ("body", "Fissare una call con Luca sul layout giovedì")],
            DraftLinks.Parameters(Url(preview.Draft)));
        Assert.Equal("no date: in the next digest; Luca is not in People: add them to fill the attendee", preview.Reading);
    }

    // The length is the setting Calendar:MeetingMinutes.
    [Fact]
    public async Task The_draft_lasts_the_meeting_length_of_the_settings()
    {
        using var h = new CoreHarness(settings: CoreHarness.Settings with { MeetingLength = TimeSpan.FromMinutes(45) });
        await h.App.AddPersonAsync("Sara", "Sara Galli", SaraAddress, Ct);

        var preview = await h.App.PreviewCaptureAsync(Line, null, false, Ct);

        Assert.Equal("2026-11-05T10:45:00", DraftLinks.Query(Url(preview.Draft))["enddt"]);
    }

    [Fact]
    public async Task A_quick_time_picked_is_when_the_step_reminds_not_the_meetings_slot()
    {
        await AddSaraAsync();

        var preview = await _h.App.PreviewCaptureAsync(Line, QuickTime.Monday, false, Ct);
        var captured = await _h.App.CaptureAsync(Line, QuickTime.Monday, false, Ct);

        Assert.Equal("reminds you Mon 9 Nov, 09:00", preview.Reading);
        Assert.Equal([new TimeTrigger(CoreHarness.StartOfDay(new DateOnly(2026, 11, 9)))], Assert.Single(captured.Plan.Steps).Triggers);
        var query = DraftLinks.Query(Url(preview.Draft));
        Assert.Equal(("2026-11-05T10:00:00", "2026-11-05T10:30:00"), (query["startdt"], query["enddt"]));
    }

    // "Open the draft" is a link and answers nothing; "Sent" marks the step done; Later and Drop as
    // on any reminder.
    [Fact]
    public async Task When_due_the_card_carries_the_draft_and_sent_and_sent_marks_the_step_done()
    {
        await AddSaraAsync();
        var preview = await _h.App.PreviewCaptureAsync(Line, QuickTime.Tomorrow, false, Ct);
        var captured = await _h.App.CaptureAsync(Line, QuickTime.Tomorrow, false, Ct);

        var card = await CardStepAsync(captured.Step);

        Assert.Equal(StepAction.PrepareMeeting, card.Action);
        Assert.Equal(Url(preview.Draft), Url(card.Draft));
        Assert.Equal(
            [
                (DecisionOptionKind.Done, "Sent"),
                (DecisionOptionKind.Drop, "Drop"),
                (DecisionOptionKind.SnoozeOneHour, "In an hour"),
                (DecisionOptionKind.SnoozeUntilStartOfDay, "At the start of day"),
                (DecisionOptionKind.Postpone, "Postpone"),
            ],
            card.Options.Select(o => (o.Kind, o.Label)));
        Assert.Equal(StepState.Due, (await _h.StepAsync(captured.Plan.Id, captured.Step)).State);

        var decision = Assert.Single(await _h.DecisionsAboutAsync(captured.Step));
        await _h.App.AnswerDecisionAsync(decision.Id, [new StepAnswer(captured.Step, DecisionOptionKind.Done)], Ct);

        Assert.Equal(StepState.Done, (await _h.StepAsync(captured.Plan.Id, captured.Step)).State);
        Assert.Equal("Sent", Assert.Single(await _h.App.ListAnswersAsync(Ct)).Taken);
    }

    // The slot is the one the line gave when it was written: read again on Thursday, "giovedì" would be the next one.
    [Fact]
    public async Task The_cards_draft_keeps_the_slot_the_line_gave_when_it_was_written_across_a_restart()
    {
        await AddSaraAsync();
        var captured = await _h.App.CaptureAsync(Line, QuickTime.Tomorrow, false, Ct);
        _h.Restart();

        var card = await CardStepAsync(captured.Step);

        var query = DraftLinks.Query(Url(card.Draft));
        Assert.Equal(("2026-11-05T10:00:00", "2026-11-05T10:30:00"), (query["startdt"], query["enddt"]));
    }

    // The attendee is looked up when the draft is shown: a person added after the line was saved fills the card's draft.
    [Fact]
    public async Task A_person_added_after_the_save_fills_the_attendee_of_the_cards_draft()
    {
        var captured = await _h.App.CaptureAsync("Fissare una call con Luca sul layout giovedì", QuickTime.Tomorrow, false, Ct);
        await _h.App.AddPersonAsync("Luca", "Luca Moretti", "luca.moretti@example.com", Ct);

        var card = await CardStepAsync(captured.Step);

        Assert.Equal("luca.moretti@example.com", DraftLinks.Query(Url(card.Draft))["to"]);
    }

    [Fact]
    public async Task Waiting_on_your_list_the_line_carries_the_draft_and_sent()
    {
        await AddSaraAsync();
        var captured = await _h.App.CaptureAsync(Line, QuickTime.Tomorrow, false, Ct);

        var item = Assert.Single((await _h.App.GetPanelAsync(Ct)).List);

        Assert.Equal(captured.Step, item.Id);
        Assert.Equal("sara.galli@example.com", DraftLinks.Query(Url(item.Draft))["to"]);
        Assert.Equal([(DecisionOptionKind.Done, "Sent"), (DecisionOptionKind.Drop, "Drop")], item.Options.Select(o => (o.Kind, o.Label)));
    }

    // The subject is the step's words, the body the plan's other steps; only the prepare_meeting step has a draft.
    [Fact]
    public async Task An_extracted_prepare_meeting_step_whose_person_is_in_people_gets_the_draft_with_the_plans_other_steps_as_its_body()
    {
        await AddSaraAsync();
        var plan = await _h.ConfirmedAsync(
            new ExtractedStep(ExtractedAction.PrepareMeeting, ExtractedTrigger.Time, [], ["Sara"], Thursday, "Organise the budget review with Sara"),
            Extracted.OnDate("Send the figures to Anna", Thursday, ExtractedAction.SendMessage),
            Extracted.OnDate("Draft the agenda", Thursday, ExtractedAction.WriteDocument));

        await _h.PollAtAsync(ThursdayNine);

        var card = Assert.Single(Assert.IsType<Flyout>(await _h.FlyoutAsync()).Decisions);
        var meeting = card.Steps.Single(s => s.Id == plan.Steps[0].Id);
        Assert.Equal(
            [("subject", "Organise the budget review with Sara"), ("to", SaraAddress), ("body", "- Send the figures to Anna\n- Draft the agenda")],
            DraftLinks.Parameters(Url(meeting.Draft)));
        Assert.Equal("Sent", meeting.Options.Single(o => o.Kind == DecisionOptionKind.Done).Label);
        Assert.All(card.Steps.Where(s => s.Id != meeting.Id), s =>
        {
            Assert.Null(s.Draft);
            Assert.Equal("Done", s.Options.Single(o => o.Kind == DecisionOptionKind.Done).Label);
        });
    }

    // A person resolves through People by alias or by name, ignoring case; any other reference gives no draft, and "Done"
    // stays "Done".
    [Theory]
    [InlineData("Sara", SaraAddress)]
    [InlineData("sara galli", SaraAddress)]
    [InlineData("Paolo", null)]
    public async Task An_extracted_prepare_meeting_step_gets_the_draft_only_when_its_person_resolves_through_people(string reference, string? attendee)
    {
        await AddSaraAsync();
        var plan = await _h.ConfirmedAsync(
            new ExtractedStep(ExtractedAction.PrepareMeeting, ExtractedTrigger.Time, [], [reference], Thursday, "Organise the budget review"));

        var step = await CardStepAsync(plan.Steps[0].Id);

        if (attendee is null)
        {
            Assert.Null(step.Draft);
            Assert.Equal("Done", step.Options.Single(o => o.Kind == DecisionOptionKind.Done).Label);
        }
        else
        {
            Assert.Equal(attendee, DraftLinks.Query(Url(step.Draft))["to"]);
        }
    }
}
