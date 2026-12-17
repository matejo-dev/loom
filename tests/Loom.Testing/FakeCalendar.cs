using Loom.Core;
using Loom.Core.Calendar;
using Loom.Core.Intake;

namespace Loom.Testing;

/// <summary>
/// The user's calendar as a test scripts it: each read answers with the next answer queued for reads, each
/// probe with the next queued for probes, and once a queue is empty with <see cref="Calendar"/>, or an empty probe. It
/// records the window of every read and counts the probes. A read for a person answers the next answer queued
/// for such reads, and once none is queued the events of <see cref="Calendar"/> whose organizer's or an attendee's address
/// contains the filter, ignoring case, as the connector's <c>attendee</c> filter does; it records the filter and the window.
/// </summary>
public sealed class FakeCalendar : ICalendarSource
{
    private readonly Queue<CalendarRead> _reads = new();
    private readonly Queue<CalendarRead> _probes = new();
    private readonly List<(DateTimeOffset From, DateTimeOffset Until)> _windows = [];
    private readonly Queue<CalendarRead> _readsWith = new();
    private readonly List<(string Attendee, DateTimeOffset From, DateTimeOffset Until)> _attendeeReads = [];
    private readonly Lock _lock = new();
    private int _probed;

    public SourceKey Name { get; } = new("m365-calendar");

    public string DisplayName => "The Outlook calendar";

    /// <summary>What a read answers when nothing is queued: by default an empty calendar.</summary>
    public CalendarRead Calendar { get; set; } = CalendarRead.Ok([]);

    /// <summary>The window of every read, in order.</summary>
    public IReadOnlyList<(DateTimeOffset From, DateTimeOffset Until)> Reads
    {
        get
        {
            lock (_lock)
            {
                return [.. _windows];
            }
        }
    }

    /// <summary>The filter and the window of every read for a person, in order.</summary>
    public IReadOnlyList<(string Attendee, DateTimeOffset From, DateTimeOffset Until)> AttendeeReads
    {
        get
        {
            lock (_lock)
            {
                return [.. _attendeeReads];
            }
        }
    }

    /// <summary>How many probes were asked.</summary>
    public int Probes
    {
        get
        {
            lock (_lock)
            {
                return _probed;
            }
        }
    }

    /// <summary>Every read from now on answers these events.</summary>
    public FakeCalendar Holding(params CalendarEvent[] events)
    {
        Calendar = CalendarRead.Ok(events);
        return this;
    }

    /// <summary>Queues the answer of the next read.</summary>
    public FakeCalendar ThenRead(CalendarRead answer)
    {
        lock (_lock)
        {
            _reads.Enqueue(answer);
        }

        return this;
    }

    /// <summary>Queues the answer of the next read for a person.</summary>
    public FakeCalendar ThenReadWith(CalendarRead answer)
    {
        lock (_lock)
        {
            _readsWith.Enqueue(answer);
        }

        return this;
    }

    /// <summary>Queues the answer of the next probe.</summary>
    public FakeCalendar ThenProbe(CalendarRead answer)
    {
        lock (_lock)
        {
            _probes.Enqueue(answer);
        }

        return this;
    }

    public Task<CalendarRead> ReadAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _windows.Add((from, until));
            return Task.FromResult(_reads.Count > 0 ? _reads.Dequeue() : Calendar);
        }
    }

    public Task<CalendarRead> ReadWithAsync(string attendee, DateTimeOffset from, DateTimeOffset until, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _attendeeReads.Add((attendee, from, until));
            if (_readsWith.Count > 0)
            {
                return Task.FromResult(_readsWith.Dequeue());
            }

            return Task.FromResult(Calendar.Failure is not null
                ? Calendar
                : Calendar with
                {
                    Events =
                    [
                        .. Calendar.Events.Where(e => e.Attendees.Prepend(e.Organizer)
                            .Any(p => p.Address.Contains(attendee, StringComparison.OrdinalIgnoreCase))),
                    ],
                });
        }
    }

    public Task<CalendarRead> ProbeAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _probed++;
            return Task.FromResult(_probes.Count > 0 ? _probes.Dequeue() : CalendarRead.Ok([]));
        }
    }

    /// <summary>The connector is gone.</summary>
    public static CalendarRead NotAvailable { get; } =
        CalendarRead.Failed(SourceFailureKind.NotAvailable, "the Microsoft 365 connector's calendar tool is not offered");

    /// <summary>A read stopped at its init because Claude Code offered a tool that is not a read.</summary>
    public static CalendarRead NotReadOnly { get; } =
        CalendarRead.Failed(SourceFailureKind.NotReadOnly, "Claude Code offered tools that are not reads: mcp__claude_ai_Microsoft_365__teams_send_chat_message");

    /// <summary>One event, invented, in the shape the adapter keeps.</summary>
    public static CalendarEvent Event(
        string subject, DateTimeOffset start, TimeSpan length, string showAs = "busy", bool allDay = false, bool cancelled = false) => new(
        "evt-" + subject.Replace(' ', '-').ToLowerInvariant(),
        subject,
        start,
        start + length,
        new CalendarPerson("Rossi, Elena", "elena.rossi@example.com"),
        [new CalendarPerson("Conti, Dario", "dario.conti@example.com")],
        showAs,
        allDay,
        cancelled,
        null);

    /// <summary>
    /// One meeting, invented, with its own id, organised by Paolo Neri, with the user (Dario Conti) and the attendees given,
    /// in the shape the adapter keeps. Every name is invented.
    /// </summary>
    public static CalendarEvent Meeting(
        string id, string subject, DateTimeOffset start, TimeSpan length, CalendarPerson[] attendees, bool cancelled = false, bool allDay = false, string showAs = "busy") => new(
        id,
        subject,
        start,
        start + length,
        Paolo,
        [new CalendarPerson("Conti, Dario", "dario.conti@example.com"), .. attendees],
        showAs,
        allDay,
        cancelled,
        null);

    /// <summary>Paolo Neri, who organises <see cref="Meeting"/>s.</summary>
    public static CalendarPerson Paolo { get; } = new("Neri, Paolo", "paolo.neri@example.com");

    /// <summary>Sara Galli: a line names her "Sara", or "Gal" (her surname's start).</summary>
    public static CalendarPerson Sara { get; } = new("Galli, Sara", "sara.galli@example.com");

    /// <summary>Elena Rossi: a line names her "Ele", the start of her given name.</summary>
    public static CalendarPerson Elena { get; } = new("Rossi, Elena", "elena.rossi@example.com");

    /// <summary>Marco Bianchi, whom the tests' people call "Capo": his name does not start with the alias.</summary>
    public static CalendarPerson Marco { get; } = new("Bianchi, Marco", "m.bianchi@example.com");
}
