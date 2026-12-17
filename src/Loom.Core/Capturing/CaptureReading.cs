using Loom.Core.Calendar;
using Loom.Core.Plans;
using Loom.Core.Presenting;

namespace Loom.Core.Capturing;

/// <summary>
/// What a line with no date and no trigger does (the setting <c>QuickAdd:NoDate</c>).
/// </summary>
public enum NoDate
{
    /// <summary>The step is due at once, so it is in the next digest as any step due at confirmation.</summary>
    Digest,

    /// <summary>The line is not saved until the user picks a quick time, types a time, or picks "No reminder".</summary>
    Ask,

    /// <summary>The line is saved with no reminder: on the panel's list, never due, never in a flyout or a digest.</summary>
    List,
}

/// <summary>The quick times the box offers beside the line.</summary>
public enum QuickTime
{
    /// <summary>Today at 14:00; not offered from 14:00 on.</summary>
    ThisAfternoon,

    /// <summary>Tomorrow at the start of day.</summary>
    Tomorrow,

    /// <summary>The next Monday, never today, at the start of day.</summary>
    Monday,

    /// <summary>Seven days from today at the start of day.</summary>
    InAWeek,
}

/// <summary>
/// What <see cref="Capture.Read"/> understood of one line, before any lookup: the time it reminds at,
/// the clauses it waits on, the PRs and work items it names. Nothing is guessed: what the line does not say plainly stays
/// a condition, or is not read.
/// </summary>
/// <param name="Text">The line as typed, outer spaces trimmed: the step's description. Nothing is cut out of it.</param>
/// <param name="At">
/// When it reminds: the time typed, or the quick time picked; null when neither, and when the time typed is not used
/// (<paramref name="TimeNotUsed"/>).
/// </param>
/// <param name="Clauses">
/// What it waits on, in the order of the line: each clause opened by <c>quando</c>, <c>dopo che</c>, <c>appena</c>,
/// <c>when</c>, <c>once</c>, <c>after</c> (and <c>dopo</c>, <c>non appena</c>), a watched PR or work item when the clause
/// is exactly one named by number or claimed key and a completion word, a condition with its text otherwise.
/// </param>
/// <param name="References">Every numbered PR or work item and every claimed work item key, in order, each once, as written.</param>
/// <param name="TimeNotUsed">
/// True when the line types a time outside its clauses but waits on something and no quick time was picked: the time
/// does not go with what it waits on.
/// </param>
/// <param name="Quick">The quick time picked, or null.</param>
/// <param name="QuickTimes">The quick times offered now, each with its instant, in the box's order.</param>
public sealed record CaptureReading(
    string Text,
    DateTimeOffset? At,
    IReadOnlyList<CaptureClause> Clauses,
    IReadOnlyList<string> References,
    bool TimeNotUsed,
    QuickTime? Quick,
    IReadOnlyList<CaptureQuick> QuickTimes)
{
    /// <summary>
    /// For a line that asks to set up a meeting with someone (<c>set up a meeting with Sara about the roadmap tomorrow at 10:30</c>), what its Outlook draft is
    /// made of; null for every other line. Such a line makes a <c>prepare_meeting</c> step.
    /// </summary>
    public MeetingSetUp? SetUp { get; init; }
}

/// <summary>
/// What a line that sets up a meeting says of it: one of <c>mettere</c>,
/// <c>fissare</c>, <c>organizzare</c>, <c>set up</c>, <c>schedule</c>, then an article or none, one of <c>riunione</c>,
/// <c>call</c>, <c>meeting</c>, then <c>con</c> or <c>with</c> and the person, one word, read ignoring case.
/// </summary>
/// <param name="Person">The person as typed, with no punctuation after the name.</param>
/// <param name="Subject">
/// The draft's subject: the line minus those set-up words and the person, and minus its day and time, with the spaces and
/// punctuation at its ends trimmed; "Meeting with &lt;person&gt;" when nothing is left.
/// </param>
/// <param name="Day">
/// The day the line gives, in the user's zone, or the one a time alone gives (today, or tomorrow once that time has passed),
/// as <see cref="Capture.Read"/> reads days; null when it gives neither. A quick time picked is when the step reminds, not
/// the meeting's day.
/// </param>
/// <param name="Time">The time of day the line gives; null when it gives none.</param>
public sealed record MeetingSetUp(string Person, string Subject, DateOnly? Day, TimeOnly? Time);

/// <summary>One clause a line waits on.</summary>
/// <param name="Text">The clause as typed, from the word that opens it to the end of the line or to a comma, semicolon or full stop.</param>
/// <param name="Kind">For a watched clause, whether it names a PR or a work item; null for a condition.</param>
/// <param name="Reference">For a watched clause, the PR or work item as typed (<c>PR 7101</c>); null for a condition.</param>
public sealed record CaptureClause(string Text, ReferenceKind? Kind = null, string? Reference = null)
{
    /// <summary>
    /// For a condition that waits on a meeting with someone (<c>when the call with Ele ends</c>), the person as typed; null for every other clause.
    /// </summary>
    public string? MeetingWith { get; init; }
}

/// <summary>One quick time offered, with the instant it stands for now.</summary>
public sealed record CaptureQuick(QuickTime Quick, DateTimeOffset At);

/// <summary>
/// What the box shows under the line before it is saved, written by the core: what saving would
/// make, in words, with the links of the PRs and work items resolved, and the quick times. Nothing was written to make it.
/// </summary>
/// <param name="Reading">
/// The line's reading in words, its parts joined by "; ": "reminds you Fri 28 Nov, 10:00", "when PR 7101 is completed",
/// "condition: …, asked in the digest", "no date: in the next digest".
/// </param>
/// <param name="Links">The PRs and work items of the line loom resolved, as on a card.</param>
/// <param name="QuickTimes">The quick times offered now, in the box's order, each with its label and its instant in words.</param>
/// <param name="Quick">The quick time this reading applied, or null.</param>
/// <param name="Saveable">
/// False only with <see cref="NoDate.Ask"/> for a line with no date and no trigger: Enter does nothing until the user
/// picks a quick time, types a time or picks "No reminder".
/// </param>
/// <param name="NoReminder">
/// The label of the box's "No reminder" while it is offered (<see cref="NoDate.Ask"/>, a line with no date and no
/// trigger); null otherwise.
/// </param>
public sealed record CapturePreview(
    string Reading,
    IReadOnlyList<FlyoutLink> Links,
    IReadOnlyList<CaptureQuickTime> QuickTimes,
    QuickTime? Quick,
    bool Saveable,
    string? NoReminder)
{
    /// <summary>
    /// For a line that waits on a meeting with someone, the meetings with that
    /// person among the events of today already read, best guess first, at most three: what Tab moves through. Empty
    /// otherwise.
    /// </summary>
    public IReadOnlyList<CaptureMeeting> Meetings { get; init; } = [];

    /// <summary>The id of the meeting this reading binds: the one picked with Tab, or the best guess; null for none.</summary>
    public string? Meeting { get; init; }

    /// <summary>
    /// For a line that sets up a meeting, the link "Open the draft": a meeting draft in Outlook
    /// on the web (<c>https://outlook.office.com/calendar/0/deeplink/compose</c>), as the step's card will carry it; null for
    /// every other line. Opening it answers nothing.
    /// </summary>
    public FlyoutLink? Draft { get; init; }
}

/// <summary>One meeting the box offers for a line that waits on a meeting with someone.</summary>
/// <param name="Id">The calendar's id of the event, which the box sends back when the user picks it with Tab.</param>
/// <param name="Subject">Its subject.</param>
/// <param name="Start">When it starts.</param>
/// <param name="End">When it ends: when the step would be due.</param>
/// <param name="With">The attendee the line named.</param>
/// <param name="When">Its day and times in the user's zone, as the box shows them ("Wed 4 Nov, 14:00–15:00").</param>
public sealed record CaptureMeeting(string Id, string Subject, DateTimeOffset Start, DateTimeOffset End, CalendarPerson With, string When)
{
    /// <summary>The meeting as a button of the box names it: "Budget review", Wed 4 Nov, 14:00–15:00.</summary>
    public string Label => $"\"{Subject}\", {When}";
}

/// <summary>One quick time as the box shows it.</summary>
/// <param name="Quick">The quick time, as a capture names it.</param>
/// <param name="Label">The text of its button.</param>
/// <param name="At">The instant it stands for now.</param>
/// <param name="When">That instant in the user's zone, as the cards write a time ("Thu 26 Nov, 09:00").</param>
public sealed record CaptureQuickTime(QuickTime Quick, string Label, DateTimeOffset At, string When);

/// <summary>What saving a line made: the private item, its one step, and what was read, in words.</summary>
/// <param name="Plan">The private item.</param>
/// <param name="Step">Its one step: what "Undo" drops.</param>
/// <param name="Reading">The reading saved, as the preview wrote it.</param>
public sealed record Captured(Plan Plan, StepId Step, string Reading)
{
    /// <summary>
    /// When the line was bound to a meeting for a name that is no alias yet, the offer to
    /// remember that name for the attendee it matched; null otherwise.
    /// </summary>
    public CaptureRemember? Remember { get; init; }
}

/// <summary>
/// The box's one offer to remember a name as a person of the user's list, accepted by adding
/// that person.
/// </summary>
/// <param name="Alias">The name as typed in the line.</param>
/// <param name="Name">The attendee's name, given name first.</param>
/// <param name="Address">The attendee's address.</param>
/// <param name="Text">The offer in words, as the box shows it: "Remember Ele = Elena Rossi?".</param>
public sealed record CaptureRemember(string Alias, string Name, string Address, string Text);
