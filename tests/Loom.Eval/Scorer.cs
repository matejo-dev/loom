using System.Globalization;
using Loom.Core.Extraction;
using Loom.Core.MeetingMemory;

namespace Loom.Eval;

/// <summary>
/// Deterministic scoring on structured fields only; free text is not scored.
/// A case passes a run when the multiset of (action, trigger) matches, every expected reference appears
/// in the matching step's references or description, and every expected due date matches.
/// A negative case passes when there are no steps. The owner flag must match on every step, and the references expected as written must appear in the step's
/// references themselves, kind word included.
/// </summary>
internal static class Scorer
{
    public static (bool Pass, string Outcome) Score(Expected expected, ExtractionResult output)
    {
        if (expected.Steps.Count == 0)
        {
            return output.Steps.Count == 0 ? (true, "ok") : (false, $"false_positive({output.Steps.Count})");
        }

        if (output.Steps.Count == 0)
        {
            return (false, "missed_all");
        }

        var remaining = output.Steps.ToList();
        var problems = new List<string>();
        foreach (var e in expected.Steps)
        {
            var candidates = remaining.Where(s => s.Action == e.Action && s.Trigger == e.Trigger).ToList();
            if (candidates.Count == 0)
            {
                problems.Add($"missing:{Name(e.Action, e.Trigger)}");
                continue;
            }

            var match = candidates.FirstOrDefault(s => RefsOk(e, s) && DateOk(e, s) && OwnerOk(e, s) && AsWrittenOk(e, s))
                ?? candidates.FirstOrDefault(s => OwnerOk(e, s))
                ?? candidates[0];
            remaining.Remove(match);
            if (!RefsOk(e, match))
            {
                problems.Add($"wrong_ref:{Name(e.Action, e.Trigger)}");
            }

            if (!DateOk(e, match))
            {
                problems.Add($"wrong_date:{Date(match.DueDate)}!={Date(e.DueDate)}");
            }

            if (!OwnerOk(e, match))
            {
                problems.Add($"wrong_owner:{Name(e.Action, e.Trigger)}");
            }

            problems.AddRange(NotAsWritten(e, match).Select(r => $"not_as_written:{r}"));
        }

        if (remaining.Count > 0)
        {
            problems.Add($"invented({remaining.Count}):{string.Join("+", remaining.Select(s => Name(s.Action, s.Trigger)))}");
        }

        return problems.Count == 0 ? (true, "ok") : (false, string.Join(" ", problems));
    }

    /// <summary>
    /// The decisions of a transcript case, reported, never gated sets the recall
    /// thresholds; null for a case that expects nothing of them. Scored as the daemon keeps them: a decision whose quote is in
    /// no passage of the transcript is dropped. A kept decision matches an expected one when either quote holds
    /// the other, ignoring case, since a model may quote a few words more or less than the case.
    /// </summary>
    public static DecisionScore? Decisions(Expected expected, ExtractionResult output, IReadOnlyList<Passage> passages)
    {
        if (expected.Decisions is not { } wanted)
        {
            return null;
        }

        var kept = DecisionQuotes.Found(output.Decisions, passages).ToList();
        var dropped = output.Decisions.Count - kept.Count;
        var found = 0;
        foreach (var e in wanted)
        {
            if (kept.FirstOrDefault(d => Overlaps(d.Quote, e.Quote)) is { } match)
            {
                kept.Remove(match);
                found++;
            }
        }

        return new DecisionScore(wanted.Count, found, kept.Count, dropped);
    }

    private static bool Overlaps(string a, string b) =>
        a.Contains(b, StringComparison.OrdinalIgnoreCase) || b.Contains(a, StringComparison.OrdinalIgnoreCase);

    private static bool RefsOk(ExpectedStep e, ExtractedStep s)
    {
        var joined = string.Join(" | ", s.References) + " | " + s.Description;
        return e.References.All(r => joined.Contains(r, StringComparison.OrdinalIgnoreCase));
    }

    private static bool DateOk(ExpectedStep e, ExtractedStep s) => e.DueDate is null || e.DueDate == s.DueDate;

    private static bool OwnerOk(ExpectedStep e, ExtractedStep s) => e.OwnerStated == s.OwnerStated;

    private static bool AsWrittenOk(ExpectedStep e, ExtractedStep s) => !NotAsWritten(e, s).Any();

    // A reference expected as written is looked for in the step's references only: found only in the description, or bare,
    // it is not kept as the source wrote it.
    private static IEnumerable<string> NotAsWritten(ExpectedStep e, ExtractedStep s) =>
        (e.ReferencesAsWritten ?? []).Where(r => !s.References.Any(x => x.Contains(r, StringComparison.OrdinalIgnoreCase)));

    private static string Name(ExtractedAction a, ExtractedTrigger t) => $"{a}/{t}";

    private static string Date(DateOnly? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "null";
}

/// <summary>How one run did on a transcript case's decisions: reported, not gated.</summary>
/// <param name="Expected">The decisions the case expects.</param>
/// <param name="Found">Those of them a kept decision of the answer matches.</param>
/// <param name="Extra">Decisions of the answer kept, their quote found, that match none expected.</param>
/// <param name="Dropped">Decisions of the answer whose quote is in no passage, which the daemon would not keep.</param>
internal sealed record DecisionScore(int Expected, int Found, int Extra, int Dropped)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"decisions {Found}/{Expected}, extra {Extra}, dropped {Dropped}");
}
