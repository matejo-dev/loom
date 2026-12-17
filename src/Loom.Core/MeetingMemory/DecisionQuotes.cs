using Loom.Core.Extraction;

namespace Loom.Core.MeetingMemory;

/// <summary>
/// The check of every decision's quote against the meeting's passages: a quote is
/// looked for within one passage's text, never across two nor in the speaker's name, verbatim first and then ignoring case,
/// and kept with the passage's own characters and its number. A decision whose quote is in no passage is not kept: the
/// analysis record keeps it as returned, and its count is the difference.
/// </summary>
public static class DecisionQuotes
{
    /// <summary>The decisions of <paramref name="decisions"/> whose quote is found, in their order, each with a new id.</summary>
    public static IReadOnlyList<MeetingDecision> Found(IReadOnlyList<ExtractedDecision> decisions, IReadOnlyList<Passage> passages)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        ArgumentNullException.ThrowIfNull(passages);
        var found = new List<MeetingDecision>();
        foreach (var decision in decisions)
        {
            foreach (var passage in passages)
            {
                if (Verbatim(passage.Text, decision.Quote) is { } quote)
                {
                    found.Add(new MeetingDecision(MeetingDecisionId.New(), decision.Text, quote, passage.Number));
                    break;
                }
            }
        }

        return found;
    }

    // The quote as the text writes it, or null when it is not there; a blank quote supports nothing.
    private static string? Verbatim(string text, string quote)
    {
        if (string.IsNullOrWhiteSpace(quote))
        {
            return null;
        }

        var at = text.IndexOf(quote, StringComparison.Ordinal);
        if (at < 0)
        {
            at = text.IndexOf(quote, StringComparison.OrdinalIgnoreCase);
        }

        return at < 0 ? null : text.Substring(at, quote.Length);
    }
}
