using Loom.Core;
using Loom.Core.Calendar;
using Loom.Core.MeetingMemory;
using Loom.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Loom.Store.Sqlite;

/// <summary>
/// The transcript watches (schema version 23): one <c>transcript_watch</c> row per calendar
/// event watched, with its owner, listed latest start first; since schema version 27 with its meeting's chat thread, its
/// source, its move and the other source's answer.
/// </summary>
internal sealed class TranscriptWatchRepository(Sql sql) : ITranscriptWatchRepository
{
    private const string Columns =
        "event_id, subject, start_at, end_at, attendees, state, tries, last_try_at, last_outcome, meeting_id, opened_at, closed_at, "
        + "chat_thread, source, moved_at, other_answer";

    public void Insert(TranscriptWatch watch) => sql.Execute(
        """
        INSERT INTO transcript_watch (owner_id, event_id, subject, start_at, start_ticks, end_at, attendees, state, tries,
                                      last_try_at, last_outcome, meeting_id, opened_at, closed_at, chat_thread, source,
                                      moved_at, other_answer)
        VALUES (@owner, @event, @subject, @start, @start_ticks, @end, @attendees, @state, @tries,
                @last_try_at, @last_outcome, @meeting, @opened_at, @closed_at, @chat_thread, @source,
                @moved_at, @other_answer)
        """,
        Parameters(watch));

    public void Update(TranscriptWatch watch) => sql.Execute(
        """
        UPDATE transcript_watch SET subject = @subject, start_at = @start, start_ticks = @start_ticks, end_at = @end,
                                    attendees = @attendees, state = @state, tries = @tries, last_try_at = @last_try_at,
                                    last_outcome = @last_outcome, meeting_id = @meeting, opened_at = @opened_at,
                                    closed_at = @closed_at, chat_thread = @chat_thread, source = @source,
                                    moved_at = @moved_at, other_answer = @other_answer
        WHERE owner_id = @owner AND event_id = @event
        """,
        Parameters(watch));

    public TranscriptWatch? Get(string eventId) => sql.Query(
        $"SELECT {Columns} FROM transcript_watch WHERE owner_id = @owner AND event_id = @event",
        Read,
        ("@event", eventId)).SingleOrDefault();

    // Latest start first; of two watches that start together, the one opened later first.
    public IReadOnlyList<TranscriptWatch> List() =>
        sql.Query($"SELECT {Columns} FROM transcript_watch WHERE owner_id = @owner ORDER BY start_ticks DESC, rowid DESC", Read);

    private static (string, object?)[] Parameters(TranscriptWatch watch) =>
    [
        ("@event", watch.Event),
        ("@subject", watch.Subject),
        ("@start", Codec.Instant(watch.Start)),
        ("@start_ticks", watch.Start.UtcTicks),
        ("@end", Codec.Instant(watch.End)),
        ("@attendees", Codec.ToJson(watch.Attendees)),
        ("@state", Codec.Name(watch.State)),
        ("@tries", watch.Tries),
        ("@last_try_at", Codec.Instant(watch.LastTryAt)),
        ("@last_outcome", watch.LastOutcome is { } outcome ? Codec.Name(outcome) : null),
        ("@meeting", watch.Meeting?.ToString()),
        ("@opened_at", Codec.Instant(watch.OpenedAt)),
        ("@closed_at", Codec.Instant(watch.ClosedAt)),
        ("@chat_thread", watch.ChatThread),
        ("@source", Codec.Name(watch.Source)),
        ("@moved_at", Codec.Instant(watch.MovedAt)),
        ("@other_answer", Codec.Name(watch.OtherAnswer)),
    ];

    private static TranscriptWatch Read(SqliteDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        Codec.Instant(r.GetString(2)),
        Codec.Instant(r.GetString(3)),
        Codec.FromJson<List<CalendarPerson>>(r.GetString(4)),
        Codec.Enum<TranscriptWatchState>(r.GetString(5)),
        r.GetInt32(6),
        Codec.NullableString(r, 7) is { } lastTry ? Codec.Instant(lastTry) : null,
        Codec.NullableString(r, 8) is { } outcome ? Codec.Enum<TranscriptReadOutcome>(outcome) : null,
        Codec.NullableString(r, 9) is { } meeting ? MeetingId.Parse(meeting) : null,
        Codec.Instant(r.GetString(10)),
        Codec.NullableString(r, 11) is { } closed ? Codec.Instant(closed) : null)
    {
        ChatThread = Codec.NullableString(r, 12),
        Source = Codec.Enum<TranscriptService>(r.GetString(13)),
        MovedAt = Codec.NullableString(r, 14) is { } moved ? Codec.Instant(moved) : null,
        OtherAnswer = Codec.Enum<OtherSourceAnswer>(r.GetString(15)),
    };
}
