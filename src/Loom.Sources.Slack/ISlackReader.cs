using Loom.Core.Extraction;
using Loom.Core.Intake;

namespace Loom.Sources.Slack;

/// <summary>
/// How the Slack feed reads Slack: who the user is, which listed names are which channels, and pages of channels and
/// threads. The feed picks what to read, writes the texts and moves the watermarks; the reader only reads, read-only, and
/// answers typed data with the provider calls it cost.
/// </summary>
internal interface ISlackReader
{
    /// <summary>The user as Slack knows them.</summary>
    Task<SlackAnswer<SlackMe>> MeAsync(CancellationToken cancellationToken);

    /// <summary>The channels the user is a member of whose names start with each of <paramref name="names"/>, one list per name.</summary>
    Task<SlackAnswer<IReadOnlyList<IReadOnlyList<SlackChannel>>>> ChannelsAsync(IReadOnlyList<string> names, CancellationToken cancellationToken);

    /// <summary>One page per read of <paramref name="reads"/>, in the order asked; a read Slack refuses is a page with its failure.</summary>
    Task<SlackAnswer<IReadOnlyList<SlackPage>>> ReadAsync(IReadOnlyList<SlackRead> reads, CancellationToken cancellationToken);
}

/// <summary>One answer of <see cref="ISlackReader"/>: the value, or why Slack could not be read, with the calls it cost.</summary>
internal sealed record SlackAnswer<T>(T? Value, SourceFailure? Failure, IReadOnlyList<ProviderCall> Calls)
    where T : class;

/// <summary>The user as Slack knows them.</summary>
/// <param name="Id">The member id, <c>U…</c>: the author of the user's own messages and the target of a mention of the user.</param>
/// <param name="Name">The name Slack shows for the user.</param>
internal sealed record SlackMe(string Id, string Name);

/// <summary>A channel the user is a member of.</summary>
internal sealed record SlackChannel(string Id, string Name);

/// <summary>
/// One page to read: a channel's messages outside threads and the first message of each thread, newest first, or a thread's first
/// message and its replies, oldest first.
/// </summary>
/// <param name="Channel">The channel's id.</param>
/// <param name="Thread">The timestamp of the thread's first message; null to read the channel.</param>
/// <param name="Oldest">Only what was written after it; null for everything.</param>
/// <param name="Cursor">The page after the one that gave this cursor; null for the first.</param>
internal sealed record SlackRead(string Channel, SlackTs? Thread, SlackTs? Oldest, string? Cursor);

/// <summary>One page read.</summary>
/// <param name="Read">What was asked.</param>
/// <param name="ChannelName">The channel's name, without <c>#</c>, as the page gives it; null when it gave none.</param>
/// <param name="Posts">Its messages: a channel's newest first, a thread's first message then its replies.</param>
/// <param name="Next">The cursor of the next page; null on the last.</param>
/// <param name="Failure">Why Slack refused the read; null when it did not.</param>
internal sealed record SlackPage(SlackRead Read, string? ChannelName, IReadOnlyList<SlackPost> Posts, string? Next, SourceFailure? Failure);

/// <summary>One message as a page gives it.</summary>
/// <param name="Ts">Its timestamp, its id in the channel.</param>
/// <param name="AuthorId">Its author's member id; null when the page gives none.</param>
/// <param name="AuthorName">Its author's name as Slack shows it.</param>
/// <param name="AuthorEmail">Its author's address; null when the page gives none.</param>
/// <param name="Lines">Its text, line by line, in Slack's markup.</param>
/// <param name="Replies">How many replies its thread holds, on a thread's first message; zero otherwise.</param>
/// <param name="LatestReply">
/// When its thread's latest reply was written, to the second, on a thread's first message; null when there is none or its time
/// zone could not be told.
/// </param>
internal sealed record SlackPost(
    SlackTs Ts, string? AuthorId, string AuthorName, string? AuthorEmail, IReadOnlyList<string> Lines, int Replies, DateTimeOffset? LatestReply)
{
    /// <summary>How an author with no name is written.</summary>
    public const string UnknownAuthor = "unknown user";

    /// <summary>
    /// A join or leave of the channel, which Slack writes as a message of its author's that starts by naming the author, in the
    /// workspace's language: one line that starts with the author's own mention.
    /// </summary>
    public bool IsMembershipEvent =>
        AuthorId is { } author && Lines.Count == 1 && Lines[0].StartsWith("<@" + author, StringComparison.Ordinal);
}
