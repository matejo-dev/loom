using System.Text.Json;
using System.Text.RegularExpressions;
using Loom.Core.Calendar;

namespace Loom.Sources.M365;

/// <summary>
/// One page of <c>outlook_calendar_search</c>'s answer: its events as loom keeps them and the offset of the next page, or
/// why the answer is not understood. The tool's result is a list of text blocks, each one JSON object: an event, or last
/// the page's closing item, <c>{"moreResults":true,"nextOffset":3,"totalResultCount":29,"note":…}</c> when more pages
/// follow and <c>{"totalResultCount":29}</c> on the last.
/// </summary>
/// <param name="Events">The events of the page.</param>
/// <param name="NextOffset">The offset of the next page; null on the last.</param>
/// <param name="Failure">Why the page is not understood; null when it is.</param>
internal sealed partial record CalendarPage(IReadOnlyList<CalendarEvent> Events, int? NextOffset, string? Failure)
{
    /// <summary>The page in the texts of one tool result. Never keeps an event's <c>summary</c> nor its <c>location</c>.</summary>
    public static CalendarPage Parse(IReadOnlyList<string> texts, Func<string, TimeZoneInfo?> findZone)
    {
        var reader = new Reader(findZone);
        foreach (var text in texts)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(text);
            }
            catch (JsonException)
            {
                // Only the start of the text, which is the tool's own words when it is not JSON, never a calendar.
                return Failed("a result of the calendar tool is not JSON: " + (text.Length <= 60 ? text : text[..60] + "…"));
            }

            using (document)
            {
                if (reader.Item(document.RootElement) is { } failure)
                {
                    return Failed(failure);
                }
            }
        }

        return new CalendarPage(reader.Events, reader.NextOffset, null);
    }

    /// <summary>
    /// The offset still to read when the pages read so far, following each page's <c>nextOffset</c> from the first, do not
    /// reach a last page; null when they do.
    /// </summary>
    public static int? Follow(IReadOnlyDictionary<int, CalendarPage> pages)
    {
        var offset = 0;
        while (pages.TryGetValue(offset, out var page))
        {
            // A next offset that does not move forward would never end: the page is taken as the last.
            if (page.NextOffset is not { } next || next <= offset)
            {
                return null;
            }

            offset = next;
        }

        return offset;
    }

    private static CalendarPage Failed(string failure) => new([], null, failure);

    private sealed partial class Reader(Func<string, TimeZoneInfo?> findZone)
    {
        [GeneratedRegex(@"meetup-join/(?<thread>[^/\s?#""'<>]+)", RegexOptions.CultureInvariant)]
        private static partial Regex JoinLink();

        public List<CalendarEvent> Events { get; } = [];

        public int? NextOffset { get; private set; }

        // One text block is one item: an event, which has an id, or the closing item of a page, which has no id and says how
        // many events match and, when more follow, the next offset. A failure's reason or null.
        public string? Item(JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return "a text block of the calendar tool's result is not one JSON object";
            }

            if (item.TryGetProperty("id", out _))
            {
                return Event(item);
            }

            if (!item.TryGetProperty("totalResultCount", out _) && !item.TryGetProperty("moreResults", out _) && !item.TryGetProperty("nextOffset", out _))
            {
                return "an item of the calendar tool's result is neither an event nor the end of a page";
            }

            var more = !item.TryGetProperty("moreResults", out var moreResults) || moreResults.ValueKind != JsonValueKind.False;
            if (more && item.TryGetProperty("nextOffset", out var next) && next.ValueKind != JsonValueKind.Null)
            {
                if (!next.TryGetInt32(out var offset))
                {
                    return "the calendar tool's nextOffset is not a number";
                }

                NextOffset = offset;
            }

            return null;
        }

        private string? Event(JsonElement e)
        {
            var id = String(e, "id");
            if (id is null || !e.TryGetProperty("start", out var start) || !e.TryGetProperty("end", out var end))
            {
                return "an event of the calendar lacks its id, start or end";
            }

            var (from, fromFailure) = Instant(start);
            var (until, untilFailure) = Instant(end);
            if ((fromFailure ?? untilFailure) is { } failure)
            {
                return failure;
            }

            Events.Add(new CalendarEvent(
                id,
                String(e, "subject") ?? "",
                from,
                until,
                Organizer(e),
                e.TryGetProperty("namedAttendees", out var attendees) && attendees.ValueKind == JsonValueKind.Array
                    ? [.. attendees.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.Object).Select(a => new CalendarPerson(String(a, "name") ?? "", String(a, "address") ?? ""))]
                    : [],
                String(e, "showAs") ?? "",
                Bool(e, "isAllDay"),
                Bool(e, "isCancelled"),
                String(e, "webLink"))
            {
                ChatThread = ChatThread(String(e, "summary")),
            });
            return null;
        }

        // The thread of the meeting's chat, which its Teams join link in the summary carries encoded
        // (…/l/meetup-join/19%3ameeting_…%40thread.v2/…): decoded, and only when it is a thread.
        // Nothing else of the summary or the link is kept.
        private static string? ChatThread(string? summary)
        {
            if (summary is null || JoinLink().Match(summary) is not { Success: true } link)
            {
                return null;
            }

            var thread = Uri.UnescapeDataString(link.Groups["thread"].Value);
            return thread.StartsWith("19:", StringComparison.Ordinal) ? thread : null;
        }

        // A time pair as an instant; the pair's text in the failure, never the event's.
        private (DateTimeOffset At, string? Failure) Instant(JsonElement pair)
        {
            var dateTime = pair.ValueKind == JsonValueKind.Object ? String(pair, "dateTime") : null;
            var zone = pair.ValueKind == JsonValueKind.Object ? String(pair, "timeZone") : null;
            return dateTime is not null && zone is not null && CalendarTime.ToInstant(dateTime, zone, findZone) is { } at
                ? (at, null)
                : (default, $"an event's time is not understood: '{dateTime}' in the zone '{zone}'");
        }

        // The organizer as the read gave it, an address and a name beside it.
        private static CalendarPerson Organizer(JsonElement e) =>
            new(String(e, "organizerName") ?? "", String(e, "organizer") ?? "");

        private static string? String(JsonElement e, string name) =>
            e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static bool Bool(JsonElement e, string name) =>
            e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    }
}
