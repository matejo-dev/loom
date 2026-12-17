using System.Globalization;
using Loom.Core.Extraction;

namespace Loom.Core.MeetingMemory;

/// <summary>
/// What <c>recall</c> sends to the Answer recall operation and how it reads the answer back. The request holds, for each meeting a search found (latest first), the passages found, their
/// context, and the passage of each of its decisions that the search did not find, by number, numbered <c>P1</c>, <c>P2</c>,
/// ... across the meetings; then the meetings' decisions, <c>D1</c>, <c>D2</c>, ..., each naming its passage's id, so that
/// every decision sent can be a finding. What the search found, which retrieval is scored
/// on, is not changed by the passages added for the decisions.
/// </summary>
internal static class MeetingRecall
{
    /// <summary>
    /// The terms <c>recall</c> searches: the question's own terms
    /// first, then the rewrite's, normalised (<see cref="MeetingSearch.RewriteTerms"/>), that the question's do not already
    /// hold, in the rewrite's order; and what the answer says of the rewrite: its status and exactly the terms it added. A
    /// rewrite that failed, or none configured, adds no term, so the search is the question's own.
    /// </summary>
    /// <param name="own">The question's own terms (<see cref="MeetingSearch.Terms"/>).</param>
    /// <param name="outcome">What the rewrite answered, or null when no rewrite operation is configured.</param>
    public static (IReadOnlyList<string> Terms, RecallRewrite Rewrite) Union(IReadOnlyList<string> own, RewriteOutcome? outcome)
    {
        if (outcome is null)
        {
            return (own, new RecallRewrite(ExtractionStatus.Unavailable, [], "No rewrite operation is configured."));
        }

        if (outcome.Status != ExtractionStatus.Ok)
        {
            return (own, new RecallRewrite(outcome.Status, [], outcome.Detail));
        }

        List<string> added = [.. MeetingSearch.RewriteTerms(outcome.Terms ?? []).Where(t => !own.Contains(t, StringComparer.Ordinal))];
        return ([.. own, .. added], new RecallRewrite(ExtractionStatus.Ok, added, null));
    }

    /// <summary>The request for <paramref name="question"/> over what a search found, and where each passage id points.</summary>
    public static (RecallRequest Request, IReadOnlyDictionary<string, SentPassage> Sent) Request(
        string question, IReadOnlyList<SearchedMeeting> meetings)
    {
        var passages = new List<RecallPassage>();
        var decisions = new List<RecallDecision>();
        var sent = new Dictionary<string, SentPassage>(StringComparer.Ordinal);
        foreach (var meeting in meetings)
        {
            var found = meeting.Found;
            var numbers = found.Passages.Select(p => p.Number).Concat(found.Decisions.Select(d => d.Passage)).ToHashSet();
            var ids = new Dictionary<int, string>();
            foreach (var passage in meeting.All.Where(p => numbers.Contains(p.Number)))
            {
                var id = string.Create(CultureInfo.InvariantCulture, $"P{passages.Count + 1}");
                ids[passage.Number] = id;
                passages.Add(new RecallPassage(id, found.Subject, found.Start, passage.Speaker, passage.Offset, passage.Text));
                sent[id] = new SentPassage(found, passage);
            }

            foreach (var decision in found.Decisions)
            {
                // A decision's passage is one of its meeting's (a foreign key of the store), so it was just sent.
                decisions.Add(new RecallDecision(
                    string.Create(CultureInfo.InvariantCulture, $"D{decisions.Count + 1}"),
                    found.Subject, found.Start, decision.Text, decision.Quote, ids[decision.Passage]));
            }
        }

        return (new RecallRequest(question, passages, decisions), sent);
    }

    /// <summary>
    /// The findings of an answer that was ok, as <c>recall</c> answers them, in the operation's order (latest meeting first);
    /// null when a finding names a passage that was not sent, which the operation's own check rules out.
    /// </summary>
    public static IReadOnlyList<RecallFinding>? Findings(
        IReadOnlyList<RecallFindingAnswer> answers, IReadOnlyDictionary<string, SentPassage> sent)
    {
        var findings = new List<RecallFinding>();
        foreach (var answer in answers)
        {
            if (!sent.TryGetValue(answer.PassageId, out var at))
            {
                return null;
            }

            findings.Add(new RecallFinding(
                at.Meeting.Id, at.Meeting.Subject, at.Meeting.Start, at.Passage.Number, at.Passage.Speaker, at.Passage.Offset,
                answer.Decision, answer.Quote, answer.Superseded));
        }

        return findings;
    }
}

/// <summary>One passage a recall request sent, with its meeting.</summary>
/// <param name="Meeting">The meeting found that holds it.</param>
/// <param name="Passage">The passage.</param>
internal sealed record SentPassage(FoundMeeting Meeting, Passage Passage);
