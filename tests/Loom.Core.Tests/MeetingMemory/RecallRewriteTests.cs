using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;
using Loom.Testing;

namespace Loom.Core.Tests.MeetingMemory;

/// <summary>
/// The rewrite of the question for <c>recall</c> through the
/// application layer, over the real store and the Rewrite question and Answer recall operations stubbed at the level of their
/// meaning. Recall first asks the rewrite for terms with the question as asked and the languages of meeting memory, then
/// searches on the question's own terms and the rewrite's, each once; its answer lists the terms searched, those the rewrite
/// added marked as such. When the rewrite fails recall searches on the question's own terms and answers,
/// saying so. Every call of the rewrite is recorded as <c>rewrite_question</c>, serving no excerpt. <c>search_meetings</c>
/// never asks the rewrite.
/// </summary>
public sealed class RecallRewriteTests : IDisposable
{
    // In the user's zone (+01:00): the retention was set to thirty days in October, then to ninety in November.
    private static readonly DateTimeOffset October = new(2026, 10, 27, 10, 0, 0, TimeSpan.FromHours(1));
    private static readonly DateTimeOffset November = new(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1));

    // Its terms are "decide" and "retention".
    private const string English = "What did we decide about the retention?";

    // Its terms are "deciso", "conservazione" and "dati", none of which the meetings, held in English, hold.
    private const string Italian = "Cosa abbiamo deciso sulla conservazione dei dati?";

    private readonly CoreHarness _h = new(rewrite: new StubRewriteQuestion());

    private MeetingId _november;
    private MeetingId _october;

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private StubRewriteQuestion Rewrite => _h.Rewrite!;

    // Two meetings on the retention, the later given first, each with its decisions: five passages in all, fewer than the 8
    // a search keeps.
    private async Task MeetingsAsync()
    {
        _h.Extraction.Yields(Extracted.Nothing() with
        {
            Decisions =
            [
                new ExtractedDecision("Retention stays at 90 days", "we keep the retention at ninety days"),
                new ExtractedDecision("The release moves to Friday", "release on Friday"),
            ],
        });
        _november = (await _h.App.AddTranscriptAsync(
            "[00:05] Elena Rossi: We keep the retention at ninety days.\n[00:12] Dario Conti: Fine.\n[00:20] Elena Rossi: Release on Friday.",
            "Export sync", November, November.AddHours(1), null, Ct)).Meeting;
        _h.Extraction.Yields(Extracted.Nothing() with { Decisions = [new ExtractedDecision("Retention is 30 days", "retention is thirty days")] });
        _october = (await _h.App.AddTranscriptAsync(
            "[01:00] Sara Galli: Retention is thirty days for now.\n[01:30] Dario Conti: Agreed.",
            "Retention review", October, October.AddHours(1), null, Ct)).Meeting;
    }

    private IReadOnlyList<ProviderCallRecord> CallsOf(LlmOperation operation)
    {
        using var store = _h.Store.ForOwner(_h.Owner);
        using var tx = store.Begin();
        return tx.ProviderCalls.Of(operation);
    }

    // The passages a search ranked, not those it added as context.
    private static HashSet<(MeetingId, int)> Ranked(MeetingSearchResult found) =>
        [.. found.Meetings.SelectMany(m => m.Passages.Where(p => !p.Context).Select(p => (m.Id, p.Number)))];

    [Fact]
    public async Task Recall_asks_the_rewrite_once_with_the_question_as_asked_and_the_languages_of_meeting_memory()
    {
        await MeetingsAsync();

        await _h.App.RecallAsync(Italian, Ct);

        var request = Assert.Single(Rewrite.Requests);
        Assert.Equal(Italian, request.Question);
        Assert.Equal(["English", "Italian"], request.Languages);
    }

    [Fact]
    public async Task A_question_whose_own_words_find_nothing_is_answered_from_the_passages_the_rewrites_terms_find()
    {
        await MeetingsAsync();
        Rewrite.Gives("Retention", "data retention", "conservazione");
        _h.Recall
            .Shows("Retention is thirty days", "The retention was set to 30 days", superseded: true)
            .Shows("We keep the retention at ninety days", "The retention is 90 days");
        Assert.Empty((await _h.App.SearchMeetingsAsync(Italian, Ct)).Meetings);

        var answer = await _h.App.RecallAsync(Italian, Ct);

        Assert.Equal((ExtractionStatus.Ok, (bool?)true, (string?)null), (answer.Status, answer.Covered, answer.Detail));
        Assert.Equal([_november, _october], answer.Found.Meetings.Select(m => m.Id));
        Assert.Equal([(_november, 1, false), (_october, 1, true)], answer.Findings.Select(f => (f.Meeting, f.Passage, f.Superseded)));

        // The Answer recall operation reads the question as asked, not the terms.
        Assert.Equal(Italian, Assert.Single(_h.Recall.Requests).Question);
    }

    [Fact]
    public async Task Recall_answers_the_terms_searched_the_questions_own_first_then_those_the_rewrite_added_marked_as_the_rewrites()
    {
        await MeetingsAsync();
        Rewrite.Gives("retention", "Ninety days", "decide", "conservazione dei dati");

        var answer = await _h.App.RecallAsync(English, Ct);

        // A rewrite term the question already holds is searched once, as the question's.
        Assert.Equal(["decide", "retention", "ninety days", "conservazione dei dati"], answer.Found.Terms);
        var rewrite = Assert.IsType<RecallRewrite>(answer.Rewrite);
        Assert.Equal((ExtractionStatus.Ok, (string?)null), (rewrite.Status, rewrite.Detail));
        Assert.Equal(["ninety days", "conservazione dei dati"], rewrite.Terms);
    }

    [Fact]
    public async Task The_rewrites_terms_are_normalised_before_the_search_and_a_term_of_stop_words_or_one_letter_is_dropped_not_an_error()
    {
        await MeetingsAsync();
        Rewrite.Gives("The Retention", "of the", "x", "Data-Retention");

        var answer = await _h.App.RecallAsync(Italian, Ct);

        var rewrite = Assert.IsType<RecallRewrite>(answer.Rewrite);
        Assert.Equal(ExtractionStatus.Ok, rewrite.Status);
        Assert.Equal(["retention", "data retention"], rewrite.Terms);
        Assert.Equal(["deciso", "conservazione", "dati", "retention", "data retention"], answer.Found.Terms);
        Assert.Equal([_november, _october], answer.Found.Meetings.Select(m => m.Id));
    }

    public static TheoryData<string[], string[]> Phrases => new()
    {
        // A phrase finds its words together, in their order: only November says "ninety days".
        { ["ninety days"], ["Export sync"] },
        { ["days ninety"], [] },

        // The same words as two terms find every passage holding either.
        { ["ninety", "days"], ["Export sync", "Retention review"] },
    };

    [Theory]
    [MemberData(nameof(Phrases))]
    public async Task A_phrase_of_the_rewrite_is_searched_as_a_phrase(string[] terms, string[] meetings)
    {
        await MeetingsAsync();
        Rewrite.Gives(terms);

        // Its terms are "teniamo" and "documenti", which find nothing, nor any word one letter apart from them.
        var answer = await _h.App.RecallAsync("Quanto teniamo i documenti?", Ct);

        Assert.Equal(meetings, answer.Found.Meetings.Select(m => m.Subject));
        Assert.Equal(meetings.Length > 0 ? 1 : 0, _h.Recall.Requests.Count);
    }

    public static TheoryData<string[]> AnyRewrite => new()
    {
        { [] },
        { ["release"] },
        { ["friday", "thirty"] },
        { ["agreed", "fine", "release", "ninety", "export"] },
        { ["badge printer", "stampante"] },
    };

    // Nothing the search finds without a rewrite stops being found with one, by a term of the question. The terms are OR'ed, so a
    // passage the question's terms match is matched whatever the rewrite adds; the 8 best may change when more passages than
    // that match, since added terms raise other passages' ranks. Here every passage the union can match fits in the 8 (the
    // meetings hold five), so every passage ranked on the question's terms alone is still ranked.
    [Theory]
    [MemberData(nameof(AnyRewrite))]
    public async Task Whatever_the_rewrite_adds_every_passage_the_questions_own_terms_rank_is_still_ranked_while_every_match_fits_in_the_8_best(string[] terms)
    {
        await MeetingsAsync();
        Rewrite.Gives(terms);
        var alone = Ranked(await _h.App.SearchMeetingsAsync(English, Ct));

        var answer = await _h.App.RecallAsync(English, Ct);

        Assert.NotEmpty(alone);
        Assert.True(Ranked(answer.Found).Count <= MeetingSearch.Best);
        Assert.Subset(Ranked(answer.Found), alone);
    }

    [Theory]
    [InlineData(ExtractionStatus.Malformed)]
    [InlineData(ExtractionStatus.Unavailable)]
    public async Task When_the_rewrite_fails_recall_searches_the_questions_own_terms_answers_as_usual_and_says_the_rewrite_failed(ExtractionStatus status)
    {
        await MeetingsAsync();
        Rewrite.Fails(status).Gives("ninety days");
        _h.Recall.Shows("We keep the retention at ninety days", "The retention is 90 days");

        var answer = await _h.App.RecallAsync(English, Ct);

        Assert.Equal((ExtractionStatus.Ok, (bool?)true, (string?)null), (answer.Status, answer.Covered, answer.Detail));
        Assert.Equal([(_november, 1)], answer.Findings.Select(f => (f.Meeting, f.Passage)));
        Assert.Equal(["decide", "retention"], answer.Found.Terms);
        Assert.Equal([_november, _october], answer.Found.Meetings.Select(m => m.Id));
        var rewrite = Assert.IsType<RecallRewrite>(answer.Rewrite);
        Assert.Equal((status, $"stubbed {status}"), (rewrite.Status, rewrite.Detail));
        Assert.Empty(rewrite.Terms);
        Assert.Single(_h.Recall.Requests);
    }

    [Fact]
    public async Task With_no_rewrite_operation_recall_searches_the_questions_own_terms_and_says_the_rewrite_is_unavailable()
    {
        using var h = new CoreHarness();
        h.Extraction.AlwaysYields(Extracted.Nothing());
        await h.App.AddTranscriptAsync("[00:05] Elena Rossi: We keep the retention at ninety days.", "Export sync", November, null, null, Ct);

        var answer = await h.App.RecallAsync(English, Ct);

        Assert.Equal(ExtractionStatus.Ok, answer.Status);
        Assert.Equal(["decide", "retention"], answer.Found.Terms);
        Assert.Single(answer.Found.Meetings);
        var rewrite = Assert.IsType<RecallRewrite>(answer.Rewrite);
        Assert.Equal((ExtractionStatus.Unavailable, "No rewrite operation is configured."), (rewrite.Status, rewrite.Detail));
        Assert.Empty(rewrite.Terms);
    }

    [Fact]
    public async Task When_even_the_rewrites_terms_find_nothing_recall_answers_not_covered_with_no_recall_call_and_the_rewrites_call_recorded()
    {
        await MeetingsAsync();
        Rewrite.Gives("printer", "stampante");

        var answer = await _h.App.RecallAsync("What did we decide about the badge printer?", Ct);

        Assert.Equal((ExtractionStatus.Ok, (bool?)false), (answer.Status, answer.Covered));
        Assert.Empty(answer.Found.Meetings);
        Assert.Equal(["stampante"], Assert.IsType<RecallRewrite>(answer.Rewrite).Terms);
        Assert.Single(Rewrite.Requests);
        Assert.Empty(_h.Recall.Requests);
        Assert.Single(CallsOf(LlmOperation.RewriteQuestion));
        Assert.Empty(CallsOf(LlmOperation.AnswerRecall));
    }

    [Fact]
    public async Task A_question_with_no_term_of_its_own_is_still_rewritten_and_answered_from_the_rewrites_terms()
    {
        await MeetingsAsync();
        Rewrite.Gives("retention");

        var answer = await _h.App.RecallAsync("What did we do about it?", Ct);

        Assert.Single(Rewrite.Requests);
        Assert.Equal(["retention"], answer.Found.Terms);
        Assert.Equal([_november, _october], answer.Found.Meetings.Select(m => m.Id));
        Assert.Single(_h.Recall.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_question_is_answered_not_covered_with_no_call_of_either_operation(string question)
    {
        await MeetingsAsync();
        Rewrite.Gives("retention");

        var answer = await _h.App.RecallAsync(question, Ct);

        Assert.Equal((ExtractionStatus.Ok, (bool?)false), (answer.Status, answer.Covered));
        Assert.Empty(answer.Found.Meetings);
        Assert.Null(answer.Rewrite);
        Assert.Empty(Rewrite.Requests);
        Assert.Empty(_h.Recall.Requests);
    }

    [Fact]
    public async Task Every_call_of_the_rewrite_is_recorded_as_rewrite_question_serving_no_excerpt_whatever_its_outcome()
    {
        await MeetingsAsync();
        Rewrite.Fails(ExtractionStatus.Malformed);

        await _h.App.RecallAsync(English, Ct);
        await _h.App.RecallAsync(English, Ct);

        var calls = CallsOf(LlmOperation.RewriteQuestion);
        Assert.Equal(
            [ExtractionStatus.Malformed, ExtractionStatus.Malformed, ExtractionStatus.Malformed, ExtractionStatus.Ok],
            calls.Select(c => c.Call.Outcome));
        Assert.All(calls, c => Assert.Null(c.Excerpt));
        Assert.Equal([ExtractionStatus.Ok, ExtractionStatus.Ok], CallsOf(LlmOperation.AnswerRecall).Select(c => c.Call.Outcome));

        // The totals count them with the two extractions of the meetings and the two recalls.
        Assert.Equal(8, Assert.Single((await _h.App.GetStatusAsync(Ct)).ProviderCalls.Last7Days).Calls);
    }

    [Fact]
    public async Task Search_meetings_never_asks_the_rewrite_and_searches_the_querys_own_terms()
    {
        await MeetingsAsync();
        Rewrite.Gives("ninety days", "release");

        var found = await _h.App.SearchMeetingsAsync(English, Ct);

        Assert.Equal(["decide", "retention"], found.Terms);
        Assert.Empty(Rewrite.Requests);
        Assert.Empty(CallsOf(LlmOperation.RewriteQuestion));
    }
}
