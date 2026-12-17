using Loom.Core;
using Loom.Core.Calendar;
using Loom.Core.MeetingMemory;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Data.Sqlite;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// The transcript watches on the real SQLite engine (schema version 23): one
/// <c>transcript_watch</c> row per calendar event watched (owner, the event's id, subject, start, end, attendees as JSON,
/// state, tries, the last try's time and outcome, the meeting once found or pasted, opened and closed times). One owner's only;
/// a restart is opening the same file again. A meeting of meeting memory from Teams keeps its origin and its
/// attendees' addresses.
/// </summary>
public sealed class TranscriptWatchStoreTests : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly OwnerId Anna = new("anna");
    private static readonly DateTimeOffset Opened = new(2026, 11, 4, 11, 5, 0, TimeSpan.Zero);

    private static readonly CalendarPerson[] People =
    [
        new("Neri, Paolo", "paolo.neri@example.com"),
        new("Conti, Dario", "dario.conti@example.com"),
        new("Galli, Sara", "sara.galli@example.com"),
    ];

    private static readonly TranscriptWatch Export = new(
        "AAMkAGEx-evt-7/Qx+v==", "Export sync", new DateTimeOffset(2026, 11, 4, 10, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 4, 11, 0, 0, TimeSpan.Zero),
        People, TranscriptWatchState.Waiting, 1, Opened, TranscriptReadOutcome.NotYet, null, Opened, null);

    private static readonly TranscriptWatch Review = new(
        "AAMkAGEx-evt-8", "Ledger review", new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 4, 12, 30, 0, TimeSpan.Zero),
        [], TranscriptWatchState.Waiting, 0, null, null, null, Opened.AddHours(1).AddMinutes(30), null);

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    public void Dispose() => _folder.Dispose();

    private void Write(OwnerId owner, Action<Loom.Core.Storage.IStoreTransaction> write)
    {
        using var store = SqliteStore.Open(DbPath).ForOwner(owner);
        using var tx = store.Begin();
        write(tx);
        tx.Commit();
    }

    // Record equality compares lists by reference: a watch read back is compared field by field.
    private static void AssertSame(TranscriptWatch expected, TranscriptWatch? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected with { Attendees = [] }, actual with { Attendees = [] });
        Assert.Equal(expected.Attendees, actual.Attendees);
    }

    [Fact]
    public void A_watch_reads_back_equal_after_a_restart_and_the_watches_are_listed_latest_start_first()
    {
        Write(Dario, tx =>
        {
            tx.TranscriptWatches.Insert(Export);
            tx.TranscriptWatches.Insert(Review);
        });

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        AssertSame(Export, read.TranscriptWatches.Get(Export.Event));
        AssertSame(Review, read.TranscriptWatches.Get(Review.Event));
        Assert.Equal([Review.Event, Export.Event], read.TranscriptWatches.List().Select(w => w.Event));
        Assert.Null(read.TranscriptWatches.Get("AAMkAGEx-evt-unknown"));
    }

    [Theory]
    [InlineData(TranscriptWatchState.Found)]
    [InlineData(TranscriptWatchState.NotOnline)]
    [InlineData(TranscriptWatchState.Missing)]
    [InlineData(TranscriptWatchState.Skipped)]
    [InlineData(TranscriptWatchState.Pasted)]
    [InlineData(TranscriptWatchState.Cancelled)]
    public void An_update_replaces_the_watch_of_its_event_whatever_state_it_reaches(TranscriptWatchState state)
    {
        Write(Dario, tx => tx.TranscriptWatches.Insert(Export));
        var meeting = state is TranscriptWatchState.Found or TranscriptWatchState.Pasted ? MeetingId.New() : (MeetingId?)null;
        var closed = state == TranscriptWatchState.Missing ? (DateTimeOffset?)null : Opened.AddMinutes(15);
        var updated = Export with
        {
            State = state,
            Tries = 2,
            LastTryAt = Opened.AddMinutes(15),
            LastOutcome = TranscriptReadOutcome.Found,
            Meeting = meeting,
            End = Export.End.AddMinutes(30),
            ClosedAt = closed,
        };

        Write(Dario, tx => tx.TranscriptWatches.Update(updated));

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        AssertSame(updated, read.TranscriptWatches.Get(Export.Event));
        Assert.Single(read.TranscriptWatches.List());
    }

    [Fact]
    public void Another_owner_reads_none_of_the_users_watches_and_may_watch_the_same_event()
    {
        Write(Dario, tx => tx.TranscriptWatches.Insert(Export));
        var hers = Export with { Subject = "Export sync (Anna)", Attendees = [] };

        using (var anna = SqliteStore.Open(DbPath).ForOwner(Anna))
        using (var tx = anna.Begin())
        {
            Assert.Null(tx.TranscriptWatches.Get(Export.Event));
            Assert.Empty(tx.TranscriptWatches.List());
            tx.TranscriptWatches.Insert(hers);
            tx.Commit();
        }

        using var dario = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var mine = dario.Begin();
        AssertSame(Export, mine.TranscriptWatches.Get(Export.Event));
        Assert.Equal(["Export sync"], mine.TranscriptWatches.List().Select(w => w.Subject));
    }

    [Fact]
    public void The_watches_table_carries_the_owner_and_the_store_is_at_schema_version_23()
    {
        SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 23, "the transcript watches need a schema version after 22");
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info('transcript_watch')";
        var columns = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                columns.Add(reader.GetString(0));
            }
        }

        Assert.Contains("owner_id", columns);
    }

    [Fact]
    public void A_meeting_from_teams_reads_back_with_its_origin_its_event_and_its_attendees_addresses()
    {
        var meeting = new Meeting(
            MeetingId.New(), "Export sync", Export.Start, Export.End, ["Paolo Neri", "Dario Conti", "Sara Galli"], MeetingOrigin.Teams, Export.Event, Opened)
        {
            AttendeeAddresses = ["paolo.neri@example.com", "dario.conti@example.com", "sara.galli@example.com"],
        };
        Write(Dario, tx => tx.Meetings.Insert(meeting, [new Passage(1, "Dario Conti", TimeSpan.FromSeconds(9), "I will write the ADR tomorrow.")]));

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        var back = read.Meetings.Get(meeting.Id)!;
        Assert.Equal((MeetingOrigin.Teams, Export.Event), (back.Origin, back.EventId));
        Assert.Equal(meeting.Attendees, back.Attendees);
        Assert.Equal(meeting.AttendeeAddresses, back.AttendeeAddresses);
    }

    // A watch keeps its meeting's chat thread, the source it is trying,
    // when it moved to the other source and what that source answered, through an insert, an update and a restart.
    [Theory]
    [InlineData(OtherSourceAnswer.Unknown)]
    [InlineData(OtherSourceAnswer.HasIt)]
    [InlineData(OtherSourceAnswer.None)]
    public void A_watch_reads_back_with_its_chat_thread_its_source_its_move_and_the_other_sources_answer(OtherSourceAnswer answer)
    {
        var onTeams = Export with { ChatThread = "19:meeting_ZXhwb3J0LXN5bmM@thread.v2", OtherAnswer = answer };
        Write(Dario, tx => tx.TranscriptWatches.Insert(onTeams));
        using (var store = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = store.Begin())
        {
            AssertSame(onTeams, tx.TranscriptWatches.Get(Export.Event));
        }

        var moved = onTeams with { Source = TranscriptService.Fireflies, MovedAt = Opened.AddHours(1), State = TranscriptWatchState.Waiting };
        Write(Dario, tx => tx.TranscriptWatches.Update(moved));

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        AssertSame(moved, read.TranscriptWatches.Get(Export.Event));
    }

    [Fact]
    public void A_meeting_from_fireflies_reads_back_with_its_origin_its_event_and_its_attendees_addresses()
    {
        var meeting = new Meeting(
            MeetingId.New(), "Export sync", Export.Start, Export.End, ["Paolo Neri", "Dario Conti", "Sara Galli"], MeetingOrigin.Fireflies, Export.Event, Opened)
        {
            AttendeeAddresses = ["paolo.neri@example.com", "dario.conti@example.com", "sara.galli@example.com"],
        };
        Write(Dario, tx => tx.Meetings.Insert(meeting, [new Passage(1, "Dario Conti", TimeSpan.FromSeconds(16), "I will write the ADR tomorrow.")]));

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        var back = read.Meetings.Get(meeting.Id)!;
        Assert.Equal((MeetingOrigin.Fireflies, Export.Event), (back.Origin, back.EventId));
        Assert.Equal(meeting.AttendeeAddresses, back.AttendeeAddresses);
    }
}
