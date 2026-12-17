using Loom.Core.Calendar;
using Loom.Core.MeetingMemory;
using Loom.Testing;

namespace Loom.Core.Tests.MeetingMemory;

/// <summary>
/// What a calendar read makes of a waiting watch's chat thread. The thread names the meeting to Fireflies, so a waiting watch takes the event's thread as the
/// calendar gives it, as it takes its subject, times and people.
/// </summary>
public sealed class TranscriptWatchFollowTests
{
    private static readonly DateTimeOffset Day = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Ten = Day.AddHours(10);

    [Fact]
    public void A_waiting_watch_with_no_thread_takes_the_thread_a_later_read_gives_its_event()
    {
        var unlinked = FakeCalendar.Event("Export sync", Ten, TimeSpan.FromHours(1));
        var watch = TranscriptWatches.Opened(unlinked, TranscriptService.Teams, Ten.AddHours(1));
        Assert.Null(watch.ChatThread);
        var linked = unlinked with { ChatThread = "19:meeting_ZXhwb3J0LXN5bmM@thread.v2" };

        var followed = TranscriptWatches.Follow(watch, [linked], Day, Day.AddDays(1), Ten.AddHours(1).AddMinutes(15));

        Assert.Equal(("19:meeting_ZXhwb3J0LXN5bmM@thread.v2", TranscriptWatchState.Waiting), (followed.ChatThread, followed.State));
    }

    [Fact]
    public void A_waiting_watch_whose_event_did_not_change_is_returned_as_it_was()
    {
        var linked = FakeCalendar.Event("Export sync", Ten, TimeSpan.FromHours(1)) with { ChatThread = "19:meeting_ZXhwb3J0LXN5bmM@thread.v2" };
        var watch = TranscriptWatches.Opened(linked, TranscriptService.Teams, Ten.AddHours(1));

        Assert.Same(watch, TranscriptWatches.Follow(watch, [linked], Day, Day.AddDays(1), Ten.AddHours(1).AddMinutes(15)));
    }
}
