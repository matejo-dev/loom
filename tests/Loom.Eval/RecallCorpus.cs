using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;

namespace Loom.Eval;

/// <summary>
/// One meeting of a recall set: its subject and times as the user
/// would give them, its transcript as a file beside the cases file, read through reader into a fresh store, and the
/// decisions meeting memory holds for it, as the extraction would have kept them (their quotes found in its passages).
/// </summary>
/// <param name="Id">Unique in its set, <c>Mnn</c> or any short name; an expected finding names it.</param>
/// <param name="Subject">The meeting's subject.</param>
/// <param name="Start">When it started, with its offset.</param>
/// <param name="End">When it ended, or null.</param>
/// <param name="Attendees">The people invited, by name, or null.</param>
/// <param name="Transcript">The transcript file, relative to the cases file, with <c>/</c> between folders: WebVTT or plain lines.</param>
/// <param name="Decisions">The decisions kept with the meeting, or null for none.</param>
internal sealed record RecallMeeting(
    string Id,
    string Subject,
    DateTimeOffset Start,
    DateTimeOffset? End,
    IReadOnlyList<string>? Attendees,
    string Transcript,
    IReadOnlyList<RecallMeetingDecision>? Decisions = null);

/// <summary>A decision meeting memory holds for a meeting of a recall set: its text and the words of a passage that support it.</summary>
internal sealed record RecallMeetingDecision(string Text, string Quote);

/// <summary>
/// One question of a recall set: either not covered, or the passages that answer it, each with
/// the decision it shows, marked superseded where a later meeting changed it.
/// </summary>
/// <param name="Id">Unique across every corpus, <c>Qnn</c>.</param>
/// <param name="Question">The question, as the user would ask it.</param>
/// <param name="Covered">Whether a meeting of the set answers it.</param>
/// <param name="Kind">One meeting, several meetings, or not covered; it must agree with the answers.</param>
/// <param name="Answers">The findings expected; none when not covered.</param>
/// <param name="Tags">Labels for what this case covers, copied into the result file.</param>
/// <param name="Notes">Free notes for the person adjudicating the case; never read by the evaluation.</param>
/// <param name="Language">
/// The language the question is asked in, <c>en</c> or <c>it</c>, or null when the case does not say: the run reports the
/// cases of each language stated apart.
/// </param>
internal sealed record RecallCase(
    string Id,
    string Question,
    bool Covered,
    RecallKind Kind,
    IReadOnlyList<ExpectedFinding> Answers,
    IReadOnlyList<string>? Tags = null,
    string? Notes = null,
    RecallLanguage? Language = null);

/// <summary>The language a recall case's question is asked in, written as its ISO 639-1 code.</summary>
internal enum RecallLanguage
{
    [JsonStringEnumMemberName("en")]
    English,

    [JsonStringEnumMemberName("it")]
    Italian,
}

/// <summary>What a recall case asks of meeting memory.</summary>
internal enum RecallKind
{
    /// <summary>The answer is in one meeting.</summary>
    OneMeeting,

    /// <summary>The answer spans several meetings.</summary>
    SeveralMeetings,

    /// <summary>No meeting of the set answers it.</summary>
    NotCovered,
}

/// <summary>
/// A finding expected: the meeting and the numbers of the passages any of which shows it, the decision in words (documenting
/// the expectation, never scored: it is free text), a quote of one of those passages, and whether a later
/// meeting of the same case superseded it.
/// </summary>
internal sealed record ExpectedFinding(string Meeting, IReadOnlyList<int> Passages, string Decision, string Quote, bool Superseded);

/// <summary>A meeting of a recall set with its transcript read: the text as the file holds it and the passages reader makes of it.</summary>
internal sealed record LoadedMeeting(RecallMeeting Meeting, string Text, IReadOnlyList<Passage> Passages);

/// <summary>
/// A recall set as the evaluation runs it: the file <c>{meetings, cases}</c> and the transcripts it names.
/// </summary>
/// <param name="Label">The set's name in the result file.</param>
/// <param name="Hash">SHA-256 of the cases file's bytes followed by each transcript file's bytes in the order of the meetings.</param>
/// <param name="Meetings">The meetings, in the file's order.</param>
/// <param name="Cases">The cases, in the file's order.</param>
internal sealed record RecallCorpus(string Label, string Hash, IReadOnlyList<LoadedMeeting> Meetings, IReadOnlyList<RecallCase> Cases)
{
    /// <summary>
    /// Loads a recall set. A shape the records do not have (an unknown or missing property) is a <c>JsonException</c>; an
    /// expectation that cannot be right is an <see cref="InvalidOperationException"/> naming the case or the meeting: an id
    /// given twice, a transcript file missing or with no passage, a meeting's decision whose quote is in none of its passages,
    /// a finding naming a meeting not in the set or a passage it does not have, a finding's quote in none of its passages,
    /// covered disagreeing with the answers, a kind disagreeing with them, a finding superseded with no finding of a later
    /// meeting in the case.
    /// </summary>
    public static RecallCorpus Load(string label, string path)
    {
        var bytes = File.ReadAllBytes(path);

        // Decoding as UTF-8 drops a BOM, which the JSON reader would reject.
        var set = JsonSerializer.Deserialize<RecallSetFile>(Text(bytes), Options)
            ?? throw new InvalidOperationException($"{path} holds no recall set.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(bytes);

        var folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? ".";
        var meetings = new List<LoadedMeeting>();
        foreach (var meeting in set.Meetings)
        {
            if (meetings.Any(m => m.Meeting.Id == meeting.Id))
            {
                throw Refused(path, $"meeting {meeting.Id} is given twice");
            }

            // The transcript is named with '/' whatever the system, so the set reads the same on Linux and Windows.
            var file = System.IO.Path.Combine(folder, meeting.Transcript.Replace('/', System.IO.Path.DirectorySeparatorChar));
            if (!File.Exists(file))
            {
                throw Refused(path, $"meeting {meeting.Id}: its transcript {meeting.Transcript} is missing");
            }

            var transcript = File.ReadAllBytes(file);
            hash.AppendData(transcript);
            var text = Text(transcript);
            var passages = TranscriptPassages.Read(text);
            if (passages.Count == 0)
            {
                throw Refused(path, $"meeting {meeting.Id}: its transcript {meeting.Transcript} holds no passage");
            }

            // As meeting memory keeps a decision only when its quote is found in a passage.
            foreach (var decision in meeting.Decisions ?? [])
            {
                if (string.IsNullOrWhiteSpace(decision.Quote) || !passages.Any(p => p.Text.Contains(decision.Quote, StringComparison.OrdinalIgnoreCase)))
                {
                    throw Refused(path, $"meeting {meeting.Id}: the quote of the decision \"{decision.Text}\" is in none of its passages");
                }
            }

            meetings.Add(new LoadedMeeting(meeting, text, passages));
        }

        var byId = meetings.ToDictionary(m => m.Meeting.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in set.Cases)
        {
            if (!seen.Add(c.Id))
            {
                throw Refused(path, $"case {c.Id} is given twice");
            }

            Check(path, c, byId);
        }

        return new RecallCorpus(label, Convert.ToHexStringLower(hash.GetHashAndReset()), meetings, set.Cases);
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    // Each expected finding on passages of its meeting, one of which holds its quote (the operation rejects any other quote); covered and kind agreeing with the answers; a finding superseded only by one of a meeting that started
    // later in the same case.
    private static void Check(string path, RecallCase c, Dictionary<string, LoadedMeeting> meetings)
    {
        foreach (var answer in c.Answers)
        {
            if (!meetings.TryGetValue(answer.Meeting, out var meeting))
            {
                throw Refused(path, $"case {c.Id}: a finding names the meeting {answer.Meeting}, which the set does not hold");
            }

            if (answer.Passages.Count == 0 || answer.Passages.Any(n => n < 1 || n > meeting.Passages.Count))
            {
                throw Refused(
                    path,
                    $"case {c.Id}: a finding names passages {string.Join(", ", answer.Passages)} of {answer.Meeting}, which has passages 1 to {meeting.Passages.Count}");
            }

            if (string.IsNullOrWhiteSpace(answer.Quote)
                || !answer.Passages.Any(n => meeting.Passages[n - 1].Text.Contains(answer.Quote, StringComparison.OrdinalIgnoreCase)))
            {
                throw Refused(path, $"case {c.Id}: the quote \"{answer.Quote}\" is in none of the passages its finding names in {answer.Meeting}");
            }
        }

        if (c.Covered != c.Answers.Count > 0)
        {
            throw Refused(path, $"case {c.Id}: covered is {(c.Covered ? "true" : "false")} with {c.Answers.Count} finding(s)");
        }

        var count = c.Answers.Select(a => a.Meeting).Distinct(StringComparer.Ordinal).Count();
        var kind = !c.Covered ? RecallKind.NotCovered : count > 1 ? RecallKind.SeveralMeetings : RecallKind.OneMeeting;
        if (c.Kind != kind)
        {
            throw Refused(path, $"case {c.Id}: its kind is {c.Kind} while its findings make it {kind}");
        }

        foreach (var answer in c.Answers.Where(a => a.Superseded))
        {
            var start = meetings[answer.Meeting].Meeting.Start;
            if (!c.Answers.Any(other => meetings[other.Meeting].Meeting.Start > start))
            {
                throw Refused(path, $"case {c.Id}: the finding in {answer.Meeting} is superseded with no finding of a later meeting");
            }
        }
    }

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes).TrimStart('﻿');

    private static InvalidOperationException Refused(string path, string reason) => new($"{path}: {reason}.");

    private sealed record RecallSetFile(IReadOnlyList<RecallMeeting> Meetings, IReadOnlyList<RecallCase> Cases);
}

/// <summary>
/// The score of one recall run: retrieval and generation apart.
/// </summary>
/// <param name="Retrieved">
/// True when every expected finding has a passage among those the search found, ranked or context; null for a case not
/// covered, whose retrieval is not scored.
/// </param>
/// <param name="AnswersRetrieved">How many expected findings have a passage among those found.</param>
/// <param name="Answers">How many findings the case expects.</param>
/// <param name="Generated">
/// True when the operation answered covered rightly, cited every expected finding the search retrieved (a finding naming one
/// of its passages) and marked each superseded rightly; null when the case is covered and the search retrieved none of its
/// findings, so that no right answer exists on the passages found.
/// </param>
/// <param name="CoveredRight">Whether the operation's covered equals the case's; false when the operation failed.</param>
/// <param name="AnswersCited">How many of the expected findings retrieved a finding of the answer cites.</param>
/// <param name="SupersededWrong">How many citing findings mark superseded otherwise than expected.</param>
/// <param name="ExtraFindings">How many findings cite no passage of an expected finding: reported, never failing.</param>
/// <param name="Outcome">
/// <c>ok</c>, or the problems space-separated in this order: <c>not_retrieved:M/n</c> for each expected finding the search
/// missed; then the operation's failure status in snake_case, or, when generation is scored, <c>covered_wrong</c> and
/// <c>not_cited:M/n</c> or <c>superseded_wrong:M/n</c> for each expected finding retrieved; an expected finding is named by its
/// meeting's id in the set and its first passage, in the case's order.
/// </param>
internal sealed record RecallScore(
    bool? Retrieved,
    int AnswersRetrieved,
    int Answers,
    bool? Generated,
    bool CoveredRight,
    int AnswersCited,
    int SupersededWrong,
    int ExtraFindings,
    string Outcome);

/// <summary>Deterministic scoring of a recall run; the decision's wording is not scored.</summary>
internal static class RecallScorer
{
    /// <summary>
    /// Scores what <c>recall</c> answered for <paramref name="expected"/>, the store's meetings named by their ids in the set
    /// through <paramref name="meetings"/>.
    /// </summary>
    public static RecallScore Score(RecallCase expected, IReadOnlyDictionary<MeetingId, string> meetings, RecallAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(meetings);
        ArgumentNullException.ThrowIfNull(answer);

        // A passage as the set names it: its meeting's id in the set and its number. A meeting the set does not name (none, in
        // a store the run filled from the set) is named by its id.
        string Name(MeetingId id) => meetings.TryGetValue(id, out var name) ? name : id.ToString();
        var found = answer.Found.Meetings
            .SelectMany(m => m.Passages.Select(p => (Meeting: Name(m.Id), p.Number)))
            .ToHashSet();
        var cited = answer.Findings.Select(f => (Meeting: Name(f.Meeting), Number: f.Passage, f.Superseded)).ToList();

        bool Holds(ExpectedFinding finding, (string Meeting, int Number) passage) =>
            string.Equals(passage.Meeting, finding.Meeting, StringComparison.Ordinal) && finding.Passages.Contains(passage.Number);
        string Label(ExpectedFinding finding) => string.Create(CultureInfo.InvariantCulture, $"{finding.Meeting}/{finding.Passages[0]}");

        var problems = new List<string>();
        var retrieved = new List<ExpectedFinding>();
        foreach (var finding in expected.Answers)
        {
            if (found.Any(p => Holds(finding, p)))
            {
                retrieved.Add(finding);
            }
            else
            {
                problems.Add($"not_retrieved:{Label(finding)}");
            }
        }

        var extra = cited.Count(f => !expected.Answers.Any(e => Holds(e, (f.Meeting, f.Number))));
        var failed = answer.Status != ExtractionStatus.Ok;
        var coveredRight = !failed && answer.Covered == expected.Covered;

        // A covered case whose findings the search missed entirely has no right answer on the passages found.
        var scored = !expected.Covered || retrieved.Count > 0;
        var citedCount = 0;
        var supersededWrong = 0;
        if (failed)
        {
            problems.Add(JsonNamingPolicy.SnakeCaseLower.ConvertName(answer.Status.ToString()));
        }
        else if (scored)
        {
            if (!coveredRight)
            {
                problems.Add("covered_wrong");
            }

            foreach (var finding in retrieved)
            {
                var citing = cited.Where(f => Holds(finding, (f.Meeting, f.Number))).ToList();
                if (citing.Count == 0)
                {
                    problems.Add($"not_cited:{Label(finding)}");
                    continue;
                }

                citedCount++;
                if (citing.Any(f => f.Superseded != finding.Superseded))
                {
                    supersededWrong++;
                    problems.Add($"superseded_wrong:{Label(finding)}");
                }
            }
        }

        bool? generated = !scored ? null : !failed && coveredRight && citedCount == retrieved.Count && supersededWrong == 0;
        return new RecallScore(
            Retrieved: expected.Covered ? retrieved.Count == expected.Answers.Count : null,
            AnswersRetrieved: retrieved.Count,
            Answers: expected.Answers.Count,
            Generated: generated,
            CoveredRight: coveredRight,
            AnswersCited: citedCount,
            SupersededWrong: supersededWrong,
            ExtraFindings: extra,
            Outcome: problems.Count == 0 ? "ok" : string.Join(' ', problems));
    }
}
