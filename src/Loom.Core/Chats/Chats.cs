using System.Globalization;
using System.Text;
using Loom.Core.Extraction;
using Loom.Core.Intake;

namespace Loom.Core.Chats;

/// <summary>
/// The user's Teams chats as an adapter reads them: who the user is, one page of
/// the user's own messages at a time, and one chat at a time with exactly the messages asked for. The adapter answers typed
/// data; the core picks the chats, cuts their context, writes the excerpt and moves the watermarks.
/// </summary>
public interface IChatSource
{
    /// <summary>
    /// The key of the chats' own source record, <c>m365-chats</c>, which holds their failures, their notice and the
    /// search's start; each chat's watermark is a record of its own under this feed.
    /// </summary>
    SourceKey Name { get; }

    /// <summary>The chats in plain words, "Teams chats", for their notice.</summary>
    string DisplayName { get; }

    /// <summary>
    /// Whether the connector could be read now, at the least cost: null, or the failure. Asked at each due read while the
    /// chats' own record says "not available" and no calendar is read.
    /// </summary>
    Task<SourceFailure?> ProbeAsync(CancellationToken cancellationToken);

    /// <summary>The user as the connector knows them (<c>get_me</c>), or why it could not be read.</summary>
    Task<ChatMe> GetMeAsync(CancellationToken cancellationToken);

    /// <summary>
    /// One page of the messages <paramref name="sender"/> sent after <paramref name="after"/> in every chat, newest first, from
    /// <paramref name="offset"/> (one <c>chat_message_search</c> call): an empty page, with no hit
    /// and no channel hit, is the end. Only chat messages are returned; a channel's are counted.
    /// </summary>
    Task<ChatSearchPage> SearchAsync(string sender, DateTimeOffset after, int offset, CancellationToken cancellationToken);

    /// <summary>
    /// The chat's listing and the messages of <paramref name="messageUris"/> whole (one call reading exactly those resources), or why it could not be read.
    /// </summary>
    Task<ChatRead> ReadChatAsync(string chatUri, IReadOnlyList<string> messageUris, CancellationToken cancellationToken);
}

/// <summary>The user as <c>get_me</c> answers.</summary>
/// <param name="Id">The user's directory id, one of the two ids of a one-to-one chat's id.</param>
/// <param name="DisplayName">The user's name in the directory.</param>
/// <param name="Mail">The address the search's <c>sender</c> takes.</param>
public sealed record ChatUser(string Id, string DisplayName, string Mail);

/// <summary>What <c>get_me</c> answered.</summary>
/// <param name="User">The user; null when the call failed.</param>
/// <param name="Failure">Why it failed; null when it did not.</param>
/// <param name="Calls">The provider calls it cost, recorded as <see cref="LlmOperation.ReadChats"/>.</param>
public sealed record ChatMe(ChatUser? User, SourceFailure? Failure, IReadOnlyList<ProviderCall> Calls)
{
    public static ChatMe Ok(ChatUser user, params ProviderCall[] calls) => new(user, null, calls);

    public static ChatMe Failed(SourceFailureKind kind, string detail, params ProviderCall[] calls) =>
        new(null, new SourceFailure(kind, detail), calls);
}

/// <summary>One message of the user the search found in a chat.</summary>
/// <param name="ChatId">The chat's id: <c>19:…@unq.gbl.spaces</c> one-to-one, <c>19:meeting_…@thread.v2</c> a meeting's, else a group.</param>
/// <param name="ChatUri">The chat's listing, <c>teams:///chats/&lt;chat&gt;/messages</c>.</param>
/// <param name="MessageUri">The message's own resource.</param>
/// <param name="Id">The message's id: its sending instant in milliseconds since 1970, exact where the search's time is not.</param>
/// <param name="SentAt">When it was sent, as the search gives it: to the second, up to 2 seconds off.</param>
public sealed record ChatHit(string ChatId, string ChatUri, string MessageUri, long Id, DateTimeOffset SentAt);

/// <summary>One page of the search.</summary>
/// <param name="Hits">The chat messages of the page, in the search's order.</param>
/// <param name="ChannelHits">How many hits were channel posts, skipped.</param>
/// <param name="Failure">Why the page could not be read; null when it could.</param>
/// <param name="Calls">The provider calls it cost.</param>
public sealed record ChatSearchPage(IReadOnlyList<ChatHit> Hits, int ChannelHits, SourceFailure? Failure, IReadOnlyList<ProviderCall> Calls)
{
    /// <summary>How many hits a page holds at most: the search asks this <c>limit</c>, and the next page starts this much further.</summary>
    public const int PageSize = 25;

    public static ChatSearchPage Ok(IReadOnlyList<ChatHit> hits, int channelHits = 0, params ProviderCall[] calls) => new(hits, channelHits, null, calls);

    public static ChatSearchPage Failed(SourceFailureKind kind, string detail, params ProviderCall[] calls) =>
        new([], 0, new SourceFailure(kind, detail), calls);
}

/// <summary>
/// What one read of the chats did, for the daemon's log line: the chats read, those left
/// waiting by the cap of 10, those whose call failed, and the hits skipped because they are channel posts.
/// </summary>
public sealed record ChatsRead(int Read, int Waiting, int Failed, int ChannelHitsSkipped);

/// <summary>What a message of a chat is.</summary>
public enum ChatMessageKind
{
    Message,

    /// <summary>A system event: a call started or ended, a rename, members added or removed.</summary>
    Event,

    Deleted,
}

/// <summary>One message as the adapter gives it, its HTML made text.</summary>
/// <param name="Id">Its id, its sending instant in milliseconds.</param>
/// <param name="Writer">Who wrote it, by name.</param>
/// <param name="SentAt">When it was sent, to the millisecond.</param>
/// <param name="Text">
/// Its text: mentions as names, emoji as their <c>alt</c>, an image as <c>[image]</c>, a file as <c>[file: &lt;name&gt;]</c>, the
/// quoted message left out; a listing's preview cut by the service without its <c>...</c>.
/// </param>
/// <param name="Kind">A message, a system event or a deleted message.</param>
/// <param name="Cut">A listing's preview the service cut (it ended in <c>...</c>).</param>
/// <param name="Quotes">The id of the message it quotes, for a quoted reply; else null.</param>
public sealed record ChatMessage(
    long Id,
    string Writer,
    DateTimeOffset SentAt,
    string Text,
    ChatMessageKind Kind = ChatMessageKind.Message,
    bool Cut = false,
    long? Quotes = null);

/// <summary>What one chat call answered.</summary>
/// <param name="Listing">The chat's latest messages as previews, in sending order (the service orders them by last update).</param>
/// <param name="Messages">The messages asked for, whole.</param>
/// <param name="Failure">Why the chat could not be read; null when it could.</param>
/// <param name="Calls">The provider calls it cost.</param>
public sealed record ChatRead(
    IReadOnlyList<ChatMessage> Listing, IReadOnlyList<ChatMessage> Messages, SourceFailure? Failure, IReadOnlyList<ProviderCall> Calls)
{
    public static ChatRead Ok(IReadOnlyList<ChatMessage> listing, IReadOnlyList<ChatMessage> messages, params ProviderCall[] calls) =>
        new(listing, messages, null, calls);

    public static ChatRead Failed(SourceFailureKind kind, string detail, params ProviderCall[] calls) =>
        new([], [], new SourceFailure(kind, detail), calls);
}

/// <summary>The kind of a chat, told by its id.</summary>
public enum ChatKind
{
    OneOnOne,
    Group,
    Meeting,
}

/// <summary>One line of a chat's excerpt.</summary>
/// <param name="Author">Who wrote it, by name.</param>
/// <param name="Time">When it was sent, already in the user's zone: its date and time are written as they are.</param>
/// <param name="Text">Its text.</param>
/// <param name="New">One of the user's new messages, the lines the extraction reads for steps.</param>
/// <param name="Cut">A preview the service cut.</param>
/// <param name="Quote">For a quoted reply, the message it quotes; else null.</param>
public sealed record ChatLine(string Author, DateTimeOffset Time, string Text, bool New = false, bool Cut = false, ChatQuote? Quote = null);

/// <summary>The message a quoted reply quotes.</summary>
/// <param name="Author">Its writer; null when the listing does not hold it (an earlier message).</param>
/// <param name="Text">Its preview; null when the listing does not hold it.</param>
/// <param name="Cut">A preview the service cut.</param>
public sealed record ChatQuote(string? Author, string? Text, bool Cut = false);

/// <summary>
/// The text the extraction reads for a chat (<see cref="SourceKind.Chat"/>): one line per message
/// in time order. Public so that the evaluation sends a chat case exactly as the daemon does, as
/// <see cref="MeetingMemory.MeetingInput"/> for a meeting.
/// </summary>
public static class ChatInput
{
    // The mark of a preview the service cut.
    private const string CutMark = "…";

    /// <summary>
    /// The lines, joined by LF whatever the platform: each <c>[HH:mm] Name: text</c> on the clock of its own offset, the user's
    /// new ones marked <c>(new)</c> after the name, the date written <c>[yyyy-MM-dd HH:mm]</c> when the line is not on the
    /// excerpt's day (the day of its last new line), a cut preview ending in <c>…</c>; a quoted reply preceded by the line
    /// <c>&gt; Name: preview</c>, or <c>&gt; (earlier message)</c> when the listing does not hold what it quotes.
    /// </summary>
    /// <param name="lines">The excerpt's lines, in time order.</param>
    public static string Write(IReadOnlyList<ChatLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var day = (lines.LastOrDefault(l => l.New) ?? (lines.Count > 0 ? lines[^1] : null))?.Time.Date;
        var text = new StringBuilder();
        foreach (var line in lines)
        {
            if (line.Quote is { } quote)
            {
                text.Append(quote is { Author: { } author, Text: { } quoted }
                    ? $"> {author}: {quoted}{(quote.Cut ? CutMark : "")}\n"
                    : "> (earlier message)\n");
            }

            var time = line.Time.ToString(line.Time.Date == day ? "HH:mm" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            text.Append(CultureInfo.InvariantCulture, $"[{time}] {line.Author}{(line.New ? " (new)" : "")}: {line.Text}{(line.Cut ? CutMark : "")}\n");
        }

        return text.ToString().TrimEnd('\n');
    }
}
