using System.Globalization;
using Loom.Core.Decisions;
using Loom.Core.Noise;
using Loom.Core.Storage;

namespace Loom.Core.Presenting;

/// <summary>
/// The tray's reports: what the tray says it has on screen
/// changes the decisions it names and is written to the noise log, and the noise log is where present reads the last
/// flyout and the last digest shown. The core acts on what the user saw, not on what present would return now.
/// </summary>
internal static class TrayReports
{
    /// <summary>
    /// What the tray last reported: when the last flyout that showed something new was shown, which the grouping window
    /// counts from, and the last digest shown, closed once a closing report named it.
    /// </summary>
    public static (DateTimeOffset? LastShownAt, ShownDigest? LastDigest) Last(INoiseLog noise)
    {
        var digest = noise.Last(NoiseEventKind.DigestShown) is { } shown
            ? Digest(shown.Subject, closed: noise.Last(NoiseEventKind.DigestClosed)?.Subject == shown.Subject)
            : null;
        return (noise.Last(NoiseEventKind.FlyoutShown)?.At, digest);
    }

    /// <summary>
    /// A flyout shown: its open decisions become presented, a digest not shown before counts as shown, and each candidate
    /// of the digest counts as presented the first time. Only a report that brought something new
    /// on screen is a flyout shown; a tray redrawing its window is not.
    /// </summary>
    public static void Shown(IStoreTransaction tx, FlyoutReport report, DateTimeOffset now)
    {
        var opened = Named(tx, report).Where(d => d.Disposition == DecisionDisposition.Open).ToList();
        foreach (var decision in opened)
        {
            _ = tx.Decisions.Update(decision with { Disposition = DecisionDisposition.Presented, PresentedAt = now }, DecisionDisposition.Open);
        }

        // The store presents a plan once, and only this owner's.
        foreach (var candidate in report.Candidates ?? [])
        {
            tx.Plans.MarkPresented(candidate, now);
        }

        var last = Last(tx.Noise).LastDigest;
        var digest = report.DigestUntil is { } until ? Shown(last, until) : last;
        if (opened.Count > 0 || digest != last)
        {
            tx.Noise.Append(new NoiseEvent(now, NoiseEventKind.FlyoutShown, Subject(report)));
        }

        if (digest != last)
        {
            tx.Noise.Append(new NoiseEvent(now, NoiseEventKind.DigestShown, Range(digest!)));
        }
    }

    /// <summary>
    /// A flyout closed, with "later" or its window: every decision of it still open or
    /// presented is deferred now, the digest it shows is closed, and the noise log records how. A decision already
    /// deferred stays deferred from when it was, and the others named are left as they are, its candidates included: they
    /// wait for the next digest.
    /// </summary>
    public static void Closed(IStoreTransaction tx, FlyoutReport report, NoiseEventKind how, DateTimeOffset now)
    {
        foreach (var decision in Named(tx, report).Where(d => d.Disposition is DecisionDisposition.Open or DecisionDisposition.Presented))
        {
            _ = tx.Decisions.Update(decision with { Disposition = DecisionDisposition.Deferred, DeferredAt = now }, decision.Disposition);
        }

        if (report.DigestUntil is { } until)
        {
            var last = Last(tx.Noise).LastDigest;
            var digest = Shown(last, until);
            if (digest != last)
            {
                tx.Noise.Append(new NoiseEvent(now, NoiseEventKind.DigestShown, Range(digest)));
            }

            tx.Noise.Append(new NoiseEvent(now, NoiseEventKind.DigestClosed, Range(digest)));
        }

        tx.Noise.Append(new NoiseEvent(now, how, Subject(report)));
    }

    // The decisions a report names that are this owner's; another owner's, or an unknown id, is not found and left alone.
    private static IEnumerable<Decision> Named(IStoreTransaction tx, FlyoutReport report) =>
        report.Decisions.Select(tx.Decisions.Get).OfType<Decision>();

    // The digest a report shows: the last one shown when its end is the same, otherwise a new one, starting where present
    // started it.
    private static ShownDigest Shown(ShownDigest? last, DateTimeOffset until) =>
        until == last?.Until ? last : new ShownDigest(Present.DigestFrom(last), until, Closed: false);

    // A flyout in the noise log: its decisions and, when it shows the digest, the digest's end.
    private static string Subject(FlyoutReport report) =>
        string.Join(' ', report.Decisions.Select(d => d.ToString()).Concat(report.DigestUntil is { } until ? [Instant(until)] : []));

    // A digest in the noise log: its range, the start left empty for the first digest.
    private static string Range(ShownDigest digest) => $"{(digest.From is { } from ? Instant(from) : string.Empty)} {Instant(digest.Until)}";

    private static ShownDigest Digest(string range, bool closed)
    {
        var parts = range.Split(' ');
        return new ShownDigest(parts[0].Length == 0 ? null : Parse(parts[0]), Parse(parts[1]), closed);
    }

    private static string Instant(DateTimeOffset at) => at.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string text) => DateTimeOffset.ParseExact(text, "O", CultureInfo.InvariantCulture);
}
