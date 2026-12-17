using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Testing;
using static Loom.Core.Tests.Chats.ChatWorld;

namespace Loom.Core.Tests.Chats;

/// <summary>
/// Through the application: the chats' failures. A failed
/// <c>get_me</c> or search fails the read and nothing moves; a failed chat fails that chat alone; the <c>m365-chats</c>
/// record counts one failure per read that had any, its notice after 3 reads in a row, withdrawn by the first read without
/// one. The connector gone: while the calendar is read it is the calendar's record, and no chat read is made until the
/// calendar's probe sees it back; with no calendar, the chats' own record, one notice at once and a probe at each due read.
/// </summary>
public sealed class ChatFailureTests : IDisposable
{
    private readonly FakeChats _chats = new();
    private readonly CoreHarness _h;

    public ChatFailureTests()
    {
        _h = new CoreHarness(chats: _chats);
        _h.Extraction.AlwaysYields(Extracted.Nothing());
    }

    public void Dispose() => _h.Dispose();

    private static CancellationToken Ct => CoreHarness.Ct;

    private Task<IReadOnlyList<Decision>> DecisionsAsync() => _h.App.ListDecisionsAsync(Ct);

    [Fact]
    public async Task A_failed_get_me_fails_the_read_and_the_next_read_asks_it_again()
    {
        _chats.MeFailure = FakeChats.Unreachable;
        await ReadAtAsync(_h, At(9, 30));

        Assert.Empty(_chats.Searches);
        Assert.Equal(1, Record(_h, Feed)?.ConsecutiveFailures);
        Assert.Contains((await _h.App.GetStatusAsync(Ct)).FailingSources, s => s.Source == Feed);

        _chats.MeFailure = null;
        await ReadLaterAsync(_h);

        Assert.Equal(2, _chats.MeReads);
        Assert.Single(_chats.Searches);
        Assert.Equal(0, Record(_h, Feed)?.ConsecutiveFailures);
    }

    [Fact]
    public async Task A_failed_search_fails_the_read_nothing_moves_and_the_next_read_repeats_it_from_the_same_start()
    {
        await ReadAtAsync(_h, At(9, 30));
        _chats.Writes(Elena, At(10, 0), "I'll send the numbers");
        _chats.SearchFailure = FakeChats.Unreachable;

        await ReadAtAsync(_h, At(10, 30));
        Assert.Empty(_chats.ChatReads);
        Assert.Null(Record(_h, ChatKey(Elena)));

        _chats.SearchFailure = null;
        await ReadAtAsync(_h, At(11, 0));

        Assert.Equal(At(9, 29), _chats.Searches[1].After);
        Assert.Equal(At(9, 29), _chats.Searches.Last(s => s.Offset == 0).After);
        Assert.Equal([Uri(Elena, At(10, 0))], Assert.Single(_chats.ChatReads).MessageUris);
        Assert.Single(ChatRequests(_h));
    }

    [Fact]
    public async Task A_failed_chat_fails_that_chat_alone_its_watermark_stays_and_the_next_read_asks_it_again()
    {
        await ReadAtAsync(_h, At(9, 30));
        _chats.Writes(Elena, At(10, 0), "I'll send the numbers");
        _chats.Writes(Billing, At(10, 1), "I'll update the runbook");
        _chats.FailingChats.Add(Elena);

        await ReadAtAsync(_h, At(10, 30));

        Assert.Equal([SourceKind.Chat], ChatRequests(_h).Select(r => r.SourceKind));
        Assert.Contains("I'll update the runbook", ChatRequests(_h)[0].Text, StringComparison.Ordinal);
        Assert.Null(Record(_h, ChatKey(Elena))?.Watermark);
        Assert.Equal(1, Record(_h, Feed)?.ConsecutiveFailures);

        _chats.FailingChats.Clear();
        await ReadAtAsync(_h, At(11, 0));

        Assert.Equal(FakeChats.ChatUri(Elena), _chats.ChatReads[^1].ChatUri);
        Assert.Equal([Uri(Elena, At(10, 0))], _chats.ChatReads[^1].MessageUris);
        Assert.Equal(3, _chats.ChatReads.Count);
        Assert.Equal(2, ChatRequests(_h).Count);
        Assert.Equal(0, Record(_h, Feed)?.ConsecutiveFailures);
    }

    // The notice counts reads, not chats: three chats failing in one read are one failure.
    [Fact]
    public async Task The_notice_comes_after_three_reads_in_a_row_with_a_failure_not_three_chats_and_the_next_read_without_one_withdraws_it()
    {
        await ReadAtAsync(_h, At(9, 30));
        string[] failing = [Elena, Billing, ExportSync];
        foreach (var chat in failing)
        {
            _chats.Writes(chat, At(10, Array.IndexOf(failing, chat)), "I'll do it");
            _chats.FailingChats.Add(chat);
        }

        await ReadAtAsync(_h, At(10, 30));
        await ReadLaterAsync(_h);
        Assert.Empty(await DecisionsAsync());
        await ReadLaterAsync(_h);

        var notice = Assert.Single(await DecisionsAsync());
        Assert.Equal((DecisionKind.SourceUnreachable, Feed), (notice.Kind, notice.Source));

        _chats.FailingChats.Clear();
        await ReadLaterAsync(_h);

        Assert.Empty(await DecisionsAsync());
        Assert.Equal(3, ChatRequests(_h).Count);
    }

    // While the calendar is read, "not available" is the calendar's, and no chat read is made until its probe
    // sees the connector back.
    [Fact]
    public async Task While_the_calendar_finds_the_connector_gone_no_chat_read_is_made_until_its_probe_sees_it_back()
    {
        var calendar = new FakeCalendar();
        using var h = new CoreHarness(calendar: calendar, chats: _chats);
        h.Extraction.AlwaysYields(Extracted.Nothing());
        calendar.Holding(FakeCalendar.Event("Billing retro", At(16, 0), TimeSpan.FromHours(1)));
        h.Time.SetUtcNow(At(9, 30));
        await h.App.ReadCalendarAsync(Ct);
        await ReadAtAsync(h, At(9, 30));
        calendar.ThenRead(FakeCalendar.NotAvailable);
        h.Time.SetUtcNow(At(10, 0));
        await h.App.ReadCalendarAsync(Ct);
        _chats.Writes(Elena, At(10, 5), "I'll send the numbers");
        var calls = _chats.Calls;

        await ReadAtAsync(h, At(10, 30));

        Assert.Equal((calls, 0), (_chats.Calls, _chats.Probes));
        Assert.DoesNotContain(await h.App.ListDecisionsAsync(Ct), d => d.Source == Feed);

        await h.App.ReadCalendarAsync(Ct);
        await ReadAtAsync(h, At(11, 0));

        Assert.Equal([Uri(Elena, At(10, 5))], Assert.Single(_chats.ChatReads).MessageUris);
    }

    // A chats call stopped because the connector offered a write tool is the connector gone
    // too, on the calendar's record with its own kind.
    [Theory]
    [InlineData(SourceFailureKind.NotAvailable)]
    [InlineData(SourceFailureKind.NotReadOnly)]
    public async Task While_the_calendar_is_read_the_chats_finding_the_connector_gone_say_so_on_the_calendars_record(SourceFailureKind kind)
    {
        var calendar = new FakeCalendar();
        using var h = new CoreHarness(calendar: calendar, chats: _chats);
        calendar.Holding(FakeCalendar.Event("Billing retro", At(16, 0), TimeSpan.FromHours(1)));
        h.Time.SetUtcNow(At(9, 30));
        await h.App.ReadCalendarAsync(Ct);
        if (kind == SourceFailureKind.NotAvailable)
        {
            _chats.NotAvailable = true;
        }
        else
        {
            _chats.MeFailure = FakeChats.NotReadOnly;
        }

        await ReadAtAsync(h, At(9, 30));

        var notice = Assert.Single(await h.App.ListDecisionsAsync(Ct));
        Assert.Equal((DecisionKind.SourceUnreachable, calendar.Name), (notice.Kind, notice.Source));
        Assert.Equal(kind, Record(h, calendar.Name)?.Failure?.Kind);
        Assert.Null(Record(h, Feed)?.Failure);
    }

    // With no calendar, the chats' own record says "not available", once, and each due read probes.
    [Fact]
    public async Task With_no_calendar_the_connector_gone_is_one_notice_at_once_on_the_chats_each_due_read_probes_and_the_answer_withdraws_it()
    {
        _chats.NotAvailable = true;
        await ReadAtAsync(_h, At(9, 30));

        var notice = Assert.Single(await DecisionsAsync());
        Assert.Equal((DecisionKind.SourceUnreachable, Feed), (notice.Kind, notice.Source));
        Assert.Equal(SourceFailureKind.NotAvailable, Record(_h, Feed)?.Failure?.Kind);
        var calls = _chats.Calls;

        await ReadLaterAsync(_h);
        Assert.Equal((calls, 1), (_chats.Calls, _chats.Probes));
        Assert.Single(await DecisionsAsync());

        _chats.NotAvailable = false;
        await ReadLaterAsync(_h);

        Assert.Equal(2, _chats.Probes);
        Assert.Contains(_chats.Searches, s => s.After == At(10, 29));
        Assert.Empty(await DecisionsAsync());
    }
}
