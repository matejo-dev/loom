using Loom.Core;
using Loom.Core.Calendar;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Data.Sqlite;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// The calendar's current state on the real SQLite engine (schema version 17): the last read with
/// its time and window, each read replacing the one before, no column for an event's summary or location, scoped to its
/// owner. A restart is opening the same file again.
/// </summary>
public sealed class CalendarStoreTests : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly OwnerId Anna = new("anna");
    private static readonly DateTimeOffset Nine = new(2026, 11, 25, 9, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void The_last_read_reads_back_after_a_restart_with_its_time_window_and_events_in_order()
    {
        var sync = FakeCalendar.Event("Billing sync", Nine, TimeSpan.FromMinutes(30));
        var review = FakeCalendar.Event("Ledger review", Nine.AddHours(1), TimeSpan.FromHours(1), "tentative") with
        {
            WebLink = "https://outlook.example.com/calendar/item/AAMkAGEx-evt-2",
            Start = new DateTimeOffset(2026, 11, 25, 11, 0, 0, TimeSpan.FromHours(1)),
        };
        var snapshot = new CalendarSnapshot(Nine.AddMinutes(-5), Nine.AddDays(-1), Nine.AddDays(8), [review, sync]);
        Replace(Dario, snapshot);

        var last = Last(Dario)!;

        Assert.Equal((snapshot.ReadAt, snapshot.From, snapshot.Until), (last.ReadAt, last.From, last.Until));
        Assert.Equal(["Billing sync", "Ledger review"], last.Events.Select(e => e.Subject));
        var read = last.Events[1];
        Assert.Equal((review.Id, review.Start, review.End, review.ShowAs, review.WebLink), (read.Id, read.Start, read.End, read.ShowAs, read.WebLink));
        Assert.Equal(review.Organizer, read.Organizer);
        Assert.Equal(review.Attendees, read.Attendees);
        Assert.Equal((false, false), (read.IsAllDay, read.IsCancelled));
    }

    [Fact]
    public void A_read_replaces_the_one_before_so_an_event_gone_from_the_calendar_is_gone()
    {
        Replace(Dario, new CalendarSnapshot(Nine, Nine.AddDays(-1), Nine.AddDays(8),
            [FakeCalendar.Event("Billing sync", Nine, TimeSpan.FromHours(1)), FakeCalendar.Event("Billing retro", Nine.AddDays(1), TimeSpan.FromHours(1))]));

        Replace(Dario, new CalendarSnapshot(Nine.AddMinutes(30), Nine.AddDays(-1), Nine.AddDays(8),
            [FakeCalendar.Event("Billing sync", Nine.AddHours(2), TimeSpan.FromHours(1), allDay: true)]));

        var last = Last(Dario)!;
        Assert.Equal(Nine.AddMinutes(30), last.ReadAt);
        var only = Assert.Single(last.Events);
        Assert.Equal((Nine.AddHours(2), true), (only.Start, only.IsAllDay));
    }

    [Fact]
    public void Each_owner_sees_only_their_own_calendar_and_none_before_the_first_read()
    {
        Replace(Dario, new CalendarSnapshot(Nine, Nine.AddDays(-1), Nine.AddDays(8), [FakeCalendar.Event("Billing sync", Nine, TimeSpan.FromHours(1))]));

        Assert.Null(Last(Anna));
        Replace(Anna, new CalendarSnapshot(Nine, Nine.AddDays(-1), Nine.AddDays(8), []));
        Assert.Empty(Last(Anna)!.Events);
        Assert.Single(Last(Dario)!.Events);
    }

    [Fact]
    public void The_table_has_no_place_for_an_events_summary_or_location()
    {
        _ = SqliteStore.Open(DbPath);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info('calendar_event')";
        using var reader = command.ExecuteReader();
        var columns = new List<string>();
        while (reader.Read())
        {
            columns.Add(reader.GetString(0));
        }

        Assert.Contains("subject", columns);
        Assert.DoesNotContain(columns, c => c.Contains("summary", StringComparison.Ordinal) || c.Contains("location", StringComparison.Ordinal) || c.Contains("body", StringComparison.Ordinal));
    }

    private void Replace(OwnerId owner, CalendarSnapshot snapshot)
    {
        using var store = SqliteStore.Open(DbPath).ForOwner(owner);
        using var tx = store.Begin();
        tx.Calendar.Replace(snapshot);
        tx.Commit();
    }

    private CalendarSnapshot? Last(OwnerId owner)
    {
        using var store = SqliteStore.Open(DbPath).ForOwner(owner);
        using var tx = store.Begin();
        return tx.Calendar.Last();
    }
}
