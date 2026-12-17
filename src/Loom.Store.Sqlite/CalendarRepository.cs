using Loom.Core.Calendar;
using Loom.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Loom.Store.Sqlite;

/// <summary>
/// The last read of the calendar (schema version 17): one <c>calendar_read</c> row per owner and the
/// events of that read, each read replacing the one before; since schema version 25, each event with the thread of its
/// Teams meeting chat.
/// </summary>
internal sealed class CalendarRepository(Sql sql) : ICalendarRepository
{
    private const string Columns = "id, subject, start_at, end_at, organizer, attendees, show_as, is_all_day, is_cancelled, web_link, chat_thread";

    public void Replace(CalendarSnapshot snapshot)
    {
        sql.Execute("DELETE FROM calendar_event WHERE owner_id = @owner");
        sql.Execute(
            """
            INSERT INTO calendar_read (owner_id, read_at, window_from, window_until)
            VALUES (@owner, @read_at, @from, @until)
            ON CONFLICT (owner_id) DO UPDATE SET read_at = excluded.read_at, window_from = excluded.window_from, window_until = excluded.window_until
            """,
            ("@read_at", Codec.Instant(snapshot.ReadAt)),
            ("@from", Codec.Instant(snapshot.From)),
            ("@until", Codec.Instant(snapshot.Until)));
        foreach (var e in snapshot.Events)
        {
            sql.Execute(
                """
                INSERT INTO calendar_event (owner_id, id, subject, start_at, start_ticks, end_at, organizer, attendees, show_as,
                                            is_all_day, is_cancelled, web_link, chat_thread, read_at)
                VALUES (@owner, @id, @subject, @start, @start_ticks, @end, @organizer, @attendees, @show_as,
                        @all_day, @cancelled, @web_link, @chat_thread, @read_at)
                """,
                ("@id", e.Id),
                ("@subject", e.Subject),
                ("@start", Codec.Instant(e.Start)),
                ("@start_ticks", e.Start.UtcTicks),
                ("@end", Codec.Instant(e.End)),
                ("@organizer", Codec.ToJson(e.Organizer)),
                ("@attendees", Codec.ToJson(e.Attendees)),
                ("@show_as", e.ShowAs),
                ("@all_day", e.IsAllDay ? 1 : 0),
                ("@cancelled", e.IsCancelled ? 1 : 0),
                ("@web_link", e.WebLink),
                ("@chat_thread", e.ChatThread),
                ("@read_at", Codec.Instant(snapshot.ReadAt)));
        }
    }

    public CalendarSnapshot? Last()
    {
        var reads = sql.Query(
            "SELECT read_at, window_from, window_until FROM calendar_read WHERE owner_id = @owner",
            r => (ReadAt: Codec.Instant(r.GetString(0)), From: Codec.Instant(r.GetString(1)), Until: Codec.Instant(r.GetString(2))));
        if (reads.Count == 0)
        {
            return null;
        }

        var events = sql.Query($"SELECT {Columns} FROM calendar_event WHERE owner_id = @owner ORDER BY start_ticks, id", Read);
        return new CalendarSnapshot(reads[0].ReadAt, reads[0].From, reads[0].Until, events);
    }

    private static CalendarEvent Read(SqliteDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        Codec.Instant(r.GetString(2)),
        Codec.Instant(r.GetString(3)),
        Codec.FromJson<CalendarPerson>(r.GetString(4)),
        Codec.FromJson<List<CalendarPerson>>(r.GetString(5)),
        r.GetString(6),
        r.GetInt64(7) != 0,
        r.GetInt64(8) != 0,
        Codec.NullableString(r, 9))
    {
        ChatThread = Codec.NullableString(r, 10),
    };
}
