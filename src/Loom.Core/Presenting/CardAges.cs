using System.Globalization;
using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Noise;
using Loom.Core.Plans;
using Loom.Core.Storage;

namespace Loom.Core.Presenting;

/// <summary>
/// When loom first saw what a card is about, and how many times it was pushed later, read
/// from what the store already keeps, so that pushes made before answers were recorded count too: the snoozes and postponements answered
/// on the decisions about the card's steps, and the noise log's "later" and dismissed entries naming them; a candidate is
/// pushed once by each digest that carried it and was closed with "later" or its X. One per read of the flyout or the panel:
/// the decisions and the noise log are read once, when first asked.
/// </summary>
internal sealed class CardAges(IStoreTransaction tx, LoomSettings settings)
{
    private static readonly DecisionOptionKind[] Pushing =
        [DecisionOptionKind.SnoozeOneHour, DecisionOptionKind.SnoozeUntilStartOfDay, DecisionOptionKind.Postpone];

    private IReadOnlyList<Decision>? _decisions;
    private IReadOnlyList<Closed>? _closes;

    /// <summary>
    /// When loom first saw what <paramref name="plan"/> is about: when its source's text was received (a captured line when
    /// written), the oldest of its own and of every plan merged into it.
    /// </summary>
    public DateTimeOffset FirstSeen(Plan plan) =>
        Merged(plan.Id).Prepend(plan).Select(p => tx.Excerpts.Get(p.Excerpt)?.AddedAt ?? p.CreatedAt).Min();

    /// <summary>
    /// How many times a decision's card was pushed later: every decision about one of <paramref name="steps"/>, and the card
    /// itself (none for a step of the list), counts each "later" or closed flyout that named it and its answer if it snoozed
    /// or postponed one of them.
    /// </summary>
    public int Pushes(DecisionId? card, IReadOnlyList<StepId> steps)
    {
        var about = Decisions()
            .Where(d => d.Id == card || d.Steps.Any(steps.Contains))
            .ToList();
        var ids = about.Select(d => d.Id.ToString()).ToHashSet(StringComparer.Ordinal);
        var snoozed = about.Count(d => d.Answer.Any(a => steps.Contains(a.Step) && Pushing.Contains(a.Option)));
        return snoozed + Closes().Count(c => c.Decisions.Overlaps(ids));
    }

    /// <summary>
    /// How many times a candidate's card was pushed later: each digest closed with "later" or its X that carried it, every
    /// digest ending after the plan was proposed carrying it.
    /// </summary>
    public int Pushes(Plan candidate) => Closes().Count(c => c.DigestUntil is { } until && candidate.CreatedAt < until);

    /// <summary>"first seen Tue 24 Nov, 09:12 · pushed later 3 times"; with no push, the first part alone.</summary>
    public string Line(DateTimeOffset firstSeen, int pushes) =>
        $"first seen {FlyoutBuilder.When(firstSeen, settings)}"
        + (pushes == 0 ? string.Empty : $" · pushed later {pushes.ToString(CultureInfo.InvariantCulture)} {(pushes == 1 ? "time" : "times")}");

    private IEnumerable<Plan> Merged(PlanId plan) => tx.Plans.MergedInto(plan).SelectMany(p => Merged(p.Id).Prepend(p));

    private IReadOnlyList<Decision> Decisions() => _decisions ??= tx.Decisions.List();

    // Every flyout closed with "later" or its X, as the noise log names it: its decisions, then the digest's end if it showed
    // one (TrayReports).
    private IReadOnlyList<Closed> Closes() => _closes ??=
    [
        .. tx.Noise.Since(DateTimeOffset.MinValue)
            .Where(e => e.Kind is NoiseEventKind.FlyoutLater or NoiseEventKind.FlyoutDismissed)
            .Select(e => Closed.Of(e.Subject)),
    ];

    private sealed record Closed(HashSet<string> Decisions, DateTimeOffset? DigestUntil)
    {
        public static Closed Of(string subject)
        {
            var parts = subject.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            DateTimeOffset? until = parts.Length > 0
                && DateTimeOffset.TryParseExact(parts[^1], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                    ? at
                    : null;
            return new Closed([.. until is null ? parts : parts[..^1]], until);
        }
    }
}
