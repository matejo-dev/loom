using Loom.Core.Application;
using Loom.Core.Decisions;
using Loom.Core.Storage;

namespace Loom.Core.Intake;

/// <summary>Records on a source's own record that a read of it failed or succeeded, with the notice the user gets.</summary>
internal sealed class SourceFailures(LoomSettings settings)
{
    // The watermark stays where it was, so the next poll reads the same content again; so does a feed's baseline. The
    // failure that reaches the notice threshold opens one notice, unless one was opened since the first of these
    // consecutive failures, answered or not: the user is told once per run of failures. The words a
    // failing read still gives for its source replace those kept, as a successful read's do.
    internal void RecordFailure(
        IStoreTransaction tx,
        SourceKey source,
        SourceKey feed,
        SourceFailure failure,
        DateTimeOffset now,
        DecisionKind notice = DecisionKind.SourceUnreachable,
        string? displayName = null,
        int? noticeAfter = null)
    {
        var before = tx.Sources.Get(source);
        var failures = (before?.ConsecutiveFailures ?? 0) + 1;
        var since = before?.FailingSince ?? now;
        tx.Sources.Save(new SourceRecord(
            source, feed, before?.Watermark, failure, failures, now, before?.BaselinedAt, since, displayName ?? before?.DisplayName, before?.SwitchedOffAt));
        if (failures >= (noticeAfter ?? settings.NoticeAfterFailures) && !tx.Decisions.List().Any(d => d.Source == source && d.OpenedAt >= since))
        {
            tx.Decisions.Insert(new Decision(
                DecisionId.New(), notice, null, [], null, [], DecisionDisposition.Open, now, null, null, null, [], Source: source));
        }
    }

    // A read that succeeded: the record keeps no failure, and the notice still live about it, if any, is withdrawn.
    internal static void Recovered(IStoreTransaction tx, SourceRecord record, DateTimeOffset now)
    {
        if (record.Failure is not null)
        {
            foreach (var notice in tx.Decisions.List().Where(d => d.Source == record.Source && DueSteps.Live(d)))
            {
                _ = tx.Decisions.Update(notice with { Disposition = DecisionDisposition.Withdrawn, WithdrawnAt = now }, notice.Disposition);
            }
        }

        tx.Sources.Save(record with
        {
            Failure = null,
            ConsecutiveFailures = 0,
            LastFailedAt = null,
            FailingSince = null,
        });
    }

    // Whether a source's record says its connector is gone.
    internal static bool ConnectorGone(IStoreTransaction tx, SourceKey source) =>
        tx.Sources.Get(source)?.Failure is { } failure && failure.Kind.IsConnectorGone();
}
