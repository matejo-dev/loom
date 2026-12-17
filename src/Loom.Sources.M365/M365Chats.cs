using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Loom.Cli.ClaudeCode;
using Loom.Core;
using Loom.Core.Chats;
using Loom.Core.Extraction;
using Loom.Core.Intake;

namespace Loom.Sources.M365;

/// <summary>The Teams chats' settings.</summary>
/// <param name="Model">The model every call is pinned to: the calendar read's (<c>Operations:ReadCalendar:Model</c>).</param>
/// <param name="ProjectsFolder">Claude Code's projects folder, where it writes a tool result too large for the stream.</param>
public sealed record M365ChatsOptions(string Model, string ProjectsFolder);

/// <summary>
/// The user's Teams chats through Claude Code's Microsoft 365 connector: three kinds of
/// <c>claude -p</c> call in stream mode, each allowing its one tool alone and checked by code on the raw tool
/// results, never on the model's answer: <c>get_me</c>; one <c>chat_message_search</c> per page; one call per chat reading,
/// with <c>read_resource</c>, the chat's listing and exactly the messages asked for.
/// </summary>
/// <remarks>
/// One connector per kind of call: each <see cref="ReadOnlyConnector"/> builds its deny
/// list for one tool, so each kind of call probes once, at its first call, and keeps its own list. Nothing of a hit's
/// summary, nor of a message's links or addresses, is kept: a hit keeps its chat, its URI, its id and its time; a message its
/// writer's name, its time and its text, its HTML made text here. A failure's detail never quotes a result.
/// </remarks>
public sealed class M365Chats(ClaudeCodeRunner runner, M365ChatsOptions options) : IChatSource
{
    /// <summary>The tool of the call that says who the user is.</summary>
    public const string GetMeTool = M365Calendar.ServerPrefix + "get_me";

    /// <summary>The tool of a search call.</summary>
    public const string SearchTool = M365Calendar.ServerPrefix + "chat_message_search";

    /// <summary>The tool of a chat call.</summary>
    public const string ReadResourceTool = M365Calendar.ServerPrefix + "read_resource";

    /// <summary>The key of the chats' own record, which the daemon also names when the chats are switched off.</summary>
    public static readonly SourceKey FeedKey = new("m365-chats");

    // The tool's own limit on a search's offset (its description).
    private const int OffsetLimit = 1000;

    // What a chat's resource URI starts with; a hit elsewhere is a channel post, skipped.
    private const string ChatUriPrefix = "teams:///chats/";

    private const string Done = " Call nothing else. Do not summarize or restate any data. When finished, reply with exactly: DONE";

    private readonly ReadOnlyConnector _me = ConnectorAnswers.Of(runner, options.Model, GetMeTool, options.ProjectsFolder);
    private readonly ReadOnlyConnector _search = ConnectorAnswers.Of(runner, options.Model, SearchTool, options.ProjectsFolder);
    private readonly ReadOnlyConnector _read = ConnectorAnswers.Of(runner, options.Model, ReadResourceTool, options.ProjectsFolder);

    public SourceKey Name => FeedKey;

    public string DisplayName => "Teams chats";

    public async Task<SourceFailure?> ProbeAsync(CancellationToken cancellationToken)
    {
        foreach (var connector in new[] { _me, _search, _read })
        {
            if ((await connector.ProbeAsync(cancellationToken).ConfigureAwait(false)).ToSource() is { } failure)
            {
                return failure;
            }
        }

        return null;
    }

    public async Task<ChatMe> GetMeAsync(CancellationToken cancellationToken)
    {
        if ((await _me.EnsureProbedAsync(cancellationToken).ConfigureAwait(false)).ToSource() is { } probe)
        {
            return new ChatMe(null, probe, []);
        }

        var calls = new List<ProviderCall>();
        var (result, failure) = await CallOnceAsync(
            _me, "Call the Microsoft 365 get_me tool once, with no arguments.", "who the user is", _ => true, calls, cancellationToken)
            .ConfigureAwait(false);
        if (result is null)
        {
            return new ChatMe(null, failure, [.. calls]);
        }

        var user = _me.Oversized.Read(result.Texts, User, notRead => new Parsed<ChatUser>(null, notRead));
        return user.Value is { } me
            ? new ChatMe(me, null, [.. calls])
            : new ChatMe(null, new SourceFailure(SourceFailureKind.FormatNotUnderstood, user.Failure!), [.. calls]);
    }

    public async Task<ChatSearchPage> SearchAsync(string sender, DateTimeOffset after, int offset, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sender);

        // Losing the oldest messages silently is worse than a read that fails and says so. The start does not move
        // while the read fails, so the way out is to switch the chats off and on, which starts them from now.
        if (offset >= OffsetLimit)
        {
            return ChatSearchPage.Failed(
                SourceFailureKind.Unreachable,
                $"More of your messages were sent since the last read of the chats than the search tool pages to (an offset of "
                + $"{OffsetLimit}); none of them was read. Switch Teams chats off and on again to start from now.");
        }

        if ((await _search.EnsureProbedAsync(cancellationToken).ConfigureAwait(false)).ToSource() is { } probe)
        {
            return new ChatSearchPage([], 0, probe, []);
        }

        // To the second, as the tool takes it; rounded down, so that the page starts no later than asked.
        var afterText = after.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var asked = DateTimeOffset.Parse(afterText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var arguments = JsonSerializer.Serialize(new SearchArguments("*", sender, afterText, ChatSearchPage.PageSize, offset));
        var calls = new List<ProviderCall>();
        var (result, failure) = await CallOnceAsync(
            _search,
            $"Call the Microsoft 365 chat_message_search tool once, with exactly these arguments and no other: {arguments}.",
            "one page of the user's messages",
            input => AsksPage(input, sender, asked, offset),
            calls,
            cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            return new ChatSearchPage([], 0, failure, [.. calls]);
        }

        var page = _search.Oversized.Read(result.Texts, Hits, notRead => new Parsed<ChatSearchPage>(null, notRead));
        return page.Value is { } hits
            ? hits with { Calls = [.. calls] }
            : ChatSearchPage.Failed(SourceFailureKind.FormatNotUnderstood, page.Failure!, [.. calls]);
    }

    public async Task<ChatRead> ReadChatAsync(string chatUri, IReadOnlyList<string> messageUris, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chatUri);
        ArgumentNullException.ThrowIfNull(messageUris);
        if ((await _read.EnsureProbedAsync(cancellationToken).ConfigureAwait(false)).ToSource() is { } probe)
        {
            return new ChatRead([], [], probe, []);
        }

        var calls = new List<ProviderCall>();
        ChatRead NotUnderstood(string detail) => ChatRead.Failed(SourceFailureKind.FormatNotUnderstood, detail, [.. calls]);

        List<string> uris = [chatUri, .. messageUris];
        var call = await _read.CallAsync(
            "Call the Microsoft 365 read_resource tool once for each of these URIs, with the URI verbatim, one call per URI: "
            + string.Join(", ", uris.Select(u => $"'{u}'")) + "." + Done,
            cancellationToken).ConfigureAwait(false);
        var (events, failure) = _read.Checked(call, calls);
        if (events is null)
        {
            return new ChatRead([], [], failure, [.. calls]);
        }

        // Exactly the listing and the messages asked for, each once, in any order: anything else read, or anything asked left
        // unread, fails the chat.
        var reads = events.ToolCalls;
        if (reads.Any(r => r.Name != ReadResourceTool))
        {
            return NotUnderstood("the chat call used a tool other than read_resource");
        }

        if (!reads.Select(r => Argument(r.Input, "uri") ?? "").Order(StringComparer.Ordinal)
                .SequenceEqual(uris.Order(StringComparer.Ordinal), StringComparer.Ordinal))
        {
            return NotUnderstood("the chat call did not read exactly the chat's listing and the messages asked for");
        }

        if (reads.Any(r => r.Result is null))
        {
            return NotUnderstood("a resource of the chat came with no result");
        }

        if (reads.FirstOrDefault(r => r.Result!.IsError) is { } error)
        {
            return new ChatRead([], [], _read.ToolError(error).ToSource(), [.. calls]);
        }

        // The listing and messages can share one saved-results folder.
        var listingRead = reads.First(r => string.Equals(Argument(r.Input, "uri"), chatUri, StringComparison.Ordinal));
        var results = reads.Where(r => !string.Equals(Argument(r.Input, "uri"), chatUri, StringComparison.Ordinal))
            .Prepend(listingRead).Select(r => r.Result!.Texts).ToArray();
        return _read.Oversized.ReadBatch(results, ParseChat, NotUnderstood);

        ChatRead ParseChat(IReadOnlyList<IReadOnlyList<string>> texts)
        {
            var listing = Listing(texts[0]);
            if (listing.Value is not { } previews)
            {
                return NotUnderstood(listing.Failure!);
            }

            var messages = new List<ChatMessage>();
            foreach (var result in texts.Skip(1))
            {
                var whole = Whole(result);
                if (whole.Value is not { } text)
                {
                    return NotUnderstood(whole.Failure!);
                }

                messages.Add(text);
            }

            return ChatRead.Ok([.. previews.OrderBy(m => m.SentAt).ThenBy(m => m.Id)], messages, [.. calls]);
        }
    }

    // One call that may call its tool once with what loom asked, checked by code: exactly one call of the tool, its
    // arguments as asked, with a result that is not a tool error.
    private static async Task<(ClaudeCodeToolResult? Result, SourceFailure? Failure)> CallOnceAsync(
        ReadOnlyConnector connector, string ask, string what, Func<string, bool> asked, List<ProviderCall> calls, CancellationToken cancellationToken)
    {
        static (ClaudeCodeToolResult?, SourceFailure?) NotUnderstood(string detail) =>
            (null, new SourceFailure(SourceFailureKind.FormatNotUnderstood, detail));

        var call = await connector.CallAsync(ask + Done, cancellationToken).ConfigureAwait(false);
        var (events, failure) = connector.Checked(call, calls);
        if (events is null)
        {
            return (null, failure);
        }

        var used = events.ToolCalls;
        if (used.Any(c => !connector.Reads.Contains(c.Name)))
        {
            return NotUnderstood($"the call used another tool than the one allowed, asking {what}");
        }

        if (used.Count == 0)
        {
            return NotUnderstood($"the call stopped before asking {what}");
        }

        if (used.Count > 1 || !asked(used[0].Input))
        {
            return NotUnderstood($"the call asked something other than {what}");
        }

        if (used[0].Result is not { } result)
        {
            return NotUnderstood($"{what} came with no result");
        }

        return result.IsError ? (null, connector.ToolError(used[0]).ToSource()) : (result, null);
    }

    // The search's arguments exactly as loom gave them: query "*", the sender, afterDateTime as the same instant, limit 25 and
    // the offset, and nothing else.
    private static bool AsksPage(string input, string sender, DateTimeOffset after, int offset)
    {
        using var document = JsonDocument.Parse(input);
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Object
            && root.EnumerateObject().Count() == 5
            && Text(root, "query") == "*"
            && string.Equals(Text(root, "sender"), sender, StringComparison.OrdinalIgnoreCase)
            && Instant(root, "afterDateTime") == after
            && Number(root, "limit") == ChatSearchPage.PageSize
            && Number(root, "offset") == offset;
    }

    // get_me's answer, {id, displayName, userPrincipalName, mail}; the sign-in name stands in for an account with no mail.
    private static Parsed<ChatUser> User(IReadOnlyList<string> texts)
    {
        var items = Items(texts, "get_me's answer");
        if (items.Failure is { } failure)
        {
            return new Parsed<ChatUser>(null, failure);
        }

        return items.Value is [var me]
            && Text(me, "id") is { Length: > 0 } id
            && Text(me, "displayName") is { } name
            && (Text(me, "mail") ?? Text(me, "userPrincipalName")) is { Length: > 0 } mail
                ? new Parsed<ChatUser>(new ChatUser(id, name, mail), null)
                : new Parsed<ChatUser>(null, "get_me's answer lacks the user's id, name or address");
    }

    // A search page: one JSON object per text block, a hit with its uri, or the page's closing item {moreResults, nextOffset,
    // note}, read past: an empty answer, not that item, marks the end. A hit outside a chat is counted.
    private static Parsed<ChatSearchPage> Hits(IReadOnlyList<string> texts)
    {
        var items = Items(texts, "the search's answer");
        if (items.Failure is { } failure)
        {
            return new Parsed<ChatSearchPage>(null, failure);
        }

        var hits = new List<ChatHit>();
        var channels = 0;
        foreach (var item in items.Value!)
        {
            if (Text(item, "uri") is not { } uri)
            {
                continue;
            }

            if (!uri.StartsWith(ChatUriPrefix, StringComparison.Ordinal))
            {
                channels++;
                continue;
            }

            if (Text(item, "chatId") is not { Length: > 0 } chatId
                || Text(item, "chatUri") is not { Length: > 0 } chatUri
                || Id(item) is not { } id
                || Instant(item, "createdDateTime") is not { } sent)
            {
                return new Parsed<ChatSearchPage>(null, "a hit of the search lacks its chat, its id or its time");
            }

            hits.Add(new ChatHit(chatId, chatUri, uri, id, sent));
        }

        return new Parsed<ChatSearchPage>(ChatSearchPage.Ok(hits, channels), null);
    }

    // A chat's listing: one JSON object per message, then {truncated, note} when the chat has more, read past. Each message's
    // writer is a name; its preview is HTML, cut with "..." when long.
    private static Parsed<List<ChatMessage>> Listing(IReadOnlyList<string> texts)
    {
        var items = Items(texts, "the chat's listing");
        if (items.Failure is { } failure)
        {
            return new Parsed<List<ChatMessage>>(null, failure);
        }

        var messages = new List<ChatMessage>();
        foreach (var item in items.Value!.Where(i => i.TryGetProperty("id", out _)))
        {
            if (Id(item) is not { } id || Instant(item, "createdDateTime") is not { } sent)
            {
                return new Parsed<List<ChatMessage>>(null, "a message of the chat's listing lacks its id or its time");
            }

            var writer = Text(item, "from") ?? "";
            var kind = KindOf(item);
            if (kind != ChatMessageKind.Message)
            {
                messages.Add(new ChatMessage(id, writer, sent, "", kind));
                continue;
            }

            var (text, quotes) = ChatHtml.Text(Text(item, "bodyPreview") ?? "", attachments: null);
            var cut = text.EndsWith("...", StringComparison.Ordinal);
            messages.Add(new ChatMessage(id, writer, sent, cut ? text[..^3].TrimEnd() : text, kind, cut, quotes));
        }

        return new Parsed<List<ChatMessage>>(messages, null);
    }

    // One message whole: {id, messageType, body {contentType, content}, from {user {displayName}}, createdDateTime,
    // deletedDateTime, attachments [...]}; mentions, reactions and links are read past.
    private static Parsed<ChatMessage> Whole(IReadOnlyList<string> texts)
    {
        var items = Items(texts, "a message of the chat");
        if (items.Failure is { } failure)
        {
            return new Parsed<ChatMessage>(null, failure);
        }

        if (items.Value is not [var item] || Id(item) is not { } id || Instant(item, "createdDateTime") is not { } sent)
        {
            return new Parsed<ChatMessage>(null, "a message of the chat lacks its id or its time");
        }

        var writer = item.TryGetProperty("from", out var from) && from.ValueKind == JsonValueKind.Object
            && from.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object
                ? Text(user, "displayName") ?? ""
                : "";
        var kind = KindOf(item);
        if (kind != ChatMessageKind.Message)
        {
            return new Parsed<ChatMessage>(new ChatMessage(id, writer, sent, "", kind), null);
        }

        var body = item.TryGetProperty("body", out var content) && content.ValueKind == JsonValueKind.Object ? Text(content, "content") ?? "" : "";
        var (text, quotes) = ChatHtml.Text(body, Attachments(item));
        return new Parsed<ChatMessage>(new ChatMessage(id, writer, sent, text, kind, false, quotes), null);
    }

    // A deleted message; a system event (not a "message", or one with an eventDetail: a call, a rename, members added); else
    // a message.
    private static ChatMessageKind KindOf(JsonElement item)
    {
        if (Text(item, "deletedDateTime") is not null)
        {
            return ChatMessageKind.Deleted;
        }

        var isEvent = Text(item, "messageType") is { } type && type != "message"
            || item.TryGetProperty("eventDetail", out var detail) && detail.ValueKind == JsonValueKind.Object;
        return isEvent ? ChatMessageKind.Event : ChatMessageKind.Message;
    }

    // A message's attachments by id: a quoted reply (messageReference), or a file by its name.
    private static Dictionary<string, ChatAttachment> Attachments(JsonElement item)
    {
        var attachments = new Dictionary<string, ChatAttachment>(StringComparer.Ordinal);
        if (!item.TryGetProperty("attachments", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return attachments;
        }

        foreach (var attachment in list.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.Object))
        {
            if (Text(attachment, "id") is { } id)
            {
                attachments[id] = new ChatAttachment(
                    string.Equals(Text(attachment, "contentType"), "messageReference", StringComparison.OrdinalIgnoreCase), Text(attachment, "name"));
            }
        }

        return attachments;
    }

    // The texts of one tool result as JSON objects: one per text block, or a block holding an array of them. None of the
    // text goes into the failure.
    private static Parsed<List<JsonElement>> Items(IReadOnlyList<string> texts, string what)
    {
        var items = new List<JsonElement>();
        foreach (var text in texts)
        {
            // Claude Code writes a tool that answered nothing as "(<tool> completed with no output)": no item.
            if (text.StartsWith('(') && text.EndsWith(" completed with no output)", StringComparison.Ordinal))
            {
                continue;
            }

            JsonElement root;
            try
            {
                using var document = JsonDocument.Parse(text);
                root = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return new Parsed<List<JsonElement>>(null, what + " is not JSON");
            }

            if (root.ValueKind == JsonValueKind.Array)
            {
                items.AddRange(root.EnumerateArray());
            }
            else
            {
                items.Add(root);
            }
        }

        return items.All(i => i.ValueKind == JsonValueKind.Object)
            ? new Parsed<List<JsonElement>>(items, null)
            : new Parsed<List<JsonElement>>(null, what + " holds an item that is not a JSON object");
    }

    private static string? Argument(string input, string name)
    {
        using var document = JsonDocument.Parse(input);
        return document.RootElement.ValueKind == JsonValueKind.Object ? Text(document.RootElement, name) : null;
    }

    // A message's id, its sending instant in milliseconds, as text or as a number.
    private static long? Id(JsonElement item) =>
        Text(item, "id") is { } text ? (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null)
        : item.TryGetProperty("id", out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt64(out var value) ? value
        : null;

    private static string? Text(JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Number(JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static DateTimeOffset? Instant(JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var at)
            ? at
            : null;

    // The search's arguments as loom asks them.
    private sealed record SearchArguments(
        [property: JsonPropertyName("query")] string Query,
        [property: JsonPropertyName("sender")] string Sender,
        [property: JsonPropertyName("afterDateTime")] string AfterDateTime,
        [property: JsonPropertyName("limit")] int Limit,
        [property: JsonPropertyName("offset")] int Offset);

    // What a result held, or why it is not understood.
    private sealed record Parsed<T>(T? Value, string? Failure)
        where T : class;
}

/// <summary>A message's attachment as its text names it: a quoted reply, or a file by its name.</summary>
/// <param name="IsQuote">A <c>messageReference</c>: the message it quotes.</param>
/// <param name="Name">The file's name, for a file.</param>
internal sealed record ChatAttachment(bool IsQuote, string? Name);

/// <summary>
/// A Teams message's HTML made text: paragraphs and line breaks on
/// lines of their own, a mention as its inner text, an emoji as its <c>alt</c>, an image as <c>[image]</c>, a file as
/// <c>[file: &lt;name&gt;]</c>, a quoted reply's <c>&lt;attachment&gt;</c> left out and its id kept, every other tag dropped,
/// entities decoded, spaces collapsed. No link nor address of the HTML is kept.
/// </summary>
internal static partial class ChatHtml
{
    /// <summary>The text, and the id of the message it quotes if any.</summary>
    /// <param name="html">A message's HTML, or a listing's preview.</param>
    /// <param name="attachments">
    /// The message's attachments by id; null for a listing's preview, where an attachment whose id is a number, a message's
    /// id, is the quoted reply.
    /// </param>
    public static (string Text, long? Quotes) Text(string html, IReadOnlyDictionary<string, ChatAttachment>? attachments)
    {
        long? quotes = null;
        var text = Attachment().Replace(html, match =>
        {
            var id = match.Groups["id"].Value;
            var attachment = attachments?.GetValueOrDefault(id);
            var isQuote = attachment?.IsQuote ?? (attachments is null);
            if (isQuote && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var quoted))
            {
                quotes ??= quoted;
                return " ";
            }

            return attachment?.Name is { Length: > 0 } name ? $" [file: {name}] " : " [file] ";
        });
        text = Emoji().Replace(text, match => match.Groups["alt"].Value);
        text = Image().Replace(text, " [image] ");
        text = Break().Replace(text, "\n");
        text = WebUtility.HtmlDecode(Tag().Replace(text, ""));
        var lines = text.Split('\n').Select(l => Spaces().Replace(l, " ").Trim()).Where(l => l.Length > 0);
        return (string.Join("\n", lines), quotes);
    }

    [GeneratedRegex(@"<attachment\b[^>]*\bid\s*=\s*[""'](?<id>[^""']*)[""'][^>]*>(?:\s*</attachment>)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Attachment();

    [GeneratedRegex(@"<emoji\b[^>]*\balt\s*=\s*[""'](?<alt>[^""']*)[""'][^>]*>(?:\s*</emoji>)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Emoji();

    [GeneratedRegex(@"<img\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Image();

    [GeneratedRegex(@"</p\s*>|<br\s*/?>|</div\s*>|</li\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Break();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    [GeneratedRegex(@"[ \t\r\f\v ]+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();
}
