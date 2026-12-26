using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Sources.Slack;

namespace Loom.Contracts.Tests.Slack;

/// <summary>
/// A Slack workspace in memory, read as the connector reads it: a channel's page newest first, the first message of a thread
/// carrying its reply count and latest reply, a thread's page its first message then its replies after <c>oldest</c>, pages of
/// <see cref="PageSize"/> by cursor. Every name and address is invented. Records each read.
/// </summary>
internal sealed class FakeSlackReader : ISlackReader
{
    public const string MeId = "U0ME";
    public const string MeName = "Foo Example";

    private readonly Dictionary<string, (string Name, List<Message> Messages)> _channels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _refusals = new(StringComparer.Ordinal);

    public int PageSize { get; set; } = 100;

    public List<SlackRead> Reads { get; } = [];

    public int MeCalls { get; private set; }

    public int ChannelListCalls { get; private set; }

    /// <summary>When set, every read fails with it, as the connector gone.</summary>
    public SourceFailure? Down { get; set; }

    /// <summary>The threads whose reads are refused, as by a rate limit, while channels are listed as usual; null for none.</summary>
    public Func<SlackTs, bool>? RefusesThread { get; set; }

    /// <summary>When set, a channel is listed oldest first, against the reader's contract.</summary>
    public bool ListsOldestFirst { get; set; }

    /// <summary>When set, a page asked for by cursor is refused, as by a rate limit, while first pages are given.</summary>
    public bool RefusesCursors { get; set; }

    /// <summary>The pages still given before every page is refused; null for no limit.</summary>
    public int? PagesLeft { get; set; }

    /// <summary>When set, a page asked for by cursor holds no message, and still names the next.</summary>
    public bool EmptyPages { get; set; }

    public FakeSlackReader Channel(string id, string name)
    {
        _channels[id] = (name, []);
        return this;
    }

    public void Refuse(string channel, string error) => _refusals[channel] = error;

    public SlackTs Post(string channel, DateTimeOffset at, string author, string name, string text, string? email = null) =>
        Add(channel, null, at, author, name, text, email);

    public SlackTs Reply(string channel, SlackTs thread, DateTimeOffset at, string author, string name, string text, string? email = null) =>
        Add(channel, thread, at, author, name, text, email);

    /// <summary>Deletes one message, and nothing else of its thread.</summary>
    public void Delete(string channel, SlackTs message) => _channels[channel].Messages.RemoveAll(m => m.Ts == message);

    public Task<SlackAnswer<SlackMe>> MeAsync(CancellationToken cancellationToken)
    {
        MeCalls++;
        return Task.FromResult(Down is { } down ? new SlackAnswer<SlackMe>(null, down, [Call()]) : new SlackAnswer<SlackMe>(new SlackMe(MeId, MeName), null, [Call()]));
    }

    public Task<SlackAnswer<IReadOnlyList<IReadOnlyList<SlackChannel>>>> ChannelsAsync(IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        ChannelListCalls++;
        IReadOnlyList<IReadOnlyList<SlackChannel>> lists = [.. names.Select(name => (IReadOnlyList<SlackChannel>)[.. _channels
            .Where(c => c.Value.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            .Select(c => new SlackChannel(c.Key, c.Value.Name))])];
        return Task.FromResult(new SlackAnswer<IReadOnlyList<IReadOnlyList<SlackChannel>>>(lists, null, [Call()]));
    }

    public Task<SlackAnswer<IReadOnlyList<SlackPage>>> ReadAsync(IReadOnlyList<SlackRead> reads, CancellationToken cancellationToken)
    {
        if (Down is { } down)
        {
            return Task.FromResult(new SlackAnswer<IReadOnlyList<SlackPage>>(null, down, [Call()]));
        }

        Reads.AddRange(reads);
        IReadOnlyList<SlackPage> pages = [.. reads.Select(Page)];
        return Task.FromResult(new SlackAnswer<IReadOnlyList<SlackPage>>(pages, null, [Call()]));
    }

    private SlackPage Page(SlackRead read)
    {
        if (_refusals.TryGetValue(read.Channel, out var refusal) || !_channels.TryGetValue(read.Channel, out var channel))
        {
            return new SlackPage(read, null, [], null, new SourceFailure(SourceFailureKind.NotFound, refusal ?? "channel_not_found"));
        }

        if (read.Thread is { } asked && RefusesThread?.Invoke(asked) == true)
        {
            return new SlackPage(read, null, [], null, new SourceFailure(SourceFailureKind.Unreachable, "ratelimited"));
        }

        if ((read.Cursor is not null && RefusesCursors) || PagesLeft-- <= 0)
        {
            return new SlackPage(read, null, [], null, new SourceFailure(SourceFailureKind.Unreachable, "ratelimited"));
        }

        List<Message> listed = read.Thread is { } thread
            ? [.. channel.Messages.Where(m => m.Ts == thread), .. channel.Messages.Where(m => m.Thread == thread && (read.Oldest is not { } o || m.Ts > o)).OrderBy(m => m.Ts)]
            : [.. channel.Messages.Where(m => m.Thread is null && (read.Oldest is not { } o || m.Ts > o)).OrderByDescending(m => m.Ts)];
        if (read.Thread is null && ListsOldestFirst)
        {
            listed.Reverse();
        }

        // The cursor names the next message, so that a message written between two pages moves none of them.
        var offset = read.Cursor is null ? 0 : listed.FindIndex(m => m.Ts.ToString() == read.Cursor[..m.Ts.ToString().Length]);
        var page = listed.Skip(offset).Take(PageSize).ToList();
        var next = offset + PageSize < listed.Count ? listed[offset + PageSize].Ts.ToString() : null;
        if (EmptyPages && read.Cursor is not null)
        {
            return new SlackPage(read, channel.Name, [], read.Cursor + "0", null);
        }

        return new SlackPage(read, channel.Name, [.. page.Select(m => Post(channel.Messages, m))], next, null);
    }

    private static SlackPost Post(List<Message> all, Message m)
    {
        var replies = all.Where(r => r.Thread == m.Ts).ToList();
        return new SlackPost(m.Ts, m.Author, m.Name, m.Email, m.Text.Split('\n'), replies.Count,
            replies.Count == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(replies.Max(r => r.Ts).Seconds));
    }

    private SlackTs Add(string channel, SlackTs? thread, DateTimeOffset at, string author, string name, string text, string? email)
    {
        var ts = SlackTs.Of(at);
        _channels[channel].Messages.Add(new Message(ts, thread, author, name, email, text));
        return ts;
    }

    private static ProviderCall Call() => new("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, "claude-haiku-5-5", 10, 0, 0, 5, 0.001);

    private sealed record Message(SlackTs Ts, SlackTs? Thread, string Author, string Name, string? Email, string Text);
}
