using Loom.Core.Application;
using Loom.Core.Decisions;

namespace Loom.Core.Presenting;

/// <summary>
/// The present function: one pure function of the state the tray's read finds, which
/// returns what must be on screen now, or nothing. It runs on every read of the tray, never in the poll, which only
/// creates and updates decisions. The meeting hold, the grouping window, the catch-up after the PC was off and the digest
/// all go through it, so that its rule is one property of one function.
/// </summary>
public static class Present
{
    /// <summary>
    /// What must be on screen at <see cref="PresentInput.Now"/>, or null for nothing.
    /// <list type="bullet">
    /// <item>Inside a meeting of an available calendar: nothing.</item>
    /// <item>Every presented decision, until it is answered or deferred: a flyout on screen stays there, and one lost with
    /// the tray comes back.</item>
    /// <item>The open decisions and a new digest only when no flyout showed something new within the grouping window;
    /// otherwise they are held until the window ends, then shown together.</item>
    /// <item>A new digest when a digest time has passed since the last digest shown and something entered the panel at or
    /// after that digest's end and before the latest digest time: what enters later waits for the next digest, so
    /// a digest time with nothing to list is skipped. A digest shown and not yet closed stays, less what was answered
    /// since.</item>
    /// <item>A candidate or a plan in shadow mode waiting for an answer is in every new digest, and in the one on screen,
    /// whose end is after it was proposed, whatever the digest's start: it comes back each day until answered, and a digest
    /// with one waiting is never empty.</item>
    /// </list>
    /// Deferred decisions never raise a flyout: they are in the digest.
    /// </summary>
    public static Presentation? Flyout(PresentInput input)
    {
        var now = input.Now;
        if (input.Calendar.Busy.Any(meeting => meeting.Start <= now && now < meeting.End))
        {
            return null;
        }

        var windowPassed = input.LastFlyoutShownAt is not { } last || now - last >= input.Settings.GroupingWindow;
        IReadOnlyList<DecisionId> decisions =
        [
            .. input.Decisions
                .Where(d => d.Disposition == DecisionDisposition.Presented || (windowPassed && d.Disposition == DecisionDisposition.Open))
                .Select(d => d.Id),
        ];
        var digest = Digest(input, windowPassed);
        return decisions.Count == 0 && digest is null ? null : new Presentation(decisions, digest);
    }

    /// <summary>
    /// Where a digest shown after <paramref name="last"/> starts: where the digest on screen started while it is not
    /// closed, so that it grows rather than loses what the user has not closed yet; otherwise at the end of the last digest
    /// shown, or nowhere before the first.
    /// </summary>
    internal static DateTimeOffset? DigestFrom(ShownDigest? last) => last is { Closed: false } ? last.From : last?.Until;

    /// <summary>A deferred decision is stale from <see cref="LoomSettings.StaleAfter"/> after it was deferred.</summary>
    internal static bool IsStale(Decision decision, DateTimeOffset now, TimeSpan staleAfter) =>
        decision is { Disposition: DecisionDisposition.Deferred, DeferredAt: { } deferredAt } && now - deferredAt >= staleAfter;

    // The digest up to the latest digest time once the window allows a new flyout, otherwise up to the end of the digest
    // last shown, which lists something only while that digest is not closed. A deferred decision enters the range when it
    // was deferred and again when it turned stale. A waiting candidate or shadow plan ignores the range's start, but a
    // digest whose range is empty (the one last shown, already closed) lists nothing.
    private static DigestPresentation? Digest(PresentInput input, bool windowPassed)
    {
        var settings = input.Settings;
        DateTimeOffset? until = windowPassed ? settings.LatestDigestTime(input.Now) : input.LastDigest?.Until;
        if (until is not { } end)
        {
            return null;
        }

        var from = DigestFrom(input.LastDigest);
        var start = from ?? DateTimeOffset.MinValue;
        bool InRange(DateTimeOffset at) => at >= start && at < end;
        bool Listed(DigestItem item) =>
            item.Kind == DigestItemKind.ExcerptNotAnalysed ? InRange(item.Since) : start < end && item.Since < end;

        var deferred = input.Decisions
            .Where(d => d is { Disposition: DecisionDisposition.Deferred, DeferredAt: { } at } && (InRange(at) || InRange(at + settings.StaleAfter)))
            .ToList();
        IReadOnlyList<DigestItem> items = [.. input.PanelItems.Where(Listed).OrderBy(i => i.Since)];
        return deferred.Count == 0 && items.Count == 0
            ? null
            : new DigestPresentation(
                from,
                end,
                [.. deferred.Select(d => d.Id)],
                [.. deferred.Where(d => IsStale(d, input.Now, settings.StaleAfter)).Select(d => d.Id)],
                items);
    }
}

/// <summary>The inputs of the present function.</summary>
/// <param name="Now">When the tray asks.</param>
/// <param name="Decisions">The decisions not yet answered nor withdrawn, of every kind and disposition.</param>
/// <param name="PanelItems">
/// What the digest lists that is not a decision: candidates not reviewed, plans confirmed in shadow mode, excerpts not
/// analysed, each with the time it entered the panel.
/// </param>
/// <param name="Calendar">The user's calendar, or <see cref="CalendarView.Unavailable"/>.</param>
/// <param name="LastFlyoutShownAt">When the tray last reported a flyout that showed something new, or null.</param>
/// <param name="LastDigest">The last digest the tray reported shown, or null before the first.</param>
/// <param name="Settings">The grouping window, the digest time, the stale age and the user's zone.</param>
public sealed record PresentInput(
    DateTimeOffset Now,
    IReadOnlyList<Decision> Decisions,
    IReadOnlyList<DigestItem> PanelItems,
    CalendarView Calendar,
    DateTimeOffset? LastFlyoutShownAt,
    ShownDigest? LastDigest,
    LoomSettings Settings);

/// <summary>What must be on screen: the decisions to answer and the digest, either of which may be empty.</summary>
/// <param name="Decisions">The presented decisions and the open ones released, oldest first.</param>
/// <param name="Digest">The digest, or null.</param>
public sealed record Presentation(IReadOnlyList<DecisionId> Decisions, DigestPresentation? Digest);

/// <summary>
/// One digest: what entered the panel at or after <paramref name="From"/> and before <paramref name="Until"/>, the
/// digest time it was due at, and every candidate still waiting that was proposed before <paramref name="Until"/>.
/// </summary>
/// <param name="From">The end of the digest shown before, or null for the first digest, which lists everything before its time.</param>
/// <param name="Until">The digest time this digest was due at.</param>
/// <param name="Decisions">
/// The deferred decisions deferred in the range, and those that turned stale in it, oldest first.
/// </param>
/// <param name="Stale">Those of <paramref name="Decisions"/> that are stale now.</param>
/// <param name="Items">
/// The texts not analysed that entered the panel in the range and the candidates and shadow plans waiting, oldest first.
/// </param>
public sealed record DigestPresentation(
    DateTimeOffset? From,
    DateTimeOffset Until,
    IReadOnlyList<DecisionId> Decisions,
    IReadOnlyList<DecisionId> Stale,
    IReadOnlyList<DigestItem> Items);

/// <summary>One thing the digest lists that is not a decision.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Subject">Its id: the plan's for a candidate or a plan in shadow mode, the excerpt's for a text not analysed.</param>
/// <param name="Since">When it entered the panel: a plan's proposal, the time loom received an excerpt.</param>
public sealed record DigestItem(DigestItemKind Kind, string Subject, DateTimeOffset Since);

/// <summary>The panel items of the digest.</summary>
public enum DigestItemKind
{
    /// <summary>A candidate not yet confirmed or rejected.</summary>
    Candidate,

    /// <summary>A plan confirmed in shadow mode, waiting to be confirmed again.</summary>
    ShadowPlan,

    /// <summary>A text whose analysis failed and waits for the user's retry.</summary>
    ExcerptNotAnalysed,
}

/// <summary>The last digest the tray reported shown.</summary>
/// <param name="From">The end of the digest shown before it, or null.</param>
/// <param name="Until">The digest time it was due at.</param>
/// <param name="Closed">True once the tray reported the flyout that showed it closed, with "later" or dismissed.</param>
public sealed record ShownDigest(DateTimeOffset? From, DateTimeOffset Until, bool Closed);

/// <summary>The calendar as present sees it: unavailable (no connector, or the connector revoked), or the user's meetings.</summary>
/// <param name="Available">False when loom has no calendar: the meeting rule is then inactive.</param>
/// <param name="Busy">The meetings; empty when unavailable.</param>
public sealed record CalendarView(bool Available, IReadOnlyList<BusyInterval> Busy)
{
    /// <summary>No calendar: the meeting rule is inactive.</summary>
    public static CalendarView Unavailable { get; } = new(false, []);

    /// <summary>A calendar with these meetings.</summary>
    public static CalendarView With(params BusyInterval[] busy) => new(true, busy);
}

/// <summary>One meeting: the user is busy from <paramref name="Start"/> included to <paramref name="End"/> excluded.</summary>
public readonly record struct BusyInterval(DateTimeOffset Start, DateTimeOffset End);
