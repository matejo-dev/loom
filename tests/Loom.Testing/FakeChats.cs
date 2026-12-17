using Loom.Core;
using Loom.Core.Chats;
using Loom.Core.Extraction;
using Loom.Core.Intake;

namespace Loom.Testing;

/// <summary>
/// The user's Teams chats as a test scripts them, at the level of the port: what was said in
/// each chat, by whom and when. A message's id is its sending instant in milliseconds, as the service's. The search answers
/// the user's messages sent after its bound, newest first, 25 a page, and an empty page after the last; a chat answers its
/// whole listing in sending order and the messages asked for, whole. Every answer costs one <see cref="Call"/>, and every
/// call is recorded.
/// </summary>
public sealed class FakeChats : IChatSource
{
    /// <summary>The page size of the search, as the connector's.</summary>
    public const int PageSize = 25;

    private readonly Dictionary<string, List<ChatMessage>> _listings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChatMessage> _whole = new(StringComparer.Ordinal);
    private readonly List<ChatHit> _hits = [];
    private readonly List<(string Sender, DateTimeOffset After, int Offset)> _searches = [];
    private readonly List<(string ChatUri, IReadOnlyList<string> MessageUris)> _chatReads = [];
    private readonly Lock _lock = new();
    private int _meReads;
    private int _probes;

    /// <summary>The user, Dario Conti, as <c>get_me</c> answers.</summary>
    public static ChatUser User { get; } = new("4f1d2c3b-0000-4000-8000-00000000d0c0", "Dario Conti", "dario.conti@example.com");

    /// <summary>One call of a chat read as the subscription reports it, on the calendar read's model.</summary>
    public static ProviderCall Call { get; } =
        new("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, "claude-haiku-5-5", 12, 9100, 2400, 40, 0.004);

    /// <summary>The connector gone.</summary>
    public static SourceFailure Gone { get; } = new(SourceFailureKind.NotAvailable, "the Microsoft 365 connector's chat tools are not offered");

    /// <summary>A call stopped at its init because Claude Code offered a tool that is not a read.</summary>
    public static SourceFailure NotReadOnly { get; } =
        new(SourceFailureKind.NotReadOnly, "Claude Code offered tools that are not reads: mcp__claude_ai_Microsoft_365__teams_send_chat_message");

    /// <summary>A read that could not reach the service.</summary>
    public static SourceFailure Unreachable { get; } = new(SourceFailureKind.Unreachable, "The tool chat_message_search answered an error: 503");

    public SourceKey Name { get; } = new("m365-chats");

    public string DisplayName => "Teams chats";

    /// <summary>What <c>get_me</c> answers when the connector is there and <see cref="MeFailure"/> is not set.</summary>
    public ChatUser Me { get; set; } = User;

    /// <summary>While set, <c>get_me</c> fails so.</summary>
    public SourceFailure? MeFailure { get; set; }

    /// <summary>While set, every search page fails so.</summary>
    public SourceFailure? SearchFailure { get; set; }

    /// <summary>While true, every call and every probe answers <see cref="Gone"/>.</summary>
    public bool NotAvailable { get; set; }

    /// <summary>The chats whose read fails, unreachable, while they are in it.</summary>
    public HashSet<string> FailingChats { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// While set, awaited by every chat read before it answers, with the chat's URI: what happens elsewhere while loom waits
    /// on the connector (a poll running meanwhile).
    /// </summary>
    public Func<string, Task>? WhileReading { get; set; }

    /// <summary>Every search, in order: the sender, the bound and the offset asked.</summary>
    public IReadOnlyList<(string Sender, DateTimeOffset After, int Offset)> Searches
    {
        get
        {
            lock (_lock)
            {
                return [.. _searches];
            }
        }
    }

    /// <summary>Every chat read, in order: the chat's listing and the messages asked for.</summary>
    public IReadOnlyList<(string ChatUri, IReadOnlyList<string> MessageUris)> ChatReads
    {
        get
        {
            lock (_lock)
            {
                return [.. _chatReads];
            }
        }
    }

    /// <summary>How many times <c>get_me</c> was asked.</summary>
    public int MeReads
    {
        get
        {
            lock (_lock)
            {
                return _meReads;
            }
        }
    }

    /// <summary>How many probes were made.</summary>
    public int Probes
    {
        get
        {
            lock (_lock)
            {
                return _probes;
            }
        }
    }

    /// <summary>How many answers cost a call: each <c>get_me</c>, each search page and each chat read.</summary>
    public int Calls => MeReads + Searches.Count + ChatReads.Count;

    /// <summary>A one-to-one chat's id with the person of <paramref name="directoryId"/>.</summary>
    public static string OneOnOne(string directoryId) => $"19:{directoryId}_{User.Id}@unq.gbl.spaces";

    /// <summary>A group chat's id.</summary>
    public static string Group(string hex) => $"19:{hex}@thread.v2";

    /// <summary>A meeting chat's id.</summary>
    public static string Meeting(string token) => $"19:meeting_{token}@thread.v2";

    /// <summary>The URI of a chat's listing.</summary>
    public static string ChatUri(string chatId) => $"teams:///chats/{chatId}/messages";

    /// <summary>The URI of one message.</summary>
    public static string MessageUri(string chatId, long id) => $"teams:///chats/{chatId}/messages/{id}";

    /// <summary>A message's id: its sending instant in milliseconds.</summary>
    public static long IdOf(DateTimeOffset sentAt) => sentAt.ToUnixTimeMilliseconds();

    /// <summary>Someone else writes in the chat: a message of its listing. Returns its id.</summary>
    public long Says(string chatId, string writer, DateTimeOffset at, string text, bool cut = false, long? quotes = null) =>
        AddToListing(chatId, new ChatMessage(IdOf(at), writer, at, text, ChatMessageKind.Message, cut, quotes));

    /// <summary>A system event in the chat's listing (a call ended, members added).</summary>
    public long Event(string chatId, DateTimeOffset at) =>
        AddToListing(chatId, new ChatMessage(IdOf(at), "Unknown", at, "Call ended", ChatMessageKind.Event));

    /// <summary>A message deleted, as the chat's listing holds it.</summary>
    public long Deleted(string chatId, string writer, DateTimeOffset at) =>
        AddToListing(chatId, new ChatMessage(IdOf(at), writer, at, "", ChatMessageKind.Deleted));

    /// <summary>
    /// The user writes in the chat: the search finds it, the listing holds its preview (<paramref name="preview"/>, cut, or
    /// the text whole), and a read of its URI gives it whole. Returns its id.
    /// </summary>
    public long Writes(string chatId, DateTimeOffset at, string text, long? quotes = null, string? preview = null)
    {
        var id = IdOf(at);
        var uri = MessageUri(chatId, id);
        lock (_lock)
        {
            _whole[uri] = new ChatMessage(id, Me.DisplayName, at, text, ChatMessageKind.Message, false, quotes);
            _hits.Add(new ChatHit(chatId, ChatUri(chatId), uri, id, at));
        }

        return AddToListing(chatId, new ChatMessage(id, Me.DisplayName, at, preview ?? text, ChatMessageKind.Message, preview is not null, quotes));
    }

    /// <summary>
    /// The user writes in the chat, but the search does not find the message yet: the listing holds its preview, and a read
    /// of its URI gives it whole. <see cref="Indexes"/> lets the search find it later, as the service does (a message found
    /// by the search hours after its sending, with that later time). Returns its id.
    /// </summary>
    public long WritesUnsearched(string chatId, DateTimeOffset at, string text, string? preview = null)
    {
        var id = IdOf(at);
        lock (_lock)
        {
            _whole[MessageUri(chatId, id)] = new ChatMessage(id, Me.DisplayName, at, text, ChatMessageKind.Message, false);
        }

        return AddToListing(chatId, new ChatMessage(id, Me.DisplayName, at, preview ?? text, ChatMessageKind.Message, preview is not null));
    }

    /// <summary>The search finds the user's message <paramref name="id"/> from now on, with <paramref name="searchedAt"/> as its time.</summary>
    public void Indexes(string chatId, long id, DateTimeOffset searchedAt)
    {
        lock (_lock)
        {
            _hits.Add(new ChatHit(chatId, ChatUri(chatId), MessageUri(chatId, id), id, searchedAt));
        }
    }

    public Task<SourceFailure?> ProbeAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _probes++;
            return Task.FromResult(NotAvailable ? Gone : null);
        }
    }

    public Task<ChatMe> GetMeAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _meReads++;
            return Task.FromResult(
                NotAvailable ? new ChatMe(null, Gone, [Call])
                : MeFailure is { } failure ? new ChatMe(null, failure, [Call])
                : ChatMe.Ok(Me, Call));
        }
    }

    public Task<ChatSearchPage> SearchAsync(string sender, DateTimeOffset after, int offset, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _searches.Add((sender, after, offset));
            if (NotAvailable || SearchFailure is not null)
            {
                return Task.FromResult(new ChatSearchPage([], 0, NotAvailable ? Gone : SearchFailure, [Call]));
            }

            List<ChatHit> page = string.Equals(sender, Me.Mail, StringComparison.OrdinalIgnoreCase)
                ? [.. _hits.Where(h => h.SentAt > after).OrderByDescending(h => h.Id).Skip(offset).Take(PageSize)]
                : [];
            return Task.FromResult(ChatSearchPage.Ok(page, 0, Call));
        }
    }

    public async Task<ChatRead> ReadChatAsync(string chatUri, IReadOnlyList<string> messageUris, CancellationToken cancellationToken)
    {
        if (WhileReading is { } meanwhile)
        {
            await meanwhile(chatUri).ConfigureAwait(false);
        }

        return await Answer(chatUri, messageUris).ConfigureAwait(false);
    }

    private Task<ChatRead> Answer(string chatUri, IReadOnlyList<string> messageUris)
    {
        lock (_lock)
        {
            _chatReads.Add((chatUri, [.. messageUris]));
            var chatId = _listings.Keys.FirstOrDefault(id => string.Equals(ChatUri(id), chatUri, StringComparison.Ordinal));
            if (NotAvailable)
            {
                return Task.FromResult(new ChatRead([], [], Gone, [Call]));
            }

            if (chatId is null || FailingChats.Contains(chatId))
            {
                return Task.FromResult(ChatRead.Failed(SourceFailureKind.Unreachable, "The tool read_resource answered an error: 503", Call));
            }

            return Task.FromResult(ChatRead.Ok(
                [.. _listings[chatId].OrderBy(m => m.SentAt)],
                [.. messageUris.Where(_whole.ContainsKey).Select(u => _whole[u])],
                Call));
        }
    }

    private long AddToListing(string chatId, ChatMessage message)
    {
        lock (_lock)
        {
            if (!_listings.TryGetValue(chatId, out var listing))
            {
                listing = [];
                _listings[chatId] = listing;
            }

            listing.Add(message);
            return message.Id;
        }
    }
}
