using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Loom.Core.MeetingMemory;
using Loom.Eval;
using Loom.Testing;

namespace Loom.Contracts.Tests.Evaluation;

/// <summary>
/// The recall set as the evaluation reads it: a file of meetings,
/// each with its transcript as a file beside it, read through reader, and of questions, each either not covered or
/// the passages that answer it with the decisions they show, marked superseded where a later meeting changed them. The
/// committed synthetic set, on invented meetings, is loaded from the copy the build puts beside the tests; no provider is
/// called. These tests check that each expectation is well formed, not that it is right.
/// </summary>
public sealed partial class RecallCorpusTests : IDisposable
{
    private static string SetFile => Path.Combine(AppContext.BaseDirectory, "corpus", "recall", "cases.json");

    private static RecallCorpus Recall => RecallCorpus.Load("recall", SetFile);

    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    // ---- The committed synthetic set ----

    [Fact]
    public void The_synthetic_set_holds_a_case_of_each_kind_one_with_a_superseded_finding_and_meetings_from_webvtt_and_plain_lines()
    {
        var set = Recall;

        Assert.Contains(set.Cases, c => c.Kind == RecallKind.OneMeeting);
        Assert.Contains(set.Cases, c => c.Kind == RecallKind.SeveralMeetings && c.Answers.Any(a => a.Superseded));
        Assert.True(set.Cases.Count(c => c.Kind == RecallKind.NotCovered) >= 2, "at least two questions no meeting answers");
        Assert.Contains(set.Meetings, m => m.Text.StartsWith("WEBVTT", StringComparison.Ordinal));
        Assert.Contains(set.Meetings, m => !m.Text.StartsWith("WEBVTT", StringComparison.Ordinal));
        Assert.All(set.Meetings, m => Assert.Equal(TranscriptPassages.Read(m.Text), m.Passages));
    }

    [Fact]
    public void Every_case_id_is_unique_across_the_recall_mention_synthetic_and_pending_corpora()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "corpus");
        var ids = Recall.Cases.Select(c => c.Id)
            .Concat(MentionCorpus.Load("mentions", Path.Combine(root, "mentions", "cases.json")).Cases.Select(c => c.Id))
            .Concat(Corpus.Load("synthetic", Path.Combine(root, "synthetic", "cases.json")).Cases.Select(c => c.Id))
            .Concat(Corpus.Load("pending", Path.Combine(root, "pending", "cases.json")).Cases.Select(c => c.Id))
            .ToList();

        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.All(Recall.Cases, c => Assert.Matches(CaseId(), c.Id));
    }

    // The operation rejects a quote that is not in its own passage: an expectation quoting other words would be
    // wrong, not the model.
    [Fact]
    public void Every_expected_finding_names_passages_of_its_meeting_one_of_which_holds_its_quote()
    {
        var set = Recall;

        Assert.All(set.Cases, c => Assert.All(c.Answers, a =>
        {
            var meeting = Assert.Single(set.Meetings, m => m.Meeting.Id == a.Meeting);
            Assert.NotEmpty(a.Passages);
            Assert.All(a.Passages, n => Assert.InRange(n, 1, meeting.Passages.Count));
            Assert.Contains(a.Passages, n => meeting.Passages[n - 1].Text.Contains(a.Quote, StringComparison.OrdinalIgnoreCase));
        }));
    }

    [Fact]
    public void A_superseded_finding_has_a_finding_of_a_later_meeting_in_its_case_and_the_kind_agrees_with_the_answers()
    {
        var set = Recall;
        var start = set.Meetings.ToDictionary(m => m.Meeting.Id, m => m.Meeting.Start, StringComparer.Ordinal);

        Assert.All(set.Cases, c =>
        {
            Assert.Equal(c.Covered, c.Answers.Count > 0);
            var meetings = c.Answers.Select(a => a.Meeting).Distinct(StringComparer.Ordinal).Count();
            Assert.Equal(c.Kind, !c.Covered ? RecallKind.NotCovered : meetings > 1 ? RecallKind.SeveralMeetings : RecallKind.OneMeeting);
            Assert.All(c.Answers.Where(a => a.Superseded), a => Assert.Contains(c.Answers, later => start[later.Meeting] > start[a.Meeting]));
        });
    }

    [Fact]
    public void Every_case_is_tagged_as_a_recall_case_and_only_with_recall_tags()
    {
        Assert.All(Recall.Cases, c =>
        {
            Assert.Contains("recall-answer", c.Tags ?? []);
            Assert.All(c.Tags ?? [], tag => Assert.StartsWith("recall-", tag, StringComparison.Ordinal));
        });
    }

    // ---- The loader ----

    // One meeting of two passages, plain lines, and one case answered by its second passage: each test spoils one thing.
    private const string Transcript = "[00:05] Elena Rossi: Good morning.\n[00:20] Dario Conti: We keep the retention at ninety days.\n";

    private static Dictionary<string, object?> Meeting(string id = "M1", string start = "2026-11-03T14:00:00+01:00", string transcript = "meetings/m1.txt", string decisionQuote = "keep the retention") =>
        new()
        {
            ["id"] = id,
            ["subject"] = "Contoso export sync",
            ["start"] = start,
            ["end"] = null,
            ["attendees"] = null,
            ["transcript"] = transcript,
            ["decisions"] = new[] { new Dictionary<string, object?> { ["text"] = "Retention stays at 90 days", ["quote"] = decisionQuote } },
        };

    private static Dictionary<string, object?> Answer(string meeting = "M1", int[]? passages = null, string quote = "retention at ninety days", bool superseded = false) =>
        new()
        {
            ["meeting"] = meeting,
            ["passages"] = passages ?? [2],
            ["decision"] = "Retention stays at 90 days",
            ["quote"] = quote,
            ["superseded"] = superseded,
        };

    private static Dictionary<string, object?> Case(
        string id = "Q01", bool covered = true, string kind = "one_meeting", IReadOnlyList<Dictionary<string, object?>>? answers = null) =>
        new()
        {
            ["id"] = id,
            ["tags"] = new[] { "recall-answer" },
            ["question"] = "What did we decide about the retention?",
            ["covered"] = covered,
            ["kind"] = kind,
            ["answers"] = answers ?? (covered ? [Answer()] : []),
        };

    // Writes the set and its transcripts in a folder of the test's own and loads it.
    private RecallCorpus LoadWritten(object set, IReadOnlyDictionary<string, string>? transcripts = null)
    {
        var meetings = Path.Combine(_folder.Path, "meetings");
        Directory.CreateDirectory(meetings);
        foreach (var (name, text) in transcripts ?? new Dictionary<string, string> { ["m1.txt"] = Transcript })
        {
            File.WriteAllText(Path.Combine(meetings, name), text, Encoding.UTF8);
        }

        var file = Path.Combine(_folder.Path, "cases.json");
        File.WriteAllText(file, JsonSerializer.Serialize(set), Encoding.UTF8);
        return RecallCorpus.Load("written", file);
    }

    [Fact]
    public void A_well_formed_set_loads_its_meetings_read_as_transcripts_and_its_decisions_and_cases_as_written()
    {
        var set = LoadWritten(new { meetings = new[] { Meeting() }, cases = new[] { Case() } });

        var meeting = Assert.Single(set.Meetings);
        Assert.Equal(TranscriptPassages.Read(Transcript), meeting.Passages);
        Assert.Equal(new DateTimeOffset(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(1)), meeting.Meeting.Start);
        Assert.Equal([new RecallMeetingDecision("Retention stays at 90 days", "keep the retention")], meeting.Meeting.Decisions);
        var only = Assert.Single(set.Cases);
        Assert.Equal(("Q01", true, RecallKind.OneMeeting), (only.Id, only.Covered, only.Kind));
        var answer = Assert.Single(only.Answers);
        Assert.Equal(("M1", "Retention stays at 90 days", "retention at ninety days", false), (answer.Meeting, answer.Decision, answer.Quote, answer.Superseded));
        Assert.Equal([2], answer.Passages);
    }

    [Fact]
    public void The_hash_covers_the_cases_file_and_every_transcript_it_names()
    {
        var set = new { meetings = new[] { Meeting() }, cases = new[] { Case() } };
        var first = LoadWritten(set).Hash;

        var again = LoadWritten(set).Hash;
        var changed = LoadWritten(set, new Dictionary<string, string> { ["m1.txt"] = Transcript + "[00:40] Elena Rossi: Thanks.\n" }).Hash;

        Assert.Equal(first, again);
        Assert.NotEqual(first, changed);
    }

    public static TheoryData<string> Wrong => new()
    {
        "a case id given twice",
        "a meeting id given twice",
        "a transcript file missing",
        "a transcript with no passage",
        "a meeting decision quoting words in none of its passages",
        "a finding naming a meeting not in the set",
        "a finding naming passage 0",
        "a finding naming a passage past the meeting's last",
        "a finding quoting words in none of its passages",
        "a finding quoting words of another passage than its own",
        "covered with no answer",
        "not covered with an answer",
        "a kind of one meeting with answers in two",
        "a kind of several meetings with answers in one",
        "a kind of not covered for a covered case",
        "a finding superseded with no finding of a later meeting",
        "a finding superseded by a finding of the same meeting",
    };

    [Theory]
    [MemberData(nameof(Wrong))]
    public void An_expectation_that_cannot_be_right_is_refused_naming_its_case_or_meeting(string wrong)
    {
        var later = Meeting("M2", start: "2026-11-10T14:00:00+01:00", transcript: "meetings/m2.txt");
        List<Dictionary<string, object?>> meetings = [Meeting()];
        var cases = new List<Dictionary<string, object?>>();
        var transcripts = new Dictionary<string, string> { ["m1.txt"] = Transcript, ["m2.txt"] = Transcript };
        var names = "Q01";
        switch (wrong)
        {
            case "a case id given twice": cases = [Case(), Case()]; break;
            case "a meeting id given twice": meetings = [Meeting(), Meeting()]; cases = [Case()]; names = "M1"; break;
            case "a transcript file missing": meetings = [Meeting(transcript: "meetings/gone.txt")]; cases = [Case()]; names = "M1"; break;
            case "a transcript with no passage": transcripts["m1.txt"] = "WEBVTT\n\n"; cases = [Case()]; names = "M1"; break;
            case "a meeting decision quoting words in none of its passages": meetings = [Meeting(decisionQuote: "the retention is thirty days")]; cases = [Case()]; names = "M1"; break;
            case "a finding naming a meeting not in the set": cases = [Case(answers: [Answer(meeting: "M9")])]; break;
            case "a finding naming passage 0": cases = [Case(answers: [Answer(passages: [0, 2])])]; break;
            case "a finding naming a passage past the meeting's last": cases = [Case(answers: [Answer(passages: [2, 3])])]; break;
            case "a finding quoting words in none of its passages": cases = [Case(answers: [Answer(quote: "retention is thirty days")])]; break;
            case "a finding quoting words of another passage than its own": cases = [Case(answers: [Answer(passages: [1])])]; break;
            case "covered with no answer": cases = [Case(answers: [])]; break;
            case "not covered with an answer": cases = [Case(covered: false, kind: "not_covered", answers: [Answer()])]; break;
            case "a kind of one meeting with answers in two": meetings = [Meeting(), later]; cases = [Case(answers: [Answer(), Answer(meeting: "M2")])]; break;
            case "a kind of several meetings with answers in one": cases = [Case(kind: "several_meetings")]; break;
            case "a kind of not covered for a covered case": cases = [Case(kind: "not_covered")]; break;
            case "a finding superseded with no finding of a later meeting":
                meetings = [Meeting(), later];
                cases = [Case(kind: "several_meetings", answers: [Answer(meeting: "M2", superseded: true), Answer()])];
                break;
            case "a finding superseded by a finding of the same meeting": cases = [Case(answers: [Answer(superseded: true), Answer()])]; break;
            default: throw new ArgumentOutOfRangeException(nameof(wrong), wrong, null);
        }

        var ex = Assert.Throws<InvalidOperationException>(() => LoadWritten(new { meetings, cases }, transcripts));

        Assert.Contains(names, ex.Message, StringComparison.Ordinal);
    }

    // A case may state its question's language, so that the run reports each language
    // apart; the committed set states none.
    [Fact]
    public void A_case_may_state_the_language_of_its_question_as_en_or_it()
    {
        var english = Case("Q01");
        english["language"] = "en";
        var italian = Case("Q02");
        italian["language"] = "it";

        var set = LoadWritten(new { meetings = new[] { Meeting() }, cases = new[] { english, italian, Case("Q03") } });

        Assert.Equal([RecallLanguage.English, RecallLanguage.Italian, null], set.Cases.Select(c => c.Language));
        Assert.All(Recall.Cases, c => Assert.Null(c.Language));
    }

    [Theory]
    [InlineData("fr")]
    [InlineData("english")]
    [InlineData("IT")]
    public void A_language_other_than_en_or_it_is_refused(string language)
    {
        var spoiled = Case();
        spoiled["language"] = language;

        Assert.ThrowsAny<JsonException>(() => LoadWritten(new { meetings = new[] { Meeting() }, cases = new[] { spoiled } }));
    }

    [Theory]
    [InlineData("confidence")]
    [InlineData("-question")]
    public void A_property_the_format_does_not_have_or_one_missing_is_refused(string change)
    {
        var spoiled = Case();
        if (change.StartsWith('-'))
        {
            spoiled.Remove(change[1..]);
        }
        else
        {
            spoiled[change] = 0.9;
        }

        Assert.ThrowsAny<JsonException>(() => LoadWritten(new { meetings = new[] { Meeting() }, cases = new[] { spoiled } }));
    }

    [GeneratedRegex(@"^Q\d{2,}$")]
    private static partial Regex CaseId();
}
