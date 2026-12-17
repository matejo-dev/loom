using System.Globalization;
using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;
using Loom.Testing;

namespace Loom.Core.Tests.MeetingMemory;

/// <summary>
/// The search also looks for the owner's words one letter apart from a term, through the application layer over the real store and its FTS5 index on a temporary file, the
/// extraction and the rewrite stubbed. A variant is searched as every term is, as the start of a word; the passages the terms
/// searched find rank first, by bm25, and the passages found only by a variant fill the places of the 8 best left free, so a
/// variant never pushes out a passage the words searched find. The answer lists the variants under their term. In recall only
/// the question's own terms are varied, never the rewrite's, and the rewrite's terms rank with the question's.
/// </summary>
public sealed class SearchVariantsTests : IDisposable
{
    // In the user's zone (+01:00).
    private static readonly DateTimeOffset October = new(2026, 10, 27, 10, 0, 0, TimeSpan.FromHours(1));
    private static readonly DateTimeOffset November = new(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1));
    private static readonly DateTimeOffset December = new(2026, 12, 9, 11, 0, 0, TimeSpan.FromHours(1));

    // Long, so that a short passage holding a variant twice would outrank it on bm25 alone.
    private const string LongTail = "while the whole finance team and both auditors walked through every open point once more today";

    private readonly CoreHarness _h = new(rewrite: new StubRewriteQuestion());

    public SearchVariantsTests() => _h.Extraction.AlwaysYields(Extracted.Nothing());

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    // One timed line per passage, the speakers alternating so that no two lines merge, ten seconds apart.
    private static string Transcript(params string[] passages) =>
        string.Join('\n', passages.Select((text, i) => string.Create(
            CultureInfo.InvariantCulture, $"[{i * 10 / 60:00}:{i * 10 % 60:00}] {(i % 2 == 0 ? "Elena Rossi" : "Dario Conti")}: {text}")));

    private async Task<MeetingId> MeetingAsync(string subject, DateTimeOffset start, params string[] passages) =>
        (await _h.App.AddTranscriptAsync(Transcript(passages), subject, start, start.AddHours(1), null, Ct)).Meeting;

    // The passages a search ranked, not those it added as context.
    private static HashSet<(MeetingId, int)> Ranked(MeetingSearchResult found) =>
        [.. found.Meetings.SelectMany(m => m.Passages.Where(p => !p.Context).Select(p => (m.Id, p.Number)))];

    private static string[] Lines(MeetingSearchResult found) =>
        [.. found.Variants.Select(v => $"{v.Term}: {string.Join(' ', v.Words)}")];

    // Seven passages holding the word searched once each, long: they fill seven of the 8 best.
    private static string[] Seven(string word) =>
        [.. Enumerable.Range(1, 7).Select(n => $"Point {n}: the {word} came up {LongTail}.")];

    // A short passage holding the variant twice, a filler, then two long ones holding it once.
    private static readonly string[] Lodger =
    [
        "Lodger, lodger.",
        "Nothing else.",
        $"Somebody named the lodger {LongTail}.",
        "Nothing else.",
        $"Again the lodger {LongTail}.",
    ];

    [Theory]
    [InlineData("Mathias", "mathias", "matias")]
    [InlineData("Matias", "matias", "mathias")]
    public async Task Either_spelling_of_a_name_finds_the_meetings_of_both_and_the_answer_lists_the_other_under_the_term(
        string query, string term, string other)
    {
        // One passage writes the given name with the "h", another of the same meeting and one of an earlier
        // meeting without it.
        var supplier = await MeetingAsync(
            "Supplier call", December, "Mathias sends the Contoso offer today.", "Fine.", "Then Matias checks the invoice.");
        var invoices = await MeetingAsync("Invoice review", November, "Matias chases the example.org invoice.");

        var found = await _h.App.SearchMeetingsAsync(query, Ct);

        Assert.Equal([term], found.Terms);
        Assert.Equal([$"{term}: {other}"], Lines(found));
        Assert.Equal([supplier, invoices], found.Meetings.Select(m => m.Id));
        Assert.True(Ranked(found).SetEquals([(supplier, 1), (supplier, 3), (invoices, 1)]), "every passage of either spelling is ranked");
    }

    [Fact]
    public async Task A_search_with_no_word_one_letter_apart_answers_no_variant()
    {
        await MeetingAsync("Export sync", November, "We keep the retention at ninety days.", "Fine.");

        var found = await _h.App.SearchMeetingsAsync("retention", Ct);

        Assert.Single(found.Meetings);
        Assert.Empty(found.Variants);
    }

    [Fact]
    public async Task The_passages_the_words_searched_find_rank_first_and_a_variants_passages_fill_only_the_places_of_the_8_best_left_free()
    {
        var ledger = await MeetingAsync("Ledger review", November, Seven("ledger"));
        var lodger = await MeetingAsync("Lodger notes", October, Lodger);

        var found = await _h.App.SearchMeetingsAsync("ledger", Ct);

        // Seven passages hold "ledger"; one place is left, taken by the best of the variant's passages on bm25: the short one.
        // OR'ed as one query, the three passages holding "lodger", a rarer word, would outrank some holding "ledger".
        Assert.Equal(["ledger: lodger"], Lines(found));
        Assert.True(
            Ranked(found).SetEquals([.. Enumerable.Range(1, 7).Select(n => (ledger, n)), (lodger, 1)]),
            $"ranked {string.Join(", ", Ranked(found))}");
        Assert.Equal([(1, false), (2, true)], found.Meetings.Single(m => m.Id == lodger).Passages.Select(p => (p.Number, p.Context)));
    }

    [Fact]
    public async Task When_the_words_searched_fill_the_8_best_no_passage_found_only_by_a_variant_is_shown_and_the_variant_is_still_listed()
    {
        var ledger = await MeetingAsync("Ledger review", November, [.. Seven("ledger"), "And the ledger closes.", "Last, the ledger again."]);
        await MeetingAsync("Lodger notes", October, Lodger);

        var found = await _h.App.SearchMeetingsAsync("ledger", Ct);

        Assert.Equal(["ledger: lodger"], Lines(found));
        Assert.Equal([ledger], found.Meetings.Select(m => m.Id));
        Assert.Equal(MeetingSearch.Best, Ranked(found).Count);
    }

    [Fact]
    public async Task A_variant_is_searched_as_the_start_of_a_word_as_every_term_is()
    {
        var meeting = await MeetingAsync("Lodger notes", October, "The lodger pays monthly.", "Ok.", "Ok.", "Two lodgers moved out.");

        var found = await _h.App.SearchMeetingsAsync("ledger", Ct);

        // "lodgers" is two edits from "ledger", so not a variant; "lodger" finds it as the start of the word.
        Assert.Equal(["ledger: lodger"], Lines(found));
        Assert.True(Ranked(found).SetEquals([(meeting, 1), (meeting, 4)]), $"ranked {string.Join(", ", Ranked(found))}");
    }

    [Fact]
    public async Task A_word_only_a_deleted_meeting_held_is_no_longer_a_variant()
    {
        await MeetingAsync("Export sync", November, "Mathias keeps the retention at ninety days.");
        var gone = await MeetingAsync("Invoice review", October, "Matias chases the invoice.");
        await _h.App.DeleteMeetingAsync(gone, Ct);

        var found = await _h.App.SearchMeetingsAsync("mathias", Ct);

        Assert.Empty(found.Variants);
        Assert.Single(found.Meetings);
    }

    // ---- Recall ----

    [Fact]
    public async Task Recall_varies_only_the_questions_own_terms_never_the_rewrites_and_its_found_lists_the_variants()
    {
        var lodger = await MeetingAsync("Lodger notes", November, "The lodger pays monthly.");
        await MeetingAsync("Invoice review", October, "Matias chases the invoice.");
        _h.Rewrite!.Gives("mathias");

        var answer = await _h.App.RecallAsync("What about the ledger?", Ct);

        // "matias" is one edit from the rewrite's "mathias": not a variant, so its meeting is not found.
        Assert.Equal(["ledger", "mathias"], answer.Found.Terms);
        Assert.Equal(["ledger: lodger"], Lines(answer.Found));
        Assert.Equal([lodger], answer.Found.Meetings.Select(m => m.Id));
    }

    [Fact]
    public async Task In_recall_the_passages_the_rewrites_terms_find_rank_with_the_questions_before_a_variants()
    {
        var registro = await MeetingAsync("Ledger review", November, Seven("registro"));
        var lodger = await MeetingAsync("Lodger notes", October, Lodger);
        _h.Rewrite!.Gives("registro");

        var answer = await _h.App.RecallAsync("What about the ledger?", Ct);

        Assert.Equal(["ledger: lodger"], Lines(answer.Found));
        Assert.True(
            Ranked(answer.Found).SetEquals([.. Enumerable.Range(1, 7).Select(n => (registro, n)), (lodger, 1)]),
            $"ranked {string.Join(", ", Ranked(answer.Found))}");
    }

    [Fact]
    public async Task A_question_whose_only_match_is_a_variant_is_found_and_sent_to_the_answer_recall_operation()
    {
        var invoices = await MeetingAsync("Invoice review", October, "Matias chases the example.org invoice.");

        var answer = await _h.App.RecallAsync("What did Mathias do?", Ct);

        Assert.Equal(["mathias: matias"], Lines(answer.Found));
        Assert.Equal([invoices], answer.Found.Meetings.Select(m => m.Id));
        Assert.Equal(["Matias chases the example.org invoice."], Assert.Single(_h.Recall.Requests).Passages.Select(p => p.Text));
    }
}
