using Loom.Core;
using Loom.Core.MeetingMemory;
using Loom.Store.Sqlite;
using Loom.Testing;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// The search of meeting memory on the real SQLite engine and its FTS5 index <c>meeting_passage_fts</c>: the terms the core picks, each written by the store in FTS5's syntax as a quoted prefix,
/// joined by OR, ranked by <c>bm25</c>, at most the limit, one owner's passages only. A term is searched as words: its
/// quotes, operators and punctuation never fail the query nor change its meaning. Diacritics are folded by the index's
/// tokenizer (<c>unicode61 remove_diacritics 2</c>); a deleted meeting is not found.
/// </summary>
public sealed class MeetingSearchStoreTests : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly OwnerId Anna = new("anna");
    private static readonly DateTimeOffset Added = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private static readonly Meeting Export = new(
        MeetingId.New(), "Export sync", new DateTimeOffset(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1)),
        null, [], MeetingOrigin.Pasted, null, Added);

    private static readonly Meeting Review = new(
        MeetingId.New(), "Release review", new DateTimeOffset(2026, 11, 4, 11, 0, 0, TimeSpan.FromHours(1)),
        null, [], MeetingOrigin.Pasted, null, Added.AddMinutes(5));

    private static readonly IReadOnlyList<Passage> ExportPassages =
    [
        new(1, "Elena Rossi", TimeSpan.FromSeconds(3), "We keep the retention of the export files at ninety days."),
        new(2, "Dario Conti", TimeSpan.FromSeconds(9), "The retention of the ledger stays as it is."),
        new(3, "Sara Galli", TimeSpan.FromSeconds(15), "The export queue is near its limit, and the migration waits."),
        new(4, "Elena Rossi", TimeSpan.FromSeconds(21), "La qualità del dato è buona, perché il controllo passa."),
        new(5, "Dario Conti", TimeSpan.FromSeconds(30), "Nothing else from me."),
    ];

    private static readonly IReadOnlyList<Passage> ReviewPassages =
    [
        new(1, "Sara Galli", null, "The release goes out on Monday with the export fix."),
    ];

    private readonly TempFolder _folder = new();

    public MeetingSearchStoreTests()
    {
        Insert(Dario, Export, ExportPassages);
        Insert(Dario, Review, ReviewPassages);
    }

    private string DbPath => _folder.File("loom.db");

    public void Dispose() => _folder.Dispose();

    private void Insert(OwnerId owner, Meeting meeting, IReadOnlyList<Passage> passages)
    {
        using var store = SqliteStore.Open(DbPath).ForOwner(owner);
        using var tx = store.Begin();
        tx.Meetings.Insert(meeting, passages);
        tx.Commit();
    }

    private IReadOnlyList<PassageHit> Search(OwnerId owner, int limit, params string[] terms)
    {
        using var store = SqliteStore.Open(DbPath).ForOwner(owner);
        using var tx = store.Begin();
        return tx.Meetings.Search(terms, limit);
    }

    private IReadOnlyList<(MeetingId Meeting, int Number)> Found(params string[] terms) =>
        [.. Search(Dario, 8, terms).Select(h => (h.Meeting, h.Passage.Number))];

    // The passages found whatever their rank: a meeting id has no order of its own, so the set is compared.
    private static void AssertFound(IEnumerable<(MeetingId, int)> expected, IEnumerable<(MeetingId, int)> actual)
    {
        var found = actual.ToList();
        Assert.Equal(found.Count, found.Distinct().Count());
        Assert.True(expected.ToHashSet().SetEquals(found), $"found {string.Join(", ", found)}");
    }

    [Fact]
    public void Each_term_is_searched_as_a_prefix_and_any_term_finds_a_passage_whole_with_its_meeting()
    {
        var hits = Search(Dario, 8, "migrat", "ledger");

        AssertFound([(Export.Id, 2), (Export.Id, 3)], hits.Select(h => (h.Meeting, h.Passage.Number)));
        Assert.Equal(ExportPassages[2], hits.Single(h => h.Passage.Number == 3).Passage);
    }

    [Fact]
    public void Passages_are_ranked_by_bm25_best_first_a_passage_holding_more_terms_before_one_holding_fewer()
    {
        var hits = Found("retention", "export", "files");

        Assert.Equal((Export.Id, 1), hits[0]);
        AssertFound([(Export.Id, 1), (Export.Id, 2), (Export.Id, 3), (Review.Id, 1)], hits);
    }

    [Fact]
    public void At_most_the_limit_is_kept_the_best_ones()
    {
        var all = Found("retention", "export", "files");

        var two = Search(Dario, 2, "retention", "export", "files").Select(h => (h.Meeting, h.Passage.Number));

        Assert.Equal(all.Take(2), two);
    }

    [Fact]
    public void Case_and_diacritics_are_ignored_both_ways()
    {
        Assert.Equal([(Export.Id, 4)], Found("qualita"));
        Assert.Equal([(Export.Id, 4)], Found("perche"));
        Assert.Equal([(Export.Id, 4)], Found("DATO"));
        Assert.Equal([(Export.Id, 4)], Found("contròllo"));
    }

    // Each term is one quoted string of FTS5, its quotes doubled, searched as a prefix: the words it holds, in their order.
    public static TheoryData<string, int[]> Operators => new()
    {
        // A quote around a term changes nothing; one inside it splits its words.
        { "\"migration\"", [3] },
        { "migra\"tion", [] },

        // A star, an operator word or a parenthesis is not syntax: an operator is the start of a word ("NOT" of "Nothing").
        { "migration*", [3] },
        { "NEAR", [3] },
        { "(migration)", [3] },
        { "NOT", [5] },
        { "AND", [3] },
        { "OR", [] },

        // A column filter is not one: read as one, the first would find passage 3.
        { "text:migration", [] },
        { "owner_id:dario", [] },

        // A term holding no word finds nothing.
        { "-", [] },
        { "\"", [] },
        { "*", [] },
        { "()", [] },
        { ":", [] },
    };

    [Theory]
    [MemberData(nameof(Operators))]
    public void A_term_holding_the_syntax_of_fts5_is_searched_as_its_words_and_never_fails(string term, int[] passages)
    {
        var hits = Found(term);

        AssertFound(passages.Select(n => (Export.Id, n)), hits);
    }

    [Fact]
    public void A_term_with_operators_beside_plain_terms_changes_nothing_the_plain_terms_find()
    {
        Assert.Equal(Found("ledger"), Found("ledger", "-", "\"", "*", "()"));
        AssertFound(Found("ledger", "monday").Concat(Found("and")), Found("ledger", "AND", "monday"));
    }

    // ---- A term of several words ----

    // The core searches a rewrite's phrase as one term: its words next to each other, in their
    // order, the last one as a prefix; the index keeps every word, stop words included, so a phrase whose inner stop words were
    // dropped would no longer find the words it was written from.
    public static TheoryData<string, int[]> Phrases => new()
    {
        { "retention of the ledger", [2] },
        { "retention ledger", [] },
        { "ledger retention", [] },
        { "export fil", [1] },
        { "export queue", [3] },
        { "QUALITÀ DEL DATO", [4] },
        { "qualita del dato", [4] },
    };

    [Theory]
    [MemberData(nameof(Phrases))]
    public void A_term_of_several_words_is_searched_as_a_phrase_its_words_together_in_their_order_the_last_as_a_prefix(string phrase, int[] passages)
    {
        AssertFound(passages.Select(n => (Export.Id, n)), Found(phrase));
    }

    // The union: the terms are OR'ed, so a passage a term of the question matches is
    // matched whatever terms are added; only its rank among the limit can change.
    [Fact]
    public void More_terms_never_lose_a_passage_that_fewer_terms_match_only_its_rank_among_the_limit_can_change()
    {
        var question = Search(Dario, 100, "ledger", "migration").Select(h => (h.Meeting, h.Passage.Number)).ToHashSet();
        var union = Search(Dario, 100, "ledger", "migration", "retention", "export fi", "monday").Select(h => (h.Meeting, h.Passage.Number)).ToHashSet();

        Assert.NotEmpty(question);
        Assert.Subset(union, question);
    }

    [Fact]
    public void No_term_finds_nothing()
    {
        Assert.Empty(Found());
    }

    [Fact]
    public void Another_owners_passages_holding_the_same_words_are_never_found()
    {
        var annas = Export with { Id = MeetingId.New() };
        Insert(Anna, annas, ExportPassages);

        Assert.DoesNotContain(annas.Id, Found("retention", "export", "migration", "qualità").Select(h => h.Meeting));
        var annasHits = Search(Anna, 8, "retention", "export", "migration", "monday");
        Assert.NotEmpty(annasHits);
        Assert.All(annasHits, h => Assert.Equal(annas.Id, h.Meeting));
    }

    // ---- The owner's words ----

    private IReadOnlyList<string> Words(OwnerId owner)
    {
        using var store = SqliteStore.Open(DbPath).ForOwner(owner);
        using var tx = store.Begin();
        return tx.Meetings.Words();
    }

    // The words compared as a set: the store answers each once, in no fixed order.
    private static void AssertWords(IEnumerable<string> expected, IReadOnlyList<string> actual)
    {
        Assert.Equal(actual.Count, actual.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
    }

    // Every word of the two meetings' passages as the tokenizer stores it; the speakers are not indexed.
    private static readonly string[] DariosWords =
    [
        "we", "keep", "the", "retention", "of", "export", "files", "at", "ninety", "days",
        "ledger", "stays", "as", "it", "is",
        "queue", "near", "its", "limit", "and", "migration", "waits",
        "la", "qualita", "del", "dato", "e", "buona", "perche", "il", "controllo", "passa",
        "nothing", "else", "from", "me",
        "release", "goes", "out", "on", "monday", "with", "fix",
    ];

    [Fact]
    public void The_words_are_every_word_the_index_holds_for_the_owners_passages_each_once_lowercased_and_accents_folded_with_no_speaker()
    {
        AssertWords(DariosWords, Words(Dario));
    }

    // The core folds a term with a table of its own; these are the stored forms the
    // table must give the same, read on the bundled SQLite on Linux in the gate.
    [Fact]
    public void A_word_is_answered_as_the_tokenizer_stores_it_a_letter_with_an_accent_folded_and_a_combining_accent_dropped()
    {
        var accents = Export with { Id = MeetingId.New(), Subject = "Accents" };
        Insert(Anna, accents, [new(1, "Elena Rossi", null, "Città, MÜLLER, señor, façade, naïve, caffè, Cafè perché.")]);

        AssertWords(["citta", "muller", "senor", "facade", "naive", "caffe", "cafe", "perche"], Words(Anna));
    }

    [Fact]
    public void Another_owners_words_are_never_answered_and_a_word_both_owners_hold_is_answered_to_each()
    {
        var annas = Export with { Id = MeetingId.New() };
        Insert(Anna, annas, [new(1, "Sara Galli", null, "The zanzibar ledger.")]);

        AssertWords(DariosWords, Words(Dario));
        AssertWords(["the", "zanzibar", "ledger"], Words(Anna));
    }

    [Fact]
    public void A_deleted_meetings_words_are_no_longer_answered_and_a_word_another_meeting_holds_still_is()
    {
        using (var store = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = store.Begin())
        {
            Assert.True(tx.Meetings.Delete(Review.Id));
            tx.Commit();
        }

        string[] reviewOnly = ["release", "goes", "out", "on", "monday", "with", "fix"];
        AssertWords(DariosWords.Except(reviewOnly, StringComparer.Ordinal), Words(Dario));
    }

    [Fact]
    public void An_owner_with_no_meeting_has_no_word()
    {
        Assert.Empty(Words(Anna));
    }

    [Fact]
    public void A_deleted_meetings_passages_are_not_found()
    {
        using (var store = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = store.Begin())
        {
            Assert.True(tx.Meetings.Delete(Export.Id));
            tx.Commit();
        }

        Assert.Equal([(Review.Id, 1)], Found("retention", "export", "migration"));
    }
}
