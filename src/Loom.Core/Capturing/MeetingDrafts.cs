using System.Globalization;
using System.Text;
using Loom.Core.Application;
using Loom.Core.Calendar;
using Loom.Core.People;
using Loom.Core.Plans;
using Loom.Core.Presenting;

namespace Loom.Core.Capturing;

/// <summary>
/// The Outlook draft of a meeting to set up: which steps have one, and its
/// link. loom proposes no free slot, reads no calendar for it and sends nothing: the link opens
/// Outlook on the web's compose page and the user sends the invite from there.
/// </summary>
internal static class MeetingDrafts
{
    /// <summary>
    /// The draft of a line that sets up a meeting: its subject, its slot (the day and time the line gives and the meeting
    /// length, a day alone, or none), the attendee when the person is an alias of <paramref name="people"/>, and the line as
    /// its body.
    /// </summary>
    public static FlyoutLink Of(MeetingSetUp setUp, string line, IReadOnlyList<Person> people, LoomSettings settings)
    {
        var (start, end) = Slot(setUp, settings);
        return Link(setUp.Subject, start, end, Meetings.Alias(setUp.Person, people)?.Address, line);
    }

    /// <summary>
    /// The draft of <paramref name="step"/> of <paramref name="plan"/>, or null: only a <c>prepare_meeting</c> step has one.
    /// A line written down that still reads as setting up a meeting gets it as its preview did, read again at the time it was
    /// written so that "giovedì" stays the Thursday it meant, with the attendee looked up now. An extracted step gets
    /// it when one of its references is a person of <paramref name="people"/>, by alias or name ignoring case: the
    /// step's words as the subject, the plan's other steps as the body, no slot.
    /// </summary>
    public static FlyoutLink? Of(Step step, Plan plan, IReadOnlyList<Person> people, LoomSettings settings)
    {
        if (step.Action != StepAction.PrepareMeeting)
        {
            return null;
        }

        if (plan.Private)
        {
            return Capture.Read(step.Description, plan.SourceTimestamp, settings).SetUp is { } setUp
                ? Of(setUp, step.Description, people, settings)
                : null;
        }

        var attendee = step.References
            .Select(r => r.Text.Trim())
            .Select(text => people.FirstOrDefault(p =>
                string.Equals(p.Alias, text, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Name, text, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(p => p is not null);
        if (attendee is null)
        {
            return null;
        }

        var body = string.Join("\n", plan.Steps.Where(s => s.Id != step.Id).Select(s => $"- {s.Description}"));
        return Link(step.Description, null, null, attendee.Address, body);
    }

    /// <summary>For a line that sets up a meeting with a name that is no alias of <paramref name="people"/>, that name; else null.</summary>
    public static string? NotInPeople(MeetingSetUp? setUp, IReadOnlyList<Person> people) =>
        setUp is not null && Meetings.Alias(setUp.Person, people) is null ? setUp.Person : null;

    /// <summary>
    /// The link: every value percent-encoded as UTF-8 by RFC 3986, whatever the machine; the parameters in the order subject,
    /// startdt, enddt, to, body, those with no value left out.
    /// </summary>
    public static FlyoutLink Link(string subject, string? start, string? end, string? to, string body)
    {
        var url = new StringBuilder(MeetingDraftLink.Compose);
        var first = true;
        foreach (var (name, value) in new[] { ("subject", subject), ("startdt", start), ("enddt", end), ("to", to), ("body", body) })
        {
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            url.Append(first ? '?' : '&').Append(name).Append('=').Append(Uri.EscapeDataString(value));
            first = false;
        }

        return new FlyoutLink(MeetingDraftLink.Text, url.ToString());
    }

    // The user's wall-clock time with no offset, which Outlook reads in the mailbox's zone: the
    // day and time and the end a meeting length later; a day alone, with no end; or nothing.
    private static (string? Start, string? End) Slot(MeetingSetUp setUp, LoomSettings settings)
    {
        if (setUp.Day is not { } day)
        {
            return (null, null);
        }

        if (setUp.Time is not { } time)
        {
            return (day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), null);
        }

        var start = day.ToDateTime(time, DateTimeKind.Unspecified);
        const string Format = "yyyy-MM-dd'T'HH:mm:ss";
        return (start.ToString(Format, CultureInfo.InvariantCulture), start.Add(settings.MeetingLength).ToString(Format, CultureInfo.InvariantCulture));
    }
}
