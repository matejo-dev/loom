using Loom.Core.Application;
using Loom.Core.Calendar;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;
using Loom.Testing;

namespace Loom.Core.Tests.MeetingMemory;

/// <summary>
/// The transcript watch in the core, through the application layer
/// over the real store on a temporary file, a fake calendar and fake Teams transcripts. A watch opens for each meeting of the
/// calendar read that holds flyouts (not cancelled, not all day, busy or tentative) and ends after the first poll that had
/// the transcripts, once its end has passed; it is read at every poll until a transcript comes, the meeting turns out not
/// online, or the grace period (<c>Transcripts:GraceMinutes</c>, 60 minutes by default) has passed since its end, when it is
/// missing and waits for the user's "Paste it" or "Skip". The clock starts on Wednesday 4 November 2026 at 09:30 UTC, 10:30
/// in the user's zone (+01:00); the export sync runs from 10:00 to 11:00 UTC.
/// </summary>
public sealed class TranscriptWatchTests : IDisposable
{
    private const string Vtt = """
        WEBVTT

        5d1e7c2a-3b4f-4e6a-9c8d-0a1b2c3d4e5f/7-0
        00:00:04.200 --> 00:00:08.900
        <v Rossi, Elena>We keep the retention at ninety days.</v>

        5d1e7c2a-3b4f-4e6a-9c8d-0a1b2c3d4e5f/8-0
        00:00:09.300 --> 00:00:13.100
        <v Conti, Dario>Fine. I will write the ADR tomorrow.</v>

        5d1e7c2a-3b4f-4e6a-9c8d-0a1b2c3d4e5f/9-0
        00:00:14.000 --> 00:00:17.400
        <v Galli, Sara>I will review it by Friday.</v>
        """;

    private const string FirstPart = """
        WEBVTT

        00:00:04.200 --> 00:00:08.900
        <v Rossi, Elena>We keep the retention at ninety days.</v>

        00:00:09.300 --> 00:00:13.100
        <v Conti, Dario>Fine. I will write the ADR tomorrow.</v>
        """;

    private const string SecondPart = """
        WEBVTT

        00:00:01.000 --> 00:00:04.000
        <v Galli, Sara>Transcription is on again. I will review it by Friday.</v>
        """;

    private const string Pasted = """
        Elena Rossi: We keep the retention at ninety days.
        Dario Conti: Fine. I will write the ADR tomorrow.
        """;

    private static readonly DateTimeOffset Today = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = Today.AddHours(9).AddMinutes(30);

    private static readonly CalendarEvent Standup = FakeCalendar.Meeting("evt-standup", "Standup", Today.AddHours(8), TimeSpan.FromMinutes(30), [FakeCalendar.Elena]);
    private static readonly CalendarEvent Export = FakeCalendar.Meeting("evt-export", "Export sync", Today.AddHours(10), TimeSpan.FromHours(1), [FakeCalendar.Sara]);
    private static readonly CalendarEvent Review = FakeCalendar.Meeting("evt-review", "Ledger review", Today.AddHours(12), TimeSpan.FromMinutes(30), [FakeCalendar.Elena], showAs: "tentative");
    private static readonly CalendarEvent Lunch = FakeCalendar.Meeting("evt-lunch", "Lunch", Today.AddHours(12).AddMinutes(30), TimeSpan.FromHours(1), [], showAs: "free");
    private static readonly CalendarEvent Dentist = FakeCalendar.Meeting("evt-dentist", "Dentist", Today.AddHours(10), TimeSpan.FromMinutes(45), [], showAs: "oof");
    private static readonly CalendarEvent Retro = FakeCalendar.Meeting("evt-retro", "Billing retro", Today.AddHours(10), TimeSpan.FromMinutes(30), [FakeCalendar.Marco], cancelled: true);
    private static readonly CalendarEvent Offsite = FakeCalendar.Meeting("evt-offsite", "Offsite", Today, TimeSpan.FromDays(1), [FakeCalendar.Marco], allDay: true);

    private static readonly string[] ExportAttendees = ["Paolo Neri", "Dario Conti", "Sara Galli"];

    private readonly FakeCalendar _calendar = new FakeCalendar().Holding(Standup, Export, Review, Lunch, Dentist, Retro, Offsite);
    private readonly FakeTranscripts _transcripts = new();
    private readonly CoreHarness _h;

    public TranscriptWatchTests()
    {
        _h = new CoreHarness(calendar: _calendar, transcripts: _transcripts);
        _h.Extraction.AlwaysYields(Extracted.Nothing());
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static DateTimeOffset At(int hour, int minute) => Today.AddHours(hour).AddMinutes(minute);

    // Today's calendar read and the first poll with the transcripts, at 09:30 UTC: the first start.
    private async Task StartAsync()
    {
        await _h.App.ReadCalendarAsync(Ct);
        await _h.PollAtAsync(Now);
    }

    private async Task<IReadOnlyList<TranscriptWatchSummary>> WatchesAsync() => (await _h.App.ListMeetingsAsync(Ct)).Watches;

    private async Task<TranscriptWatchSummary> WatchAsync(string eventId) =>
        Assert.Single(await WatchesAsync(), w => w.Event == eventId);

    private async Task<TranscriptWatch?> StoredWatchAsync(string eventId)
    {
        using var store = _h.Store.ForOwner(_h.Owner);
        using var tx = store.Begin();
        return tx.TranscriptWatches.Get(eventId);
    }

    // The export sync read at 11:05, 11:20, 11:35, 11:50 and 12:05, the grace period of 60 minutes passing at 12:00.
    private async Task MissingAsync()
    {
        await StartAsync();
        foreach (var minutes in new[] { 65, 80, 95, 110, 125 })
        {
            await _h.PollAtAsync(At(10, 0).AddMinutes(minutes));
        }

        Assert.Equal(TranscriptWatchState.Missing, (await WatchAsync(Export.Id)).State);
    }

    [Fact]
    public async Task Only_the_meetings_that_hold_are_watched_and_each_is_first_read_at_the_first_poll_after_its_end()
    {
        await StartAsync();

        await _h.PollAtAsync(At(10, 45));
        Assert.Empty(_transcripts.Reads);
        Assert.Empty(await WatchesAsync());

        await _h.PollAtAsync(At(11, 5));
        Assert.Equal([Export.Id], _transcripts.Reads);
        Assert.Equal(
            new TranscriptWatchSummary(Export.Id, "Export sync", Export.Start, Export.End, ExportAttendees, TranscriptWatchState.Waiting, 1),
            await WatchAsync(Export.Id));

        await _h.PollAtAsync(At(12, 40));
        Assert.Equal(2, _transcripts.ReadsOf(Export.Id));
        Assert.Equal(1, _transcripts.ReadsOf(Review.Id));
        Assert.Equal([Export.Id, Review.Id], _transcripts.Reads.Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_meeting_that_ended_before_the_first_start_is_never_watched_and_a_restart_is_not_a_first_start()
    {
        await StartAsync();
        _h.Time.SetUtcNow(At(11, 30));
        _h.Restart();

        await _h.PollAtAsync(At(11, 30));

        Assert.Equal([Export.Id], _transcripts.Reads);
        Assert.DoesNotContain(Standup.Id, _transcripts.Reads);
    }

    [Fact]
    public async Task On_a_store_polled_before_the_transcripts_came_the_meetings_that_ended_before_their_first_poll_are_not_fetched_in_a_burst()
    {
        using var h = new CoreHarness(calendar: _calendar);
        h.Extraction.AlwaysYields(Extracted.Nothing());
        await h.App.ReadCalendarAsync(Ct);
        await h.PollAtAsync(Now);
        var transcripts = new FakeTranscripts();
        h.Transcripts = transcripts;
        h.Time.SetUtcNow(At(11, 30));
        h.Restart();

        await h.App.ReadCalendarAsync(Ct);
        await h.PollAtAsync(At(11, 30));
        Assert.Empty(transcripts.Reads);

        await h.PollAtAsync(At(12, 35));
        Assert.Equal([Review.Id], transcripts.Reads);
    }

    // The computer asleep from 10:45 to 08:15 UTC the next day, after its start (09:00 local): no poll saw the export sync or
    // the ledger review end, and the next day's calendar read, which no longer holds them, comes before the first poll of the
    // day. Both are still watched and, their grace
    // period long passed, missing after one try, so they are listed to paste or skip instead of vanishing.
    [Fact]
    public async Task Meetings_that_ended_while_no_poll_ran_are_still_watched_when_the_next_days_calendar_read_comes_first()
    {
        await StartAsync();
        await _h.PollAtAsync(At(10, 45));
        var tomorrow = FakeCalendar.Meeting("evt-planning", "Planning", Today.AddDays(1).AddHours(9), TimeSpan.FromHours(1), [FakeCalendar.Sara]);
        _calendar.Holding(tomorrow);

        _h.Time.SetUtcNow(Today.AddDays(1).AddHours(8).AddMinutes(15));
        await _h.App.ReadCalendarAsync(Ct);
        await _h.PollAtAsync(Today.AddDays(1).AddHours(8).AddMinutes(15));

        Assert.Equal([Export.Id, Review.Id], _transcripts.Reads.Order(StringComparer.Ordinal));
        Assert.Equal(
            [(Export.Id, TranscriptWatchState.Missing), (Review.Id, TranscriptWatchState.Missing)],
            (await WatchesAsync()).Select(w => (w.Event, w.State)).OrderBy(w => w.Event, StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_transcript_not_there_yet_is_read_at_every_poll_until_the_grace_period_has_passed_then_the_meeting_is_missing_and_no_longer_read()
    {
        await StartAsync();
        foreach (var at in new[] { At(11, 5), At(11, 20), At(11, 35), At(11, 50) })
        {
            await _h.PollAtAsync(at);
        }

        Assert.Equal((TranscriptWatchState.Waiting, 4), ((await WatchAsync(Export.Id)).State, (await WatchAsync(Export.Id)).Tries));

        await _h.PollAtAsync(At(12, 5));
        Assert.Equal((TranscriptWatchState.Missing, 5), ((await WatchAsync(Export.Id)).State, (await WatchAsync(Export.Id)).Tries));

        // Listed in the panel, not raised in a flyout: no step waits on this transcript.
        await _h.PollAtAsync(At(12, 20));
        Assert.Equal(5, _transcripts.ReadsOf(Export.Id));
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));
    }

    [Fact]
    public async Task The_grace_period_is_the_setting()
    {
        using var h = new CoreHarness(
            calendar: _calendar, transcripts: _transcripts, settings: CoreHarness.Settings with { TranscriptGrace = TimeSpan.FromMinutes(30) });
        h.Extraction.AlwaysYields(Extracted.Nothing());
        await h.App.ReadCalendarAsync(Ct);
        await h.PollAtAsync(Now);

        await h.PollAtAsync(At(11, 5));
        await h.PollAtAsync(At(11, 20));
        Assert.Equal(TranscriptWatchState.Waiting, Assert.Single((await h.App.ListMeetingsAsync(Ct)).Watches).State);

        await h.PollAtAsync(At(11, 35));
        Assert.Equal(TranscriptWatchState.Missing, Assert.Single((await h.App.ListMeetingsAsync(Ct)).Watches).State);
    }

    [Fact]
    public async Task A_transcript_that_comes_within_the_grace_period_goes_to_meeting_memory_from_teams_with_the_calendars_subject_times_and_attendees_and_one_candidate()
    {
        _transcripts.Then(Export.Id, FakeTranscripts.NotYet, FakeTranscripts.Transcript(Vtt, At(10, 2), At(11, 10).AddSeconds(44)));
        _h.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Write the ADR", new DateOnly(2026, 11, 5), ExtractedAction.WriteDocument)));
        await StartAsync();

        await _h.PollAtAsync(At(11, 5));
        await _h.PollAtAsync(At(11, 20));

        Assert.Empty(await WatchesAsync());
        var listed = Assert.Single((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Equal(("Export sync", MeetingOrigin.Teams, 3), (listed.Subject, listed.Origin, listed.Passages));

        // The calendar's times, never the transcript's: it ended 10 minutes 44 seconds after the event.
        var meeting = Assert.IsType<MeetingDetail>(await _h.App.GetMeetingAsync(listed.Id, Ct)).Meeting;
        Assert.Equal((Export.Start, (DateTimeOffset?)Export.End, Export.Id), (meeting.Start, meeting.End, meeting.EventId));
        Assert.Equal(ExportAttendees, meeting.Attendees);
        Assert.Equal(["paolo.neri@example.com", "dario.conti@example.com", "sara.galli@example.com"], meeting.AttendeeAddresses);

        var request = Assert.Single(_h.Extraction.Requests);
        Assert.Equal((SourceKind.Transcript, Export.End), (request.SourceKind, request.Timestamp));
        Assert.StartsWith(
            "Meeting: Export sync\nDate: 2026-11-04 (Wednesday)\nStart: 11:00\nAttendees: Paolo Neri, Dario Conti, Sara Galli\n\nElena Rossi: ",
            request.Text,
            StringComparison.Ordinal);
        var candidate = Assert.Single(await _h.App.ListCandidatesAsync(Ct));
        Assert.Equal(MeetingSource.Of(listed.Id), candidate.Source);

        var watch = Assert.IsType<TranscriptWatch>(await StoredWatchAsync(Export.Id));
        Assert.Equal((TranscriptWatchState.Found, listed.Id, 2), (watch.State, watch.Meeting, watch.Tries));
        await _h.PollAtAsync(At(11, 35));
        Assert.Equal(2, _transcripts.ReadsOf(Export.Id));
    }

    [Fact]
    public async Task Several_transcripts_of_one_meeting_are_joined_in_their_creation_order_into_one_meeting()
    {
        _transcripts.Then(Export.Id, FakeTranscripts.Transcripts(
            new TeamsTranscript("tr-2", At(10, 40), At(11, 0), SecondPart),
            new TeamsTranscript("tr-1", At(10, 2), At(10, 31), FirstPart)));
        await StartAsync();

        await _h.PollAtAsync(At(11, 5));

        var listed = Assert.Single((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        using (var store = _h.Store.ForOwner(_h.Owner))
        using (var tx = store.Begin())
        {
            Assert.Equal(
                [(1, "Elena Rossi"), (2, "Dario Conti"), (3, "Sara Galli")],
                tx.Meetings.Passages(listed.Id).Select(p => (p.Number, p.Speaker)));
        }

        Assert.EndsWith("Sara Galli: Transcription is on again. I will review it by Friday.", Assert.Single(_h.Extraction.Requests).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_meeting_that_was_not_online_ends_its_watch_at_its_first_try_with_no_notice_and_is_never_read_again()
    {
        _transcripts.Always(Export.Id, FakeTranscripts.NotOnline);
        await StartAsync();

        await _h.PollAtAsync(At(11, 5));
        await _h.PollAtAsync(At(11, 20));

        Assert.Equal(1, _transcripts.ReadsOf(Export.Id));
        Assert.Empty(await WatchesAsync());
        Assert.Equal(TranscriptWatchState.NotOnline, (await StoredWatchAsync(Export.Id))?.State);
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));
    }

    [Fact]
    public async Task A_meeting_already_in_memory_by_its_subject_and_start_ends_the_watch_and_nothing_is_added_again()
    {
        await StartAsync();
        var pasted = await _h.App.AddTranscriptAsync(Pasted, "export sync ", Export.Start, null, null, Ct);
        _transcripts.Then(Export.Id, FakeTranscripts.Transcript(Vtt, At(10, 2)));

        await _h.PollAtAsync(At(11, 5));

        Assert.Equal([pasted.Meeting], (await _h.App.ListMeetingsAsync(Ct)).Meetings.Select(m => m.Id));
        Assert.Single(_h.Extraction.Requests);
        Assert.Empty(await WatchesAsync());
        Assert.Equal((TranscriptWatchState.Found, (MeetingId?)pasted.Meeting), ((await StoredWatchAsync(Export.Id))?.State, (await StoredWatchAsync(Export.Id))?.Meeting));
    }

    [Fact]
    public async Task A_try_that_fails_takes_no_transcript_counts_as_the_transcripts_failure_and_the_next_poll_tries_again()
    {
        _transcripts.Then(
            Export.Id,
            TranscriptRead.Failed(SourceFailureKind.FormatNotUnderstood, "the second read_resource call read another URI than the event gave", FakeTranscripts.Call),
            FakeTranscripts.Transcript(Vtt, At(10, 2)));
        await StartAsync();

        await _h.PollAtAsync(At(11, 5));
        Assert.Empty((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Equal((TranscriptWatchState.Waiting, 1), ((await WatchAsync(Export.Id)).State, (await WatchAsync(Export.Id)).Tries));
        Assert.Contains((await _h.App.GetStatusAsync(Ct)).FailingSources, s => s.Source == _transcripts.Name);

        await _h.PollAtAsync(At(11, 20));
        Assert.Single((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.DoesNotContain((await _h.App.GetStatusAsync(Ct)).FailingSources, s => s.Source == _transcripts.Name);
    }

    // One meeting's try used to fail the same way at every poll for a day, one provider call each.
    // A failed try is counted as "not yet" is: at or after the end plus the grace period it makes the meeting missing, listed
    // to paste or skip and never read again. A try answered "not available" is not counted.
    [Fact]
    public async Task A_try_that_still_fails_once_the_grace_period_has_passed_makes_the_meeting_missing_and_it_is_no_longer_read()
    {
        _transcripts.Always(
            Export.Id,
            TranscriptRead.Failed(SourceFailureKind.FormatNotUnderstood, "the call read something other than the meetingTranscriptUrl its event gave", FakeTranscripts.Call));
        await StartAsync();
        foreach (var at in new[] { At(11, 5), At(11, 20), At(11, 35), At(11, 50) })
        {
            await _h.PollAtAsync(at);
        }

        Assert.Equal((TranscriptWatchState.Waiting, 4), ((await WatchAsync(Export.Id)).State, (await WatchAsync(Export.Id)).Tries));

        await _h.PollAtAsync(At(12, 5));
        Assert.Equal((TranscriptWatchState.Missing, 5), ((await WatchAsync(Export.Id)).State, (await WatchAsync(Export.Id)).Tries));

        await _h.PollAtAsync(At(12, 20));
        Assert.Equal(5, _transcripts.ReadsOf(Export.Id));
        Assert.Empty((await _h.App.ListMeetingsAsync(Ct)).Meetings);

        // The failures still reach the source's record and its notice; the missing meeting raises nothing of its own.
        Assert.All(
            await _h.App.ListDecisionsAsync(Ct),
            d => Assert.Equal((Loom.Core.Decisions.DecisionKind.SourceUnreachable, (SourceKey?)_transcripts.Name), (d.Kind, d.Source)));
    }

    [Fact]
    public async Task With_the_connector_gone_no_transcript_is_read_pasting_still_works_and_a_grace_period_passed_meanwhile_makes_the_meeting_missing_at_the_first_try_back()
    {
        await StartAsync();
        _calendar.ThenRead(FakeCalendar.NotAvailable);
        _h.Time.SetUtcNow(At(10, 30));
        await _h.App.ReadCalendarAsync(Ct);

        foreach (var at in new[] { At(11, 5), At(11, 35), At(12, 5) })
        {
            await _h.PollAtAsync(at);
        }

        Assert.Empty(_transcripts.Reads);
        var intake = await _h.App.AddTranscriptAsync(Pasted, "Release review", At(9, 0), At(9, 30), null, Ct);
        Assert.Equal(2, intake.Passages);
        Assert.All(await WatchesAsync(), w => Assert.Equal((TranscriptWatchState.Waiting, 0), (w.State, w.Tries)));

        // The probe answers: the calendar is back, and the first try finds no transcript an hour after the end.
        _h.Time.SetUtcNow(At(12, 10));
        await _h.App.ReadCalendarAsync(Ct);
        await _h.PollAtAsync(At(12, 15));

        Assert.Equal([Export.Id], _transcripts.Reads);
        Assert.Equal((TranscriptWatchState.Missing, 1), ((await WatchAsync(Export.Id)).State, (await WatchAsync(Export.Id)).Tries));
    }

    // A try stopped because the connector offered a write tool is the connector gone too, on
    // the calendar's record with its own kind.
    [Theory]
    [InlineData(SourceFailureKind.NotAvailable)]
    [InlineData(SourceFailureKind.NotReadOnly)]
    public async Task A_try_that_finds_the_connector_gone_leaves_the_watch_as_it_was_and_no_transcript_is_read_until_the_probe_answers(SourceFailureKind kind)
    {
        _transcripts.Then(Export.Id, kind == SourceFailureKind.NotAvailable ? FakeTranscripts.NotAvailable : FakeTranscripts.NotReadOnly);
        await StartAsync();

        await _h.PollAtAsync(At(11, 5));
        Assert.Equal((TranscriptWatchState.Waiting, 0), ((await WatchAsync(Export.Id)).State, (await WatchAsync(Export.Id)).Tries));
        Assert.False((await _h.App.GetStatusAsync(Ct)).MeetingHoldActive);
        var failing = Assert.Single((await _h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.Equal((_calendar.Name, kind), (failing.Source, failing.Kind));

        await _h.PollAtAsync(At(11, 20));
        Assert.Single(_transcripts.Reads);

        _h.Time.SetUtcNow(At(11, 25));
        await _h.App.ReadCalendarAsync(Ct);
        await _h.PollAtAsync(At(11, 35));
        Assert.Equal(2, _transcripts.ReadsOf(Export.Id));
    }

    [Fact]
    public async Task A_meeting_moved_later_while_watched_is_followed_by_the_calendar_read_and_read_again_after_its_new_end()
    {
        await StartAsync();
        await _h.PollAtAsync(At(11, 5));
        var moved = Export with { Start = At(14, 0), End = At(15, 0) };
        _calendar.Holding(Standup, moved, Review);

        _h.Time.SetUtcNow(At(11, 10));
        await _h.App.ReadCalendarAsync(Ct);

        Assert.Equal((moved.Start, moved.End, TranscriptWatchState.Waiting), ((await WatchAsync(Export.Id)).Start, (await WatchAsync(Export.Id)).End, (await WatchAsync(Export.Id)).State));
        await _h.PollAtAsync(At(11, 20));
        await _h.PollAtAsync(At(14, 50));
        Assert.Equal(1, _transcripts.ReadsOf(Export.Id));

        await _h.PollAtAsync(At(15, 5));
        Assert.Equal(2, _transcripts.ReadsOf(Export.Id));
        await _h.PollAtAsync(At(15, 50));
        Assert.Equal(TranscriptWatchState.Waiting, (await WatchAsync(Export.Id)).State);
        await _h.PollAtAsync(At(16, 5));
        Assert.Equal(TranscriptWatchState.Missing, (await WatchAsync(Export.Id)).State);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("gone")]
    public async Task A_meeting_cancelled_or_gone_from_the_calendar_ends_its_watch_with_no_notice(string what)
    {
        await StartAsync();
        await _h.PollAtAsync(At(11, 5));
        _ = what == "cancelled" ? _calendar.Holding(Standup, Export with { IsCancelled = true }, Review) : _calendar.Holding(Standup, Review);

        _h.Time.SetUtcNow(At(11, 10));
        await _h.App.ReadCalendarAsync(Ct);
        await _h.PollAtAsync(At(11, 20));

        Assert.Empty(await WatchesAsync());
        Assert.Equal(TranscriptWatchState.Cancelled, (await StoredWatchAsync(Export.Id))?.State);
        Assert.Equal(1, _transcripts.ReadsOf(Export.Id));
        Assert.Empty(await _h.App.ListDecisionsAsync(Ct));
    }

    [Fact]
    public async Task Each_try_is_recorded_as_a_provider_call_of_the_operation_read_transcript_serving_no_excerpt()
    {
        await StartAsync();

        await _h.PollAtAsync(At(11, 5));
        await _h.PollAtAsync(At(11, 20));

        using var store = _h.Store.ForOwner(_h.Owner);
        using var tx = store.Begin();
        var calls = tx.ProviderCalls.Of(LlmOperation.ReadTranscript);
        Assert.Equal([FakeTranscripts.Call, FakeTranscripts.Call], calls.Select(c => c.Call));
        Assert.All(calls, c => Assert.Null(c.Excerpt));
    }

    [Fact]
    public async Task Skip_ends_a_missing_transcripts_watch_and_it_is_never_read_again()
    {
        await MissingAsync();

        var skipped = await _h.App.SkipTranscriptAsync(Export.Id, Ct);

        Assert.Equal((Export.Id, TranscriptWatchState.Skipped), (skipped.Event, skipped.State));
        Assert.Empty(await WatchesAsync());
        await _h.PollAtAsync(At(12, 20));
        Assert.Equal(5, _transcripts.ReadsOf(Export.Id));
        Assert.Equal(TranscriptWatchState.Skipped, (await StoredWatchAsync(Export.Id))?.State);
    }

    [Fact]
    public async Task Skip_is_refused_for_an_event_loom_does_not_watch_and_for_a_watch_that_is_not_missing()
    {
        await StartAsync();
        await _h.PollAtAsync(At(11, 5));

        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.SkipTranscriptAsync("evt-unknown", Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => _h.App.SkipTranscriptAsync(Export.Id, Ct));
        Assert.Equal(TranscriptWatchState.Waiting, (await WatchAsync(Export.Id)).State);
    }

    // The panel's "Dismiss all": the missing transcripts the page shows answered "Skip" at once, in one command. An event
    // answered elsewhere meanwhile, or never watched, is passed over; a watch still waiting is left to its tries.
    [Fact]
    public async Task Skipping_the_missing_transcripts_shown_ends_their_watches_at_once_and_passes_over_any_other_event()
    {
        await MissingAsync();
        await _h.PollAtAsync(At(12, 35));
        Assert.Equal(TranscriptWatchState.Waiting, (await WatchAsync(Review.Id)).State);

        var skipped = await _h.App.SkipMissingTranscriptsAsync([Export.Id, Review.Id, "evt-unknown"], Ct);

        var export = Assert.Single(skipped);
        Assert.Equal((Export.Id, TranscriptWatchState.Skipped), (export.Event, export.State));
        Assert.Equal(Review.Id, Assert.Single(await WatchesAsync()).Event);
        var stored = await StoredWatchAsync(Export.Id);
        Assert.Equal((TranscriptWatchState.Skipped, (DateTimeOffset?)At(12, 35)), (stored?.State, stored?.ClosedAt));
        Assert.Empty(await _h.App.SkipMissingTranscriptsAsync([Export.Id], Ct));
        Assert.Equal(At(12, 35), (await StoredWatchAsync(Export.Id))?.ClosedAt);
        Assert.Equal(5, _transcripts.ReadsOf(Export.Id));
    }

    // The page's events were taken before the review went missing: the review is not among them and stays missing.
    [Fact]
    public async Task A_transcript_that_went_missing_after_the_events_were_taken_stays_missing()
    {
        await MissingAsync();
        IReadOnlyList<string> shown = [.. (await WatchesAsync()).Where(w => w.State == TranscriptWatchState.Missing).Select(w => w.Event)];
        foreach (var minutes in new[] { 5, 20, 35, 50, 65 })
        {
            await _h.PollAtAsync(At(12, 30).AddMinutes(minutes));
        }

        Assert.Equal(TranscriptWatchState.Missing, (await WatchAsync(Review.Id)).State);

        Assert.Equal([Export.Id], (await _h.App.SkipMissingTranscriptsAsync(shown, Ct)).Select(w => w.Event));

        Assert.Equal(TranscriptWatchState.Missing, Assert.Single(await WatchesAsync()).State);
        Assert.Equal(Review.Id, Assert.Single(await WatchesAsync()).Event);
    }

    // Transcripts:MissingDaysKept, asked at each poll: a missing transcript is skipped by the first poll at or after its
    // meeting's end plus the days set, as "Skip" would, and never read again.
    [Fact]
    public async Task A_missing_transcript_is_skipped_by_the_first_poll_once_the_days_set_have_passed_since_its_meetings_end()
    {
        var days = 7;
        using var h = new CoreHarness(
            calendar: _calendar, transcripts: _transcripts, settings: CoreHarness.Settings with { MissingTranscriptDaysKept = () => days });
        h.Extraction.AlwaysYields(Extracted.Nothing());
        await h.App.ReadCalendarAsync(Ct);
        await h.PollAtAsync(Now);
        foreach (var minutes in new[] { 65, 80, 95, 110, 125 })
        {
            await h.PollAtAsync(At(10, 0).AddMinutes(minutes));
        }

        await h.PollAtAsync(Export.End.AddDays(3));
        Assert.Equal(TranscriptWatchState.Missing, Assert.Single((await h.App.ListMeetingsAsync(Ct)).Watches, w => w.Event == Export.Id).State);

        days = 3;
        await h.PollAtAsync(Export.End.AddDays(3).AddMinutes(15));

        Assert.DoesNotContain((await h.App.ListMeetingsAsync(Ct)).Watches, w => w.Event == Export.Id);
        using var store = h.Store.ForOwner(h.Owner);
        using var tx = store.Begin();
        var stored = tx.TranscriptWatches.Get(Export.Id);
        Assert.Equal((TranscriptWatchState.Skipped, (DateTimeOffset?)Export.End.AddDays(3).AddMinutes(15)), (stored?.State, stored?.ClosedAt));
        Assert.Equal(5, _transcripts.ReadsOf(Export.Id));
    }

    [Fact]
    public async Task A_transcript_still_waiting_is_never_skipped_by_the_days_set_for_a_missing_one()
    {
        using var h = new CoreHarness(
            calendar: _calendar,
            transcripts: _transcripts,
            settings: CoreHarness.Settings with { TranscriptGrace = TimeSpan.FromDays(30), MissingTranscriptDaysKept = () => 1 });
        h.Extraction.AlwaysYields(Extracted.Nothing());
        await h.App.ReadCalendarAsync(Ct);
        await h.PollAtAsync(Now);
        await h.PollAtAsync(At(11, 5));

        await h.PollAtAsync(Export.End.AddDays(2));

        Assert.Equal(TranscriptWatchState.Waiting, Assert.Single((await h.App.ListMeetingsAsync(Ct)).Watches, w => w.Event == Export.Id).State);
    }

    [Fact]
    public async Task Pasting_a_missing_transcript_with_its_event_links_the_meeting_to_the_event_and_the_watch_stops()
    {
        await MissingAsync();

        var intake = await _h.App.AddTranscriptAsync(Pasted, "Export sync", Export.Start, Export.End, ExportAttendees, Export.Id, Ct);

        var meeting = Assert.IsType<MeetingDetail>(await _h.App.GetMeetingAsync(intake.Meeting, Ct)).Meeting;
        Assert.Equal((Export.Id, MeetingOrigin.Pasted), (meeting.EventId, meeting.Origin));
        Assert.Empty(await WatchesAsync());
        var watch = await StoredWatchAsync(Export.Id);
        Assert.Equal((TranscriptWatchState.Pasted, (MeetingId?)intake.Meeting), (watch?.State, watch?.Meeting));
        await _h.PollAtAsync(At(12, 20));
        Assert.Equal(5, _transcripts.ReadsOf(Export.Id));
    }

    [Fact]
    public async Task Pasting_with_an_event_loom_does_not_watch_is_refused_and_nothing_is_kept_or_sent()
    {
        await StartAsync();

        await Assert.ThrowsAsync<LoomCommandException>(
            () => _h.App.AddTranscriptAsync(Pasted, "Export sync", Export.Start, Export.End, null, "evt-unknown", Ct));

        Assert.Empty((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Empty(_h.Extraction.Requests);
    }

    // The event-id half of the rule of the same meeting.
    [Fact]
    public async Task A_meeting_found_in_teams_is_refused_when_pasted_again_with_its_event_whatever_its_subject_and_start()
    {
        _transcripts.Then(Export.Id, FakeTranscripts.Transcript(Vtt, At(10, 2)));
        await StartAsync();
        await _h.PollAtAsync(At(11, 5));
        var found = Assert.Single((await _h.App.ListMeetingsAsync(Ct)).Meetings).Id;

        var refused = await Assert.ThrowsAsync<LoomCommandException>(
            () => _h.App.AddTranscriptAsync(Pasted, "Another subject", At(16, 0), null, null, Export.Id, Ct));

        Assert.Contains(found.ToString(), refused.Message, StringComparison.Ordinal);
        Assert.Single((await _h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Single(_h.Extraction.Requests);
    }

    [Fact]
    public async Task Watches_survive_a_restart_and_a_missing_one_is_not_read_after_it()
    {
        await MissingAsync();
        var before = await WatchesAsync();

        _h.Restart();
        await _h.PollAtAsync(At(12, 20));

        Assert.Equal(before, await WatchesAsync());
        Assert.Equal(5, _transcripts.ReadsOf(Export.Id));
    }

    [Fact]
    public async Task List_meetings_gives_the_watches_waiting_or_missing_latest_start_first_and_none_that_ended()
    {
        _transcripts.Always(Review.Id, FakeTranscripts.NotOnline);
        await MissingAsync();
        var later = FakeCalendar.Meeting("evt-design", "Design sync", At(12, 15), TimeSpan.FromMinutes(30), [FakeCalendar.Elena]);
        _calendar.Holding(Standup, Export, Review, later);
        _h.Time.SetUtcNow(At(12, 10));
        await _h.App.ReadCalendarAsync(Ct);

        await _h.PollAtAsync(At(12, 50));

        Assert.Equal(
            [(later.Id, TranscriptWatchState.Waiting), (Export.Id, TranscriptWatchState.Missing)],
            (await WatchesAsync()).Select(w => (w.Event, w.State)));
    }
}
