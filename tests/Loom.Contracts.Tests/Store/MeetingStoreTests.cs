using Loom.Core;
using Loom.Core.MeetingMemory;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Data.Sqlite;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// Meeting memory on the real SQLite engine (schema version 22): one <c>meeting</c>
/// row each (owner, id, subject, start, end, attendees as JSON, where it came from, the calendar event's id, when it was
/// added), its passages in <c>meeting_passage</c> (owner, meeting, number, speaker, offset, text) with the external-content
/// FTS5 index <c>meeting_passage_fts</c> that recall will query, and its decisions in <c>meeting_decision</c>
/// (owner, meeting, id, text, quote, passage). One owner's only; a restart is opening the same file again.
/// </summary>
public sealed class MeetingStoreTests : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly OwnerId Anna = new("anna");
    private static readonly DateTimeOffset Added = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private static readonly Meeting Export = new(
        MeetingId.New(), "Export sync", new DateTimeOffset(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1)),
        new DateTimeOffset(2026, 11, 3, 15, 0, 0, TimeSpan.FromHours(1)), ["Dario Conti", "Elena Rossi"], MeetingOrigin.Pasted, null, Added);

    private static readonly Meeting Review = new(
        MeetingId.New(), "Release review", new DateTimeOffset(2026, 11, 4, 11, 0, 0, TimeSpan.FromHours(1)),
        null, [], MeetingOrigin.Pasted, null, Added.AddMinutes(5));

    private static readonly IReadOnlyList<Passage> ExportPassages =
    [
        new(1, "Elena Rossi", new TimeSpan(0, 0, 0, 3, 120), "Abbiamo deciso perché la retention resta a novanta giorni."),
        new(2, "Dario Conti", new TimeSpan(0, 0, 0, 9, 200), "Fine. I will write the ADR by Friday."),
    ];

    private static readonly IReadOnlyList<Passage> ReviewPassages = [new(1, "Sara Galli", null, "The release goes out on Monday.")];

    private static readonly MeetingDecision Retention = new(MeetingDecisionId.New(), "Retention stays at 90 days", "la retention resta a novanta giorni", 1);

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    public void Dispose() => _folder.Dispose();

    private void Insert(OwnerId owner, Meeting meeting, IReadOnlyList<Passage> passages, params MeetingDecision[] decisions)
    {
        using var store = SqliteStore.Open(DbPath).ForOwner(owner);
        using var tx = store.Begin();
        tx.Meetings.Insert(meeting, passages);
        if (decisions.Length > 0)
        {
            tx.Meetings.AddDecisions(meeting.Id, decisions);
        }

        tx.Commit();
    }

    // Record equality compares lists by reference: a meeting read back is compared field by field.
    private static void AssertSame(Meeting expected, Meeting actual)
    {
        Assert.Equal(expected with { Attendees = [] }, actual with { Attendees = [] });
        Assert.Equal(expected.Attendees, actual.Attendees);
        Assert.Equal(expected.Start.Offset, actual.Start.Offset);
    }

    [Fact]
    public void A_meeting_its_passages_and_its_decisions_read_back_equal_after_a_restart_meetings_latest_start_first()
    {
        Insert(Dario, Export, ExportPassages, Retention);
        Insert(Dario, Review, ReviewPassages);

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var tx = again.Begin();
        var listed = tx.Meetings.List();
        Assert.Equal([Review.Id, Export.Id], listed.Select(m => m.Id));
        AssertSame(Export, tx.Meetings.Get(Export.Id)!);
        AssertSame(Review, tx.Meetings.Get(Review.Id)!);
        Assert.Equal(ExportPassages, tx.Meetings.Passages(Export.Id));
        Assert.Equal(ReviewPassages, tx.Meetings.Passages(Review.Id));
        Assert.Equal([Retention], tx.Meetings.Decisions(Export.Id));
        Assert.Empty(tx.Meetings.Decisions(Review.Id));
        Assert.Null(tx.Meetings.Get(MeetingId.New()));
    }

    [Fact]
    public void Decisions_added_later_follow_those_already_held()
    {
        var later = new MeetingDecision(MeetingDecisionId.New(), "Dario writes the ADR", "I will write the ADR", 2);
        Insert(Dario, Export, ExportPassages, Retention);

        using (var store = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = store.Begin())
        {
            tx.Meetings.AddDecisions(Export.Id, [later]);
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal([Retention, later], read.Meetings.Decisions(Export.Id));
    }

    [Fact]
    public void Deleting_a_meeting_removes_its_passages_and_decisions_once_and_leaves_the_other_meetings()
    {
        Insert(Dario, Export, ExportPassages, Retention);
        Insert(Dario, Review, ReviewPassages);

        using (var store = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = store.Begin())
        {
            Assert.True(tx.Meetings.Delete(Export.Id));
            Assert.False(tx.Meetings.Delete(Export.Id));
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal([Review.Id], read.Meetings.List().Select(m => m.Id));
        Assert.Null(read.Meetings.Get(Export.Id));
        Assert.Empty(read.Meetings.Passages(Export.Id));
        Assert.Empty(read.Meetings.Decisions(Export.Id));
        Assert.Equal(ReviewPassages, read.Meetings.Passages(Review.Id));
        Assert.Equal((0L, 0L), (Count("meeting_passage WHERE meeting_id = '" + Export.Id + "'"), Count("meeting_decision WHERE meeting_id = '" + Export.Id + "'")));
    }

    [Fact]
    public void Another_owner_reads_and_deletes_none_of_the_users_meetings()
    {
        Insert(Dario, Export, ExportPassages, Retention);
        Insert(Anna, Review, ReviewPassages);

        using (var store = SqliteStore.Open(DbPath).ForOwner(Anna))
        using (var tx = store.Begin())
        {
            Assert.Equal([Review.Id], tx.Meetings.List().Select(m => m.Id));
            Assert.Null(tx.Meetings.Get(Export.Id));
            Assert.Empty(tx.Meetings.Passages(Export.Id));
            Assert.Empty(tx.Meetings.Decisions(Export.Id));
            Assert.False(tx.Meetings.Delete(Export.Id));
            tx.Commit();
        }

        using var dario = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = dario.Begin();
        Assert.Equal([Export.Id], read.Meetings.List().Select(m => m.Id));
        Assert.Equal(ExportPassages, read.Meetings.Passages(Export.Id));
        Assert.Equal([Retention], read.Meetings.Decisions(Export.Id));
    }

    [Fact]
    public void Two_owners_may_each_hold_a_meeting_with_the_same_id()
    {
        Insert(Dario, Export, ExportPassages);
        Insert(Anna, Export with { Subject = "Anna's export sync" }, ReviewPassages);

        using var anna = SqliteStore.Open(DbPath).ForOwner(Anna);
        using var tx = anna.Begin();
        Assert.Equal("Anna's export sync", tx.Meetings.Get(Export.Id)!.Subject);
        Assert.Equal(ReviewPassages, tx.Meetings.Passages(Export.Id));
    }

    // The index recall will query: created and kept in step with the passages here,
    // queried only by recall. Read with raw SQL, as recall does; the tokenizer ignores diacritics, as the engine test
    // checks.
    [Fact]
    public void The_passages_are_in_the_full_text_index_and_leave_it_with_their_meeting()
    {
        Insert(Dario, Export, ExportPassages);
        Insert(Dario, Review, ReviewPassages);

        Assert.Equal(["Abbiamo deciso perché la retention resta a novanta giorni."], Matching("perche"));
        Assert.Equal(["The release goes out on Monday."], Matching("release"));

        using (var store = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = store.Begin())
        {
            tx.Meetings.Delete(Export.Id);
            tx.Commit();
        }

        Assert.Empty(Matching("perche"));
        Assert.Equal(["The release goes out on Monday."], Matching("release"));
    }

    private List<string> Matching(string query)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.text FROM meeting_passage_fts f JOIN meeting_passage p ON p.rowid = f.rowid
            WHERE meeting_passage_fts MATCH $query ORDER BY p.rowid
            """;
        command.Parameters.AddWithValue("$query", query);
        using var reader = command.ExecuteReader();
        var texts = new List<string>();
        while (reader.Read())
        {
            texts.Add(reader.GetString(0));
        }

        return texts;
    }

    private long Count(string fromWhere)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM " + fromWhere;
        return (long)command.ExecuteScalar()!;
    }
}
