using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;
using Loom.Eval;

namespace Loom.Contracts.Tests.Evaluation;

/// <summary>
/// The scorer of recall: retrieval and generation scored apart.
/// Retrieval: every expected finding has a passage among those the search found, ranked or context; a question no meeting
/// covers is not scored on retrieval. Generation, on what the search found: covered right, every expected finding the
/// search retrieved cited by a finding, the superseded marks right; a finding citing no expected passage is counted, never
/// failing; the decision's wording is never scored. No provider is called.
/// </summary>
public class RecallScorerTests
{
    private static readonly MeetingId October = MeetingId.New();
    private static readonly MeetingId November = MeetingId.New();
    private static readonly DateTimeOffset OctoberStart = new(2026, 10, 13, 10, 0, 0, TimeSpan.FromHours(2));
    private static readonly DateTimeOffset NovemberStart = new(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1));

    private static readonly IReadOnlyDictionary<MeetingId, string> Names = new Dictionary<MeetingId, string> { [October] = "M1", [November] = "M2" };

    // Thirty days in October, ninety in November: the November finding is passage 4, the October one passage 2.
    private static readonly RecallCase Retention = new(
        "Q02", "What did we decide about the retention?", true, RecallKind.SeveralMeetings,
        [
            new ExpectedFinding("M2", [4], "Ninety days", "ninety days", false),
            new ExpectedFinding("M1", [2, 3], "Thirty days", "thirty days", true),
        ]);

    private static readonly RecallCase Parking = new(
        "Q05", "What did we decide about the parking?", false, RecallKind.NotCovered, []);

    private static FoundPassage Ranked(int number) => new(number, "Elena Rossi", null, $"passage {number}", Context: false);

    private static FoundPassage Context(int number) => new(number, "Dario Conti", null, $"passage {number}", Context: true);

    // The meetings found latest first, a meeting with no passage found left out.
    private static MeetingSearchResult Found(IReadOnlyList<FoundPassage> november, IReadOnlyList<FoundPassage> october)
    {
        var meetings = new List<FoundMeeting>();
        if (november.Count > 0)
        {
            meetings.Add(new FoundMeeting(November, "Export sync", NovemberStart, november, []));
        }

        if (october.Count > 0)
        {
            meetings.Add(new FoundMeeting(October, "Export sync", OctoberStart, october, []));
        }

        return new MeetingSearchResult(["retention"], meetings);
    }

    private static RecallFinding Finding(MeetingId meeting, int passage, bool superseded, string decision = "any words of the model") =>
        new(meeting, "Export sync", meeting == November ? NovemberStart : OctoberStart, passage, "Elena Rossi", null, decision, "passage", superseded);

    private static RecallAnswer Answer(MeetingSearchResult found, bool? covered, params RecallFinding[] findings) =>
        new(ExtractionStatus.Ok, covered, findings, found, null);

    // Both expected findings found: November's passage 4 ranked, October's passage 3 as the context of passage 4.
    private static readonly MeetingSearchResult Both = Found([Context(3), Ranked(4), Context(5)], [Context(3), Ranked(4)]);

    [Fact]
    public void Findings_citing_every_expected_passage_with_the_right_superseded_marks_pass_both_whatever_their_words()
    {
        var score = RecallScorer.Score(Retention, Names, Answer(Both, true, Finding(November, 4, false), Finding(October, 3, true, "entirely other words")));

        Assert.Equal(
            new RecallScore(Retrieved: true, AnswersRetrieved: 2, Answers: 2, Generated: true, CoveredRight: true, AnswersCited: 2, SupersededWrong: 0, ExtraFindings: 0, Outcome: "ok"),
            score);
    }

    [Fact]
    public void An_expected_passage_found_only_as_context_is_retrieved()
    {
        var score = RecallScorer.Score(Retention, Names, Answer(Found([Context(4), Ranked(5)], [Ranked(2)]), true, Finding(November, 4, false), Finding(October, 2, true)));

        Assert.Equal((true, 2, true), (score.Retrieved, score.AnswersRetrieved, score.Generated));
    }

    [Fact]
    public void An_expected_finding_the_search_missed_fails_retrieval_and_is_not_asked_of_generation()
    {
        var score = RecallScorer.Score(Retention, Names, Answer(Found([Ranked(4)], []), true, Finding(November, 4, false)));

        Assert.Equal((false, 1, 2), (score.Retrieved, score.AnswersRetrieved, score.Answers));
        Assert.Equal((true, 1, 0), (score.Generated, score.AnswersCited, score.SupersededWrong));
        Assert.Equal("not_retrieved:M1/2", score.Outcome);
    }

    [Fact]
    public void A_covered_case_whose_findings_the_search_missed_entirely_is_not_scored_on_generation()
    {
        var score = RecallScorer.Score(Retention, Names, Answer(Found([Ranked(1)], []), false));

        Assert.Equal((false, 0, (bool?)null), (score.Retrieved, score.AnswersRetrieved, score.Generated));
        Assert.Equal("not_retrieved:M2/4 not_retrieved:M1/2", score.Outcome);
    }

    [Fact]
    public void A_retrieved_finding_not_cited_and_a_superseded_mark_wrong_fail_generation_each_named()
    {
        var notCited = RecallScorer.Score(Retention, Names, Answer(Both, true, Finding(November, 4, false)));
        var wrongMark = RecallScorer.Score(Retention, Names, Answer(Both, true, Finding(November, 4, false), Finding(October, 3, false)));

        Assert.Equal((true, false, 1, "not_cited:M1/2"), (notCited.Retrieved, notCited.Generated, notCited.AnswersCited, notCited.Outcome));
        Assert.Equal((false, 2, 1, "superseded_wrong:M1/2"), (wrongMark.Generated, wrongMark.AnswersCited, wrongMark.SupersededWrong, wrongMark.Outcome));
    }

    [Fact]
    public void Covered_answered_wrong_fails_generation_both_ways()
    {
        var missed = RecallScorer.Score(Retention, Names, Answer(Both, false));
        var invented = RecallScorer.Score(Parking, Names, Answer(Both, true, Finding(November, 4, false)));

        Assert.Equal((false, false, "covered_wrong not_cited:M2/4 not_cited:M1/2"), (missed.Generated, missed.CoveredRight, missed.Outcome));
        Assert.Equal((false, false, "covered_wrong"), (invented.Generated, invented.CoveredRight, invented.Outcome));
    }

    [Fact]
    public void A_case_no_meeting_covers_is_not_scored_on_retrieval_and_passes_generation_not_covered_whatever_was_found()
    {
        var nothing = RecallScorer.Score(Parking, Names, Answer(new MeetingSearchResult(["parking"], []), false));
        var something = RecallScorer.Score(Parking, Names, Answer(Both, false));

        Assert.Equal(
            new RecallScore(Retrieved: null, AnswersRetrieved: 0, Answers: 0, Generated: true, CoveredRight: true, AnswersCited: 0, SupersededWrong: 0, ExtraFindings: 0, Outcome: "ok"),
            nothing);
        Assert.Equal(nothing, something);
    }

    [Fact]
    public void A_finding_citing_no_expected_passage_is_counted_and_fails_nothing()
    {
        var score = RecallScorer.Score(Retention, Names, Answer(Both, true, Finding(November, 4, false), Finding(November, 5, false), Finding(October, 3, true)));

        Assert.Equal((true, 1, "ok"), (score.Generated, score.ExtraFindings, score.Outcome));
    }

    [Theory]
    [InlineData(ExtractionStatus.Malformed, "malformed")]
    [InlineData(ExtractionStatus.Unavailable, "unavailable")]
    public void A_failed_operation_fails_generation_with_its_status_and_retrieval_is_still_scored(ExtractionStatus status, string outcome)
    {
        var score = RecallScorer.Score(Retention, Names, new RecallAnswer(status, null, [], Both, "detail"));

        Assert.Equal((true, false, false, outcome), (score.Retrieved, score.Generated, score.CoveredRight, score.Outcome));
    }
}
