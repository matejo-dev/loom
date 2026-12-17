using System.Globalization;
using Loom.Core.Answering;
using Loom.Core.Application;
using Loom.Core.Capturing;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Mentions;
using Loom.Core.People;
using Loom.Core.Plans;
using Loom.Core.Storage;

namespace Loom.Core.Presenting;

/// <summary>
/// The flyout the tray renders: what present returned, with every text the
/// tray shows, so that the tray holds no wording and no rule. Times are written in the user's zone, all in the
/// titles' format ("Thu 19 Nov, 15:29").
/// </summary>
internal static class FlyoutBuilder
{
    // What the shell shows beside "Postpone": a number box from 1 to 99 starting at 2, and the units, hours first.
    private static readonly FlyoutPostpone PostponeBox = new(
        2,
        PostponeUnit.Hours,
        Postponement.Least,
        Postponement.Most,
        [new(PostponeUnit.Hours, "hours"), new(PostponeUnit.Days, "days"), new(PostponeUnit.Months, "months")]);

    /// <summary>The flyout of <paramref name="presentation"/>, over the live decisions it was computed from.</summary>
    /// <param name="registered">
    /// The words of each feed and tracker registered, by the key of its own record, for a notice about it.
    /// </param>
    /// <param name="pages">The web pages the registered trackers and feeds write.</param>
    public static Flyout Build(
        Presentation presentation,
        IReadOnlyList<Decision> decisions,
        CalendarView calendar,
        IStoreTransaction tx,
        IReadOnlyDictionary<SourceKey, string> registered,
        WebPages pages,
        LoomSettings settings)
    {
        var byId = decisions.ToDictionary(d => d.Id);
        var ages = new CardAges(tx, settings);
        var people = tx.People.List();
        FlyoutDecision Shown(DecisionId id) => Decision(byId[id], tx, registered, pages, settings, ages, people);

        // A text not analysed is a line; a candidate or a shadow plan is a card answered in one click.
        return new Flyout(
            [.. presentation.Decisions.Select(Shown)],
            presentation.Digest is { } digest
                ? new FlyoutDigest(
                    digest.Until,
                    [.. digest.Decisions.Select(Shown)],
                    [.. digest.Items.Where(i => i.Kind == DigestItemKind.ExcerptNotAnalysed).Select(i => Line(i, tx))],
                    Waiting(digest.Items.Where(i => i.Kind != DigestItemKind.ExcerptNotAnalysed).Select(i => tx.Plans.Get(PlanId.Parse(i.Subject))!), tx, pages, settings, ages))
                : null,
            "Later",
            !calendar.Available);
    }

    /// <summary>
    /// The web panel: the flyout of now, the cards of the plans waiting for an answer, every deferred
    /// decision among <paramref name="decisions"/> as the flyout shows a decision, its stale mark included, every step still
    /// waiting in the <paramref name="confirmed"/> plans with no card of its own, in the list's order (<see cref="YourList"/>), and the <paramref name="answered"/>. Every card says when loom
    /// first saw it and how often it was pushed later.
    /// </summary>
    public static Panel Panel(
        Flyout? now,
        IReadOnlyList<Decision> decisions,
        IEnumerable<Plan> waiting,
        IEnumerable<Plan> confirmed,
        IReadOnlyList<FlyoutAnswer> answered,
        IStoreTransaction tx,
        IReadOnlyDictionary<SourceKey, string> registered,
        WebPages pages,
        LoomSettings settings)
    {
        var ages = new CardAges(tx, settings);
        var people = tx.People.List();
        return new(
            now,
            Waiting(waiting, tx, pages, settings, ages),
            [.. decisions.Where(d => d.Disposition == DecisionDisposition.Deferred).Select(d => Decision(d, tx, registered, pages, settings, ages, people))],
            [.. YourList.Of(confirmed, decisions, ages.FirstSeen, settings).Select(row => ListItem(row.Step, row.Plan, row.When, tx, pages, settings, ages, people))])
        {
            Answered = answered,
        };
    }

    /// <summary>
    /// An answer as the flyout and the panel list it among the answered: what the
    /// card was about, from the rows the answer kept, and the option taken as its button reads.
    /// </summary>
    public static FlyoutAnswer Answer(
        AnswerRecord answer, IStoreTransaction tx, IReadOnlyDictionary<SourceKey, string> registered, WebPages pages, LoomSettings settings)
    {
        var (titled, taken) = answer.Card switch
        {
            AnswerCardKind.Decision => DecisionAnswered(answer, tx, registered, settings),
            AnswerCardKind.Candidate => (
                Titled.Of(AnsweredPlan(answer).Steps.FirstOrDefault(s => s.State == StepState.Pending) ?? FirstStep(AnsweredPlan(answer))),
                CandidateOptions(AnsweredPlan(answer)).Single(o => o.Kind == AnswerOptions.Candidate(answer.Option)).Label),
            AnswerCardKind.Merge => (Titled.Of(FirstStep(AnsweredPlan(answer))), "Merged"),
            _ => ListAnswered(answer, tx, settings),
        };
        return new FlyoutAnswer(answer.Id, answer.Card, answer.CardId, titled.Title, taken, answer.At)
        {
            Image = titled.Step is { } step ? ImageOf(step, tx) : null,
            Folder = AnsweredFolder(answer, tx, pages),
        };
    }

    // The folder of an answered card: its plan's, as the card had it; a notice's source's.
    private static string AnsweredFolder(AnswerRecord answer, IStoreTransaction tx, WebPages pages)
    {
        switch (answer.Card)
        {
            case AnswerCardKind.Decision:
                var decision = answer.After.Decisions.Concat(answer.Before.Decisions).First(d => d.Id.ToString() == answer.CardId);
                if (decision.Plan is not { } planId)
                {
                    return NoticeFolder(decision, pages);
                }

                var plan = answer.After.Plans.Concat(answer.Before.Plans).FirstOrDefault(p => p.Id == planId) ?? tx.Plans.Get(planId);
                return plan is null ? FlyoutFolders.Other : Folder(plan, tx, pages);
            case AnswerCardKind.Candidate or AnswerCardKind.Merge:
                return Folder(AnsweredPlan(answer), tx, pages);
            default:
                return answer.Before.Plans.FirstOrDefault(p => p.Steps.Any(s => s.Id.ToString() == answer.CardId)) is { } listed
                    ? Folder(listed, tx, pages)
                    : FlyoutFolders.Other;
        }
    }

    /// <summary>
    /// The folder of a plan's cards in the panel's folder view: the project or repository of its source, as
    /// the feed that reports it names it; "Other" for a private item, pasted text, a line written down, or a source no
    /// feed places.
    /// </summary>
    private static string Folder(Plan plan, IStoreTransaction tx, WebPages pages)
    {
        if (plan.Private || tx.Excerpts.Get(plan.Excerpt) is not { } excerpt || excerpt.Kind == SourceKind.PastedText)
        {
            return FlyoutFolders.Other;
        }

        return pages.Folder(plan.Source, excerpt.Context) ?? FlyoutFolders.Other;
    }

    // A notice's folder: its source's, where a feed places it; "Other" for the provider and for a feed's own record.
    private static string NoticeFolder(Decision decision, WebPages pages) =>
        decision.Source is { } source ? pages.Folder(source, string.Empty) ?? FlyoutFolders.Other : FlyoutFolders.Other;

    // What an answered card's title says: a step's description, with the step, whose image the card shows; or a notice's
    // title, with none.
    private readonly record struct Titled(string Title, StepId? Step)
    {
        public static Titled Of(Step? step) => new(step?.Description ?? string.Empty, step?.Id);
    }

    /// <summary>
    /// The image written down with <paramref name="step"/> while it is kept, which the shells show as a thumbnail; null when it has none or its file was deleted.
    /// </summary>
    private static ImageId? ImageOf(StepId step, IStoreTransaction tx) =>
        tx.Images.OfStep(step) is { DeletedAt: null } image ? image.Id : null;

    // A step of the list answered: its words, and the option as its button read, "Sent" for done on a step with a meeting
    // draft.
    private static (Titled Title, string Taken) ListAnswered(AnswerRecord answer, IStoreTransaction tx, LoomSettings settings)
    {
        var plan = answer.Before.Plans.First(p => p.Steps.Any(s => s.Id.ToString() == answer.CardId));
        var step = plan.Steps.Single(s => s.Id.ToString() == answer.CardId);
        var option = AnswerOptions.Step(answer.Option);
        return (Titled.Of(step), StepOptionLabel(option, HasDraft(step, plan, tx.People.List(), settings)));
    }

    // Whether a step has a meeting draft, which makes its "Done" read "Sent".
    private static bool HasDraft(Step step, Plan plan, IReadOnlyList<Person> people, LoomSettings settings) =>
        MeetingDrafts.Of(step, plan, people, settings) is not null;

    // An option's button on a step: "Sent" for done on a step with a meeting draft, else the option's own label.
    private static string StepOptionLabel(DecisionOptionKind option, bool draft) =>
        option == DecisionOptionKind.Done && draft ? "Sent" : Label(option);

    // The plan a candidate's or a merge's card was about, as it was before the answer: the plan that stays, for a merge.
    private static Plan AnsweredPlan(AnswerRecord answer) => answer.Before.Plans.Single(p => p.Id.ToString() == answer.CardId);

    private static Step? FirstStep(Plan plan) => plan.Steps.Count > 0 ? plan.Steps[0] : null;

    // A decision's answer: the description of the first step it asked about, or a notice's title; each step's option as
    // its button reads, in the card's order, a postponement with its number and unit.
    private static (Titled Title, string Taken) DecisionAnswered(
        AnswerRecord answer, IStoreTransaction tx, IReadOnlyDictionary<SourceKey, string> registered, LoomSettings settings)
    {
        var decision = answer.After.Decisions.Single(d => d.Id.ToString() == answer.CardId);
        if (decision.Plan is not { } planId)
        {
            var notice = tx.Sources.Get(decision.Source!.Value) is { } record
                ? Notice(decision, record, registered, settings)
                : null;
            return (new Titled(notice?.Title ?? decision.Source!.Value.Value, null), "OK");
        }

        var plan = answer.After.Plans.Concat(answer.Before.Plans).FirstOrDefault(p => p.Id == planId) ?? tx.Plans.Get(planId)!;
        var title = Titled.Of(plan.Steps.FirstOrDefault(s => s.Id == decision.Steps[0]));
        var people = tx.People.List();
        var taken = decision.Steps
            .Select(step => decision.Answer.FirstOrDefault(a => a.Step == step))
            .OfType<StepAnswer>()
            .Select(a => a switch
            {
                { Option: DecisionOptionKind.Postpone, Postpone: { } by } => $"{Label(a.Option)} {Postponed(by)}",
                { Option: DecisionOptionKind.Done } when plan.Steps.FirstOrDefault(s => s.Id == a.Step) is { } done
                    && HasDraft(done, plan, people, settings) => StepOptionLabel(a.Option, draft: true),
                _ => OptionLabel(decision, a.Option, a.Meeting, settings),
            });
        return (title, string.Join(" · ", taken));
    }

    // "3 days", "1 hour": the number and the unit of a postponement, as the box beside "Postpone" names the unit.
    private static string Postponed(Postponement by)
    {
        var unit = PostponeBox.Units.Single(u => u.Unit == by.Unit).Label;
        return $"{by.Amount.ToString(CultureInfo.InvariantCulture)} {(by.Amount == 1 ? unit.TrimEnd('s') : unit)}";
    }

    // The cards of the plans waiting for an answer: the plans confirmed in shadow mode first, in their order,
    // then the candidates newest first by when loom first saw them, the one stored later
    // first among those first seen together.
    private static IReadOnlyList<FlyoutCandidate> Waiting(IEnumerable<Plan> plans, IStoreTransaction tx, WebPages pages, LoomSettings settings, CardAges ages)
    {
        var cards = plans.Select(p => (Shadow: p.ConfirmedInShadowMode, Card: Candidate(p, tx, pages, settings, ages))).ToList();
        return
        [
            .. cards.Where(c => c.Shadow).Select(c => c.Card),
            .. Enumerable.Reverse(cards.Where(c => !c.Shadow).Select(c => c.Card).ToList()).OrderByDescending(c => c.FirstSeen),
        ];
    }

    // A step of the list, first seen when its plan's text was received or its line written.
    private static FlyoutListItem ListItem(
        Step step, Plan plan, string when, IStoreTransaction tx, WebPages pages, LoomSettings settings, CardAges ages, IReadOnlyList<Person> people)
    {
        var firstSeen = ages.FirstSeen(plan);
        var pushes = ages.Pushes(null, [step.Id]);
        var draft = MeetingDrafts.Of(step, plan, people, settings);
        return new FlyoutListItem(
            step.Id,
            plan.Id,
            step.Description,
            SourceLine(plan, tx, settings),
            pages.Of(step),
            [.. ListOptions.Select(o => o with { Label = StepOptionLabel(o.Kind, draft is not null) })])
        {
            Draft = draft,
            When = when,
            FirstSeen = firstSeen,
            Pushes = pushes,
            FirstSeenLine = ages.Line(firstSeen, pushes),
            Image = ImageOf(step.Id, tx),
            Folder = Folder(plan, tx, pages),
        };
    }

    // A step of the list is answered done or dropped.
    private static readonly IReadOnlyList<FlyoutOption> ListOptions =
    [
        new(DecisionOptionKind.Done, Label(DecisionOptionKind.Done)),
        new(DecisionOptionKind.Drop, Label(DecisionOptionKind.Drop)),
    ];

    /// <summary>
    /// The card of a candidate, or of a plan confirmed in shadow mode, waiting for an answer: its
    /// source line as a decision's and its source's page, its steps still pending with what each waits for in plain words
    /// and their links, and its answers. The candidates merged into it are named in its details, each followed by those
    /// merged into it before.
    /// </summary>
    private static FlyoutCandidate Candidate(Plan plan, IStoreTransaction tx, WebPages pages, LoomSettings settings, CardAges ages)
    {
        var merged = Merged(plan.Id, tx).Select(p => $"Also from: {SourceLine(p, tx, settings)}");
        var firstSeen = ages.FirstSeen(plan);
        var pushes = ages.Pushes(plan);
        return new FlyoutCandidate(
            plan.Id,
            plan.ConfirmedInShadowMode ? "To confirm again" : "To review",
            SourceLine(plan, tx, settings),
            pages.Of(plan.Source),
            string.Join("\n", merged) is { Length: > 0 } details ? details : null,
            [
                .. plan.Steps
                    .Where(s => s.State == StepState.Pending)
                    .Select(s => new FlyoutCandidateStep(s.Id, s.Description, ActionWords(s.Action), Waits(s, plan, settings), pages.Of(s))),
            ],
            CandidateOptions(plan))
        {
            FirstSeen = firstSeen,
            Pushes = pushes,
            FirstSeenLine = ages.Line(firstSeen, pushes),
            Folder = Folder(plan, tx, pages),
        };
    }

    // The plans merged into a plan, in the order they were proposed, each followed by those merged into it.
    private static IEnumerable<Plan> Merged(PlanId plan, IStoreTransaction tx) =>
        tx.Plans.MergedInto(plan).SelectMany(p => Merged(p.Id, tx).Prepend(p));

    // Where a plan came from and when it was written, as one line. A meeting's excerpt is timed at the
    // meeting's end, for its dates; its context already names the meeting and when it started, which is the line.
    private static string SourceLine(Plan plan, IStoreTransaction tx, LoomSettings settings) =>
        SourceLine(tx.Excerpts.Get(plan.Excerpt)!, plan.Private, settings);

    /// <summary>
    /// Where a text came from and when it was written, as one line: a candidate's, and a suggestion's,
    /// which is never private.
    /// </summary>
    internal static string SourceLine(Excerpt excerpt, bool isPrivate, LoomSettings settings) =>
        excerpt.Kind == SourceKind.Transcript ? excerpt.Context : $"{SourceName(isPrivate, excerpt)}, {When(excerpt.Timestamp, settings)}";

    /// <summary>
    /// The answers of a candidate's card. A plan confirmed in shadow mode was answered once already and can only
    /// be confirmed again, as usual or as already done: its rejections are shown unavailable.
    /// </summary>
    public static IReadOnlyList<FlyoutCandidateOption> CandidateOptions(Plan plan) =>
    [
        new(CandidateOptionKind.Confirm, "Confirm", true),
        new(CandidateOptionKind.AlreadyDone, "Already done", true),
        new(CandidateOptionKind.NotACommitment, "Not a commitment", !plan.ConfirmedInShadowMode),
        new(CandidateOptionKind.Duplicate, "Duplicate", !plan.ConfirmedInShadowMode),
        new(CandidateOptionKind.Other, "Reject", !plan.ConfirmedInShadowMode),
    ];

    // What a candidate's step waits for, in plain words: its triggers, all of which must hold, then "owner not stated" for
    // a step whose owner the source does not state; null when there is nothing to say.
    private static string? Waits(Step step, Plan plan, LoomSettings settings)
    {
        string[] parts = [string.Join(" and ", step.Triggers.Select(t => WaitsFor(t, plan, settings))), step.OwnerNotStated ? "owner not stated" : ""];
        var text = string.Join("; ", parts.Where(p => p.Length > 0));
        return text.Length > 0 ? text : null;
    }

    /// <summary>
    /// What a step waits for, in plain words, as a candidate's card says it and the list's "when" repeats it.
    /// </summary>
    internal static string WaitsFor(Trigger trigger, Plan plan, LoomSettings settings) => trigger switch
    {
        TimeTrigger time => $"on {When(time.At, settings)}",
        AfterStepTrigger after => $"after: {plan.Steps.Single(s => s.Id == after.Step).Description}",
        UserAssertedTrigger said => $"when you say: {said.Text}",
        MeetingTrigger meeting => $"when \"{meeting.Subject}\" ends, {When(meeting.End, settings)}",
        PullRequestTrigger pr => $"when {pr.Reference.Display} is completed",
        _ => $"when {((WorkItemStateTrigger)trigger).Reference.Display} reaches {((WorkItemStateTrigger)trigger).State}",
    };

    // A decision's card, with when loom first saw what it is about (a notice: since when its source fails) and how often it
    // was pushed later.
    private static FlyoutDecision Decision(
        Decision decision,
        IStoreTransaction tx,
        IReadOnlyDictionary<SourceKey, string> registered,
        WebPages pages,
        LoomSettings settings,
        CardAges ages,
        IReadOnlyList<Person> people)
    {
        var pushes = ages.Pushes(decision.Id, decision.Steps);
        if (decision.Plan is not { } planId)
        {
            var notice = Notice(decision, tx.Sources.Get(decision.Source!.Value)!, registered, settings);
            var since = notice.Since ?? decision.OpenedAt;
            return notice with { FirstSeen = since, Pushes = pushes, FirstSeenLine = ages.Line(since, pushes), Folder = NoticeFolder(decision, pages) };
        }

        // Where the commitment came from is one line under the title; "Details" keeps only what does not fit it, a mention
        // match's evidence.
        var plan = tx.Plans.Get(planId)!;
        var firstSeen = ages.FirstSeen(plan);
        return new FlyoutDecision(
            decision.Id,
            decision.Kind,
            Title(decision, plan, settings),
            SourceLine(plan, tx, settings),
            pages.Of(plan.Source),
            decision.Kind == DecisionKind.MentionMatch ? Evidence(decision, settings) : null,
            [.. DueSteps.Waiting(decision, plan.Steps).Select(id => Step(plan.Steps.Single(s => s.Id == id), plan, decision, tx, pages, settings, people))],
            null,
            null,
            decision.Stale)
        {
            FirstSeen = firstSeen,
            Pushes = pushes,
            FirstSeenLine = ages.Line(firstSeen, pushes),
            Folder = Folder(plan, tx, pages),
        };
    }

    // A notice is opened with its source's failure record, which only a success clears, and a success withdraws it. Its
    // title names what fails in plain words and since when; its key and the technical detail are behind "Details". The words are the registered feed's or tracker's, else the last a read gave for the source, else the
    // key.
    private static FlyoutDecision Notice(
        Decision decision, SourceRecord record, IReadOnlyDictionary<SourceKey, string> registered, LoomSettings settings)
    {
        var since = record.FailingSince ?? decision.OpenedAt;
        if (decision.Kind == DecisionKind.ProviderUnavailable)
        {
            var provider = $"The LLM provider cannot be reached since {When(since, settings)}";
            return new FlyoutDecision(decision.Id, decision.Kind, provider, null, null, record.Failure?.Detail, [], "OK", since, decision.Stale);
        }

        var words = registered.GetValueOrDefault(record.Source) ?? record.DisplayName ?? record.Source.Value;
        var title = $"{words} cannot be read since {When(since, settings)}";
        return new FlyoutDecision(
            decision.Id, decision.Kind, title, null, null, $"{record.Source.Value}: {record.Failure?.Detail}", [], "OK", since, decision.Stale);
    }

    // The source of a plan in plain words: what the user gave loom is named by its kind, a feed's text by the context the
    // feed wrote for it.
    private static string SourceName(bool isPrivate, Excerpt excerpt) => isPrivate switch
    {
        true => "private item",
        _ when excerpt.Kind == SourceKind.PastedText => "pasted text",
        _ => excerpt.Context,
    };

    // What the decision is about: for steps due, the trigger that fired; for "it happened?", the condition; for
    // "mark this step done?" and "change this step?", the question, the step and, for a change, the new value; for "yours, someone else's (who?), or nobody's?", the question and the step; for a mention match,
    // the condition and its first evidence.
    private static string Title(Decision decision, Plan plan, LoomSettings settings) => decision.Trigger switch
    {
        _ when decision.Kind == DecisionKind.MentionMatch => MentionMatching.Title(decision),
        _ when decision.Kind == DecisionKind.ConditionHappened => $"Did it happen? {((UserAssertedTrigger)decision.Trigger!).Text}",
        _ when decision.Kind == DecisionKind.MarkStepDone => $"Mark this step done? {Asked(decision, plan)}",
        _ when decision.Kind == DecisionKind.ChangeStep => $"Change this step? {Asked(decision, plan)}: {NewValue(decision.NewValue!, settings)}",
        _ when decision.Kind == DecisionKind.OwnerNotStated => $"Yours, someone else's or nobody's? {Asked(decision, plan)}",
        _ when decision.Kind == DecisionKind.MeetingFound => MeetingQuestion.Title(decision, settings),
        TimeTrigger time => $"Due {When(time.At, settings)}",
        AfterStepTrigger after => $"Done: {plan.Steps.Single(s => s.Id == after.Step).Description}",
        UserAssertedTrigger condition => $"It happened: {condition.Text}",
        PullRequestTrigger pr => $"Completed: {pr.Reference.Display} \"{pr.Reference.Title}\"",
        WorkItemStateTrigger item => $"{item.State}: {item.Reference.Display} \"{item.Reference.Title}\"",
        MeetingTrigger meeting => $"Ended: \"{meeting.Subject}\"",
        _ => "Still to do",
    };

    private static string Asked(Decision decision, Plan plan) => plan.Steps.Single(s => s.Id == decision.Steps[0]).Description;

    // A mention match's deep dive lists every evidence, in the order found: the quote, who wrote it, where and when.
    private static string Evidence(Decision decision, LoomSettings settings) =>
        string.Join("\n", decision.Evidence!.Select(e => $"'{e.Quote}' ({e.Author}, {e.Source}, {When(e.WrittenAt, settings)})"));

    private static string NewValue(NewValue value, LoomSettings settings) =>
        value.DueAt is { } due ? $"due {When(due, settings)}" : $"waiting on {string.Join("; ", value.Conditions!)}";

    // "was due" says a late step's original time only where the card's title does not already say it: a step due late under "Due <that time>" has none.
    // A step with a meeting draft carries it, and its "Done" reads "Sent".
    private static FlyoutStep Step(
        Step step, Plan plan, Decision decision, IStoreTransaction tx, WebPages pages, LoomSettings settings, IReadOnlyList<Person> people)
    {
        var draft = decision.Kind == DecisionKind.StepsDue ? MeetingDrafts.Of(step, plan, people, settings) : null;
        return new(
            step.Id,
            step.Description,
            step.Action,
            ActionWords(step.Action),
            step.Late,
            step.Late is { } late && When(late, settings) is var original && original != TitleTime(decision, settings) ? $"was due {original}" : null,
            [
                .. decision.Options
                    .Where(o => o.Step == step.Id)
                    .Select(o => new FlyoutOption(
                        o.Kind,
                        o.Kind == DecisionOptionKind.Done && draft is not null ? StepOptionLabel(o.Kind, draft: true) : OptionLabel(decision, o.Kind, o.Meeting, settings),
                        o.Kind == DecisionOptionKind.Postpone ? PostponeBox : null)
                    {
                        Meeting = o.Meeting,
                    }),
            ],
            pages.Of(step))
        {
            Image = ImageOf(step.Id, tx),
            Draft = draft,
        };
    }

    // The time a card's title names, written as it is there: only the title of steps due on a time names one (see Title).
    private static string? TitleTime(Decision decision, LoomSettings settings) =>
        decision is { Kind: DecisionKind.StepsDue, Trigger: TimeTrigger time } ? When(time.At, settings) : null;

    /// <summary>
    /// The kind of work in plain words, as the tray shows it beside the step, and as a suggestion's type names it.
    /// </summary>
    internal static string ActionWords(StepAction action) => action switch
    {
        StepAction.CreateWorkItem => "new work item",
        StepAction.UpdateWorkItem => "work item update",
        StepAction.PrepareMeeting => "meeting to prepare",
        StepAction.Remind => "reminder",
        StepAction.RequestFromUser => "request to you",
        StepAction.SendMessage => "message",
        StepAction.WriteDocument => "document",
        StepAction.ChangeCode => "code change",
        StepAction.ReviewPullRequest => "PR review",
        StepAction.Decide => "decision",
        _ => "to look into",
    };

    // What an option's button reads on a decision's card: "is it this meeting?" names its meetings; every other kind reads the option's label.
    private static string OptionLabel(Decision decision, DecisionOptionKind option, string? meeting, LoomSettings settings) =>
        decision.Kind == DecisionKind.MeetingFound ? MeetingQuestion.Label(decision, option, meeting, settings) : Label(option);

    private static string Label(DecisionOptionKind option) => option switch
    {
        DecisionOptionKind.Done => "Done",
        DecisionOptionKind.SnoozeOneHour => "In an hour",
        DecisionOptionKind.SnoozeUntilStartOfDay => "At the start of day",
        DecisionOptionKind.Postpone => "Postpone",
        DecisionOptionKind.Drop => "Drop",
        // Offered no more; an answer given with it earlier is still named so among the answered.
        DecisionOptionKind.YouDoIt => "I do it myself",
        DecisionOptionKind.Yes => "Yes",
        DecisionOptionKind.No => "No",
        DecisionOptionKind.Mine => "Mine",
        DecisionOptionKind.SomeoneElse => "Someone else's",
        DecisionOptionKind.Nobody => "Nobody's",
        _ => "It happened",
    };

    // A text not analysed, the one panel item of the digest that stays a line.
    private static FlyoutLine Line(DigestItem item, IStoreTransaction tx) =>
        new(item.Kind, item.Subject, NotAnalysed(tx.Excerpts.Get(ExcerptId.Parse(item.Subject))!));

    private static string NotAnalysed(Intake.Excerpt excerpt) => $"Not analysed: {excerpt.Context} ({excerpt.Detail})";

    /// <summary>An instant in the user's zone, as every card writes a time: "Thu 19 Nov, 15:29".</summary>
    internal static string When(DateTimeOffset at, LoomSettings settings) =>
        settings.InUserZone(at).ToString("ddd d MMM, HH:mm", CultureInfo.InvariantCulture);
}
