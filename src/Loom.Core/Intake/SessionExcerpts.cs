using Loom.Core.Extraction;

namespace Loom.Core.Intake;

/// <summary>The shared rules for session excerpts.</summary>
public static class SessionExcerpts
{
    /// <summary>How long a session must be quiet before it is read.</summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(2);

    /// <summary>The size an excerpt is cut at, in estimated tokens, at turn boundaries.</summary>
    public const int ExcerptTokenBudget = 8000;

    /// <summary>
    /// The token estimate: characters of the rendered excerpt divided by this. Four characters per token is the usual
    /// rough figure for English; the budget is a size limit, not a billing figure, so a rough estimate is enough.
    /// </summary>
    public const int CharactersPerToken = 4;

    /// <summary>How many turns before the first new one an excerpt repeats as context.</summary>
    /// <remarks>
    /// Turns older than the feed's baseline are repeated too, on purpose: a reply means little without what it answers.
    /// docs/sources.md tells the user.
    /// </remarks>
    public const int ContextTurns = 4;

    private const int BudgetCharacters = ExcerptTokenBudget * CharactersPerToken;

    // The new turns, cut between turns into excerpts of at most the budget, each led by up to ContextTurns earlier
    // turns that fit beside its first new turn. A single turn over the budget is sent whole, alone.
    public static IEnumerable<SourceExcerpt> Cut(
        List<SessionTurn> turns, int firstNew, SourceKind kind, TimeZoneInfo userZone,
        Func<SessionTurn, string> context, Func<string, string?> remoteOf)
    {
        // The origin of a folder, read once per call: the turns of a session mostly share one.
        var remotes = new Dictionary<string, string?>(StringComparer.Ordinal);
        var start = firstNew;
        while (start < turns.Count)
        {
            var length = turns[start].Rendered.Length;
            var from = start;
            while (from > 0 && start - from < ContextTurns && Fits(length, turns[from - 1]))
            {
                from--;
                length += SessionTranscriptFormat.TurnSeparator.Length + turns[from].Rendered.Length;
            }

            var end = start + 1;
            while (end < turns.Count && Fits(length, turns[end]))
            {
                length += SessionTranscriptFormat.TurnSeparator.Length + turns[end].Rendered.Length;
                end++;
            }

            var last = turns[end - 1];
            yield return new SourceExcerpt(
                kind,
                TimeZoneInfo.ConvertTime(last.At, userZone),
                context(last),
                SessionTranscriptFormat.Join(turns[from..end].Select(t => t.Rendered)),
                Origin(turns[from..end], remotes, remoteOf));
            start = end;
        }
    }

    private static bool Fits(int length, SessionTurn next) =>
        length + SessionTranscriptFormat.TurnSeparator.Length + next.Rendered.Length <= BudgetCharacters;

    // Where the excerpt's human turns ran, only when it is certain: every human turn in a folder
    // whose repository has the same origin remote, with the branch when they all ran on one. A turn with no folder, a
    // folder whose origin is unknown, two remotes, or no human turn at all give no origin. The assistant may look at another
    // repository while the user works in one, so only the human turns count.
    private static GitOrigin? Origin(List<SessionTurn> turns, Dictionary<string, string?> remotes, Func<string, string?> remoteOf)
    {
        var human = turns.Where(t => t.Human).ToList();
        if (human.Count == 0 || human.Any(t => string.IsNullOrWhiteSpace(t.Cwd)))
        {
            return null;
        }

        var urls = human
            .Select(t => remotes.TryGetValue(t.Cwd!, out var known) ? known : remotes[t.Cwd!] = remoteOf(t.Cwd!))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (urls is not [{ } url])
        {
            return null;
        }

        var branches = human.Select(t => t.GitBranch).Distinct(StringComparer.Ordinal).ToList();
        return new GitOrigin(url, branches is [{ Length: > 0 } branch] ? branch : null);
    }

    /// <summary>A rendered turn and the metadata used to place its excerpt.</summary>
    public sealed record SessionTurn(DateTimeOffset At, string Rendered, string? Cwd, string? GitBranch, bool Human);
}
