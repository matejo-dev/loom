using System.Globalization;
using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;
using Loom.Testing;

namespace Loom.Core.Tests.MeetingMemory;

/// <summary>
/// The search of meeting memory built by code, through the application
/// layer over the real store and its FTS5 index on a temporary file, with the extraction stubbed. The terms of a question are
/// its words, lowercased, less the stop words and the words shorter than two characters, each once; a question with no term
/// finds nothing; the 8 best passages come each with the passage before and after it as context, not ranked and not counted,
/// never repeated, never past a meeting's first or last passage; the meetings latest first, a meeting's passages by number;
/// the decisions of the meetings found come with them.
/// </summary>
public sealed class MeetingSearchTests : IDisposable
{
    // In the user's zone (+01:00): two meetings a week apart, the later one given first.
    private static readonly DateTimeOffset October = new(2026, 10, 27, 10, 0, 0, TimeSpan.FromHours(1));
    private static readonly DateTimeOffset November = new(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1));

    private readonly CoreHarness _h = new();

    public MeetingSearchTests() => _h.Extraction.AlwaysYields(Extracted.Nothing());

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    // One timed line per passage, the speakers alternating so that no two lines merge, ten seconds apart.
    private static string Transcript(params string[] passages) =>
        string.Join('\n', passages.Select((text, i) => string.Create(
            CultureInfo.InvariantCulture, $"[{i * 10 / 60:00}:{i * 10 % 60:00}] {(i % 2 == 0 ? "Elena Rossi" : "Dario Conti")}: {text}")));

    private async Task<MeetingId> MeetingAsync(string subject, DateTimeOffset start, params string[] passages) =>
        (await _h.App.AddTranscriptAsync(Transcript(passages), subject, start, start.AddHours(1), null, Ct)).Meeting;

    private Task<MeetingSearchResult> SearchAsync(string query) => _h.App.SearchMeetingsAsync(query, Ct);

    // ---- The terms ----

    [Fact]
    public void The_terms_of_an_english_question_are_its_words_lowercased_less_the_stop_words()
    {
        Assert.Equal(["decide", "retention", "exports"], MeetingSearch.Terms("What did we decide about the Retention of exports?"));
    }

    [Fact]
    public void The_terms_of_an_italian_question_drop_its_stop_words_and_split_an_elided_article_whatever_its_apostrophe()
    {
        Assert.Equal(["deciso", "retention", "export"], MeetingSearch.Terms("Cosa abbiamo deciso sulla retention dell'export?"));
        Assert.Equal(["export", "coda"], MeetingSearch.Terms("L’export in coda?"));
    }

    [Fact]
    public void Each_term_comes_once_in_the_order_the_question_first_writes_it_and_words_shorter_than_two_characters_are_dropped()
    {
        Assert.Equal(["export", "queue"], MeetingSearch.Terms("Export EXPORT export, queue export"));
        Assert.Equal(["q3", "db"], MeetingSearch.Terms("x y Q3 7 DB z"));
    }

    [Fact]
    public void The_syntax_of_a_search_engine_written_in_a_question_is_punctuation_and_never_a_term()
    {
        Assert.Equal(["retention", "export", "queue"], MeetingSearch.Terms("\"retention\" AND (export*) -queue"));
    }

    [Fact]
    public void A_word_keeps_its_accent_as_written_the_index_folds_it()
    {
        Assert.Equal(["qualità", "città"], MeetingSearch.Terms("Qualità della città?"));
    }

    [Fact]
    public void A_question_of_stop_words_alone_has_no_term()
    {
        Assert.Empty(MeetingSearch.Terms("What did we do about it?"));
        Assert.Empty(MeetingSearch.Terms("  ?! "));
    }

    // ---- The search ----

    [Fact]
    public async Task A_question_with_no_term_finds_nothing_even_where_a_passage_holds_its_words()
    {
        await MeetingAsync("Export sync", November, "What did we do about it?", "We did it.");

        var found = await SearchAsync("What did we do about it?");

        Assert.Empty(found.Terms);
        Assert.Empty(found.Meetings);
    }

    [Fact]
    public async Task A_passage_found_comes_with_its_meeting_speaker_offset_and_text_and_the_passage_before_and_after_it_as_context()
    {
        var meeting = await MeetingAsync(
            "Export sync",
            November,
            "Good morning everyone.",
            "Let us start with the queue.",
            "We keep the retention at ninety days.",
            "Fine by me.",
            "Next point is the release.");

        var found = await SearchAsync("What about the retention?");

        Assert.Equal(["retention"], found.Terms);
        var only = Assert.Single(found.Meetings);
        Assert.Equal((meeting, "Export sync", November), (only.Id, only.Subject, only.Start));
        Assert.Equal(
            [
                new FoundPassage(2, "Dario Conti", TimeSpan.FromSeconds(10), "Let us start with the queue.", Context: true),
                new FoundPassage(3, "Elena Rossi", TimeSpan.FromSeconds(20), "We keep the retention at ninety days.", Context: false),
                new FoundPassage(4, "Dario Conti", TimeSpan.FromSeconds(30), "Fine by me.", Context: true),
            ],
            only.Passages);
    }

    [Fact]
    public async Task A_term_is_searched_as_the_start_of_a_word_and_ignoring_case_and_accents()
    {
        await MeetingAsync("Export sync", November, "The MIGRATION starts on Monday.", "Ok.", "La qualita del dato e buona.", "Bene.");

        var migration = await SearchAsync("migrat?");
        var quality = await SearchAsync("qualità");

        Assert.Equal([1], Assert.Single(migration.Meetings).Passages.Where(p => !p.Context).Select(p => p.Number));
        Assert.Equal([3], Assert.Single(quality.Meetings).Passages.Where(p => !p.Context).Select(p => p.Number));
    }

    [Fact]
    public async Task Only_the_8_best_passages_are_ranked_their_context_is_not_counted_and_a_passage_holding_every_term_is_among_them()
    {
        // Twenty passages, the odd ones holding "retention", one of them "export" as well.
        var passages = Enumerable.Range(1, 20)
            .Select(n => n % 2 == 1 ? $"Point {n}: the retention of the ledger tables was discussed again." : $"Point {n}: nothing to add.")
            .ToArray();
        passages[12] = "Point 13: the retention of the export files is ninety days.";
        await MeetingAsync("Export sync", November, passages);

        var found = Assert.Single((await SearchAsync("retention export")).Meetings);

        var ranked = found.Passages.Where(p => !p.Context).ToList();
        Assert.Equal(MeetingSearch.Best, ranked.Count);
        Assert.All(ranked, p => Assert.Contains("retention", p.Text, StringComparison.Ordinal));
        Assert.Contains(13, ranked.Select(p => p.Number));
        Assert.All(found.Passages.Where(p => p.Context), c => Assert.Contains(ranked, r => Math.Abs(r.Number - c.Number) == 1));
    }

    [Fact]
    public async Task Passages_found_side_by_side_are_not_repeated_as_each_others_context_and_no_context_is_taken_past_a_meetings_first_or_last_passage()
    {
        await MeetingAsync(
            "Export sync",
            November,
            "The retention comes first.",
            "Nothing else.",
            "Still nothing.",
            "Then the queue.",
            "The queue again.",
            "Something else.",
            "And the queue at the end.");

        var found = Assert.Single((await SearchAsync("retention queue")).Meetings);

        Assert.Equal(
            [(1, false), (2, true), (3, true), (4, false), (5, false), (6, true), (7, false)],
            found.Passages.Select(p => (p.Number, p.Context)));
    }

    [Fact]
    public async Task The_meetings_found_are_latest_first_and_a_meetings_passages_in_their_order_whatever_their_rank()
    {
        var november = await MeetingAsync("Export sync", November, "The retention.", "Ok.", "Retention retention retention, ninety days.");
        var october = await MeetingAsync("Retention review", October, "Retention is thirty days for now.");

        var found = await SearchAsync("retention");

        Assert.Equal([november, october], found.Meetings.Select(m => m.Id));
        Assert.Equal([1, 2, 3], found.Meetings[0].Passages.Select(p => p.Number));
    }

    [Fact]
    public async Task The_decisions_of_the_meetings_found_come_with_them_and_those_of_a_meeting_not_found_do_not()
    {
        _h.Extraction.Yields(Extracted.Nothing() with
        {
            Decisions =
            [
                new ExtractedDecision("Retention stays at 90 days", "we keep the retention at ninety days"),
                new ExtractedDecision("The release moves to Friday", "the release moves to Friday"),
            ],
        });
        await MeetingAsync("Export sync", November, "We keep the retention at ninety days.", "Fine.", "And the release moves to Friday.");
        _h.Extraction.Yields(Extracted.Nothing() with { Decisions = [new ExtractedDecision("Badges for everyone", "badges for everyone")] });
        await MeetingAsync("Office move", October, "Badges for everyone.");

        var found = Assert.Single((await SearchAsync("retention")).Meetings);

        Assert.Equal(
            [("Retention stays at 90 days", "We keep the retention at ninety days", 1), ("The release moves to Friday", "the release moves to Friday", 3)],
            found.Decisions.Select(d => (d.Text, d.Quote, d.Passage)));
    }

    [Fact]
    public async Task A_deleted_meeting_is_no_longer_found()
    {
        var meeting = await MeetingAsync("Export sync", November, "We keep the retention at ninety days.");
        await _h.App.DeleteMeetingAsync(meeting, Ct);

        Assert.Empty((await SearchAsync("retention")).Meetings);
    }
}
