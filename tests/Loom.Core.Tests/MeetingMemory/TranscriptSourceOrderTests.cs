using Loom.Core.Application;
using Loom.Core.Calendar;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;
using Loom.Testing;

namespace Loom.Core.Tests.MeetingMemory;

/// <summary>
/// The transcript watch's two sources, in the core,
/// through the application layer over the real store on a temporary file, a fake calendar, fake Teams transcripts and fake
/// Fireflies transcripts. A watch opens on the primary source (<c>Transcripts:Primary</c>, Teams by default) and is tried as
/// in the transcript watch until the grace period has passed; then <c>Transcripts:WhenMissing</c> decides: <c>ask</c> (the default) makes
/// it missing and asks the other source once whether it holds the meeting, offering it only when it does; <c>other</c> moves the watch to the other source with no notice; <c>nothing</c> makes it missing with no
/// other source. A watch moved to the other source gets one look at the next poll: nothing
/// there makes it missing at once, with no source left; a failed look is tried again for at most one more grace period. The
/// clock starts on Wednesday 4 November 2026 at 09:30 UTC; the export sync, a Teams meeting, runs from 10:00 to 11:00 UTC
/// and the grace period of 60 minutes passes at 12:00.
/// </summary>
public sealed class TranscriptSourceOrderTests : IDisposable
{
    // The sentence lines of a Fireflies transcript, names "Family, Given" as Fireflies
    // and Teams write them.
    private const string FirefliesSentences = """
        [00:04 - 00:08] Rossi, Elena: We keep the retention at ninety days.
        [00:09 - 00:13] Conti, Dario: Fine. I will write the ADR tomorrow.
        [00:14 - 00:17] Galli, Sara: I will review it by Friday.
        """;

    private const string Pasted = """
        Elena Rossi: We keep the retention at ninety days.
        Dario Conti: Fine. I will write the ADR tomorrow.
        """;

    private const string Thread = "19:meeting_ZXhwb3J0LXN5bmM@thread.v2";

    private static readonly DateTimeOffset Today = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = Today.AddHours(9).AddMinutes(30);

    private static readonly CalendarEvent Export =
        FakeCalendar.Meeting("evt-export", "Export sync", Today.AddHours(10), TimeSpan.FromHours(1), [FakeCalendar.Sara]) with { ChatThread = Thread };

    private static readonly string[] ExportAttendees = ["Paolo Neri", "Dario Conti", "Sara Galli"];

    private readonly FakeCalendar _calendar = new FakeCalendar().Holding(Export);
    private readonly FakeTranscripts _teams = new();
    private readonly FakeTranscripts _fireflies = FakeTranscripts.Fireflies();
    private readonly List<CoreHarness> _harnesses = [];

    public void Dispose()
    {
        foreach (var h in _harnesses)
        {
            h.Dispose();
        }
    }

    private static CancellationToken Ct => CoreHarness.Ct;

    private static DateTimeOffset At(int hour, int minute) => Today.AddHours(hour).AddMinutes(minute);

    private static TranscriptRead FoundInFireflies => TranscriptRead.Found(
        [new TeamsTranscript("01KAX4ZB2C3D5E6F7G8H9JKMNP", Export.Start, null, FirefliesSentences)], FakeTranscripts.Call);

    private CoreHarness Harness(
        TranscriptService primary = TranscriptService.Teams, TranscriptWhenMissing whenMissing = TranscriptWhenMissing.Ask, bool fireflies = true)
    {
        var h = new CoreHarness(
            calendar: _calendar,
            transcripts: _teams,
            fireflies: fireflies ? _fireflies : null,
            settings: CoreHarness.Settings with { TranscriptPrimary = primary, WhenTranscriptMissing = whenMissing });
        h.Extraction.AlwaysYields(Extracted.Nothing());
        _harnesses.Add(h);
        return h;
    }

    // Today's calendar read and the first poll with the transcripts, at 09:30 UTC: the first start.
    private static async Task StartAsync(CoreHarness h)
    {
        await h.App.ReadCalendarAsync(Ct);
        await h.PollAtAsync(Now);
    }

    // The polls of 11:05, 11:20, 11:35, 11:50 and 12:05: the primary source tried five times, the grace period passing at 12:00.
    private static async Task PastTheGraceAsync(CoreHarness h)
    {
        await StartAsync(h);
        foreach (var minutes in new[] { 65, 80, 95, 110, 125 })
        {
            await h.PollAtAsync(At(10, 0).AddMinutes(minutes));
        }
    }

    private static async Task<TranscriptWatchSummary?> WatchAsync(CoreHarness h) =>
        (await h.App.ListMeetingsAsync(Ct)).Watches.SingleOrDefault(w => w.Event == Export.Id);

    private static TranscriptWatch? StoredWatch(CoreHarness h)
    {
        using var store = h.Store.ForOwner(h.Owner);
        using var tx = store.Begin();
        return tx.TranscriptWatches.Get(Export.Id);
    }

    private static (TranscriptWatchState, TranscriptService, OtherSourceAnswer)? Where(TranscriptWatchSummary? watch) =>
        watch is null ? null : (watch.State, watch.Source, watch.OtherAnswer);

    [Fact]
    public async Task With_teams_first_and_ask_a_meeting_teams_never_gave_is_checked_once_in_fireflies_as_it_becomes_missing_and_offered_when_fireflies_has_it()
    {
        _fireflies.AlwaysCheck(Export.Id, FakeTranscripts.HasIt);
        var h = Harness();

        await PastTheGraceAsync(h);

        Assert.Equal((TranscriptWatchState.Missing, TranscriptService.Teams, OtherSourceAnswer.HasIt), Where(await WatchAsync(h)));
        Assert.Equal(5, _teams.ReadsOf(Export.Id));
        Assert.Equal([Export.Id], _fireflies.Checks);
        Assert.Empty(_fireflies.Reads);

        // One check, at the poll that made it missing; the transcript is read only on the user's answer.
        await h.PollAtAsync(At(12, 20));
        Assert.Equal(1, _fireflies.ChecksOf(Export.Id));
        Assert.Empty(_fireflies.Reads);
        Assert.Empty(await h.App.ListDecisionsAsync(Ct));
    }

    [Fact]
    public async Task When_fireflies_has_none_the_missing_transcript_says_so_take_it_from_fireflies_is_refused_and_fireflies_is_never_read()
    {
        var h = Harness();

        await PastTheGraceAsync(h);

        Assert.Equal((TranscriptWatchState.Missing, TranscriptService.Teams, OtherSourceAnswer.None), Where(await WatchAsync(h)));
        await Assert.ThrowsAsync<LoomCommandException>(() => h.App.FetchTranscriptAsync(Export.Id, Ct));
        await h.PollAtAsync(At(12, 20));
        Assert.Empty(_fireflies.Reads);
        Assert.Equal(1, _fireflies.ChecksOf(Export.Id));
    }

    [Fact]
    public async Task Taking_it_from_fireflies_moves_the_watch_and_the_next_poll_reads_it_once_into_meeting_memory_from_fireflies_with_the_calendars_meeting()
    {
        _fireflies.AlwaysCheck(Export.Id, FakeTranscripts.HasIt).Then(Export.Id, FoundInFireflies);
        var h = Harness();
        h.Extraction.Yields(Extracted.Plan(Extracted.OnDate("Write the ADR", new DateOnly(2026, 11, 5), ExtractedAction.WriteDocument)));
        await PastTheGraceAsync(h);
        h.Time.SetUtcNow(At(12, 10));

        var moved = await h.App.FetchTranscriptAsync(Export.Id, Ct);

        Assert.Equal((TranscriptWatchState.Waiting, TranscriptService.Fireflies), (moved.State, moved.Source));
        await h.PollAtAsync(At(12, 20));

        // Fireflies is asked for the meeting the watch holds: the event, its subject, its times and its chat thread.
        Assert.Equal([new WatchedMeeting(Export.Id, "Export sync", Export.Start, Export.End, Thread)], _fireflies.ReadMeetings);
        Assert.Equal(5, _teams.ReadsOf(Export.Id));
        Assert.Null(await WatchAsync(h));
        var listed = Assert.Single((await h.App.ListMeetingsAsync(Ct)).Meetings);
        Assert.Equal(("Export sync", MeetingOrigin.Fireflies, 3), (listed.Subject, listed.Origin, listed.Passages));
        var meeting = Assert.IsType<MeetingDetail>(await h.App.GetMeetingAsync(listed.Id, Ct)).Meeting;
        Assert.Equal((Export.Start, (DateTimeOffset?)Export.End, Export.Id), (meeting.Start, meeting.End, meeting.EventId));
        Assert.Equal(ExportAttendees, meeting.Attendees);
        Assert.Equal(["paolo.neri@example.com", "dario.conti@example.com", "sara.galli@example.com"], meeting.AttendeeAddresses);
        Assert.StartsWith(
            "Meeting: Export sync\nDate: 2026-11-04 (Wednesday)\nStart: 11:00\nAttendees: Paolo Neri, Dario Conti, Sara Galli\n\nElena Rossi: ",
            Assert.Single(h.Extraction.Requests).Text,
            StringComparison.Ordinal);
        Assert.Single(await h.App.ListCandidatesAsync(Ct));
        Assert.Equal((TranscriptWatchState.Found, (MeetingId?)listed.Id), (StoredWatch(h)?.State, StoredWatch(h)?.Meeting));

        await h.PollAtAsync(At(12, 35));
        Assert.Single(_fireflies.Reads);
    }

    [Fact]
    public async Task A_look_at_fireflies_that_finds_nothing_makes_the_transcript_missing_at_once_with_no_source_left_to_offer()
    {
        _fireflies.AlwaysCheck(Export.Id, FakeTranscripts.HasIt);
        var h = Harness();
        await PastTheGraceAsync(h);
        h.Time.SetUtcNow(At(12, 10));
        await h.App.FetchTranscriptAsync(Export.Id, Ct);

        await h.PollAtAsync(At(12, 20));

        Assert.Equal((TranscriptWatchState.Missing, TranscriptService.Fireflies, OtherSourceAnswer.None), Where(await WatchAsync(h)));
        await Assert.ThrowsAsync<LoomCommandException>(() => h.App.FetchTranscriptAsync(Export.Id, Ct));
        await h.PollAtAsync(At(12, 35));
        Assert.Single(_fireflies.Reads);
        Assert.Equal(5, _teams.ReadsOf(Export.Id));

        // Still answered as any missing transcript.
        Assert.Equal(TranscriptWatchState.Skipped, (await h.App.SkipTranscriptAsync(Export.Id, Ct)).State);
    }

    // A look stopped because the Fireflies connector offered a write
    // tool is the guard refusing that call, not Fireflies having none. It is noticed at once and counted as a failed look,
    // so the watch keeps waiting and the next look, once the guard has read the tools again, takes the transcript.
    [Fact]
    public async Task A_look_at_fireflies_stopped_for_a_write_tool_is_noticed_and_tried_again_instead_of_leaving_no_source()
    {
        _fireflies.AlwaysCheck(Export.Id, FakeTranscripts.HasIt).Then(
            Export.Id,
            TranscriptRead.Failed(
                SourceFailureKind.NotReadOnly,
                "Claude Code offered tools that are not reads: mcp__claude_ai_Fireflies__fireflies_share_meeting",
                FakeTranscripts.Call),
            FoundInFireflies);
        var h = Harness();
        await PastTheGraceAsync(h);
        h.Time.SetUtcNow(At(12, 10));
        await h.App.FetchTranscriptAsync(Export.Id, Ct);

        await h.PollAtAsync(At(12, 20));

        Assert.Equal((TranscriptWatchState.Waiting, TranscriptService.Fireflies), (StoredWatch(h)?.State, StoredWatch(h)?.Source));
        var notice = Assert.Single(await h.App.ListDecisionsAsync(Ct));
        Assert.Equal((DecisionKind.SourceUnreachable, (SourceKey?)_fireflies.Name), (notice.Kind, notice.Source));

        await h.PollAtAsync(At(12, 35));

        Assert.Equal(TranscriptWatchState.Found, StoredWatch(h)?.State);
        Assert.Equal(MeetingOrigin.Fireflies, Assert.Single((await h.App.ListMeetingsAsync(Ct)).Meetings).Origin);
    }

    // A look that fails (a timeout, a plan limit) is tried again at the following polls for at
    // most one more grace period, counted from the move, as failed tries are counted from the meeting's end.
    [Fact]
    public async Task A_failed_look_at_fireflies_is_tried_again_at_the_next_polls_for_at_most_one_more_grace_period_from_the_move()
    {
        _fireflies.AlwaysCheck(Export.Id, FakeTranscripts.HasIt)
            .Always(Export.Id, TranscriptRead.Failed(SourceFailureKind.Unreachable, "the call timed out", FakeTranscripts.Call));
        var h = Harness();
        await PastTheGraceAsync(h);
        h.Time.SetUtcNow(At(12, 10));
        await h.App.FetchTranscriptAsync(Export.Id, Ct);

        foreach (var at in new[] { At(12, 20), At(12, 35), At(12, 50), At(13, 5) })
        {
            await h.PollAtAsync(at);
        }

        Assert.Equal((TranscriptWatchState.Waiting, TranscriptService.Fireflies), (StoredWatch(h)?.State, StoredWatch(h)?.Source));
        await h.PollAtAsync(At(13, 20));
        Assert.Equal(TranscriptWatchState.Missing, StoredWatch(h)?.State);
        await h.PollAtAsync(At(13, 35));
        Assert.Equal(5, _fireflies.ReadsOf(Export.Id));
        Assert.Contains((await h.App.GetStatusAsync(Ct)).FailingSources, s => s.Source == _fireflies.Name);
    }

    [Fact]
    public async Task With_when_missing_other_a_meeting_teams_never_gave_moves_to_fireflies_unchecked_and_unannounced_and_is_read_at_the_next_poll()
    {
        _fireflies.Then(Export.Id, FoundInFireflies);
        var h = Harness(whenMissing: TranscriptWhenMissing.Other);

        await PastTheGraceAsync(h);

        Assert.Equal((TranscriptWatchState.Waiting, TranscriptService.Fireflies), (StoredWatch(h)?.State, StoredWatch(h)?.Source));
        Assert.Equal(At(12, 5), StoredWatch(h)?.MovedAt);
        Assert.Empty(_fireflies.Checks);
        Assert.Empty(_fireflies.Reads);

        await h.PollAtAsync(At(12, 20));

        Assert.Equal(MeetingOrigin.Fireflies, Assert.Single((await h.App.ListMeetingsAsync(Ct)).Meetings).Origin);
        Assert.Equal(TranscriptWatchState.Found, StoredWatch(h)?.State);
        Assert.Empty(await h.App.ListDecisionsAsync(Ct));
    }

    [Fact]
    public async Task With_when_missing_nothing_the_transcript_is_missing_and_fireflies_is_neither_checked_nor_read()
    {
        var h = Harness(whenMissing: TranscriptWhenMissing.Nothing);

        await PastTheGraceAsync(h);
        await h.PollAtAsync(At(12, 20));

        Assert.Equal((TranscriptWatchState.Missing, TranscriptService.Teams, OtherSourceAnswer.Unknown), Where(await WatchAsync(h)));
        Assert.Empty(_fireflies.Checks);
        Assert.Empty(_fireflies.Reads);

        // The other source is taken only when its check found the meeting, so never with "nothing".
        await Assert.ThrowsAsync<LoomCommandException>(() => h.App.FetchTranscriptAsync(Export.Id, Ct));
    }

    [Fact]
    public async Task With_fireflies_first_it_is_tried_at_every_poll_until_the_grace_period_then_teams_is_checked_and_taken_on_the_users_answer()
    {
        _teams.AlwaysCheck(Export.Id, FakeTranscripts.HasIt);
        var h = Harness(primary: TranscriptService.Fireflies);
        await StartAsync(h);

        await h.PollAtAsync(At(11, 5));
        Assert.Equal((TranscriptWatchState.Waiting, TranscriptService.Fireflies, OtherSourceAnswer.Unknown), Where(await WatchAsync(h)));
        foreach (var minutes in new[] { 80, 95, 110, 125 })
        {
            await h.PollAtAsync(At(10, 0).AddMinutes(minutes));
        }

        Assert.Equal(5, _fireflies.ReadsOf(Export.Id));
        Assert.Empty(_teams.Reads);
        Assert.Equal([Export.Id], _teams.Checks);
        Assert.Equal((TranscriptWatchState.Missing, TranscriptService.Fireflies, OtherSourceAnswer.HasIt), Where(await WatchAsync(h)));

        h.Time.SetUtcNow(At(12, 10));
        Assert.Equal(TranscriptService.Teams, (await h.App.FetchTranscriptAsync(Export.Id, Ct)).Source);
        await h.PollAtAsync(At(12, 20));
        Assert.Equal([Export.Id], _teams.Reads);
    }

    // Fireflies cannot hold a meeting that never ran online.
    [Theory]
    [InlineData(TranscriptService.Teams)]
    [InlineData(TranscriptService.Fireflies)]
    public async Task Not_online_from_teams_ends_the_watch_whichever_source_comes_first(TranscriptService primary)
    {
        _teams.Always(Export.Id, FakeTranscripts.NotOnline);
        var h = Harness(primary: primary, whenMissing: TranscriptWhenMissing.Other);

        await PastTheGraceAsync(h);
        await h.PollAtAsync(At(12, 20));
        await h.PollAtAsync(At(12, 35));

        Assert.Equal(TranscriptWatchState.NotOnline, StoredWatch(h)?.State);
        Assert.Null(await WatchAsync(h));
        Assert.Equal(1, _teams.ReadsOf(Export.Id));
        Assert.Empty(_fireflies.Checks);
        if (primary == TranscriptService.Teams)
        {
            Assert.Empty(_fireflies.Reads);
        }
        else
        {
            // Fireflies first: tried until the grace period, then "other" moves the watch to Teams, whose look ends it.
            Assert.Equal(5, _fireflies.ReadsOf(Export.Id));
        }
    }

    // Fireflies absent as the other source is no failure. Its check raises no notice and records nothing on its
    // record, is not made again, and the other source is simply not offered; the calendar's record is never touched.
    [Fact]
    public async Task When_the_fireflies_connector_is_gone_as_the_other_source_its_check_raises_no_notice_records_no_failure_and_it_is_not_offered()
    {
        _fireflies.AlwaysCheck(Export.Id, FakeTranscripts.CheckNotAvailable);
        var h = Harness();

        await PastTheGraceAsync(h);
        await h.PollAtAsync(At(12, 20));

        Assert.Equal((TranscriptWatchState.Missing, TranscriptService.Teams, OtherSourceAnswer.Unknown), Where(await WatchAsync(h)));
        Assert.Equal(1, _fireflies.ChecksOf(Export.Id));
        Assert.Empty(await h.App.ListDecisionsAsync(Ct));
        var status = await h.App.GetStatusAsync(Ct);
        Assert.True(status.MeetingHoldActive);
        Assert.DoesNotContain(status.FailingSources, s => s.Source == _calendar.Name || s.Source == _teams.Name || s.Source == _fireflies.Name);
        await Assert.ThrowsAsync<LoomCommandException>(() => h.App.FetchTranscriptAsync(Export.Id, Ct));
    }

    // A call stopped because the connector offered a write tool is the read-only guard, not absence: a
    // failure on Fireflies' own record, noticed at once, whether Fireflies is the first source or the other.
    [Theory]
    [InlineData(TranscriptService.Teams)]
    [InlineData(TranscriptService.Fireflies)]
    public async Task A_fireflies_call_stopped_for_a_write_tool_is_noticed_at_once_whichever_role_fireflies_has(TranscriptService primary)
    {
        const string Detail = "Claude Code offered tools that are not reads: mcp__claude_ai_Fireflies__fireflies_share_meeting";
        _fireflies.Default = TranscriptRead.Failed(SourceFailureKind.NotReadOnly, Detail, FakeTranscripts.Call);
        _fireflies.DefaultCheck = TranscriptCheck.Failed(SourceFailureKind.NotReadOnly, Detail, FakeTranscripts.Call);
        var h = Harness(primary: primary);

        await StartAsync(h);
        await h.PollAtAsync(At(11, 5));
        if (primary == TranscriptService.Teams)
        {
            foreach (var minutes in new[] { 80, 95, 110, 125 })
            {
                await h.PollAtAsync(At(10, 0).AddMinutes(minutes));
            }

            Assert.Equal((TranscriptWatchState.Missing, TranscriptService.Teams, OtherSourceAnswer.Unknown), Where(await WatchAsync(h)));
            Assert.Equal([Export.Id], _fireflies.Checks);
        }
        else
        {
            Assert.Equal([Export.Id], _fireflies.Reads);
        }

        var notice = Assert.Single(await h.App.ListDecisionsAsync(Ct));
        Assert.Equal((DecisionKind.SourceUnreachable, (SourceKey?)_fireflies.Name), (notice.Kind, notice.Source));
        var failing = Assert.Single((await h.App.GetStatusAsync(Ct)).FailingSources);
        Assert.Equal((_fireflies.Name, SourceFailureKind.NotReadOnly), (failing.Source, failing.Kind));
    }

    // As the primary source, Fireflies gone skips the tries (none is counted) while the grace
    // period keeps running, so the order moves on as if Fireflies had none.
    [Fact]
    public async Task With_fireflies_first_and_its_connector_gone_no_try_is_counted_and_past_the_grace_period_the_order_moves_on_to_teams()
    {
        _fireflies.Default = FakeTranscripts.NotAvailable;
        _teams.AlwaysCheck(Export.Id, FakeTranscripts.HasIt);
        var h = Harness(primary: TranscriptService.Fireflies);
        await StartAsync(h);

        foreach (var minutes in new[] { 65, 80, 95, 110 })
        {
            await h.PollAtAsync(At(10, 0).AddMinutes(minutes));
        }

        Assert.Equal((TranscriptWatchState.Waiting, 0), ((await WatchAsync(h))!.State, (await WatchAsync(h))!.Tries));
        Assert.Contains(await h.App.ListDecisionsAsync(Ct), d => d.Source == _fireflies.Name);
        Assert.True((await h.App.GetStatusAsync(Ct)).MeetingHoldActive);

        await h.PollAtAsync(At(12, 5));

        Assert.Equal((TranscriptWatchState.Missing, TranscriptService.Fireflies, OtherSourceAnswer.HasIt), Where(await WatchAsync(h)));
        Assert.Equal([Export.Id], _teams.Checks);
    }

    // "Other" skips a source whose connector is gone; a look answered
    // "not available" ends the order there, with no source left to offer and, Fireflies being the other source, no notice.
    [Fact]
    public async Task With_when_missing_other_and_the_fireflies_connector_gone_the_transcript_is_missing_with_no_source_left()
    {
        _fireflies.Default = FakeTranscripts.NotAvailable;
        var h = Harness(whenMissing: TranscriptWhenMissing.Other);
        await PastTheGraceAsync(h);

        await h.PollAtAsync(At(12, 20));
        await h.PollAtAsync(At(12, 35));

        Assert.Equal(TranscriptWatchState.Missing, (await WatchAsync(h))?.State);
        Assert.NotEqual(OtherSourceAnswer.HasIt, (await WatchAsync(h))?.OtherAnswer);
        Assert.Single(_fireflies.Reads);
        await Assert.ThrowsAsync<LoomCommandException>(() => h.App.FetchTranscriptAsync(Export.Id, Ct));
        Assert.Empty(await h.App.ListDecisionsAsync(Ct));
        Assert.DoesNotContain((await h.App.GetStatusAsync(Ct)).FailingSources, s => s.Source == _fireflies.Name);
    }

    // The order is the watch's own. Transcripts:Primary is read
    // when a watch opens and Transcripts:WhenMissing when it goes missing; the source a watch has not tried comes from the
    // source it holds and whether it moved, never from the primary setting in use now.
    [Fact]
    public async Task A_watch_opened_on_teams_keeps_teams_as_tried_and_fireflies_as_its_other_source_after_the_primary_setting_changes_at_restart()
    {
        _fireflies.AlwaysCheck(Export.Id, FakeTranscripts.HasIt);
        var h = Harness();
        await StartAsync(h);
        await h.PollAtAsync(At(11, 5));

        h.Restart(h.AppSettings with { TranscriptPrimary = TranscriptService.Fireflies });
        foreach (var minutes in new[] { 80, 95, 110, 125 })
        {
            await h.PollAtAsync(At(10, 0).AddMinutes(minutes));
        }

        Assert.Equal(5, _teams.ReadsOf(Export.Id));
        Assert.Empty(_fireflies.Reads);
        Assert.Equal([Export.Id], _fireflies.Checks);
        Assert.Empty(_teams.Checks);
        Assert.Equal((TranscriptWatchState.Missing, TranscriptService.Teams, OtherSourceAnswer.HasIt), Where(await WatchAsync(h)));
        h.Time.SetUtcNow(At(12, 10));
        Assert.Equal(TranscriptService.Fireflies, (await h.App.FetchTranscriptAsync(Export.Id, Ct)).Source);
    }

    [Fact]
    public async Task Each_call_to_fireflies_is_recorded_under_read_fireflies_and_each_call_to_teams_under_read_transcript_serving_no_excerpt()
    {
        _fireflies.AlwaysCheck(Export.Id, FakeTranscripts.HasIt).Then(Export.Id, FoundInFireflies);
        var h = Harness();
        await PastTheGraceAsync(h);
        h.Time.SetUtcNow(At(12, 10));
        await h.App.FetchTranscriptAsync(Export.Id, Ct);
        await h.PollAtAsync(At(12, 20));

        using var store = h.Store.ForOwner(h.Owner);
        using var tx = store.Begin();
        var fireflies = tx.ProviderCalls.Of(LlmOperation.ReadFireflies);
        var teams = tx.ProviderCalls.Of(LlmOperation.ReadTranscript);
        Assert.Equal(2, fireflies.Count);
        Assert.Equal(5, teams.Count);
        Assert.All(fireflies.Concat(teams), c => Assert.Null(c.Excerpt));
    }

    [Fact]
    public async Task A_fireflies_transcript_of_a_meeting_already_in_memory_ends_the_watch_as_found_with_no_second_meeting()
    {
        _fireflies.AlwaysCheck(Export.Id, FakeTranscripts.HasIt).Then(Export.Id, FoundInFireflies);
        var h = Harness();
        await PastTheGraceAsync(h);
        var pasted = await h.App.AddTranscriptAsync(Pasted, "export sync", Export.Start, null, null, Ct);
        h.Time.SetUtcNow(At(12, 10));
        await h.App.FetchTranscriptAsync(Export.Id, Ct);

        await h.PollAtAsync(At(12, 20));

        Assert.Equal([pasted.Meeting], (await h.App.ListMeetingsAsync(Ct)).Meetings.Select(m => m.Id));
        Assert.Single(h.Extraction.Requests);
        Assert.Equal((TranscriptWatchState.Found, (MeetingId?)pasted.Meeting), (StoredWatch(h)?.State, StoredWatch(h)?.Meeting));
    }

    // A check that fails for another reason than the connector gone is made again at the next polls,
    // for at most one more grace period after the meeting became missing (its end plus twice the grace period); meanwhile the
    // other source is not offered.
    [Fact]
    public async Task A_failed_check_is_made_again_at_the_next_polls_and_fireflies_is_offered_once_it_answers()
    {
        var failed = TranscriptCheck.Failed(SourceFailureKind.Unreachable, "the call timed out", FakeTranscripts.Call);
        _fireflies.ThenCheck(Export.Id, failed, FakeTranscripts.HasIt);
        var h = Harness();

        await PastTheGraceAsync(h);
        Assert.Equal((TranscriptWatchState.Missing, OtherSourceAnswer.Unknown), ((await WatchAsync(h))!.State, (await WatchAsync(h))!.OtherAnswer));

        await h.PollAtAsync(At(12, 20));
        Assert.Equal(OtherSourceAnswer.HasIt, (await WatchAsync(h))?.OtherAnswer);
        await h.PollAtAsync(At(12, 35));
        Assert.Equal(2, _fireflies.ChecksOf(Export.Id));
    }

    [Fact]
    public async Task A_check_that_keeps_failing_is_no_longer_made_once_a_second_grace_period_has_passed()
    {
        _fireflies.AlwaysCheck(Export.Id, TranscriptCheck.Failed(SourceFailureKind.Unreachable, "the call timed out", FakeTranscripts.Call));
        var h = Harness();
        await PastTheGraceAsync(h);

        foreach (var at in new[] { At(12, 20), At(12, 35), At(12, 50), At(13, 5), At(13, 20) })
        {
            await h.PollAtAsync(at);
        }

        Assert.Equal(4, _fireflies.ChecksOf(Export.Id));
        Assert.Equal((TranscriptWatchState.Missing, OtherSourceAnswer.Unknown), ((await WatchAsync(h))!.State, (await WatchAsync(h))!.OtherAnswer));
        Assert.Empty(_fireflies.Reads);
    }

    [Fact]
    public async Task A_watch_keeps_its_meetings_chat_thread_and_after_a_move_its_source_and_the_moves_time_across_a_restart()
    {
        _fireflies.AlwaysCheck(Export.Id, FakeTranscripts.HasIt);
        var h = Harness();
        await StartAsync(h);
        await h.PollAtAsync(At(11, 5));
        Assert.Equal(Thread, StoredWatch(h)?.ChatThread);

        foreach (var minutes in new[] { 80, 95, 110, 125 })
        {
            await h.PollAtAsync(At(10, 0).AddMinutes(minutes));
        }

        h.Time.SetUtcNow(At(12, 10));
        await h.App.FetchTranscriptAsync(Export.Id, Ct);
        var before = await WatchAsync(h);
        h.Restart();

        Assert.Equal(before, await WatchAsync(h));
        var stored = StoredWatch(h);
        Assert.Equal((TranscriptService.Fireflies, (DateTimeOffset?)At(12, 10), OtherSourceAnswer.HasIt, Thread), (stored?.Source, stored?.MovedAt, stored?.OtherAnswer, stored?.ChatThread));
    }

    [Fact]
    public async Task Fetch_is_refused_for_an_event_loom_does_not_watch_for_a_watch_still_waiting_and_with_no_second_source()
    {
        var h = Harness();
        await StartAsync(h);
        await h.PollAtAsync(At(11, 5));

        await Assert.ThrowsAsync<LoomCommandException>(() => h.App.FetchTranscriptAsync("evt-unknown", Ct));
        await Assert.ThrowsAsync<LoomCommandException>(() => h.App.FetchTranscriptAsync(Export.Id, Ct));
        Assert.Equal(TranscriptWatchState.Waiting, (await WatchAsync(h))?.State);

        var alone = Harness(fireflies: false);
        await PastTheGraceAsync(alone);
        Assert.Equal((TranscriptWatchState.Missing, OtherSourceAnswer.Unknown), ((await WatchAsync(alone))!.State, (await WatchAsync(alone))!.OtherAnswer));
        await Assert.ThrowsAsync<LoomCommandException>(() => alone.App.FetchTranscriptAsync(Export.Id, Ct));
    }
}
