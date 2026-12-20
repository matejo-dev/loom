using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.People;
using Loom.Core.Plans;

namespace Loom.Sources.Slack;

/// <summary>The Slack feed's settings.</summary>
/// <param name="Channels">The channels listed, each by its id (<c>C0123ABCD</c>) or its name (<c>#foo</c> or <c>foo</c>).</param>
/// <param name="ReadEvery">How often each channel is read.</param>
/// <param name="UserZone">The user's zone, in which times are written and days are cut.</param>
internal sealed record SlackFeedOptions(IReadOnlyList<string> Channels, TimeSpan ReadEvery, TimeZoneInfo UserZone);

/// <summary>
/// The Slack channels the user listed, read through Claude Code's Slack connector and only read. One text is one thread
/// with new messages: they are marked <c>(new)</c>, after the thread's first message as context. The new messages of a
/// channel that start no thread are one text per day of the user's zone. Nothing of a channel is read before loom first
/// places it.
/// </summary>
/// <remarks>
/// <para>
/// Each channel's record, <c>slack-channel:{id}</c>, keeps where reading started, the newest message listed and when the
/// channel was last read; each thread's, <c>slack-thread:{id}/{ts}</c>, its newest reply read and how many replies the listing
/// counted; each day's, <c>slack-day:{id}/{date}</c>, the newest of its messages read. A channel is read when
/// <see cref="SlackFeedOptions.ReadEvery"/> has passed since its last read: its listing goes back to the newest message listed,
/// or <see cref="ReplyWindow"/> when that is longer ago, and every thread whose count of replies differs from its record is
/// read from its newest reply read. So a reply to a thread up to <see cref="ReplyWindow"/> old is read, and a read after
/// downtime reads everything written meanwhile, once.
/// </para>
/// <para>
/// Every read costs a Claude Code run; the runs are recorded under <see cref="LlmOperation.ReadSlack"/>. A message edited after
/// it was read is not read again; joins and leaves are left out. Authors are named by their loom person when the address
/// Slack gives matches one, else by their Slack name.
/// </para>
/// </remarks>
internal sealed partial class SlackFeed : ISourceFeed
{
    /// <summary>How far back a channel is listed at least, and so how old a thread can be and still have its replies read.</summary>
    public static readonly TimeSpan ReplyWindow = TimeSpan.FromDays(2);

    /// <summary>The most pages one channel or thread is read to in one poll.</summary>
    public const int MostPages = 10;

    /// <summary>The feed's name.</summary>
    public static readonly SourceKey FeedKey = new("slack");

    private const string ChannelPrefix = "slack-channel:";
    private const string ThreadPrefix = "slack-thread:";
    private const string DayPrefix = "slack-day:";

    private readonly ISlackReader _reader;
    private readonly SlackFeedOptions _options;
    private readonly TimeProvider _time;
    private readonly Func<CancellationToken, Task<IReadOnlyList<Person>>>? _people;

    // Who the user is, and which names are which channels, kept while the daemon runs.
    private SlackMe? _me;
    private readonly Dictionary<string, string> _named = new(StringComparer.OrdinalIgnoreCase);

    public SlackFeed(
        ISlackReader reader, SlackFeedOptions options, TimeProvider time, Func<CancellationToken, Task<IReadOnlyList<Person>>>? people = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _reader = reader;
        _options = options;
        _time = time;
        _people = people;
    }

    public SourceKey Name => FeedKey;

    public string DisplayName => "Slack channels";

    /// <summary>A Slack thread has no page loom can name without a call.</summary>
    public string? WebUrl(SourceKey source) => null;

    /// <summary>The channel, <c>#name</c>, of a thread or a day this feed reports, from its context; null for any other key.</summary>
    public string? Folder(SourceKey source, string context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!source.Value.StartsWith(ThreadPrefix, StringComparison.Ordinal) && !source.Value.StartsWith(DayPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        const string Prefix = "Slack ";
        var comma = context.IndexOf(',', StringComparison.Ordinal);
        return context.StartsWith(Prefix + "#", StringComparison.Ordinal) && comma > Prefix.Length ? context[Prefix.Length..comma] : null;
    }

    /// <summary>The record of a channel, <c>slack-channel:{id}</c>.</summary>
    public static SourceKey ChannelOf(string channel) => new(ChannelPrefix + channel);

    /// <summary>The record of a thread, <c>slack-thread:{channel}/{ts}</c>.</summary>
    public static SourceKey ThreadOf(string channel, SlackTs thread) => new(ThreadPrefix + channel + "/" + thread);

    /// <summary>The record of a channel's day of messages outside threads, <c>slack-day:{channel}/{yyyy-MM-dd}</c>.</summary>
    public static SourceKey DayOf(string channel, DateOnly day) =>
        new(DayPrefix + channel + "/" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    /// <summary>Every listed channel placed at now: nothing written before is read. A name is resolved first.</summary>
    public async Task<FeedPoll> BaselineAsync(IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken)
    {
        var calls = new List<ProviderCall>();
        var (channels, failed, failure) = await ChannelsAsync(calls, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return Done(FeedPoll.Failed(failure.Kind, failure.Detail), calls);
        }

        var now = SlackTs.Of(_time.GetUtcNow());
        return Done(FeedPoll.Ok([.. failed, .. channels.Select(channel => Place(channel, now))]), calls);
    }

    public async Task<FeedPoll> PollAsync(
        IReadOnlyDictionary<SourceKey, Watermark> since, IReadOnlyCollection<ResolvedReference> openPlanReferences,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(since);
        var calls = new List<ProviderCall>();
        var nowInstant = _time.GetUtcNow();
        var now = SlackTs.Of(nowInstant);
        var (channels, answers, failure) = await ChannelsAsync(calls, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return Done(FeedPoll.Failed(failure.Kind, failure.Detail), calls);
        }

        // A channel added since the last read is placed, not read; a channel read less than ReadEvery ago waits.
        var due = new List<(string Channel, Mark Mark)>();
        foreach (var channel in channels)
        {
            if (!since.TryGetValue(ChannelOf(channel), out var watermark))
            {
                answers.Add(Place(channel, now));
            }
            else if (Mark.Read(watermark) is not { } mark)
            {
                answers.Add(SourcePoll.Failed(ChannelOf(channel), SourceFailureKind.FormatNotUnderstood,
                    "The read position of this Slack channel is not one loom writes."));
            }
            else if (nowInstant - mark.ReadAt >= _options.ReadEvery)
            {
                due.Add((channel, mark));
            }
        }

        if (due.Count == 0)
        {
            return Done(FeedPoll.Ok([.. answers]), calls);
        }

        if (_me is null)
        {
            var me = await _reader.MeAsync(cancellationToken).ConfigureAwait(false);
            calls.AddRange(me.Calls);
            if (me.Value is null)
            {
                return Done(FeedPoll.Failed(me.Failure!.Kind, me.Failure.Detail), calls);
            }

            _me = me.Value;
        }

        // The listings, each from the newest message listed or the reply window, whichever is older, to its last page.
        var window = SlackTs.Of(nowInstant - ReplyWindow);
        var listings = await ReadAllAsync(
            [.. due.Select(d => new SlackRead(d.Channel, null, Max(d.Mark.Start, Min(d.Mark.Seen, window)), null))], calls, cancellationToken)
            .ConfigureAwait(false);
        if (listings.Failure is { } listed)
        {
            return Done(FeedPoll.Failed(listed.Kind, listed.Detail), calls);
        }

        var people = _people is null ? [] : await _people(cancellationToken).ConfigureAwait(false);
        var work = new List<ChannelWork>();
        foreach (var (channel, mark) in due)
        {
            var pages = listings.Pages![channel];
            if (pages.FirstOrDefault(page => page.Failure is not null) is { Failure: { } refused })
            {
                answers.Add(SourcePoll.Failed(ChannelOf(channel), refused.Kind, refused.Detail));
                continue;
            }

            work.Add(new ChannelWork(channel, pages[0].ChannelName ?? channel, mark, [.. pages.SelectMany(page => page.Posts)]));
        }

        // The threads with something new. A thread read before is read again when the listing counts a different number of
        // replies than its record: the listing gives the latest reply's time only to the second, so a time compared with the
        // record's would find every thread new at every poll. A thread never read is read when its first message is new, or
        // when its latest reply is not older than the channel's last read or could not be told; the record then written keeps
        // it from being read again until a reply comes, and keeps a reply from being read twice.
        var threads = new List<(ChannelWork Work, SlackPost Parent, SlackTs? From)>();
        foreach (var w in work)
        {
            foreach (var post in w.Posts.Where(p => p.Replies > 0))
            {
                var record = since.TryGetValue(ThreadOf(w.Channel, post.Ts), out var t) ? ThreadMark.TryParse(t.Value) : null;
                var read = record is { } known
                    ? known.Replies != post.Replies
                    : post.Ts > w.Mark.Seen || post.LatestReply is not { } latest || latest > w.Mark.Seen.Instant.AddSeconds(-1);
                if (read)
                {
                    threads.Add((w, post, post.Ts > w.Mark.Seen ? record?.Newest : record?.Newest ?? w.Mark.Seen));
                }
            }
        }

        var threadPages = await ReadAllAsync(
            [.. threads.Select(t => new SlackRead(t.Work.Channel, t.Parent.Ts, t.From, null))], calls, cancellationToken).ConfigureAwait(false);
        if (threadPages.Failure is { } threadFailure)
        {
            return Done(FeedPoll.Failed(threadFailure.Kind, threadFailure.Detail), calls);
        }

        foreach (var (w, parent, from) in threads)
        {
            var key = ThreadOf(w.Channel, parent.Ts);
            var pages = threadPages.Pages![Key(w.Channel, parent.Ts)];
            if (pages.FirstOrDefault(page => page.Failure is not null) is { Failure: { } refused })
            {
                answers.Add(SourcePoll.Failed(key, refused.Kind, refused.Detail));
                continue;
            }

            var posts = pages.SelectMany(page => page.Posts).Where(p => !p.IsMembershipEvent).DistinctBy(p => p.Ts).OrderBy(p => p.Ts).ToList();
            var first = posts.FirstOrDefault(p => p.Ts == parent.Ts) ?? parent;
            var replies = posts.Where(p => p.Ts != parent.Ts).ToList();
            var fresh = replies.Where(p => from is not { } f || p.Ts > f).ToList();
            var parentIsNew = parent.Ts > w.Mark.Seen;
            var newest = replies.Count == 0 ? from ?? parent.Ts : SlackTs.Max(replies.Max(p => p.Ts), from ?? parent.Ts);
            var mark = new Watermark(new ThreadMark(newest, parent.Replies).ToString());
            if (fresh.Count == 0 && !parentIsNew)
            {
                answers.Add(SourcePoll.Ok(key, mark));
                continue;
            }

            List<SlackPost> lines = [first, .. replies.Where(p => from is { } f && p.Ts <= f), .. fresh];
            var isNew = new HashSet<SlackTs>(fresh.Select(p => p.Ts));
            if (parentIsNew)
            {
                isNew.Add(parent.Ts);
            }

            var header = $"Thread started by {AuthorOf(first, people)} on {Local(first.Ts).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
            answers.Add(SourcePoll.Ok(key, mark,
                Excerpt(w, header, $"Slack #{w.Name}, thread of {Local(first.Ts).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}", lines, isNew, people)));
        }

        // The new messages outside threads, one text per day; the channel's record moves to the newest message listed.
        foreach (var w in work)
        {
            var loose = w.Posts.Where(p => p.Ts > w.Mark.Seen && p.Replies == 0 && !p.IsMembershipEvent).OrderBy(p => p.Ts).ToList();
            foreach (var day in loose.GroupBy(p => DateOnly.FromDateTime(Local(p.Ts).DateTime)))
            {
                var date = day.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var posts = day.ToList();
                answers.Add(SourcePoll.Ok(DayOf(w.Channel, day.Key), new Watermark(posts[^1].Ts.ToString()),
                    Excerpt(w, $"Messages of {date} outside threads", $"Slack #{w.Name}, messages of {date}", posts,
                        posts.Select(p => p.Ts).ToHashSet(), people)));
            }

            var seen = w.Posts.Count == 0 ? w.Mark.Seen : SlackTs.Max(w.Mark.Seen, w.Posts.Max(p => p.Ts));
            answers.Add(SourcePoll.Ok(ChannelOf(w.Channel), (w.Mark with { Seen = seen, ReadAt = nowInstant }).Write()) with
            {
                DisplayName = $"Slack #{w.Name}",
            });
        }

        return Done(FeedPoll.Ok([.. answers]), calls);
    }

    private static FeedPoll Done(FeedPoll poll, List<ProviderCall> calls) => poll with { Calls = [.. calls], Operation = LlmOperation.ReadSlack };

    private static SourcePoll Place(string channel, SlackTs now) =>
        SourcePoll.Ok(ChannelOf(channel), new Mark(now, now, now.Instant).Write());

    // The channels listed, a name resolved to its id once; a name that is none of the user's channels fails on its own.
    private async Task<(List<string> Channels, List<SourcePoll> Failed, SourceFailure? Failure)> ChannelsAsync(
        List<ProviderCall> calls, CancellationToken cancellationToken)
    {
        var names = _options.Channels.Where(c => !ChannelId().IsMatch(c)).Select(c => c.TrimStart('#')).Where(n => !_named.ContainsKey(n)).ToList();
        if (names.Count > 0)
        {
            var listed = await _reader.ChannelsAsync(names, cancellationToken).ConfigureAwait(false);
            calls.AddRange(listed.Calls);
            if (listed.Value is null)
            {
                return ([], [], listed.Failure);
            }

            for (var i = 0; i < names.Count; i++)
            {
                if (listed.Value[i].FirstOrDefault(c => string.Equals(c.Name, names[i], StringComparison.OrdinalIgnoreCase)) is { } found)
                {
                    _named[names[i]] = found.Id;
                }
            }
        }

        var channels = new List<string>();
        var failed = new List<SourcePoll>();
        foreach (var entry in _options.Channels)
        {
            if (ChannelId().IsMatch(entry))
            {
                channels.Add(entry);
            }
            else if (_named.TryGetValue(entry.TrimStart('#'), out var id))
            {
                channels.Add(id);
            }
            else
            {
                failed.Add(SourcePoll.Failed(new SourceKey(ChannelPrefix + "#" + entry.TrimStart('#')), SourceFailureKind.NotFound,
                    $"You are a member of no Slack channel named #{entry.TrimStart('#')}: check Sources:Slack:Channels, or join it in Slack."));
            }
        }

        return ([.. channels.Distinct(StringComparer.Ordinal)], failed, null);
    }

    // Every read to its last page, or MostPages; the pages of each read by its channel, or its channel and thread.
    private async Task<(Dictionary<string, List<SlackPage>>? Pages, SourceFailure? Failure)> ReadAllAsync(
        IReadOnlyList<SlackRead> reads, List<ProviderCall> calls, CancellationToken cancellationToken)
    {
        var pages = reads.ToDictionary(r => Key(r.Channel, r.Thread), _ => new List<SlackPage>(), StringComparer.Ordinal);
        var pending = reads.ToList();
        for (var round = 0; pending.Count > 0 && round < MostPages; round++)
        {
            var answer = await _reader.ReadAsync(pending, cancellationToken).ConfigureAwait(false);
            calls.AddRange(answer.Calls);
            if (answer.Value is null)
            {
                return (null, answer.Failure);
            }

            pending = [];
            foreach (var page in answer.Value)
            {
                pages[Key(page.Read.Channel, page.Read.Thread)].Add(page);
                if (page.Failure is null && page.Next is { } next)
                {
                    pending.Add(page.Read with { Cursor = next });
                }
            }
        }

        return (pages, null);
    }

    private static string Key(string channel, SlackTs? thread) => thread is { } t ? channel + "/" + t : channel;

    private SourceExcerpt Excerpt(
        ChannelWork w, string header, string context, IReadOnlyList<SlackPost> posts, HashSet<SlackTs> isNew, IReadOnlyList<Person> people)
    {
        var names = posts.Where(p => p.AuthorId is not null).GroupBy(p => p.AuthorId!).ToDictionary(g => g.Key, g => AuthorOf(g.First(), people), StringComparer.Ordinal);
        string? NameOf(string id) => names.TryGetValue(id, out var name) ? name : id == _me!.Id ? _me.Name : null;
        var text = new StringBuilder()
            .Append("Channel: #").Append(w.Name).Append('\n')
            .Append("Posting as: ").Append(_me!.Name).Append('\n')
            .Append(header).Append("\n\n");
        var mentions = new List<ReportedMention>();
        foreach (var post in posts)
        {
            var line = SlackText.Write(post.Lines, NameOf);
            var author = AuthorOf(post, people);
            var fresh = isNew.Contains(post.Ts);
            text.Append('[').Append(Local(post.Ts).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append("] ")
                .Append(author).Append(fresh ? " (new): " : ": ").Append(line).Append('\n');
            if (fresh && post.AuthorId != _me.Id && SlackText.Mentioned(post.Lines).Contains(_me.Id))
            {
                mentions.Add(new ReportedMention($"message/{w.Channel}/{post.Ts}", author, post.Ts.Instant, line));
            }
        }

        var last = posts.Where(p => isNew.Contains(p.Ts)).Select(p => p.Ts).DefaultIfEmpty(posts[^1].Ts).Max();
        return new SourceExcerpt(SourceKind.SlackThread, Local(last), context, text.ToString().TrimEnd('\n'), Mentions: mentions);
    }

    private string AuthorOf(SlackPost post, IReadOnlyList<Person> people) =>
        post.AuthorEmail is { } email && people.FirstOrDefault(p => string.Equals(p.Address, email, StringComparison.OrdinalIgnoreCase)) is { } person
            ? person.Name
            : post.AuthorId is { } id && _me is { } me && id == me.Id ? me.Name : post.AuthorName;

    private DateTimeOffset Local(SlackTs ts) => TimeZoneInfo.ConvertTime(ts.Instant, _options.UserZone);

    private static SlackTs Max(SlackTs a, SlackTs b) => SlackTs.Max(a, b);

    private static SlackTs Min(SlackTs a, SlackTs b) => a <= b ? a : b;

    [GeneratedRegex("^[CG][A-Z0-9]{4,}$", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelId();

    // A thread's record: its newest reply read, and how many replies the listing counted when it was read; written
    // "{ts} {count}".
    private readonly record struct ThreadMark(SlackTs Newest, int Replies)
    {
        public static ThreadMark? TryParse(string text)
        {
            var parts = text.Split(' ');
            return parts.Length == 2 && SlackTs.TryParse(parts[0]) is { } newest
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var replies)
                ? new ThreadMark(newest, replies)
                : null;
        }

        public override string ToString() => Newest + " " + Replies.ToString(CultureInfo.InvariantCulture);
    }

    private sealed record ChannelWork(string Channel, string Name, Mark Mark, IReadOnlyList<SlackPost> Posts);

    // A channel's record: where reading started, the newest message listed, and when it was last read.
    private sealed record Mark(SlackTs Start, SlackTs Seen, DateTimeOffset ReadAt)
    {
        public Watermark Write() => new(JsonSerializer.Serialize(new Stored(Start.ToString(), Seen.ToString(), ReadAt)));

        public static Mark? Read(Watermark watermark)
        {
            try
            {
                var stored = JsonSerializer.Deserialize<Stored>(watermark.Value);
                return stored is not null && SlackTs.TryParse(stored.Start) is { } start && SlackTs.TryParse(stored.Seen) is { } seen
                    ? new Mark(start, seen, stored.ReadAt)
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private sealed record Stored(string Start, string Seen, DateTimeOffset ReadAt);
    }
}
