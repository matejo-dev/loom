using System.Globalization;
using System.Text.Json;
using Loom.Cli.ClaudeCode;
using Loom.Core;
using Loom.Core.Calendar;
using Loom.Core.Extraction;
using Loom.Core.Intake;

namespace Loom.Sources.M365;

/// <summary>The Microsoft 365 calendar's settings.</summary>
/// <param name="Model">The model every call is pinned to (<c>Operations:ReadCalendar:Model</c>).</param>
/// <param name="ProjectsFolder">
/// Claude Code's projects folder, where it writes a tool result too large for the stream: loom reads such a file
/// only from the folder of its own call, and deletes it.
/// </param>
public sealed record M365CalendarOptions(string Model, string ProjectsFolder)
{
    /// <summary>Finds the time zone an event's time pair names; null when the system does not know it.</summary>
    public Func<string, TimeZoneInfo?> FindZone { get; init; } = CalendarTime.SystemZone;
}

/// <summary>
/// The user's Outlook calendar through Claude Code's Microsoft 365 connector: one <c>claude -p</c> call in
/// stream mode per read, which may call <c>outlook_calendar_search</c> and nothing else, read-only by a deny list built from
/// what the connector offers, and refused at its init event if it offers anything else. What the calendar
/// returns is read from the raw tool results, never from the model's answer. The guard is the one every connector read shares,
/// <see cref="ReadOnlyConnector"/>.
/// </summary>
/// <remarks>
/// The deny list is built by a probe: Claude Code started with every server the user configured and stopped at its init
/// event, before the model's first turn, so that it costs no model call. A read refused at its init, or one that finds the
/// connector gone, drops the list, and the next read probes again first.
/// </remarks>
public sealed class M365Calendar(ClaudeCodeRunner runner, M365CalendarOptions options) : ICalendarSource
{
    /// <summary>The prefix of the connector's tools, the server's name as Claude Code writes it.</summary>
    public const string ServerPrefix = "mcp__claude_ai_Microsoft_365__";

    /// <summary>The one tool a read may call.</summary>
    public const string CalendarTool = ServerPrefix + "outlook_calendar_search";

    // The calendar tool answers at most 25 events per page (its own description).
    private const int PageSize = 25;

    // Calls one read may make to reach the last page when the model stops early: 25 events a page, so more than a hundred
    // events in nine days before a read gives up.
    private const int MostCalls = 5;

    private readonly M365CalendarOptions _options = options;
    private readonly ReadOnlyConnector _connector = ConnectorAnswers.Of(runner, options.Model, CalendarTool, options.ProjectsFolder);

    public SourceKey Name { get; } = new("m365-calendar");

    public string DisplayName => "The Outlook calendar";

    public async Task<CalendarRead> ProbeAsync(CancellationToken cancellationToken) =>
        (await _connector.ProbeAsync(cancellationToken).ConfigureAwait(false)).ToSource() is { } failure
            ? new CalendarRead([], failure, [])
            : CalendarRead.Ok([]);

    public async Task<CalendarRead> ReadAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken cancellationToken)
    {
        var (after, before) = (ToTheSecond(from), ToTheSecond(until));
        if ((await _connector.EnsureProbedAsync(cancellationToken).ConfigureAwait(false)).ToSource() is { } probe)
        {
            return new CalendarRead([], probe, []);
        }

        var pages = new Dictionary<int, CalendarPage>();
        var calls = new List<ProviderCall>();
        var offset = 0;
        for (var made = 0; made < MostCalls; made++)
        {
            var call = await _connector.CallAsync(Prompt(after, before, offset), cancellationToken).ConfigureAwait(false);
            if (Pages(call, calls, pages, after, before, attendee: null) is { } failed)
            {
                return failed;
            }

            if (CalendarPage.Follow(pages) is not { } missing)
            {
                return CalendarRead.Ok(Events(pages), [.. calls]);
            }

            offset = missing;
        }

        return CalendarRead.Failed(
            SourceFailureKind.FormatNotUnderstood,
            string.Create(CultureInfo.InvariantCulture, $"the calendar's pages did not end after {MostCalls} calls (offset {offset} still to read)"),
            [.. calls]);
    }

    /// <remarks>
    /// One call, one page, its <c>nextOffset</c> not followed: the read looks for the next meetings with one person, and the
    /// first 25 are more than the three the digest offers. The filter is quoted into the prompt as given: the core gives only a
    /// plain address or a word of letters.
    /// </remarks>
    public async Task<CalendarRead> ReadWithAsync(string attendee, DateTimeOffset from, DateTimeOffset until, CancellationToken cancellationToken)
    {
        var (after, before) = (ToTheSecond(from), ToTheSecond(until));
        if ((await _connector.EnsureProbedAsync(cancellationToken).ConfigureAwait(false)).ToSource() is { } probe)
        {
            return new CalendarRead([], probe, []);
        }

        var pages = new Dictionary<int, CalendarPage>();
        var calls = new List<ProviderCall>();
        var call = await _connector.CallAsync(PromptWith(attendee, after, before), cancellationToken).ConfigureAwait(false);
        if (Pages(call, calls, pages, after, before, attendee) is { } failed)
        {
            return failed;
        }

        // A model that answered without calling the tool read nothing, which is not "no meeting with that person".
        return pages.Count == 0
            ? CalendarRead.Failed(SourceFailureKind.FormatNotUnderstood, "the read for a person made no calendar search", [.. calls])
            : CalendarRead.Ok(Events(pages), [.. calls]);
    }

    // The pages one call read, added to those read before, and its cost added to the calls; a failure when the call or what
    // it read cannot be used. Every search the call made must have asked what loom asked: the
    // window, and for a read for a person the attendee filter; otherwise its page is not the window's, and the read fails.
    private CalendarRead? Pages(
        ClaudeCodeStreamCall call, List<ProviderCall> calls, Dictionary<int, CalendarPage> pages, DateTimeOffset from, DateTimeOffset until, string? attendee)
    {
        var (events, failure) = _connector.Checked(call, calls);
        if (events is null)
        {
            return new CalendarRead([], failure, [.. calls]);
        }

        if (events.ToolCalls.Any(c => c.Name == CalendarTool && !Asks(c.Input, from, until, attendee)))
        {
            return CalendarRead.Failed(
                SourceFailureKind.FormatNotUnderstood,
                attendee is null
                    ? "a calendar search asked another window than the one loom asked"
                    : "a calendar search asked another window or another attendee than the ones loom asked",
                [.. calls]);
        }

        var tools = events.ToolCalls.Where(c => c.Name == CalendarTool && c.Result is not null).ToArray();
        var accepted = tools.TakeWhile(c => !c.Result!.IsError).ToArray();
        // A run can save several pages in one folder.
        return _connector.Oversized.ReadBatch(
            accepted.Select(c => c.Result!.Texts).ToArray(), ReadPages, NotUnderstood);

        CalendarRead NotUnderstood(string detail) =>
            CalendarRead.Failed(SourceFailureKind.FormatNotUnderstood, detail, [.. calls]);

        CalendarRead? ReadPages(IReadOnlyList<IReadOnlyList<string>> results)
        {
            for (var i = 0; i < results.Count; i++)
            {
                var page = CalendarPage.Parse(results[i], _options.FindZone);
                if (page.Failure is { } notUnderstood)
                {
                    return NotUnderstood(notUnderstood);
                }

                pages[accepted[i].InputNumber("offset") ?? 0] = page;
            }

            return accepted.Length == tools.Length
                ? null
                : new CalendarRead([], _connector.ToolError(tools[accepted.Length]).ToSource(), [.. calls]);
        }
    }

    // A search with the arguments loom asked: every event (query "*"), the window as the same instants as
    // loom's, another offset being the same window, and the attendee filter as given (an address, compared without case)
    // in a read for a person, none in a plain read.
    private static bool Asks(string input, DateTimeOffset from, DateTimeOffset until, string? attendee)
    {
        using var document = JsonDocument.Parse(input);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !(root.TryGetProperty("query", out var query) && query.ValueKind == JsonValueKind.String && query.GetString() == "*")
            || Instant(root, "afterDateTime") != from
            || Instant(root, "beforeDateTime") != until)
        {
            return false;
        }

        var filtered = root.TryGetProperty("attendee", out var asked);
        return attendee is null
            ? !filtered
            : filtered && asked.ValueKind == JsonValueKind.String && string.Equals(asked.GetString(), attendee, StringComparison.OrdinalIgnoreCase);
    }

    // An instant written with its offset, or Z: a time with neither names no instant, and a parser would read it in the
    // machine's own zone, so that the same answer would pass on one machine and fail on another.
    private static DateTimeOffset? Instant(JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { } text && HasOffset(text) && value.TryGetDateTimeOffset(out var at)
            ? at
            : null;

    private static bool HasOffset(string text) =>
        text.EndsWith('Z') || text.EndsWith('z') || (text.Length > 6 && text[^6] is '+' or '-' && text[^3] == ':');

    // The window as the prompt writes it, to the second (Iso below): the core asks with the clock's time, to the tick, and
    // the model's faithful echo of the prompt must be the window checked.
    private static DateTimeOffset ToTheSecond(DateTimeOffset at) => at.AddTicks(-(at.Ticks % TimeSpan.TicksPerSecond));

    // The events of the pages from the first, each once, by start.
    private static List<CalendarEvent> Events(Dictionary<int, CalendarPage> pages) =>
        [.. pages.OrderBy(p => p.Key).SelectMany(p => p.Value.Events).DistinctBy(e => e.Id).OrderBy(e => e.Start)];

    // The dates are the core's, never the model's, so that every call asks for the same window; the model must not restate
    // anything, since loom reads the tool's own results.
    private static string Prompt(DateTimeOffset from, DateTimeOffset until, int offset) => string.Create(
        CultureInfo.InvariantCulture,
        $"Call the Microsoft 365 outlook_calendar_search tool with query '*', afterDateTime '{Iso(from)}', beforeDateTime '{Iso(until)}', limit {PageSize}, order 'oldest', offset {offset}. While a result ends with an item holding nextOffset, call the tool again with the same arguments and offset set to that nextOffset. Do not summarize or restate any data. When finished, reply with exactly: DONE");

    // The read for a person: the same tool and window rules with the connector's attendee filter,
    // the first page only.
    private static string PromptWith(string attendee, DateTimeOffset from, DateTimeOffset until) => string.Create(
        CultureInfo.InvariantCulture,
        $"Call the Microsoft 365 outlook_calendar_search tool once with query '*', attendee '{attendee}', afterDateTime '{Iso(from)}', beforeDateTime '{Iso(until)}', limit {PageSize}, order 'oldest', offset 0. Do not call it again. Do not summarize or restate any data. When finished, reply with exactly: DONE");

    private static string Iso(DateTimeOffset at) => at.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
}

/// <summary>The calendar's time pairs: a wall-clock time and the zone it is in.</summary>
public static class CalendarTime
{
    private static readonly string[] WallClock = ["yyyy-MM-ddTHH:mm:ss.FFFFFFF", "yyyy-MM-ddTHH:mm"];

    /// <summary>
    /// The zone the system knows by <paramref name="id"/>, or null. UTC is known everywhere; other ids depend on the system:
    /// with invariant globalization a Windows system knows Windows ids and a Linux one IANA ids.
    /// </summary>
    public static TimeZoneInfo? SystemZone(string id)
    {
        if (string.Equals(id, "UTC", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// The instant of <paramref name="dateTime"/> read as a wall-clock time in <paramref name="timeZone"/>; null when the
    /// zone is unknown or the text is not a time. A time skipped by a change to summer time, or repeated by the change back,
    /// takes the zone's standard offset.
    /// </summary>
    public static DateTimeOffset? ToInstant(string dateTime, string timeZone, Func<string, TimeZoneInfo?> findZone)
    {
        ArgumentNullException.ThrowIfNull(findZone);
        if (!DateTime.TryParseExact(dateTime, WallClock, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            || findZone(timeZone) is not { } zone)
        {
            return null;
        }

        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
    }
}
