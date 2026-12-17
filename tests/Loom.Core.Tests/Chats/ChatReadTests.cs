using System.Globalization;
using Loom.Core.Calendar;
using Loom.Core.Chats;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Testing;
using static Loom.Core.Tests.Chats.ChatWorld;

namespace Loom.Core.Tests.Chats;

/// <summary>
/// Through the application: reading the user's Teams chats. The user's
/// address asked once per daemon run; the search paged by code until a page answers nothing, from the chats' start less one
/// minute; a first read that starts from now; one excerpt per chat with new messages of the user, written by the core from the
/// listing (the context window, cut previews, quotes, the chat's name); one watermark per chat, the id of the user's last
/// message read in it; at most 10 chats per read, the others left waiting without loss; switched off and on, from now again;
/// every call recorded as <c>read_chats</c>, serving no excerpt. The adapter is faked at the level of the port.
/// </summary>
public sealed class ChatReadTests : IDisposable
{
    private readonly FakeChats _chats = new();
    private readonly CoreHarness _h;

    public ChatReadTests()
    {
        _h = new CoreHarness(chats: _chats);
        _h.Extraction.AlwaysYields(Extracted.Nothing());
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private static string Mail => FakeChats.User.Mail;

    // The exchange of the excerpt tests: Elena asks, the user answers, Elena thanks, the user adds, Elena closes.
    private void Exchange()
    {
        _chats.Says(Elena, "Elena Rossi", At(10, 0), "Can you check why the nightly export failed?");
        _chats.Writes(Elena, At(10, 2), "Sure, I'll look at it tomorrow morning");
        _chats.Says(Elena, "Elena Rossi", At(10, 3), "Thanks");
        _chats.Writes(Elena, At(10, 5), "Also the retry spec");
        _chats.Says(Elena, "Elena Rossi", At(10, 6), "Great");
    }

    [Fact]
    public async Task The_first_read_asks_who_the_user_is_searches_from_now_less_a_minute_and_reads_no_chat_so_older_messages_are_never_read()
    {
        _chats.Writes(Elena, At(9, 0), "I'll send the numbers");
        _chats.Writes(Billing, At(9, 29, 30), "I'll update the runbook");

        await ReadAtAsync(_h, At(9, 30));
        await ReadAtAsync(_h, At(10, 0));

        Assert.Equal(1, _chats.MeReads);
        Assert.Equal((Mail, At(9, 29), 0), _chats.Searches[0]);
        Assert.Empty(_chats.ChatReads);
        Assert.Empty(ChatRequests(_h));
        Assert.Empty(await _h.App.ListExcerptsAsync(Ct));
    }

    [Fact]
    public async Task The_search_asks_the_next_offset_until_a_page_answers_nothing_and_the_user_is_asked_for_once()
    {
        await ReadAtAsync(_h, At(9, 30));
        for (var i = 0; i < 30; i++)
        {
            _chats.Writes(Elena, At(10, 0).AddSeconds(i * 10), $"Note {i}");
        }

        await ReadAtAsync(_h, At(10, 30));

        Assert.Equal(1, _chats.MeReads);
        Assert.Equal([(Mail, At(9, 29), 0), (Mail, At(9, 29), 0)], _chats.Searches.Where(s => s.Offset == 0));
        Assert.Equal([0, 25, 50], _chats.Searches.Skip(1).Select(s => s.Offset));
        Assert.All(_chats.Searches.Skip(1), s => Assert.Equal(At(9, 29), s.After));
        Assert.Equal(30, Assert.Single(_chats.ChatReads).MessageUris.Count);
    }

    [Fact]
    public async Task A_chat_with_new_messages_of_the_user_is_one_excerpt_of_kind_chat_the_new_ones_marked_and_whole_nothing_after_the_last()
    {
        await ReadAtAsync(_h, At(9, 30));
        Exchange();

        await ReadAtAsync(_h, At(10, 30));

        var read = Assert.Single(_chats.ChatReads);
        Assert.Equal(FakeChats.ChatUri(Elena), read.ChatUri);
        Assert.Equal([Uri(Elena, At(10, 2)), Uri(Elena, At(10, 5))], read.MessageUris.Order(StringComparer.Ordinal));
        var request = Assert.Single(ChatRequests(_h));
        Assert.Equal(
            (SourceKind.Chat, At(10, 5), "Teams chat with Elena Rossi", "Dario Conti"),
            (request.SourceKind, request.Timestamp, request.Context, request.UserName));
        Assert.Equal(
            "[11:00] Elena Rossi: Can you check why the nightly export failed?\n"
            + "[11:02] Dario Conti (new): Sure, I'll look at it tomorrow morning\n"
            + "[11:03] Elena Rossi: Thanks\n"
            + "[11:05] Dario Conti (new): Also the retry spec",
            request.Text);
        var excerpt = Assert.Single(await _h.App.ListExcerptsAsync(Ct));
        Assert.Equal((ChatKey(Elena), SourceKind.Chat), (excerpt.Source, excerpt.Kind));
    }

    // As context, the listing's messages up to two hours before the first new one, at most ten, and every message
    // between the first and the last new one.
    [Fact]
    public async Task The_context_is_at_most_ten_messages_of_the_two_hours_before_the_first_new_one_and_every_message_between_the_new_ones()
    {
        await ReadAtAsync(_h, At(9, 30));
        _chats.Says(Elena, "Elena Rossi", At(7, 55), "Too early");
        for (var i = 0; i < 11; i++)
        {
            _chats.Says(Elena, "Elena Rossi", At(8, 10).AddMinutes(i * 10), $"Before {i}");
        }

        _chats.Writes(Elena, At(10, 0), "First");
        _chats.Says(Elena, "Elena Rossi", At(10, 1), "Between");
        _chats.Writes(Elena, At(10, 2), "Last");

        await ReadAtAsync(_h, At(10, 30));

        var lines = Assert.Single(ChatRequests(_h)).Text.Split('\n');
        Assert.Equal(
            [.. Enumerable.Range(1, 10).Select(i => $"Elena Rossi: Before {i}"), "Dario Conti (new): First", "Elena Rossi: Between", "Dario Conti (new): Last"],
            lines.Select(l => l[(l.IndexOf(']', StringComparison.Ordinal) + 2)..]));
    }

    // A cut preview marked so, the user's new message whole whatever its preview, a quoted reply after the line of
    // what it quotes, deleted messages and system events left out.
    [Fact]
    public async Task A_cut_preview_is_marked_a_quote_precedes_its_reply_and_deleted_messages_and_events_are_left_out()
    {
        await ReadAtAsync(_h, At(9, 30));
        var asked = _chats.Says(Elena, "Elena Rossi", At(10, 0), "Can you check the export, it failed twice in the", cut: true);
        _chats.Event(Elena, At(10, 1));
        _chats.Deleted(Elena, "Elena Rossi", At(10, 1, 30));
        _chats.Writes(Elena, At(10, 2), "On it, I'll look at the Parquet writer first and tell you by noon", quotes: asked, preview: "On it, I'll look at the");
        _chats.Writes(Elena, At(10, 4), "And the retry spec", quotes: FakeChats.IdOf(At(8, 0)));

        await ReadAtAsync(_h, At(10, 30));

        Assert.Equal(
            "[11:00] Elena Rossi: Can you check the export, it failed twice in the…\n"
            + "> Elena Rossi: Can you check the export, it failed twice in the…\n"
            + "[11:02] Dario Conti (new): On it, I'll look at the Parquet writer first and tell you by noon\n"
            + "> (earlier message)\n"
            + "[11:04] Dario Conti (new): And the retry spec",
            Assert.Single(ChatRequests(_h)).Text);
    }

    // No extra read; the people from the listing's other writers, in the order they first wrote, at most two names.
    [Theory]
    [InlineData(1, "Teams group chat with Anna Ferri")]
    [InlineData(2, "Teams group chat with Anna Ferri and Luca Moretti")]
    [InlineData(3, "Teams group chat with Anna Ferri, Luca Moretti and 1 other")]
    [InlineData(4, "Teams group chat with Anna Ferri, Luca Moretti and 2 others")]
    public async Task A_group_chat_is_named_after_its_other_writers_at_most_two_and_how_many_more(int others, string context)
    {
        await ReadAtAsync(_h, At(9, 30));
        _chats.Says(Billing, "Dario Conti", At(9, 0), "Morning all");
        string[] writers = ["Anna Ferri", "Luca Moretti", "Sara Galli", "Marco Bianchi"];
        for (var i = 0; i < others; i++)
        {
            _chats.Says(Billing, writers[i], At(10, i), $"Message {i}");
        }

        _chats.Says(Billing, "Anna Ferri", At(10, 8), "Again");
        _chats.Writes(Billing, At(10, 10), "I'll update the runbook");

        await ReadAtAsync(_h, At(10, 30));

        Assert.Equal(context, Assert.Single(ChatRequests(_h)).Context);
    }

    // A meeting chat is named after the meeting the calendar's last read holds with that thread in its join link.
    [Fact]
    public async Task A_meeting_chat_is_named_after_the_calendars_event_with_its_thread_and_without_one_is_a_teams_meeting_chat()
    {
        var calendar = new FakeCalendar();
        using var h = new CoreHarness(calendar: calendar, chats: _chats);
        h.Extraction.AlwaysYields(Extracted.Nothing());
        calendar.Holding(
            FakeCalendar.Event("Export sync", At(10, 0), TimeSpan.FromMinutes(30)) with { ChatThread = ExportSync },
            FakeCalendar.Event("Billing retro", At(16, 0), TimeSpan.FromHours(1)));
        h.Time.SetUtcNow(At(9, 30));
        await h.App.ReadCalendarAsync(Ct);
        await ReadAtAsync(h, At(9, 30));
        var other = FakeChats.Meeting("YmlsbGluZy1yZXRybw");
        _chats.Says(ExportSync, "Sara Galli", At(10, 5), "Who takes the export?");
        _chats.Writes(ExportSync, At(10, 6), "I'll take it");
        _chats.Writes(other, At(10, 7), "I'll send the slides");

        await ReadAtAsync(h, At(10, 30));

        Assert.Equal(
            ["Teams meeting chat", "Teams meeting chat \"Export sync\""],
            h.Extraction.Requests.Where(r => r.SourceKind == SourceKind.Chat).Select(r => r.Context).Order(StringComparer.Ordinal));
    }

    // One watermark per chat, the id of the user's last message read in it; a later read asks only the newer
    // messages, the older ones staying as context.
    [Fact]
    public async Task A_chats_watermark_is_the_id_of_the_users_last_message_read_and_the_next_read_asks_only_the_newer_ones()
    {
        await ReadAtAsync(_h, At(9, 30));
        Exchange();
        await ReadAtAsync(_h, At(10, 30));

        Assert.Equal(
            new Watermark(FakeChats.IdOf(At(10, 5)).ToString(CultureInfo.InvariantCulture)),
            Record(_h, ChatKey(Elena))?.Watermark);
        Assert.Equal(Feed, Record(_h, ChatKey(Elena))?.Feed);

        _chats.Writes(Elena, At(10, 40), "Done, the export runs again");
        await ReadAtAsync(_h, At(11, 0));

        Assert.Equal([Uri(Elena, At(10, 40))], _chats.ChatReads[1].MessageUris);
        Assert.Equal((Mail, At(10, 29), 0), _chats.Searches.Last(s => s.Offset == 0));
        Assert.Equal(
            "[11:00] Elena Rossi: Can you check why the nightly export failed?\n"
            + "[11:02] Dario Conti: Sure, I'll look at it tomorrow morning\n"
            + "[11:03] Elena Rossi: Thanks\n"
            + "[11:05] Dario Conti: Also the retry spec\n"
            + "[11:06] Elena Rossi: Great\n"
            + "[11:40] Dario Conti (new): Done, the export runs again",
            ChatRequests(_h)[1].Text);
    }

    // The search can find a message hours after it was sent, once the user
    // wrote again in the chat and its watermark moved past it. A chat read so also takes as new the user's messages of its
    // listing above its watermark, and sent since the chats are read, that the search did not answer, as their preview; the
    // chat call still reads whole only what the search answered.
    [Fact]
    public async Task A_message_of_the_user_the_search_does_not_find_yet_is_read_as_new_with_the_next_one_it_finds_and_never_again()
    {
        _chats.WritesUnsearched(Elena, At(9, 0), "I'll look at the old dashboards");
        await ReadAtAsync(_h, At(9, 30));
        _chats.Says(Elena, "Elena Rossi", At(9, 50), "Can you check the nightly export and the retry spec?");
        var late = _chats.WritesUnsearched(Elena, At(10, 0), "Sure, I'll check the export this afternoon", preview: "Sure, I'll check the export");
        _chats.Writes(Elena, At(10, 10), "And the retry spec tomorrow");

        await ReadAtAsync(_h, At(10, 30));

        Assert.Equal([Uri(Elena, At(10, 10))], Assert.Single(_chats.ChatReads).MessageUris);
        Assert.Equal(
            "[10:00] Dario Conti: I'll look at the old dashboards\n"
            + "[10:50] Elena Rossi: Can you check the nightly export and the retry spec?\n"
            + "[11:00] Dario Conti (new): Sure, I'll check the export…\n"
            + "[11:10] Dario Conti (new): And the retry spec tomorrow",
            Assert.Single(ChatRequests(_h)).Text);

        _chats.Indexes(Elena, late, At(12, 21));
        await ReadAtAsync(_h, At(13, 0));

        Assert.Single(_chats.ChatReads);
        Assert.Single(ChatRequests(_h));
    }

    // Teams writes names "Surname, Name": the excerpt and the chat's name write them given name first,
    // by the calendar's rule.
    [Fact]
    public async Task Names_teams_writes_surname_first_are_written_given_name_first_in_the_excerpt_and_the_chats_name()
    {
        _chats.Me = FakeChats.User with { DisplayName = "Conti, Dario" };
        await ReadAtAsync(_h, At(9, 30));
        _chats.Says(Billing, "Rossi, Elena", At(10, 0), "Who takes the runbook?");
        _chats.Says(Billing, "Moretti, Luca", At(10, 1), "Not me");
        _chats.Writes(Billing, At(10, 2), "I'll take it");

        await ReadAtAsync(_h, At(10, 30));

        var request = Assert.Single(ChatRequests(_h));
        Assert.Equal("Teams group chat with Elena Rossi and Luca Moretti", request.Context);
        Assert.Equal(
            "[11:00] Elena Rossi: Who takes the runbook?\n"
            + "[11:01] Luca Moretti: Not me\n"
            + "[11:02] Dario Conti (new): I'll take it",
            request.Text);
    }

    // At most 10 chats a read; the chats' record keeps the oldest new message of a chat left waiting as the next
    // search's start, so that none is lost.
    [Fact]
    public async Task At_most_ten_chats_are_read_at_a_time_and_the_next_search_starts_from_the_oldest_message_left_waiting()
    {
        await ReadAtAsync(_h, At(9, 30));
        var chats = Enumerable.Range(0, 12).Select(i => FakeChats.Group($"c{i:x2}0000000000000000000000000000c")).ToList();
        for (var i = 0; i < chats.Count; i++)
        {
            _chats.Writes(chats[i], At(10, i), $"I'll do item {i}");
        }

        await ReadAtAsync(_h, At(10, 30));
        Assert.Equal(10, _chats.ChatReads.Count);
        var waiting = chats.Where(c => !_chats.ChatReads.Any(r => r.ChatUri == FakeChats.ChatUri(c))).ToList();
        Assert.Equal(2, waiting.Count);
        var oldestWaiting = waiting.Min(c => At(10, chats.IndexOf(c)));

        await ReadAtAsync(_h, At(11, 0));

        Assert.Equal(oldestWaiting.AddMinutes(-1), _chats.Searches.Last(s => s.Offset == 0).After);
        Assert.Equal(waiting.Select(FakeChats.ChatUri).Order(StringComparer.Ordinal), _chats.ChatReads.Skip(10).Select(r => r.ChatUri).Order(StringComparer.Ordinal));
        Assert.Equal(12, ChatRequests(_h).Count);

        await ReadAtAsync(_h, At(11, 30));
        Assert.Equal(At(10, 59), _chats.Searches.Last(s => s.Offset == 0).After);
        Assert.Equal(12, _chats.ChatReads.Count);
    }

    // The 10 chats read are those whose newest new message is the most recent. The chat written in
    // first, at 10:00, wrote again last, at 10:25: it is read at once, while the two chats whose newest new message is older
    // than every other chat's wait for the next read (added with the implementation).
    [Fact]
    public async Task The_ten_chats_read_are_those_whose_newest_new_message_is_the_most_recent_and_the_others_are_read_at_the_next_read()
    {
        await ReadAtAsync(_h, At(9, 30));
        var early = FakeChats.Group("e0000000000000000000000000000000");
        var latest = FakeChats.Group("f0000000000000000000000000000000");
        var middle = Enumerable.Range(0, 10).Select(i => FakeChats.Group($"b{i:x2}00000000000000000000000000000")).ToList();
        _chats.Writes(latest, At(10, 0), "I'll draft the agenda");
        _chats.Writes(early, At(10, 5), "I'll check the export");
        for (var i = 0; i < middle.Count; i++)
        {
            _chats.Writes(middle[i], At(10, 10 + i), $"I'll do item {i}");
        }

        _chats.Writes(latest, At(10, 25), "And I'll send it round");

        await ReadAtAsync(_h, At(10, 30));

        Assert.Equal(
            [.. middle.Skip(1).Append(latest).Select(FakeChats.ChatUri).Order(StringComparer.Ordinal)],
            _chats.ChatReads.Select(r => r.ChatUri).Order(StringComparer.Ordinal));

        await ReadAtAsync(_h, At(11, 0));

        Assert.Equal(
            [.. new[] { early, middle[0] }.Select(FakeChats.ChatUri).Order(StringComparer.Ordinal)],
            _chats.ChatReads.Skip(10).Select(r => r.ChatUri).Order(StringComparer.Ordinal));
    }

    // The address is held in memory for the daemon's run; a daemon merely stopped resumes from its
    // watermarks.
    [Fact]
    public async Task After_a_restart_the_user_is_asked_for_again_and_the_read_resumes_from_where_it_was()
    {
        await ReadAtAsync(_h, At(9, 30));
        _chats.Writes(Elena, At(10, 0), "I'll send the numbers");

        _h.Restart();
        await ReadAtAsync(_h, At(10, 30));

        Assert.Equal(2, _chats.MeReads);
        Assert.Equal((Mail, At(9, 29), 0), _chats.Searches.Where(s => s.Offset == 0).ElementAt(1));
        Assert.Equal([Uri(Elena, At(10, 0))], Assert.Single(_chats.ChatReads).MessageUris);
    }

    // Switched back on after 0, the chats start from now, as the sessions do.
    [Fact]
    public async Task Switched_off_and_on_again_the_chats_start_from_now_and_what_was_written_meanwhile_is_never_read()
    {
        await ReadAtAsync(_h, At(9, 30));
        _h.Chats = null;
        _h.SwitchedOff = [Feed];
        _h.Restart();
        _h.Time.SetUtcNow(At(9, 45));
        await _h.App.RunPollAsync(Ct);
        _chats.Writes(Elena, At(10, 0), "I'll send the numbers");

        _h.Chats = _chats;
        _h.SwitchedOff = [];
        _h.Restart();
        await ReadAtAsync(_h, At(10, 30));
        await ReadAtAsync(_h, At(11, 0));

        Assert.Equal([(Mail, At(9, 29), 0), (Mail, At(10, 29), 0), (Mail, At(10, 29), 0)], _chats.Searches);
        Assert.Empty(_chats.ChatReads);
        Assert.Empty(ChatRequests(_h));
    }

    // The operation read_chats, the get_me call included, serving no excerpt.
    [Fact]
    public async Task Every_call_of_a_read_is_recorded_as_read_chats_serving_no_excerpt()
    {
        await ReadAtAsync(_h, At(9, 30));
        Exchange();
        await ReadAtAsync(_h, At(10, 30));

        using var store = _h.Store.ForOwner(_h.Owner);
        using var tx = store.Begin();
        var calls = tx.ProviderCalls.Of(LlmOperation.ReadChats);
        Assert.Equal(_chats.Calls, calls.Count);
        Assert.All(calls, c => Assert.Equal(FakeChats.Call, c.Call));
        Assert.All(calls, c => Assert.Null(c.Excerpt));
    }

    // The chats and the poll run side by side. An excerpt a chat read wrote is pending until
    // analysed; a poll that runs while the read goes on to the next chats analyses it, and the read must not analyse it a
    // second time once that poll has released it: the model would be paid twice, and a malformed second answer would
    // overwrite the first.
    [Fact]
    public async Task An_excerpt_a_poll_analysed_while_the_chat_read_went_on_is_not_analysed_again_by_that_read()
    {
        await ReadAtAsync(_h, At(9, 30));
        _chats.Writes(Elena, At(10, 0), "I'll send the numbers");
        _chats.Writes(Billing, At(10, 1), "I'll update the runbook");
        var reads = 0;
        _chats.WhileReading = async _ =>
        {
            // The second chat's read: the first chat's excerpt is written and pending, and the poll analyses it.
            if (++reads == 2)
            {
                await _h.App.RunPollAsync(Ct);
            }
        };

        await ReadAtAsync(_h, At(10, 30));

        Assert.Equal(2, reads);
        Assert.Equal(2, ChatRequests(_h).Count);
        Assert.Equal(2, ChatRequests(_h).Select(r => r.Text).Distinct(StringComparer.Ordinal).Count());
    }
    // A line of the excerpt's own day is written with no date, so in a quiet chat the same
    // message at the same minute on two days writes the same text. They are different messages: each is analysed.
    [Fact]
    public async Task The_same_message_at_the_same_minute_on_two_days_of_a_quiet_chat_makes_two_excerpts_both_analysed()
    {
        await ReadAtAsync(_h, At(9, 30));
        _chats.Writes(Elena, At(10, 0), "I'll send the numbers");
        await ReadAtAsync(_h, At(10, 30));

        _chats.Writes(Elena, At(10, 0).AddDays(3), "I'll send the numbers");
        await ReadAtAsync(_h, At(10, 30).AddDays(3));

        var requests = ChatRequests(_h);
        Assert.Equal(2, requests.Count);
        Assert.Equal(requests[0].Text, requests[1].Text);
        Assert.Equal(2, (await _h.App.ListExcerptsAsync(Ct)).Count(e => e.Source == ChatKey(Elena)));
    }

    // Guard: the same new messages read again, as a replay does (the test puts the chat's watermark
    // and the chats' search start back where they were), write no second excerpt.
    [Fact]
    public async Task The_same_new_messages_read_again_as_a_replay_write_no_second_excerpt()
    {
        await ReadAtAsync(_h, At(9, 30));
        var started = Record(_h, Feed)!;
        _chats.Writes(Elena, At(10, 0), "I'll send the numbers");
        await ReadAtAsync(_h, At(10, 30));

        using (var store = _h.Store.ForOwner(_h.Owner))
        using (var tx = store.Begin())
        {
            tx.Sources.Save(started);
            tx.Sources.Save(tx.Sources.Get(ChatKey(Elena))! with { Watermark = null });
            tx.Commit();
        }

        await ReadAtAsync(_h, At(11, 0));

        Assert.Equal(2, _chats.ChatReads.Count);
        Assert.Equal([Uri(Elena, At(10, 0))], _chats.ChatReads[1].MessageUris);
        Assert.Single(ChatRequests(_h));
        Assert.Single(await _h.App.ListExcerptsAsync(Ct), e => e.Source == ChatKey(Elena));
    }

    // A message of the user sent before the chats' first read is never new, even
    // when the search finds it only later, with a later time: here in a chat the first read did not find, which
    // has no watermark. The message's id is its sending instant, which the search gives with it.
    [Fact]
    public async Task A_message_sent_before_the_first_read_and_found_later_in_a_chat_the_first_read_did_not_find_is_not_read()
    {
        var before = _chats.WritesUnsearched(Billing, At(9, 29, 50), "I'll update the runbook");
        await ReadAtAsync(_h, At(9, 30));
        _chats.Indexes(Billing, before, At(9, 45));

        await ReadAtAsync(_h, At(10, 0));

        Assert.Empty(_chats.ChatReads);
        Assert.Empty(ChatRequests(_h));
        Assert.Empty(await _h.App.ListExcerptsAsync(Ct));
    }

    // The same in a chat the first read found, whose watermark is below the late message.
    [Fact]
    public async Task A_message_sent_before_the_first_read_and_found_later_in_a_chat_the_first_read_found_is_not_read()
    {
        _chats.Writes(Elena, At(9, 29, 30), "I'll send the numbers");
        var before = _chats.WritesUnsearched(Elena, At(9, 29, 50), "And the retry spec");
        await ReadAtAsync(_h, At(9, 30));
        Assert.Equal(new Watermark(FakeChats.IdOf(At(9, 29, 30)).ToString(CultureInfo.InvariantCulture)), Record(_h, ChatKey(Elena))?.Watermark);
        _chats.Indexes(Elena, before, At(9, 50));

        await ReadAtAsync(_h, At(10, 0));

        Assert.Empty(_chats.ChatReads);
        Assert.Empty(ChatRequests(_h));
        Assert.Empty(await _h.App.ListExcerptsAsync(Ct));
    }

    // Guard: a message sent after the first read began and found late, with a later time, is read.
    [Fact]
    public async Task A_message_sent_after_the_first_read_began_and_found_late_is_read()
    {
        await ReadAtAsync(_h, At(9, 30));
        var late = _chats.WritesUnsearched(Elena, At(9, 30, 10), "I'll send the numbers");
        await ReadAtAsync(_h, At(10, 0));
        _chats.Indexes(Elena, late, At(10, 40));

        await ReadAtAsync(_h, At(11, 0));

        Assert.Equal([Uri(Elena, At(9, 30, 10))], Assert.Single(_chats.ChatReads).MessageUris);
        Assert.Equal("[10:30] Dario Conti (new): I'll send the numbers", Assert.Single(ChatRequests(_h)).Text);
    }

}
