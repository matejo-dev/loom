using Loom.Core.Calendar;
using Loom.Core.MeetingMemory;
using Loom.Testing;

namespace Loom.Core.Tests.MeetingMemory;

/// <summary>
/// When a poll skips a missing transcript on its own: <c>Transcripts:MissingDaysKept</c> whole days, 1 to 30, 7 by default,
/// after the meeting's end. Only a missing watch is skipped so, never one still waiting, nor one already ended. A pure
/// function of the clock: a changed setting applies at the next call.
/// </summary>
public sealed class TranscriptWatchExpiredTests
{
    private static readonly DateTimeOffset Day = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Ten = Day.AddHours(10);

    /// <summary>The export sync's end, 11:00, from which the days are counted.</summary>
    private static readonly DateTimeOffset End = Ten.AddHours(1);

    private static TranscriptWatch WatchIn(TranscriptWatchState state) =>
        TranscriptWatches.Opened(FakeCalendar.Event("Export sync", Ten, TimeSpan.FromHours(1)), TranscriptService.Teams, End) with { State = state };

    [Fact]
    public void By_default_a_missing_transcript_is_listed_seven_days_and_a_user_may_set_one_to_thirty()
    {
        Assert.Equal(
            (7, 1, 30),
            (TranscriptWatches.DefaultMissingDaysKept, TranscriptWatches.LeastMissingDaysKept, TranscriptWatches.MostMissingDaysKept));
    }

    [Fact]
    public void A_missing_transcript_is_listed_for_the_days_set_after_the_meetings_end_and_skipped_from_then_on()
    {
        var missing = WatchIn(TranscriptWatchState.Missing);

        Assert.False(TranscriptWatches.Expired(missing, 7, End.AddHours(2)));
        Assert.False(TranscriptWatches.Expired(missing, 7, End.AddDays(7).AddTicks(-1)));
        Assert.True(TranscriptWatches.Expired(missing, 7, End.AddDays(7)));
        Assert.True(TranscriptWatches.Expired(missing, 7, End.AddDays(30)));
    }

    [Theory]
    [InlineData(TranscriptWatchState.Waiting)]
    [InlineData(TranscriptWatchState.Found)]
    [InlineData(TranscriptWatchState.Skipped)]
    [InlineData(TranscriptWatchState.Pasted)]
    [InlineData(TranscriptWatchState.NotOnline)]
    [InlineData(TranscriptWatchState.Cancelled)]
    public void A_watch_that_is_not_missing_is_never_skipped_however_long_ago_its_meeting_ended(TranscriptWatchState state)
    {
        Assert.False(TranscriptWatches.Expired(WatchIn(state), 1, End.AddYears(1)));
    }

    [Fact]
    public void A_changed_setting_applies_to_the_same_watch_at_the_next_call()
    {
        var missing = WatchIn(TranscriptWatchState.Missing);
        var threeDaysLater = End.AddDays(3);

        Assert.True(TranscriptWatches.Expired(missing, 1, threeDaysLater));
        Assert.True(TranscriptWatches.Expired(missing, 3, threeDaysLater));
        Assert.False(TranscriptWatches.Expired(missing, 7, threeDaysLater));
        Assert.False(TranscriptWatches.Expired(missing, 30, End.AddDays(30).AddTicks(-1)));
        Assert.True(TranscriptWatches.Expired(missing, 30, End.AddDays(30)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(31)]
    public void Days_kept_outside_one_to_thirty_are_refused(int daysKept)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TranscriptWatches.Expired(WatchIn(TranscriptWatchState.Missing), daysKept, End.AddDays(40)));
    }
}
