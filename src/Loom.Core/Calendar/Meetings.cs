using System.Globalization;
using System.Text.RegularExpressions;
using Loom.Core.Application;
using Loom.Core.People;
using Loom.Core.Plans;

namespace Loom.Core.Calendar;

/// <summary>
/// One meeting loom found with the person a line names: what a meeting trigger
/// is bound to, and what the digest's card offers.
/// </summary>
/// <param name="Id">The calendar's id of the event.</param>
/// <param name="Subject">Its subject.</param>
/// <param name="Start">When it starts.</param>
/// <param name="End">When it ends.</param>
/// <param name="With">The attendee the line named, as the calendar writes the name, with the address.</param>
public sealed record MeetingChoice(string Id, string Subject, DateTimeOffset Start, DateTimeOffset End, CalendarPerson With);

/// <summary>
/// The rules of a line that waits on a meeting with someone: which meetings are with the person the line names, the filter of the background read for
/// that person, and what a read makes of a meeting trigger.
/// </summary>
public static partial class Meetings
{
    /// <summary>How far ahead the read for a person looks.</summary>
    public static readonly TimeSpan ReadAhead = TimeSpan.FromDays(7);

    // The meetings offered for a line: the best guess and the next two.
    private const int MostOffered = 3;

    /// <summary>
    /// The meetings with <paramref name="name"/> among <paramref name="events"/>, best guess first: the events not yet ended
    /// at <paramref name="now"/>, neither cancelled nor all day, with an attendee or organizer who is that person, by start;
    /// at most three, the best guess and the next two. The person is the one whose alias is <paramref name="name"/>, matched
    /// by address; with no such alias, an attendee whose given name or surname, in "Surname, Name", starts with it, ignoring
    /// case.
    /// </summary>
    public static IReadOnlyList<MeetingChoice> With(string name, IReadOnlyList<Person> people, IReadOnlyList<CalendarEvent> events, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(people);
        ArgumentNullException.ThrowIfNull(events);

        var alias = Alias(name, people);
        Func<CalendarPerson, bool> named = alias is null
            ? person => NameStartsWith(person.Name, name)
            : person => string.Equals(person.Address, alias.Address, StringComparison.OrdinalIgnoreCase);

        return
        [
            .. events
                .Where(e => !e.IsCancelled && !e.IsAllDay && e.End > now)
                .OrderBy(e => e.Start)
                .Select(e => (Event: e, With: e.Attendees.Prepend(e.Organizer).FirstOrDefault(named)))
                .Where(m => m.With is not null)
                .Take(MostOffered)
                .Select(m => new MeetingChoice(m.Event.Id, m.Event.Subject, m.Event.Start, m.Event.End, m.With!)),
        ];
    }

    /// <summary>
    /// The <c>attendee</c> filter of the background read for <paramref name="name"/>, which goes into the read's prompt: the
    /// address of the person whose alias it is, only when it has a plain address shape (letters, digits, <c>.</c>,
    /// <c>_</c>, <c>%</c>, <c>+</c>, <c>-</c> and one <c>@</c>); otherwise the name typed, lower case, as part of an address,
    /// only when it is 2 to 40 letters. Null for anything else: then no read for a person is made.
    /// </summary>
    public static string? Filter(string name, IReadOnlyList<Person> people)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(people);

        if (Alias(name, people) is { } alias)
        {
            return PlainAddress().IsMatch(alias.Address) ? alias.Address : null;
        }

        return Letters().IsMatch(name) ? name.ToLowerInvariant() : null;
    }

    /// <summary>
    /// What a read of <paramref name="events"/>, covering <paramref name="from"/> to <paramref name="until"/>, makes of a
    /// meeting trigger not yet latched: the trigger with the end the read gives (the meeting moved); the condition, with the
    /// meeting's subject in its text, when the read gives it cancelled, or covers the whole meeting and no longer has it; the
    /// trigger as it was otherwise. A latched trigger is left as it is.
    /// </summary>
    public static Trigger Follow(MeetingTrigger trigger, IReadOnlyList<CalendarEvent> events, DateTimeOffset from, DateTimeOffset until)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(events);

        if (trigger.LatchedAt is not null)
        {
            return trigger;
        }

        var condition = trigger.Condition ?? $"the meeting with {trigger.With.Name}";
        if (events.FirstOrDefault(e => string.Equals(e.Id, trigger.EventId, StringComparison.Ordinal)) is { } read)
        {
            if (read.IsCancelled)
            {
                return new UserAssertedTrigger($"{condition}: \"{trigger.Subject}\" was cancelled");
            }

            return read.Start == trigger.Start && read.End == trigger.End ? trigger : trigger with { Start = read.Start, End = read.End };
        }

        // The read can establish absence only for a meeting wholly within its window.
        return trigger.Start >= from && trigger.Start < until && trigger.End <= until
            ? new UserAssertedTrigger($"{condition}: \"{trigger.Subject}\" is no longer in the calendar")
            : trigger;
    }

    /// <summary>A meeting's day and times in the user's zone, as the box and the digest write them: "Wed 4 Nov, 14:00–15:00".</summary>
    internal static string When(DateTimeOffset start, DateTimeOffset end, LoomSettings settings) =>
        settings.InUserZone(start).ToString("ddd d MMM, HH:mm", CultureInfo.InvariantCulture) + "–" + Time(end, settings);

    /// <summary>A time of day in the user's zone: "15:00".</summary>
    internal static string Time(DateTimeOffset at, LoomSettings settings) =>
        settings.InUserZone(at).ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>A name as the calendar writes it, "Surname, Name", given name first: "Name Surname". Any other form as it is.</summary>
    internal static string GivenNameFirst(string calendarName)
    {
        ArgumentNullException.ThrowIfNull(calendarName);
        var comma = calendarName.IndexOf(',', StringComparison.Ordinal);
        return comma < 0 ? calendarName.Trim() : $"{calendarName[(comma + 1)..].Trim()} {calendarName[..comma].Trim()}".Trim();
    }

    /// <summary>The person of the user's list whose alias is <paramref name="name"/>, ignoring case; null for none.</summary>
    internal static Person? Alias(string name, IReadOnlyList<Person> people) =>
        people.FirstOrDefault(p => string.Equals(p.Alias, name, StringComparison.OrdinalIgnoreCase));

    // The start of the given name or of the surname in "Surname, Name", ignoring case; never the middle of either. A name
    // written another way is taken as given name first: each of its words may start with it.
    private static bool NameStartsWith(string calendarName, string name)
    {
        var comma = calendarName.IndexOf(',', StringComparison.Ordinal);
        IEnumerable<string> parts = comma < 0
            ? calendarName.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [calendarName[..comma].Trim(), calendarName[(comma + 1)..].Trim()];
        return parts.Any(p => p.StartsWith(name, StringComparison.OrdinalIgnoreCase));
    }

    // An address the read's prompt can quote as it is: letters, digits, '.', '_', '%', '+', '-' and exactly one '@'.
    [GeneratedRegex(@"^[\p{L}\p{Nd}._%+\-]+@[\p{L}\p{Nd}._%+\-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainAddress();

    // A typed name the read's prompt can quote as it is: 2 to 40 letters.
    [GeneratedRegex(@"^\p{L}{2,40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Letters();
}
