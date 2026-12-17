using Loom.Core.Answering;
using Loom.Core.Decisions;
using Loom.Core.Plans;

namespace Loom.Core.Presenting;

/// <summary>
/// What the tray must have on screen now: what present returned, with every text the tray
/// shows. The tray renders it and forwards the user's clicks; every label, option, deep-dive text and the "later" choice
/// come from here.
/// </summary>
/// <param name="Decisions">The decisions to answer, oldest first; empty when only the digest is on screen.</param>
/// <param name="Digest">The digest, or null.</param>
/// <param name="Later">The label of the flyout's "later", which defers every decision in it.</param>
/// <param name="MeetingHoldInactive">
/// True while loom has no calendar: the flyout may come during a meeting.
/// </param>
public sealed record Flyout(
    IReadOnlyList<FlyoutDecision> Decisions,
    FlyoutDigest? Digest,
    string Later,
    bool MeetingHoldInactive)
{
    /// <summary>
    /// The cards of this flyout already answered, each with "Undo", newest first: kept at
    /// the flyout's end while a card of it is still to answer. Once the last is answered there is no flyout.
    /// </summary>
    /// <remarks>
    /// Which answered cards were on this flyout is read from what is already kept: the answers given since
    /// the last flyout closed ("later" or its X, in the noise log) and since the latest digest time, and not undone, whose
    /// decision was presented just before the answer (the answer record's rows before it), or whose deferred decision,
    /// candidate, or merged candidates, the digest on screen (shown and not closed) carried; and only while a card shown
    /// with it is still to answer (a decision of this flyout presented by the time of the answer, or the digest on screen
    /// since then), so that the answered cards of a flyout closed by its last answer are on no later flyout. No store change.
    /// </remarks>
    public IReadOnlyList<FlyoutAnswer> Answered { get; init; } = [];
}

/// <summary>One decision as the flyout shows it.</summary>
/// <param name="Id">The decision.</param>
/// <param name="Kind">Its kind.</param>
/// <param name="Title">
/// What the decision is about: for steps due, the trigger that fired (the time, the step done); for "it
/// happened?", the condition; for a notice, what fails in plain words and since when.
/// </param>
/// <param name="SourceLine">
/// Where the decision's commitment came from and when it was written, as one short line the tray shows under the title:
/// "pasted text, Thu 19 Nov, 15:29"; null for a notice, which has no source text.
/// </param>
/// <param name="SourceUrl">
/// The web page of the decision's source when it is a pull request or a work item, as its feed writes it: the source of the commitment, or for a notice the source that cannot be read; null otherwise.
/// </param>
/// <param name="DeepDive">
/// The text behind "Details", only for what does not fit the source line: a mention match's evidence; a notice's key and
/// technical detail, except the provider's, which has no key to show; null otherwise.
/// </param>
/// <param name="Steps">The steps it asks about, each with its options; empty for a notice.</param>
/// <param name="Acknowledge">
/// For a decision that asks about no step (a notice), the label of its one-click answer, which the tray sends as an answer
/// with no step answer; null otherwise.
/// </param>
/// <param name="Since">For a notice, when the first of its source's current consecutive failures happened; null otherwise.</param>
/// <param name="Stale">True for a deferred decision past the stale age.</param>
public sealed record FlyoutDecision(
    DecisionId Id,
    DecisionKind Kind,
    string Title,
    string? SourceLine,
    string? SourceUrl,
    string? DeepDive,
    IReadOnlyList<FlyoutStep> Steps,
    string? Acknowledge,
    DateTimeOffset? Since,
    bool Stale)
{
    /// <summary>
    /// When loom first saw what the card is about: a candidate's source as received, a
    /// captured line when written, a reminder its plan's; a plan others were merged into keeps the oldest.
    /// </summary>
    public DateTimeOffset FirstSeen { get; init; }

    /// <summary>
    /// How many times it was pushed later: each "later", closed flyout, snooze and postponement on it counts once.
    /// </summary>
    public int Pushes { get; init; }

    /// <summary>
    /// The two in the user's words, as the shells show them under the card's source line: "first seen Tue 24 Nov, 09:12 ·
    /// pushed later 3 times"; with no push, the first part alone.
    /// </summary>
    public string FirstSeenLine { get; init; } = string.Empty;

    /// <summary>
    /// The folder the card is grouped under in the panel's folder view: the project or repository of its
    /// source, as the feed that reports it names it, else "Other".
    /// </summary>
    public string Folder { get; init; } = FlyoutFolders.Other;
}

/// <summary>One step of a decision as the flyout shows it.</summary>
/// <param name="Id">The step.</param>
/// <param name="Description">Its description.</param>
/// <param name="Action">Its action, so that the kind of work is shown.</param>
/// <param name="ActionLabel">The kind of work in plain words, as the tray shows it ("message", not <c>send_message</c>).</param>
/// <param name="Late">For a step due late, its original due time; null otherwise.</param>
/// <param name="LateLabel">
/// For a step due late, the text saying so, with the original time in the user's zone; null otherwise, and null when
/// the decision's title already says that time.
/// </param>
/// <param name="Options">
/// Every option of the step, each with its label; a reminder's in the order of its grid
/// of two columns: done and drop, the two quick snoozes, then postpone on a row of its own.
/// </param>
/// <param name="Links">
/// One link per PR or work item of the step that loom resolved, in the order of its references, then those its triggers
/// wait on; empty when there is none.
/// </param>
public sealed record FlyoutStep(
    StepId Id,
    string Description,
    StepAction Action,
    string ActionLabel,
    DateTimeOffset? Late,
    string? LateLabel,
    IReadOnlyList<FlyoutOption> Options,
    IReadOnlyList<FlyoutLink> Links)
{
    /// <summary>
    /// The image written down with the step, which the shells show as a thumbnail and open whole through
    /// <c>GET /tray/images/{id}</c>; null when it has none or its file was deleted.
    /// </summary>
    public ImageId? Image { get; init; }

    /// <summary>
    /// For a <c>prepare_meeting</c> step that has one, the link "Open the
    /// draft": the meeting's draft in Outlook on the web, with its subject, its slot when the line gave a time or a day, the
    /// attendee's address when the person is one of the user's people (looked up when the card is built), and its body.
    /// Opening it answers nothing; the step's "Done" then reads "Sent". Null for every other step.
    /// </summary>
    /// <remarks>
    /// The link is <see cref="MeetingDraftLink"/>'s: every value percent-encoded as UTF-8 by RFC 3986 (spaces as
    /// <c>%20</c>), the parameters in the order <c>subject</c>, <c>startdt</c>, <c>enddt</c>, <c>to</c>, <c>body</c>, those
    /// with no value left out; a time is the user's wall-clock time with no offset (<c>2026-11-05T10:00:00</c>), a day alone
    /// a date (<c>2026-11-05</c>).
    /// </remarks>
    public FlyoutLink? Draft { get; init; }
}

/// <summary>Where the meeting drafts open (the deep link).</summary>
public static class MeetingDraftLink
{
    /// <summary>Outlook on the web's compose page for a meeting.</summary>
    public const string Compose = "https://outlook.office.com/calendar/0/deeplink/compose";

    /// <summary>The words of the link, as the shells show it.</summary>
    public const string Text = "Open the draft";
}

/// <summary>One option of a step as the flyout shows it.</summary>
/// <param name="Kind">The option, as the answer names it.</param>
/// <param name="Label">The text of its button.</param>
/// <param name="Postpone">For <see cref="DecisionOptionKind.Postpone"/>, its number box and units; null for every other option.</param>
public sealed record FlyoutOption(DecisionOptionKind Kind, string Label, FlyoutPostpone? Postpone = null)
{
    /// <summary>Whether the option can be picked: always, for a decision's option.</summary>
    // NOTE: kept on the tray API only for the Windows tray, which is published apart from the daemon: a tray published
    // before the field existed reads an option without "available" as not available and would disable every button. No decision
    // option has been unavailable since "I do it" went; a candidate's options still use theirs.
    public bool Available { get; } = true;

    /// <summary>
    /// For <see cref="DecisionOptionKind.OtherMeeting"/>, the calendar's id of the meeting it binds, which the answer sends
    /// back; null for every other option.
    /// </summary>
    public string? Meeting { get; init; }
}

/// <summary>
/// What the shell shows beside "Postpone": a number box with up and down arrows and the
/// units, each with its word; the answer carries the number and the unit picked.
/// </summary>
/// <param name="Amount">The number the box starts at.</param>
/// <param name="Unit">The unit picked at first.</param>
/// <param name="Least">The smallest number the box takes.</param>
/// <param name="Most">The largest number the box takes.</param>
/// <param name="Units">Every unit, in the order shown, each with its word.</param>
public sealed record FlyoutPostpone(int Amount, PostponeUnit Unit, int Least, int Most, IReadOnlyList<FlyoutUnit> Units);

/// <summary>One unit of a postponement as the shell shows it.</summary>
/// <param name="Unit">The unit, as the answer names it.</param>
/// <param name="Label">Its word.</param>
public sealed record FlyoutUnit(PostponeUnit Unit, string Label);

/// <summary>
/// A PR or work item a card names, as a link to its tracker's web page. The tracker's
/// registration writes the URL from the stored resolution; the shell renders it as a link only when it is <c>https</c>.
/// </summary>
/// <param name="Text">What the user reads: "PR 1301", "work item 4512".</param>
/// <param name="Url">The page.</param>
public sealed record FlyoutLink(string Text, string Url);

/// <summary>The digest as the flyout shows it.</summary>
/// <param name="Until">The digest time it was due at; the tray reports it back when the digest is shown.</param>
/// <param name="Decisions">The deferred and stale decisions it lists, each answerable as in any flyout.</param>
/// <param name="Lines">The panel items it lists that are not answered on a card, one line each: the texts not analysed.</param>
/// <param name="Candidates">
/// The candidates and the plans confirmed in shadow mode waiting for an answer, one card each, each answered in one click:
/// the shadow plans first, then the candidates newest first by when loom first saw them.
/// </param>
public sealed record FlyoutDigest(
    DateTimeOffset Until,
    IReadOnlyList<FlyoutDecision> Decisions,
    IReadOnlyList<FlyoutLine> Lines,
    IReadOnlyList<FlyoutCandidate> Candidates);

/// <summary>
/// One candidate as the digest shows it: a card the tray only lays out. Edits,
/// bindings and owners stay in the panel.
/// </summary>
/// <param name="Id">The plan.</param>
/// <param name="Title">"To review" for a candidate, "To confirm again" for a plan confirmed in shadow mode.</param>
/// <param name="SourceLine">
/// Where the candidate came from and when it was written, as for a decision: "pasted text, Thu 19
/// Nov, 15:29".
/// </param>
/// <param name="SourceUrl">The web page of its source when it is a pull request or a work item, as for a decision.</param>
/// <param name="DeepDive">
/// For a candidate others were merged into, one line per merged candidate's source, in the order they were proposed, each
/// followed by those merged into it before: "Also from: &lt;source line&gt;"; null
/// otherwise.
/// </param>
/// <param name="Steps">Its steps still waiting, in the order of the source.</param>
/// <param name="Options">Every answer of the card, each with its label, those this plan does not offer shown unavailable.</param>
public sealed record FlyoutCandidate(
    PlanId Id,
    string Title,
    string SourceLine,
    string? SourceUrl,
    string? DeepDive,
    IReadOnlyList<FlyoutCandidateStep> Steps,
    IReadOnlyList<FlyoutCandidateOption> Options)
{
    /// <summary>
    /// When loom first saw what the card is about: a candidate's source as received, a
    /// captured line when written, a reminder its plan's; a plan others were merged into keeps the oldest.
    /// </summary>
    public DateTimeOffset FirstSeen { get; init; }

    /// <summary>
    /// How many times it was pushed later: each "later", closed flyout, snooze and postponement on it counts once.
    /// </summary>
    public int Pushes { get; init; }

    /// <summary>
    /// The two in the user's words, as the shells show them under the card's source line: "first seen Tue 24 Nov, 09:12 ·
    /// pushed later 3 times"; with no push, the first part alone.
    /// </summary>
    public string FirstSeenLine { get; init; } = string.Empty;

    /// <summary>
    /// The folder the card is grouped under in the panel's folder view: the project or repository of its
    /// source, as the feed that reports it names it, else "Other".
    /// </summary>
    public string Folder { get; init; } = FlyoutFolders.Other;
}

/// <summary>One step of a candidate as the digest shows it.</summary>
/// <param name="Id">The step.</param>
/// <param name="Description">Its description.</param>
/// <param name="ActionLabel">The kind of work in plain words, as on a decision's card.</param>
/// <param name="When">
/// What the step waits for, in plain words ("on Thu 26 Nov, 09:00", "when you say: Anna is back", "after: Draft the ADR",
/// "when PR 1301 is completed", "when work item 4512 reaches Closed"), several joined by "and", then "owner not stated"
/// for a step whose owner the source does not state; null when there is nothing to say.
/// </param>
/// <param name="Links">The PRs and work items of the step loom resolved, as links, as on a decision's step.</param>
public sealed record FlyoutCandidateStep(StepId Id, string Description, string ActionLabel, string? When, IReadOnlyList<FlyoutLink> Links);

/// <summary>One answer of a candidate's card.</summary>
/// <param name="Kind">The answer, as the tray API's answer names it.</param>
/// <param name="Label">The text of its button.</param>
/// <param name="Available">False for an answer the plan does not offer: a rejection, for a plan confirmed in shadow mode.</param>
public sealed record FlyoutCandidateOption(CandidateOptionKind Kind, string Label, bool Available);

/// <summary>The one-click answers to a candidate from the digest.</summary>
public enum CandidateOptionKind
{
    /// <summary>Confirmed as it is, with no edit.</summary>
    Confirm,

    /// <summary>Confirmed as already done.</summary>
    AlreadyDone,

    /// <summary>Rejected as not a commitment.</summary>
    NotACommitment,

    /// <summary>Rejected as a duplicate.</summary>
    Duplicate,

    /// <summary>Rejected for another reason.</summary>
    Other,
}

/// <summary>
/// What the web panel shows: built by the core like the flyout, so that the
/// page holds no rule. Reading it presents the plans it carries, never a decision.
/// </summary>
/// <param name="Now">What the flyout would show now (<c>GET /tray/flyout</c>), or null.</param>
/// <param name="Candidates">
/// Every candidate, and every plan confirmed in shadow mode, waiting for an answer, as the digest's card: the shadow plans
/// first, then the candidates newest first by when loom first saw them.
/// </param>
/// <param name="Deferred">Every deferred decision, oldest first, with its stale mark.</param>
/// <param name="List">
/// The page's tab "Your list": every step still waiting in the confirmed plans, the user's
/// own lines and the steps of extracted plans alike, but no step of a candidate or of a plan confirmed in shadow mode and
/// no step on a decision not yet answered (open, presented or deferred: it is on that card). Steps with a time first, by
/// that time; then steps waiting on a condition or on another step, by their plan's first seen; then steps with no
/// reminder, by first seen. Each is closed by done or drop.
/// </param>
public sealed record Panel(
    Flyout? Now, IReadOnlyList<FlyoutCandidate> Candidates, IReadOnlyList<FlyoutDecision> Deferred, IReadOnlyList<FlyoutListItem> List)
{
    /// <summary>
    /// The page's tab *Answered*: every answer given since the last digest time
    /// and not undone, newest first, each with "Undo". It empties at each digest time.
    /// </summary>
    public IReadOnlyList<FlyoutAnswer> Answered { get; init; } = [];

    /// <summary>
    /// The folder the page puts last in the folder view, named by the daemon so that the
    /// page holds no word of its own: <see cref="FlyoutFolders.Other"/>.
    /// </summary>
    public string OtherFolder { get; init; } = FlyoutFolders.Other;
}

/// <summary>
/// One answer as the flyout and the panel show it among the answered: what the
/// card was about and the option taken, in the core's words, and the id its "Undo" sends
/// (<c>POST /tray/answers/{id}/undo</c>).
/// </summary>
/// <param name="Id">The answer.</param>
/// <param name="Card">What kind of card was answered.</param>
/// <param name="CardId">The card's id: the decision's, the candidate's, for a merge the plan that stays, for a step of the list the step's.</param>
/// <param name="Title">
/// What the card was about: the description of its first step (a candidate's first step still waiting, the first step of
/// the plan that stays for a merge, a step of the list's own), or a notice's title.
/// </param>
/// <param name="Taken">
/// The option taken, as its button reads: "Done", "Postpone 3 days", "Confirm", "Merged"; for a card of several steps each
/// step's, in the card's order, joined by " · ".
/// </param>
/// <param name="At">When it was answered.</param>
public sealed record FlyoutAnswer(AnswerId Id, AnswerCardKind Card, string CardId, string Title, string Taken, DateTimeOffset At)
{
    /// <summary>
    /// The image written down with the step <see cref="Title"/> describes, shown as a thumbnail on the answered card;
    /// null when it has none or its file was deleted.
    /// </summary>
    public ImageId? Image { get; init; }

    /// <summary>
    /// The folder the card is grouped under in the panel's folder view: the project or repository of its
    /// source, as the feed that reports it names it, else "Other".
    /// </summary>
    public string Folder { get; init; } = FlyoutFolders.Other;
}

/// <summary>
/// One step waiting, as the panel's "Your list" lists it: what to do, when it reminds,
/// where it came from, its links, and its two answers, "Done" and "Drop" (<c>POST /tray/steps/{id}/answer</c>).
/// </summary>
/// <param name="Id">The step.</param>
/// <param name="Plan">The confirmed plan it belongs to: a private item or an extracted plan.</param>
/// <param name="Description">The step's words: for a line written down, the line as typed.</param>
/// <param name="SourceLine">Where it came from and when it was written, as on a card: "private item, Wed 25 Nov, 10:02".</param>
/// <param name="Links">The PRs and work items of the line loom resolved, as on a card.</param>
/// <param name="Options">Done, then Drop, each with its label.</param>
public sealed record FlyoutListItem(
    StepId Id, PlanId Plan, string Description, string SourceLine, IReadOnlyList<FlyoutLink> Links, IReadOnlyList<FlyoutOption> Options)
{
    /// <summary>
    /// When the step reminds, in the core's words: "Mon 30 Nov, 09:00" for a time (a
    /// postponed or snoozed step's next prompt included), "after: &lt;previous step&gt;", "when PR 1301 is completed",
    /// "when work item 4512 reaches Closed", "when "&lt;subject&gt;" ends, Wed 4 Nov, 15:00" for a meeting, joined by
    /// " and " when the step still waits on several; "no reminder" for a line written down with none. A condition the user
    /// tells is never among them: its step is on its "Did it happen?" card.
    /// </summary>
    public string When { get; init; } = string.Empty;

    /// <summary>
    /// When loom first saw what the card is about: a candidate's source as received, a
    /// captured line when written, a reminder its plan's; a plan others were merged into keeps the oldest.
    /// </summary>
    public DateTimeOffset FirstSeen { get; init; }

    /// <summary>
    /// How many times it was pushed later: each "later", closed flyout, snooze and postponement on it counts once.
    /// </summary>
    public int Pushes { get; init; }

    /// <summary>
    /// The two in the user's words, as the shells show them under the card's source line: "first seen Tue 24 Nov, 09:12 ·
    /// pushed later 3 times"; with no push, the first part alone.
    /// </summary>
    public string FirstSeenLine { get; init; } = string.Empty;

    /// <summary>
    /// The folder the card is grouped under in the panel's folder view: the project or repository of its
    /// source, as the feed that reports it names it, else "Other".
    /// </summary>
    public string Folder { get; init; } = FlyoutFolders.Other;

    /// <summary>
    /// The image written down with the step, shown as a thumbnail; null when it has
    /// none or its file was deleted.
    /// </summary>
    public ImageId? Image { get; init; }

    /// <summary>
    /// For a line that sets up a meeting, waiting on the list, the link "Open the draft", as
    /// on its card (<see cref="FlyoutStep.Draft"/>); its "Done" then reads "Sent". Null for every other step.
    /// </summary>
    public FlyoutLink? Draft { get; init; }
}

/// <summary>One panel item of the digest.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Subject">Its id, as <see cref="DigestItem.Subject"/>.</param>
/// <param name="Text">The line the tray shows.</param>
public sealed record FlyoutLine(DigestItemKind Kind, string Subject, string Text);

/// <summary>
/// What the tray reports about the flyout it has on screen: the decisions it shows and, when it shows the digest, the
/// digest's <see cref="FlyoutDigest.Until"/> and its candidates. The core acts on what the user saw, not on what present
/// would return now.
/// </summary>
/// <param name="Decisions">The ids of <see cref="Flyout.Decisions"/>.</param>
/// <param name="DigestUntil">The digest's end when the flyout shows the digest, or null.</param>
/// <param name="Candidates">
/// The ids of the digest's <see cref="FlyoutDigest.Candidates"/>: a candidate counts as presented the first time a flyout
/// carrying it is reported shown. Null when the flyout shows none.
/// </param>
public sealed record FlyoutReport(
    IReadOnlyList<DecisionId> Decisions, DateTimeOffset? DigestUntil = null, IReadOnlyList<PlanId>? Candidates = null);

/// <summary>
/// The folder of a card no feed places: a private item, pasted text, a line written down, a notice of the
/// provider or of a feed as a whole.
/// </summary>
public static class FlyoutFolders
{
    /// <summary>
    /// "Other": the page puts it last in a tab's folder view, the other folders in the order of their first card
    /// (<see cref="Panel.OtherFolder"/>).
    /// </summary>
    public const string Other = "Other";
}
