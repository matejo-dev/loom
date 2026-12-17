using System.Globalization;
using Loom.Core.Calendar;
using Loom.Core.Extraction;
using Loom.Core.Intake;

namespace Loom.Core.Chats;

/// <summary>
/// The core's rules for one read of the chats: which chats hold new messages of the user
/// and which of them are read now, the watermarks of the chats and of the search, the excerpt's lines and the chat's name.
/// No I/O: <see cref="Application.LoomApp.ReadChatsAsync"/> asks the adapter and the store.
/// </summary>
internal static class ChatReading
{
    /// <summary>How many chats one read reads at most; the others wait for the next read.</summary>
    public const int ChatsPerRead = 10;

    /// <summary>How many messages of the listing before the first new one are context, at most.</summary>
    public const int ContextMessages = 10;

    /// <summary>How long before the first new message the listing's messages are context.</summary>
    public static readonly TimeSpan ContextWindow = TimeSpan.FromHours(2);

    /// <summary>How much earlier than its start the search asks: the search's times are rounded and up to 2 seconds off.</summary>
    public static readonly TimeSpan SearchMargin = TimeSpan.FromMinutes(1);

    private const string ChatKeyPrefix = "m365-chat:";

    /// <summary>The record of one chat, <c>m365-chat:&lt;chat id&gt;</c>, under the chats' own record.</summary>
    public static SourceKey Key(string chatId) => new(ChatKeyPrefix + chatId);

    /// <summary>The chat id of a chat's record key.</summary>
    public static string ChatIdOf(SourceKey key) =>
        key.Value.StartsWith(ChatKeyPrefix, StringComparison.Ordinal) ? key.Value[ChatKeyPrefix.Length..] : key.Value;

    /// <summary>
    /// The text of the suggestion a chat's step becomes: its description, then, when it has a date, that date as
    /// <c>, on 5 November 2026</c>, a form the capture box reads back (<see cref="Capturing.Capture.Read"/>) so that "Remind
    /// me" saves what the user saw. A condition is not carried.
    /// </summary>
    /// <remarks>
    /// The full date with its year, never a weekday, which the box reads as the next such day. A description that already
    /// names a day or a time is read by the box first; the extraction keeps dates out of descriptions, so this is left as is.
    /// </remarks>
    public static string SuggestionText(ExtractedStep step) =>
        step.DueDate is { } date
            ? $"{step.Description}, on {date.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)}"
            : step.Description;

    /// <summary>A chat's kind, told by its id: one-to-one <c>…@unq.gbl.spaces</c>, a meeting's <c>19:meeting_…</c>, else a group.</summary>
    public static ChatKind KindOf(string chatId) =>
        chatId.EndsWith("@unq.gbl.spaces", StringComparison.OrdinalIgnoreCase) ? ChatKind.OneOnOne
        : chatId.StartsWith("19:meeting_", StringComparison.OrdinalIgnoreCase) ? ChatKind.Meeting
        : ChatKind.Group;

    /// <summary>The search's start as the chats' record keeps it: the instant, round-trip, in UTC.</summary>
    public static Watermark Start(DateTimeOffset at) => new(at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));

    /// <summary>The search's start a record keeps; null when it keeps none, or one loom cannot read (read as a first read).</summary>
    public static DateTimeOffset? StartOf(Watermark? watermark) =>
        watermark is { } kept && DateTimeOffset.TryParse(kept.Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at
            : null;

    /// <summary>A chat's watermark: the id of the user's last message read in it.</summary>
    public static Watermark Last(long id) => new(id.ToString(CultureInfo.InvariantCulture));

    /// <summary>The id a chat's watermark holds; null when none.</summary>
    public static long? LastOf(Watermark? watermark) =>
        watermark is { } kept && long.TryParse(kept.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>
    /// The chats holding new messages of the user: each hit above its chat's watermark and sent since the chats were first
    /// read, once, grouped by chat; the chat whose newest new message is the most recent first.
    /// </summary>
    /// <param name="hits">The hits of every page of the search.</param>
    /// <param name="watermarks">Each chat's watermark, by chat id.</param>
    /// <param name="since">When the chats were first read, or read again after a switch-off, if known.</param>
    public static List<ChatNews> News(IEnumerable<ChatHit> hits, IReadOnlyDictionary<string, long> watermarks, DateTimeOffset? since)
    {
        // The id is the sending instant in milliseconds; the search time can be hours later.
        var firstId = since is { } at
            ? at.ToUnixTimeMilliseconds() + (at.UtcTicks % TimeSpan.TicksPerMillisecond == 0 ? 0 : 1)
            : long.MinValue;
        return
        [
            .. hits
                .Where(h => h.Id >= firstId && (!watermarks.TryGetValue(h.ChatId, out var last) || h.Id > last))
                .DistinctBy(h => h.MessageUri, StringComparer.Ordinal)
                .GroupBy(h => h.ChatId, StringComparer.Ordinal)
                .Select(g => new ChatNews(g.Key, g.First().ChatUri, [.. g.OrderBy(h => h.Id)]))
                .OrderByDescending(c => c.Newest)
                .ThenBy(c => c.ChatId, StringComparer.Ordinal),
        ];
    }

    /// <summary>
    /// The user's messages of a chat's listing that are new although the search did not answer them (as the
    /// connector behaves): the search can find a message hours after it was sent, once the user wrote again
    /// in the chat and its watermark moved past it. New are those above the chat's watermark and sent since the chats are
    /// read; with neither known, none.
    /// </summary>
    /// <param name="listing">The chat's listing.</param>
    /// <param name="isUser">Whether a writer's name is the user's.</param>
    /// <param name="watermark">The chat's watermark before this read, if any.</param>
    /// <param name="since">When the chats were first read, or read again after a switch-off, if known.</param>
    public static IEnumerable<long> Unsearched(IReadOnlyList<ChatMessage> listing, Func<string, bool> isUser, long? watermark, DateTimeOffset? since) =>
        watermark is null && since is null
            ? []
            : listing
                .Where(m => m.Kind == ChatMessageKind.Message && isUser(m.Writer))
                .Where(m => (watermark is not { } last || m.Id > last) && (since is not { } from || m.SentAt >= from))
                .Select(m => m.Id);

    /// <summary>
    /// The lines of a chat's excerpt, in time order: the user's new messages whole, marked new; as context, the
    /// listing's messages of the two hours before the first new one, at most ten, and every listing message between the
    /// first and the last new one; nothing after the last. Deleted messages and system events are left out; a quoted reply
    /// carries what it quotes when the listing holds it. Empty when none of the new messages is left to read.
    /// </summary>
    /// <param name="listing">The chat's listing, previews.</param>
    /// <param name="messages">The new messages whole, as the chat call read them.</param>
    /// <param name="news">The ids of the user's new messages.</param>
    /// <param name="inUserZone">Puts an instant in the user's zone.</param>
    public static List<ChatLine> Lines(
        IReadOnlyList<ChatMessage> listing, IReadOnlyList<ChatMessage> messages, IReadOnlySet<long> news, Func<DateTimeOffset, DateTimeOffset> inUserZone)
    {
        // A new message whole, or its preview when the call gave it no whole; a new message deleted since is left out.
        List<ChatMessage> fresh =
        [
            .. news.Select(id => messages.FirstOrDefault(m => m.Id == id) ?? listing.FirstOrDefault(m => m.Id == id))
                .OfType<ChatMessage>()
                .Where(m => m.Kind == ChatMessageKind.Message),
        ];
        if (fresh.Count == 0)
        {
            return [];
        }

        var first = fresh.Min(m => m.SentAt);
        var last = fresh.Max(m => m.SentAt);
        var context = listing.Where(m => m.Kind == ChatMessageKind.Message && !news.Contains(m.Id)).OrderBy(m => m.SentAt).ThenBy(m => m.Id).ToList();
        var before = context.Where(m => m.SentAt < first && m.SentAt >= first - ContextWindow).TakeLast(ContextMessages);
        var between = context.Where(m => m.SentAt > first && m.SentAt < last);

        return
        [
            .. before.Concat(between).Select(m => (Message: m, New: false))
                .Concat(fresh.Select(m => (Message: m, New: true)))
                .OrderBy(l => l.Message.SentAt)
                .ThenBy(l => l.Message.Id)
                .Select(l => new ChatLine(
                    Person(l.Message.Writer), inUserZone(l.Message.SentAt), l.Message.Text, l.New, l.Message.Cut, Quote(l.Message, listing))),
        ];
    }

    /// <summary>
    /// The chat's name, the excerpt's context and the suggestion's source line: <c>Teams chat with A</c> for a
    /// one-to-one chat; <c>Teams group chat with A</c>, <c>… with A and B</c>, <c>… with A, B and n others</c> for a group, the
    /// listing's other writers in the order they first wrote; <c>Teams meeting chat "Subject"</c> when the calendar's last read
    /// holds an event whose join link carries the chat's thread, else <c>Teams meeting chat</c>.
    /// </summary>
    /// <param name="chatId">The chat's id.</param>
    /// <param name="listing">The chat's listing.</param>
    /// <param name="isUser">Whether a writer's name is the user's.</param>
    /// <param name="calendar">The calendar's last read, or null.</param>
    public static string Name(string chatId, IReadOnlyList<ChatMessage> listing, Func<string, bool> isUser, CalendarSnapshot? calendar)
    {
        var others = listing
            .Where(m => m.Kind == ChatMessageKind.Message && m.Writer.Length > 0 && !isUser(m.Writer))
            .OrderBy(m => m.SentAt)
            .Select(m => Person(m.Writer))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return KindOf(chatId) switch
        {
            ChatKind.OneOnOne => others.Count == 0 ? "Teams chat" : $"Teams chat with {others[0]}",
            ChatKind.Group => others.Count == 0 ? "Teams group chat" : $"Teams group chat with {People(others)}",
            _ => calendar?.Events.FirstOrDefault(e => string.Equals(e.ChatThread, chatId, StringComparison.Ordinal)) is { } meeting
                ? $"Teams meeting chat \"{meeting.Subject}\""
                : "Teams meeting chat",
        };
    }

    /// <summary>
    /// A writer's name given name first: Teams writes "Surname, Name", as the calendar does, and the
    /// calendar's rule turns it (<see cref="Meetings.GivenNameFirst"/>); any other form as it is.
    /// </summary>
    public static string Person(string writer) => Meetings.GivenNameFirst(writer);

    // At most two names, then how many more.
    private static string People(List<string> names) => names.Count switch
    {
        1 => names[0],
        2 => $"{names[0]} and {names[1]}",
        _ => string.Create(CultureInfo.InvariantCulture, $"{names[0]}, {names[1]} and {names.Count - 2} {(names.Count == 3 ? "other" : "others")}"),
    };

    private static ChatQuote? Quote(ChatMessage message, IReadOnlyList<ChatMessage> listing) =>
        message.Quotes is not { } quoted ? null
        : listing.FirstOrDefault(m => m.Id == quoted && m.Kind == ChatMessageKind.Message) is { } held ? new ChatQuote(Person(held.Writer), held.Text, held.Cut)
        : new ChatQuote(null, null);
}

/// <summary>A chat holding new messages of the user, as one read found it.</summary>
/// <param name="ChatId">The chat's id.</param>
/// <param name="ChatUri">The chat's listing.</param>
/// <param name="Hits">The user's new messages in it, oldest first.</param>
internal sealed record ChatNews(string ChatId, string ChatUri, IReadOnlyList<ChatHit> Hits)
{
    /// <summary>The id of the newest new message, by which the chats are read most recent first.</summary>
    public long Newest => Hits[^1].Id;

    /// <summary>When the oldest new message was sent, as the search says: the search's start while the chat waits.</summary>
    public DateTimeOffset Oldest => Hits.Min(h => h.SentAt);
}
