using Loom.Core.Extraction;
using Loom.Core.Plans;

namespace Loom.Core.Intake;

/// <summary>
/// A polled source of texts: Claude Code sessions now, PR threads and
/// chats later. The core pulls: each poll hands the feed the read position it stored for every source of that feed,
/// and the feed answers with what is new since then. The feed holds no read position of its own.
/// </summary>
public interface ISourceFeed
{
    /// <summary>
    /// The feed's stable name, stored with the record of every source it reports, and the key under which a failure
    /// of the whole feed is recorded (for example the folder it reads is missing).
    /// </summary>
    SourceKey Name { get; }

    /// <summary>
    /// The feed's name in plain words, as a notice's title names it ("Claude Code sessions"); the
    /// technical <see cref="Name"/> stays behind the notice's "Details".
    /// </summary>
    string DisplayName { get; }

    /// <summary>
    /// The web page of a source this feed reports, when it is a pull request or a work item: a pure function of its key, so no call is made; null for a key the feed did not write or a source with no page.
    /// </summary>
    string? WebUrl(SourceKey source);

    /// <summary>
    /// The folder a source this feed reports is grouped under in the panel's folder view: the project or
    /// repository it belongs to, from its key or from the <paramref name="context"/> the feed wrote for its text. No
    /// service is called: a feed may look in its own local folder, once per source, and must answer quickly when that
    /// folder cannot be read. Null for a key the feed did not write or a source it cannot place.
    /// </summary>
    string? Folder(SourceKey source, string context);

    /// <summary>
    /// The record of the source whose means this feed reads through, when it shares them: the Linear issue feed reads through the Linear tracker's key or connector. A failure saying the
    /// means are missing (<see cref="SourceFailureKinds.IsConnectorGone"/>) is then recorded on that record and
    /// noticed at once, so that one cause gives one notice, as the Teams chats' on the calendar's record; the feed answering again ends it. Null, the default: every failure is the feed's own.
    /// </summary>
    SourceKey? MeansRecord => null;

    /// <summary>
    /// Reads what is new in every source of the feed since <paramref name="since"/>, the watermarks the core committed
    /// for the sources this feed reported before. A source absent from the answer has nothing new.
    /// </summary>
    /// <param name="since">The watermarks the core committed for the sources this feed reported before.</param>
    /// <param name="openPlanReferences">
    /// The references of open plans: the resolved references of the work items that a pending step
    /// of a confirmed plan not in shadow mode references or waits on, of every tracker, each once. Only the core knows
    /// which plans are open; a feed whose set of sources depends on them (the Azure DevOps work items) reads
    /// those of its own tracker, and every other feed ignores them.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<FeedPoll> PollAsync(
        IReadOnlyDictionary<SourceKey, Watermark> since,
        IReadOnlyCollection<ResolvedReference> openPlanReferences,
        CancellationToken cancellationToken);

    /// <summary>
    /// The read as the core asks for it, with when the poll started, the same for every feed of the poll however long the
    /// feeds before this one took. A feed that keeps an interval of its own counts it from there. The default ignores it.
    /// </summary>
    /// <param name="pollStarted">When the poll started.</param>
    /// <param name="since">The watermarks, as the other overload receives them.</param>
    /// <param name="openPlanReferences">The references of open plans, as the other overload receives them.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<FeedPoll> PollAsync(
        DateTimeOffset pollStarted,
        IReadOnlyDictionary<SourceKey, Watermark> since,
        IReadOnlyCollection<ResolvedReference> openPlanReferences,
        CancellationToken cancellationToken) => PollAsync(since, openPlanReferences, cancellationToken);

    /// <summary>
    /// Where every source of the feed starts. Asked on the feed's first read, and when reading is switched on again.
    /// The answer is committed as a poll's answer is. A session feed places existing sessions at their ends with
    /// no excerpts. A feed that answers with no positions reads its sources from their starts on the next poll.
    /// </summary>
    /// <param name="openPlanReferences">The references of open plans, as <see cref="PollAsync"/> receives them.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<FeedPoll> BaselineAsync(IReadOnlyCollection<ResolvedReference> openPlanReferences, CancellationToken cancellationToken);
}

/// <summary>
/// A read position, opaque to the core: the feed writes it, the core stores it and hands it back.
/// </summary>
public readonly record struct Watermark
{
    public Watermark(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Value = value;
    }

    public string Value { get; }

    public override string ToString() => Value;
}

/// <summary>
/// What one poll of a feed returned: either one answer per source that has something new, or a failure of the whole
/// feed, which carries no state.
/// </summary>
/// <param name="Sources">One answer per source with something new; empty when the feed failed.</param>
/// <param name="Failure">Why the whole feed could not be read, or null.</param>
public sealed record FeedPoll(IReadOnlyList<SourcePoll> Sources, SourceFailure? Failure)
{
    public static FeedPoll Ok(params SourcePoll[] sources) => new(sources, null);

    public static FeedPoll Failed(SourceFailureKind kind, string detail) => new([], new SourceFailure(kind, detail));

    /// <summary>
    /// The provider calls the read cost, failed or not: one per Claude Code run of a
    /// feed that reads through a connector, none for a feed that reads over HTTP or from disk. They serve no excerpt. The core
    /// records them under <see cref="Operation"/>.
    /// </summary>
    public IReadOnlyList<ProviderCall> Calls { get; init; } = [];

    /// <summary>
    /// The operation <see cref="Calls"/> served: <see cref="LlmOperation.ReadLinear"/> by default, the Linear issue feed's,
    /// as a work tracker's calls are; <see cref="LlmOperation.ReadSlack"/> for the Slack channels.
    /// </summary>
    public LlmOperation Operation { get; init; } = LlmOperation.ReadLinear;
}

/// <summary>
/// What one poll read from one source: <c>Ok(observations, watermark)</c> or <c>Failed(kind, detail)</c>.
/// A source fails on its own, so that one unreadable session does not stop the others.
/// </summary>
/// <param name="Source">The source.</param>
/// <param name="Excerpts">The new texts to analyse; empty when only bookkeeping was added.</param>
/// <param name="Watermark">Where the next read starts; null when the read failed.</param>
/// <param name="Failure">Why the source could not be read, or null.</param>
/// <param name="DisplayName">
/// The source in plain words, as the feed that minted its key names it ("Azure DevOps pull request 1301"), so that a notice
/// about it names it so; null when the feed cannot name it at this read, and the core then keeps
/// the words of an earlier read.
/// </param>
public sealed record SourcePoll(
    SourceKey Source, IReadOnlyList<SourceExcerpt> Excerpts, Watermark? Watermark, SourceFailure? Failure, string? DisplayName = null)
{
    public static SourcePoll Ok(SourceKey source, Watermark watermark, params SourceExcerpt[] excerpts) =>
        new(source, excerpts, watermark, null);

    public static SourcePoll Failed(SourceKey source, SourceFailureKind kind, string detail) =>
        new(source, [], null, new SourceFailure(kind, detail));
}

/// <summary>One text a feed observed, to be stored as an excerpt and analysed.</summary>
/// <param name="Kind">The kind of source, as told to the extraction.</param>
/// <param name="Timestamp">When the source wrote the text; relative dates are resolved against it.</param>
/// <param name="Context">Metadata about the source, never a judgement about the text.</param>
/// <param name="Text">The text itself.</param>
/// <param name="Origin">
/// The repository and branch the text was written in, when the feed knows them for certain;
/// null otherwise.
/// </param>
/// <param name="Item">
/// For a PR thread or a work item's description and comments: the PR or work item the text was
/// written on, as its work tracker resolves it, so that the core can tell which plans reference it and a
/// mention's source is named by it. Null for any other source. The store keeps it in the column <c>pull_request</c>.
/// </param>
/// <param name="UserComments">
/// For a PR thread or a work item: the text of each comment in it written by the user, as the
/// text writes it, the author told by the user's identity on the tracker, never by a name in the text. Null
/// or empty when the feed reports none.
/// </param>
/// <param name="Mentions">
/// For a PR thread or a work item: each comment in the text that names the user in person by their identity on the tracker
/// and is new in this read, so that loom keeps it and checks it against the conditions bound to mentions. A comment sent again because its thread is sent whole is not reported again. Null or empty when
/// the feed reports none.
/// </param>
public sealed record SourceExcerpt(
    SourceKind Kind,
    DateTimeOffset Timestamp,
    string Context,
    string Text,
    GitOrigin? Origin = null,
    ResolvedReference? Item = null,
    IReadOnlyList<string>? UserComments = null,
    IReadOnlyList<ReportedMention>? Mentions = null);

/// <summary>
/// A comment that mentions the user in person, as a feed reports it with its excerpt: on
/// Azure DevOps a comment holding <c>@&lt;id&gt;</c> with the user's id, on GitHub one holding <c>@login</c> with the
/// token user's login. A group or team named, the user's name as plain text and the user's own comments are not mentions.
/// </summary>
/// <param name="CommentId">
/// The tracker's id of the comment, unique within its source and opaque to the core: <c>{thread}/{comment}</c> on an Azure
/// DevOps PR, <c>comment/{id}</c> on an Azure DevOps work item, <c>issue-comment/{id}</c>,
/// <c>review-comment/{id}</c> or <c>review/{id}</c> on GitHub.
/// </param>
/// <param name="Author">The comment's author, as the transcript names them.</param>
/// <param name="WrittenAt">When the comment was written (published, created or submitted); an edit does not change it.</param>
/// <param name="Text">The comment's text as the transcript writes it, mentions resolved to names.</param>
public sealed record ReportedMention(string CommentId, string Author, DateTimeOffset WrittenAt, string Text);

/// <summary>
/// Where an excerpt was written: the URL of the <c>origin</c> remote of the repository its human
/// turns ran in, and their branch when they all ran on one. Read from the files on disk; the feed does not interpret the
/// URL, the work tracker does.
/// </summary>
/// <param name="RemoteUrl">
/// The <c>origin</c> remote's URL as the repository's configuration writes it, without the credentials it may carry.
/// </param>
/// <param name="Branch">The branch, without <c>refs/heads/</c>; null when the turns ran on different branches.</param>
public sealed record GitOrigin(string RemoteUrl, string? Branch)
{
    /// <summary>
    /// The <c>origin</c> remote's URL with no credentials. Taken out here, so that no origin can hold them whichever feed
    /// read it: an origin is stored with its excerpt and shown by <c>list_excerpts</c>.
    /// </summary>
    public string RemoteUrl { get; } = WithoutCredentials(RemoteUrl);

    // Over HTTP the user name goes too, since a token can be written alone in its place. Over any other scheme only the
    // password goes: the user of ssh://git@host is part of the address. The short form git@host:path has no password.
    private static string WithoutCredentials(string url)
    {
        const string SchemeEnd = "://";
        var scheme = url.IndexOf(SchemeEnd, StringComparison.Ordinal);
        if (scheme < 0)
        {
            return url;
        }

        var start = scheme + SchemeEnd.Length;
        var length = url.AsSpan(start).IndexOfAny('/', '?', '#');
        var authority = length < 0 ? url.AsSpan(start) : url.AsSpan(start, length);
        var at = authority.LastIndexOf('@');
        if (at < 0)
        {
            return url;
        }

        var overHttp = url.AsSpan(0, scheme).Trim().StartsWith("http", StringComparison.OrdinalIgnoreCase);
        var password = authority[..at].IndexOf(':');
        return overHttp ? string.Concat(url.AsSpan(0, start), url.AsSpan(start + at + 1))
            : password < 0 ? url
            : string.Concat(url.AsSpan(0, start + password), url.AsSpan(start + at));
    }
}

/// <summary>Why a source could not be read.</summary>
public sealed record SourceFailure(SourceFailureKind Kind, string Detail);

/// <summary>The closed set of failure reasons of a source.</summary>
public enum SourceFailureKind
{
    Unreachable,
    Credentials,
    NotAvailable,
    NotFound,
    FormatNotUnderstood,

    /// <summary>
    /// A connector call stopped at its init because Claude Code offered a tool outside loom's reads. Kept apart
    /// from <see cref="NotAvailable"/>: a connector merely absent as the other transcript source is silent,
    /// while this refusal is a failure noticed in either role. For the Microsoft 365 connector the core treats it as it
    /// treats <see cref="NotAvailable"/>.
    /// </summary>
    NotReadOnly,
}

/// <summary>What the failure kinds say beyond their name.</summary>
public static class SourceFailureKinds
{
    /// <summary>
    /// Whether <paramref name="kind"/> says the connector is gone: not available, or stopped at its init by the read-only guard.
    /// Every place that asks whether a connector is gone asks it of both
    /// kinds; the record keeps the kind it was given.
    /// </summary>
    public static bool IsConnectorGone(this SourceFailureKind kind) =>
        kind is SourceFailureKind.NotAvailable or SourceFailureKind.NotReadOnly;
}

/// <summary>
/// A source whose last read failed, as <see cref="Application.LoomApp.GetStatusAsync"/> reports it. The notice raised
/// after the third consecutive failure is a decision of its own.
/// </summary>
/// <param name="Source">The source, or the feed when the whole feed failed.</param>
/// <param name="Kind">Why the last read failed.</param>
/// <param name="Detail">What the feed said about it.</param>
/// <param name="ConsecutiveFailures">Reads failed in a row; the first success clears the record.</param>
/// <param name="LastFailedAt">When the last read failed.</param>
public sealed record SourceHealth(
    SourceKey Source,
    SourceFailureKind Kind,
    string Detail,
    int ConsecutiveFailures,
    DateTimeOffset LastFailedAt);
