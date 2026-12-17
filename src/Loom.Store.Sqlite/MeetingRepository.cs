using Loom.Core;
using Loom.Core.MeetingMemory;
using Loom.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Loom.Store.Sqlite;

/// <summary>
/// Meeting memory (schema version 22, the attendees' addresses from 23, the index's vocabulary from 26): one <c>meeting</c> row each, its passages in
/// <c>meeting_passage</c>, which the triggers of the migration keep in step with the full-text index
/// <c>meeting_passage_fts</c>, and its decisions in <c>meeting_decision</c>. A meeting is deleted with its passages and
/// decisions, children first; nothing else points to it.
/// </summary>
internal sealed class MeetingRepository(Sql sql) : IMeetingRepository
{
    private const string Columns = "id, subject, start_at, end_at, attendees, origin, event_id, added_at, attendee_addresses";

    public void Insert(Meeting meeting, IReadOnlyList<Passage> passages)
    {
        sql.Execute(
            """
            INSERT INTO meeting (owner_id, id, subject, start_at, start_ticks, end_at, attendees, origin, event_id, added_at,
                                 attendee_addresses)
            VALUES (@owner, @id, @subject, @start, @start_ticks, @end, @attendees, @origin, @event, @added_at, @addresses)
            """,
            ("@id", meeting.Id.ToString()),
            ("@subject", meeting.Subject),
            ("@start", Codec.Instant(meeting.Start)),
            ("@start_ticks", meeting.Start.UtcTicks),
            ("@end", Codec.Instant(meeting.End)),
            ("@attendees", Codec.ToJson(meeting.Attendees)),
            ("@origin", Codec.Name(meeting.Origin)),
            ("@event", meeting.EventId),
            ("@added_at", Codec.Instant(meeting.AddedAt)),
            ("@addresses", meeting.AttendeeAddresses.Count == 0 ? null : Codec.ToJson(meeting.AttendeeAddresses)));
        foreach (var passage in passages)
        {
            sql.Execute(
                """
                INSERT INTO meeting_passage (owner_id, meeting_id, number, speaker, offset_ticks, text)
                VALUES (@owner, @meeting, @number, @speaker, @offset, @text)
                """,
                ("@meeting", meeting.Id.ToString()),
                ("@number", passage.Number),
                ("@speaker", passage.Speaker),
                ("@offset", passage.Offset?.Ticks),
                ("@text", passage.Text));
        }
    }

    public Meeting? Get(MeetingId id) =>
        sql.Query($"SELECT {Columns} FROM meeting WHERE owner_id = @owner AND id = @id", Read, ("@id", id.ToString())).SingleOrDefault();

    // Latest start first; of two meetings that started together, the one received later first.
    public IReadOnlyList<Meeting> List() =>
        sql.Query($"SELECT {Columns} FROM meeting WHERE owner_id = @owner ORDER BY start_ticks DESC, rowid DESC", Read);

    public IReadOnlyList<Passage> Passages(MeetingId meeting) => sql.Query(
        """
        SELECT number, speaker, offset_ticks, text FROM meeting_passage
        WHERE owner_id = @owner AND meeting_id = @meeting ORDER BY number
        """,
        r => new Passage(r.GetInt32(0), r.GetString(1), r.IsDBNull(2) ? null : TimeSpan.FromTicks(r.GetInt64(2)), r.GetString(3)),
        ("@meeting", meeting.ToString()));

    public int PassageCount(MeetingId meeting) => sql.Query(
        "SELECT COUNT(*) FROM meeting_passage WHERE owner_id = @owner AND meeting_id = @meeting",
        r => r.GetInt32(0),
        ("@meeting", meeting.ToString())).Single();

    public void AddDecisions(MeetingId meeting, IReadOnlyList<MeetingDecision> decisions)
    {
        foreach (var decision in decisions)
        {
            sql.Execute(
                """
                INSERT INTO meeting_decision (owner_id, meeting_id, id, text, quote, passage)
                VALUES (@owner, @meeting, @id, @text, @quote, @passage)
                """,
                ("@meeting", meeting.ToString()),
                ("@id", decision.Id.ToString()),
                ("@text", decision.Text),
                ("@quote", decision.Quote),
                ("@passage", decision.Passage));
        }
    }

    public IReadOnlyList<MeetingDecision> Decisions(MeetingId meeting) => sql.Query(
        """
        SELECT id, text, quote, passage FROM meeting_decision
        WHERE owner_id = @owner AND meeting_id = @meeting ORDER BY seq
        """,
        r => new MeetingDecision(MeetingDecisionId.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetInt32(3)),
        ("@meeting", meeting.ToString()));

    public bool Delete(MeetingId id)
    {
        (string, object?) meeting = ("@meeting", id.ToString());
        sql.Execute("DELETE FROM meeting_decision WHERE owner_id = @owner AND meeting_id = @meeting", meeting);
        sql.Execute("DELETE FROM meeting_passage WHERE owner_id = @owner AND meeting_id = @meeting", meeting);
        return sql.Execute("DELETE FROM meeting WHERE owner_id = @owner AND id = @meeting", meeting) == 1;
    }

    // Each term becomes one string of FTS5's syntax, its quotes doubled, searched as a prefix, and the strings are joined by OR:
    // inside a string nothing is syntax, so an operator word, a star, a column
    // filter or a parenthesis is only punctuation or the start of a word. A term holding no letter or digit has no word for the
    // tokenizer and is left out; with none left nothing is queried. The owner is filtered on the content table's row, and bm25
    // ranks best first (it is negative, lower is better); of equal ranks, the passage stored first.
    public IReadOnlyList<PassageHit> Search(IReadOnlyList<string> terms, int limit)
    {
        ArgumentNullException.ThrowIfNull(terms);
        var strings = terms
            .Where(term => term.Any(char.IsLetterOrDigit))
            .Select(term => "\"" + term.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"*")
            .ToList();
        if (strings.Count == 0 || limit <= 0)
        {
            return [];
        }

        return sql.Query(
            """
            SELECT p.meeting_id, p.number, p.speaker, p.offset_ticks, p.text
            FROM meeting_passage_fts
            JOIN meeting_passage p ON p.seq = meeting_passage_fts.rowid
            WHERE meeting_passage_fts MATCH @query AND p.owner_id = @owner
            ORDER BY bm25(meeting_passage_fts), p.seq
            LIMIT @limit
            """,
            r => new PassageHit(
                MeetingId.Parse(r.GetString(0)),
                new Passage(r.GetInt32(1), r.GetString(2), r.IsDBNull(3) ? null : TimeSpan.FromTicks(r.GetInt64(3)), r.GetString(4))),
            ("@query", string.Join(" OR ", strings)),
            ("@limit", limit));
    }

    // The owner's words: the vocabulary table of migration 26 lists every occurrence of every
    // word in the index, every owner's, so each occurrence is kept when its doc is one of the owner's passages, and each word
    // answered once. FTS5 offers no filter on doc for this table, so the read walks the whole index once. The owner's passages
    // are a list built once from the owner's index on meeting_passage: a join on seq instead reads every passage's row for
    // every occurrence, about twenty times slower (5.2 s against 0.26 s for 60,000 passages of 20 words).
    public IReadOnlyList<string> Words() => sql.Query(
        """
        SELECT DISTINCT term
        FROM meeting_passage_vocabulary
        WHERE doc IN (SELECT seq FROM meeting_passage WHERE owner_id = @owner)
        """,
        r => r.GetString(0));

    // A meeting with no address (given by hand, or stored before schema 23) keeps the record's default empty list, so that a
    // meeting read back compares equal to the one written.
    private static Meeting Read(SqliteDataReader r)
    {
        var meeting = new Meeting(
            MeetingId.Parse(r.GetString(0)),
            r.GetString(1),
            Codec.Instant(r.GetString(2)),
            Codec.NullableString(r, 3) is { } end ? Codec.Instant(end) : null,
            Codec.FromJson<List<string>>(r.GetString(4)),
            Codec.Enum<MeetingOrigin>(r.GetString(5)),
            Codec.NullableString(r, 6),
            Codec.Instant(r.GetString(7)));
        return Codec.NullableString(r, 8) is { } addresses
            ? meeting with { AttendeeAddresses = Codec.FromJson<List<string>>(addresses) }
            : meeting;
    }
}
