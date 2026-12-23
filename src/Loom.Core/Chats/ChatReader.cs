using System.Globalization;
using Loom.Core.Application;
using Loom.Core.Calendar;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Storage;

namespace Loom.Core.Chats;

/// <summary>Reads the user's Teams chats, when there is a source for them, and records their calls, watermarks and excerpts.</summary>
internal sealed class ChatReader(
    IChatSource? chatSource,
    ICalendarSource? calendarSource,
    IOwnerStore store,
    TimeProvider time,
    LoomSettings settings,
    OneAtATimeSection oneAtATime,
    SourceFailures sourceFailures,
    CalendarReadState calendarReadState,
    ProviderCallRecorder callRecorder)
{
    // The user as the chats' connector knows them, asked once per daemon run and never stored.
    private ChatUser? _chatUser;

    internal async Task<(IReadOnlyList<Excerpt> Written, DateTimeOffset StartedAt, ChatsRead Read)?> ReadAsync(CancellationToken cancellationToken)
    {
        if (chatSource is not { } chats)
        {
            return null;
        }

        var startedAt = time.GetUtcNow();
        var (calendarGone, ownGone, start, baselinedAt, watermarks) = await oneAtATime.RunAsync(() =>
        {
            using var tx = store.Begin();
            var record = tx.Sources.Get(chats.Name);
            var kept = tx.Sources.List()
                .Where(r => r.Feed == chats.Name && r.Source != chats.Name && ChatReading.LastOf(r.Watermark) is not null)
                .ToDictionary(r => ChatReading.ChatIdOf(r.Source), r => ChatReading.LastOf(r.Watermark)!.Value, StringComparer.Ordinal);
            return (
                calendarSource is { } calendar && SourceFailures.ConnectorGone(tx, calendar.Name),
                calendarSource is null && record?.Failure is { } own && own.Kind.IsConnectorGone(),
                record is { SwitchedOffAt: null } ? ChatReading.StartOf(record.Watermark) : null,
                record?.BaselinedAt,
                (IReadOnlyDictionary<string, long>)kept);
        }, cancellationToken);

        // The calendar's probe brings the connector back; with no calendar, the chats probe it themselves, and a probe
        // that answers is followed by the read at once.
        if (calendarGone)
        {
            return null;
        }

        if (ownGone && await chats.ProbeAsync(cancellationToken) is { } stillGone)
        {
            await oneAtATime.RunAsync(() => CommitChatsFailed(chats, stillGone with { Kind = SourceFailureKind.NotAvailable }, []), CancellationToken.None);
            return null;
        }

        List<ProviderCall> calls = [];
        if (_chatUser is null)
        {
            var me = await chats.GetMeAsync(cancellationToken);
            calls.AddRange(me.Calls);
            if (me.User is not { } user)
            {
                await oneAtATime.RunAsync(() => CommitChatsFailed(chats, me.Failure!, calls), CancellationToken.None);
                return null;
            }

            _chatUser = user;
        }

        // Every page until one answers nothing: neither the tool's "more results" nor a short page marks the end.
        var after = (start ?? startedAt) - ChatReading.SearchMargin;
        List<ChatHit> hits = [];
        var channelHits = 0;
        for (var offset = 0; ; offset += ChatSearchPage.PageSize)
        {
            var page = await chats.SearchAsync(_chatUser.Mail, after, offset, cancellationToken);
            calls.AddRange(page.Calls);
            if (page.Failure is { } failed)
            {
                await oneAtATime.RunAsync(() => CommitChatsFailed(chats, failed, calls), CancellationToken.None);
                return null;
            }

            if (page.Hits.Count == 0 && page.ChannelHits == 0)
            {
                break;
            }

            hits.AddRange(page.Hits);
            channelHits += page.ChannelHits;
        }

        if (start is null)
        {
            await oneAtATime.RunAsync(() => CommitChatsStarted(chats, hits, startedAt, calls), CancellationToken.None);
            return ([], startedAt, new ChatsRead(0, 0, 0, channelHits));
        }

        var news = ChatReading.News(hits, watermarks, baselinedAt);
        await oneAtATime.RunAsync(() => callRecorder.RecordCalls(LlmOperation.ReadChats, calls), CancellationToken.None);

        List<ChatNews> failedChats = [];
        List<Excerpt> written = [];
        SourceFailure? failure = null;
        var read = 0;
        foreach (var chat in news.Take(ChatReading.ChatsPerRead))
        {
            var answer = await chats.ReadChatAsync(chat.ChatUri, [.. chat.Hits.Select(h => h.MessageUri)], cancellationToken);
            var excerpt = await oneAtATime.RunAsync(() => CommitChat(chats, _chatUser, chat, answer), CancellationToken.None);
            read++;
            if (answer.Failure is { } chatFailure)
            {
                failedChats.Add(chat);
                failure ??= chatFailure;

                // The connector gone stops the read: the chats left are read again, as the ones waiting are.
                if (chatFailure.Kind.IsConnectorGone())
                {
                    failure = chatFailure;
                    break;
                }
            }
            else if (excerpt is not null)
            {
                written.Add(excerpt);
            }
        }

        var waiting = news.Skip(read).ToList();
        await oneAtATime.RunAsync(() => CommitChatsRead(chats, startedAt, [.. waiting, .. failedChats], failure), CancellationToken.None);

        return (written, startedAt, new ChatsRead(read - failedChats.Count, waiting.Count, failedChats.Count, channelHits));
    }

    // A read that failed before any chat was read: its calls recorded, nothing moved, the failure counted.
    private bool CommitChatsFailed(IChatSource chats, SourceFailure failure, IReadOnlyList<ProviderCall> calls)
    {
        using var tx = store.Begin();
        var now = time.GetUtcNow();
        AddChatCalls(tx, calls, now);
        ChatsFailed(tx, chats, failure, now);
        tx.Commit();
        return true;
    }

    // The connector gone is an answer, not a hiccup, so it raises its notice at once: on the calendar's record
    // while the calendar is read, whose probe then brings the chats back, else on the chats' own. Any other
    // failure counts on the chats' record, its notice after three reads in a row.
    private void ChatsFailed(IStoreTransaction tx, IChatSource chats, SourceFailure failure, DateTimeOffset now)
    {
        if (!failure.Kind.IsConnectorGone())
        {
            sourceFailures.RecordFailure(tx, chats.Name, chats.Name, failure, now);
        }
        else if (calendarSource is { } calendar)
        {
            calendarReadState.ConnectorFoundGone(tx, calendar, failure, now);
        }
        else
        {
            sourceFailures.RecordFailure(tx, chats.Name, chats.Name, failure, now, noticeAfter: 1);
        }
    }

    // The first read, and the first after a switch-off: every chat found starts at its newest message,
    // none is read, and the chats' search starts from this read.
    private bool CommitChatsStarted(IChatSource chats, IReadOnlyList<ChatHit> hits, DateTimeOffset startedAt, IReadOnlyList<ProviderCall> calls)
    {
        using var tx = store.Begin();
        var now = time.GetUtcNow();
        AddChatCalls(tx, calls, now);
        foreach (var chat in hits.GroupBy(h => h.ChatId, StringComparer.Ordinal))
        {
            var key = ChatReading.Key(chat.Key);
            var before = tx.Sources.Get(key) ?? new SourceRecord(key, chats.Name, null, null, 0, null);
            var newest = chat.Max(h => h.Id);
            if (!(ChatReading.LastOf(before.Watermark) >= newest))
            {
                tx.Sources.Save(before with { Watermark = ChatReading.Last(newest) });
            }
        }

        var record = tx.Sources.Get(chats.Name) ?? new SourceRecord(chats.Name, chats.Name, null, null, 0, null);
        // The start of this reading of the chats: a message of the user sent before it is never new.
        SourceFailures.Recovered(tx, record with { Watermark = ChatReading.Start(startedAt), BaselinedAt = startedAt, SwitchedOffAt = null }, now);
        tx.Commit();
        return true;
    }

    // One chat call's answer: its call recorded; read, the chat's excerpt written from its listing and its
    // new messages, unless the same excerpt is already held, and its watermark moved to the user's last message in it. A chat
    // whose call failed keeps its watermark, and nothing else changes. Returns the excerpt written, if any.
    private Excerpt? CommitChat(IChatSource chats, ChatUser user, ChatNews chat, ChatRead answer)
    {
        using var tx = store.Begin();
        var now = time.GetUtcNow();
        AddChatCalls(tx, answer.Calls, now);
        if (answer.Failure is not null)
        {
            tx.Commit();
            return null;
        }

        var key = ChatReading.Key(chat.ChatId);
        var before = tx.Sources.Get(key) ?? new SourceRecord(key, chats.Name, null, null, 0, null);
        Excerpt? written = null;

        // The user's messages the search has not found yet are new too, as their preview.
        var news = chat.Hits.Select(h => h.Id)
            .Concat(ChatReading.Unsearched(
                answer.Listing, writer => IsChatUser(writer, user), ChatReading.LastOf(before.Watermark), tx.Sources.Get(chats.Name)?.BaselinedAt))
            .ToHashSet();
        var lines = ChatReading.Lines(answer.Listing, answer.Messages, news, settings.InUserZone);
        if (lines.Count > 0)
        {
            var text = ChatInput.Write(lines);
            // Same words at the same time of day can be different messages.
            var ids = string.Join(',', news.Order().Select(id => id.ToString(CultureInfo.InvariantCulture)));
            var hash = ExcerptText.ContentHash(ids + "\n" + text);
            if (tx.Excerpts.Find(key, hash) is null)
            {
                var name = ChatReading.Name(chat.ChatId, answer.Listing, writer => IsChatUser(writer, user), tx.Calendar.Last());
                written = new Excerpt(
                    ExcerptId.New(), key, SourceKind.Chat, lines.Last(l => l.New).Time, name, text, hash, ExcerptStatus.Pending, null, now, null);
                tx.Excerpts.Insert(written);
            }
        }

        tx.Sources.Save(before with { Watermark = ChatReading.Last(news.Max()) });
        tx.Commit();
        return written;
    }

    // The end of a read: the chats' search starts next from the oldest new message of a chat left waiting by
    // the cap or whose call failed, so that none is lost, else from this read; one failure counted for the read whatever
    // the number of chats that failed, and a read with none ends the failures and withdraws their notice.
    private bool CommitChatsRead(IChatSource chats, DateTimeOffset startedAt, IReadOnlyList<ChatNews> left, SourceFailure? failure)
    {
        using var tx = store.Begin();
        var now = time.GetUtcNow();
        var start = left.Count > 0 ? left.Min(c => c.Oldest) : startedAt;
        var record = (tx.Sources.Get(chats.Name) ?? new SourceRecord(chats.Name, chats.Name, null, null, 0, null)) with { Watermark = ChatReading.Start(start) };
        tx.Sources.Save(record);
        if (failure is not null)
        {
            ChatsFailed(tx, chats, failure, now);
        }
        else
        {
            SourceFailures.Recovered(tx, record, now);
        }

        tx.Commit();
        return true;
    }

    // Every call of a chat read, with no excerpt.
    private static void AddChatCalls(IStoreTransaction tx, IEnumerable<ProviderCall> calls, DateTimeOffset now)
    {
        foreach (var call in calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(null, now, LlmOperation.ReadChats, call));
        }
    }

    // A writer of a chat's listing who is the user: by the name the connector gives the user, or the name loom knows, each
    // given name first, since Teams writes "Surname, Name".
    private bool IsChatUser(string writer, ChatUser user) =>
        string.Equals(ChatReading.Person(writer), ChatReading.Person(user.DisplayName), StringComparison.OrdinalIgnoreCase)
        || string.Equals(ChatReading.Person(writer), ChatReading.Person(settings.UserName), StringComparison.OrdinalIgnoreCase);
}
