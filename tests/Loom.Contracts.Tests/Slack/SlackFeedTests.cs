using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.People;
using Loom.Core.Plans;
using Loom.Sources.Slack;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.Slack;

/// <summary>
/// The contract of the Slack feed over a reader in memory (<see cref="FakeSlackReader"/>): what it reads and when, what it
/// leaves out, its read positions over polls, its failures and the calls it reports. Every name and message is made up.
/// </summary>
public sealed class SlackFeedTests
{
    private const string General = "C0FOO";
    private const string Other = "C0BAR";
    private const string Bar = "U0BAR";
    private const string Baz = "U0BAZ";
    private const string Me = FakeSlackReader.MeId;

    /// <summary>A fixed +01:00 zone, so that no test depends on the OS time zone database.</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    private static readonly TimeSpan Every = TimeSpan.FromMinutes(15);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 18, 8, 0, 0, TimeSpan.Zero));
    private readonly FakeSlackReader _slack = new FakeSlackReader().Channel(General, "foo-team").Channel(Other, "bar-team");
    private readonly Dictionary<SourceKey, Watermark> _since = [];
    private DateTimeOffset _pollStarted = new(2026, 12, 18, 8, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SlackFeed Feed(IReadOnlyList<Person>? people = null, params string[] channels) =>
        new(_slack, new SlackFeedOptions(channels.Length == 0 ? [General] : channels, Every, Zone), _time,
            people is null ? null : _ => Task.FromResult(people));

    // The core's part, as LoomApp does it: the baseline once, then polls, each answer's watermark kept.
    private async Task<FeedPoll> BaselineAsync(SlackFeed feed)
    {
        var poll = await feed.BaselineAsync([], Ct);
        Keep(poll);
        return poll;
    }

    private async Task<FeedPoll> PollAsync(SlackFeed feed)
    {
        var poll = await feed.PollAsync(new Dictionary<SourceKey, Watermark>(_since), [], Ct);
        Keep(poll);
        return poll;
    }

    private void Keep(FeedPoll poll)
    {
        foreach (var source in poll.Sources.Where(s => s.Watermark is not null))
        {
            _since[source.Source] = source.Watermark!.Value;
        }
    }

    private static List<SourceExcerpt> Excerpts(FeedPoll poll) => [.. poll.Sources.SelectMany(s => s.Excerpts)];

    private DateTimeOffset Later(int minutes)
    {
        _time.Advance(TimeSpan.FromMinutes(minutes));
        return _time.GetUtcNow();
    }

    // Past the interval, so that the next poll reads.
    private void Due() => _time.Advance(Every);

    // The thread reads the feed asked for so far.
    private int ThreadReads() => _slack.Reads.Count(r => r.Thread is not null);

    [Fact]
    public async Task The_baseline_places_each_channel_at_now_and_reads_nothing_of_its_past()
    {
        _slack.Post(General, _time.GetUtcNow().AddMinutes(-60), Bar, "Bar Example", "Old news.");

        var baseline = await BaselineAsync(Feed());
        Due();
        var poll = await PollAsync(Feed());

        Assert.Equal(SlackFeed.ChannelOf(General), Assert.Single(baseline.Sources).Source);
        Assert.Empty(Excerpts(poll));
        Assert.Equal(LlmOperation.ReadSlack, poll.Operation);
    }

    [Fact]
    public async Task A_new_thread_is_one_text_its_messages_marked_new_and_read_once()
    {
        await BaselineAsync(Feed());
        var root = _slack.Post(General, Later(1), Bar, "Bar Example", "Can someone review the deploy checklist by Friday?");
        _slack.Reply(General, root, Later(1), Me, "Foo Example", "Sure\nI'll review it on Thursday");
        Due();

        var poll = await PollAsync(Feed());
        var threadReads = ThreadReads();
        Due();
        var again = await PollAsync(Feed());

        Assert.Equal(1, threadReads);
        Assert.Equal(threadReads, ThreadReads());
        var excerpt = Assert.Single(Excerpts(poll));
        Assert.Equal(SourceKind.SlackThread, excerpt.Kind);
        Assert.Equal(
            "Channel: #foo-team\nPosting as: Foo Example\nThread started by Bar Example on 2026-12-18\n\n"
            + "[2026-12-18 09:01] Bar Example (new): Can someone review the deploy checklist by Friday?\n"
            + "[2026-12-18 09:02] Foo Example (new): Sure / I'll review it on Thursday",
            excerpt.Text);
        Assert.Equal("Slack #foo-team, thread of 2026-12-18", excerpt.Context);
        Assert.Contains(poll.Sources, s => s.Source == SlackFeed.ThreadOf(General, root));
        Assert.Empty(Excerpts(again));
    }

    [Fact]
    public async Task A_quiet_thread_is_not_read_again_until_a_reply_comes()
    {
        await BaselineAsync(Feed());
        var root = _slack.Post(General, Later(1), Bar, "Bar Example", "Who takes the release?");
        _slack.Reply(General, root, Later(1), Baz, "Baz Example", "I do.");
        List<int> perPoll = [];
        for (var i = 0; i < 6; i++)
        {
            Due();
            var before = ThreadReads();
            await PollAsync(Feed());
            perPoll.Add(ThreadReads() - before);
        }

        _slack.Reply(General, root, Later(1), Bar, "Bar Example", "Thanks.");
        Due();
        var before2 = ThreadReads();
        var text = Assert.Single(Excerpts(await PollAsync(Feed()))).Text;

        // The listing gives the latest reply only to the second: the thread is read once, then only when a reply comes.
        Assert.Equal([1, 0, 0, 0, 0, 0], perPoll);
        Assert.Equal(1, ThreadReads() - before2);
        Assert.Contains("Bar Example (new): Thanks.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Baz Example (new)", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_thread_refused_at_its_first_read_is_read_later_with_all_of_it_new(bool laterMessage)
    {
        await BaselineAsync(Feed());
        var root = _slack.Post(General, Later(1), Bar, "Bar Example", "Who takes the release?");
        _slack.Reply(General, root, Later(1), Baz, "Baz Example", "I do.");
        if (laterMessage)
        {
            _slack.Post(General, Later(1), Bar, "Bar Example", "Lunch is here.");
        }

        _slack.RefusesThread = _ => true;
        List<FeedPoll> refused = [];
        for (var i = 0; i < 2; i++)
        {
            Due();
            refused.Add(await PollAsync(Feed()));
        }

        _slack.RefusesThread = null;
        Due();
        var read = await PollAsync(Feed());
        var threadReads = ThreadReads();
        Due();
        var quiet = await PollAsync(Feed());

        // The rest of the channel is read meanwhile, once, and the refusal is the thread's own.
        Assert.Equal(laterMessage ? 1 : 0, refused.SelectMany(Excerpts).Count(e => e.Text.Contains("Lunch is here.", StringComparison.Ordinal)));
        Assert.All(refused, p => Assert.Equal(SlackFeed.ThreadOf(General, root), Assert.Single(p.Sources, s => s.Failure is not null).Source));
        var text = Assert.Single(Excerpts(read)).Text;
        Assert.Contains("Bar Example (new): Who takes the release?", text, StringComparison.Ordinal);
        Assert.Contains("Baz Example (new): I do.", text, StringComparison.Ordinal);
        Assert.Empty(Excerpts(quiet));
        Assert.Equal(threadReads, ThreadReads());
    }

    [Fact]
    public async Task A_refused_thread_waits_out_a_long_downtime_and_is_read_though_no_longer_listed()
    {
        _slack.PageSize = 1;
        await BaselineAsync(Feed());
        var root = _slack.Post(General, Later(1), Bar, "Bar Example", "Who takes the release?");
        _slack.Reply(General, root, Later(1), Baz, "Baz Example", "I do.");
        _slack.RefusesThread = _ => true;
        for (var i = 0; i < 2; i++)
        {
            _time.Advance(SlackFeed.ReplyWindow * 2);
            await PollAsync(Feed());
        }

        // Older than the reply window, and behind as many newer messages as a listing is read to.
        for (var i = 0; i < SlackFeed.MostPages; i++)
        {
            _slack.Post(General, Later(1), Bar, "Bar Example", $"Message {i}.");
        }

        _slack.RefusesThread = null;
        Due();

        var text = Assert.Single(Excerpts(await PollAsync(Feed())), e => e.Text.Contains("Thread started by", StringComparison.Ordinal)).Text;

        Assert.Contains("Bar Example (new): Who takes the release?", text, StringComparison.Ordinal);
        Assert.Contains("Baz Example (new): I do.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_thread_refused_for_good_is_left_after_the_most_refusals_and_holds_back_no_other()
    {
        await BaselineAsync(Feed());
        var root = _slack.Post(General, Later(1), Bar, "Bar Example", "Who takes the release?");
        _slack.Reply(General, root, Later(1), Baz, "Baz Example", "I do.");
        var other = _slack.Post(General, Later(1), Bar, "Bar Example", "Who sends the notes?");
        _slack.Reply(General, other, Later(1), Baz, "Baz Example", "I will.");
        _slack.RefusesThread = asked => asked == root;
        var thread = SlackFeed.ThreadOf(General, root);
        List<SourcePoll> answers = [];
        List<SourceExcerpt> texts = [];
        for (var i = 0; i < SlackFeed.MostRefusals; i++)
        {
            Due();
            var poll = await PollAsync(Feed());
            answers.Add(Assert.Single(poll.Sources, s => s.Source == thread));
            texts.AddRange(Excerpts(poll));
        }

        var threadReads = ThreadReads();
        Due();
        await PollAsync(Feed());
        var quietReads = ThreadReads();
        _slack.RefusesThread = null;
        _slack.Reply(General, root, Later(1), Bar, "Bar Example", "Thanks.");
        Due();
        var afterReply = Assert.Single(Excerpts(await PollAsync(Feed()))).Text;

        Assert.All(answers.SkipLast(1), a => Assert.Equal("Slack #foo-team, thread of 2026-12-18", a.Failure is null ? null : a.DisplayName));
        Assert.Null(answers[^1].Failure);
        Assert.Contains("Baz Example (new): I will.", Assert.Single(texts).Text, StringComparison.Ordinal);
        Assert.Equal(threadReads, quietReads);
        Assert.Contains("Bar Example: Who takes the release?", afterReply, StringComparison.Ordinal);
        Assert.Contains("Baz Example (new): I do.", afterReply, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refused_thread_whose_replies_are_deleted_meanwhile_ends_its_failure(bool firstMessageToo)
    {
        await BaselineAsync(Feed());
        var root = _slack.Post(General, Later(1), Bar, "Bar Example", "Who takes the release?");
        var reply = _slack.Reply(General, root, Later(1), Baz, "Baz Example", "I do.");
        _slack.RefusesThread = _ => true;
        Due();
        await PollAsync(Feed());
        _slack.RefusesThread = null;
        _slack.Delete(General, reply);
        if (firstMessageToo)
        {
            _slack.Delete(General, root);
        }

        Due();
        var poll = await PollAsync(Feed());
        Due();
        var quiet = await PollAsync(Feed());

        Assert.Null(Assert.Single(poll.Sources, s => s.Source == SlackFeed.ThreadOf(General, root)).Failure);
        Assert.Equal(firstMessageToo ? 0 : 1, Excerpts(poll).Count(e => e.Text.Contains("(new): Who takes the release?", StringComparison.Ordinal)));
        Assert.Empty(Excerpts(quiet));
    }

    [Fact]
    public async Task A_refused_thread_whose_first_message_alone_is_deleted_still_gives_its_replies()
    {
        await BaselineAsync(Feed());
        var root = _slack.Post(General, Later(1), Bar, "Bar Example", "Who takes the release?");
        _slack.Reply(General, root, Later(1), Baz, "Baz Example", "I do.");
        _slack.RefusesThread = _ => true;
        Due();
        await PollAsync(Feed());
        _slack.RefusesThread = null;
        _slack.Delete(General, root);
        Due();

        var text = Assert.Single(Excerpts(await PollAsync(Feed()))).Text;

        Assert.EndsWith("Thread started on 2026-12-18\n\n[2026-12-18 09:02] Baz Example (new): I do.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_reply_is_read_later_even_when_another_deleted_leaves_the_count_as_it_was()
    {
        await BaselineAsync(Feed());
        var root = _slack.Post(General, Later(1), Bar, "Bar Example", "Who takes the release?");
        var first = _slack.Reply(General, root, Later(1), Baz, "Baz Example", "Not me.");
        Due();
        await PollAsync(Feed());
        _slack.Reply(General, root, Later(1), Baz, "Baz Example", "Fine, I do.");
        _slack.RefusesThread = _ => true;
        Due();
        await PollAsync(Feed());
        _slack.RefusesThread = null;
        _slack.Delete(General, first);
        Due();

        var text = Assert.Single(Excerpts(await PollAsync(Feed()))).Text;

        Assert.Contains("Bar Example: Who takes the release?", text, StringComparison.Ordinal);
        Assert.Contains("Baz Example (new): Fine, I do.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_channel_position_written_before_refused_threads_were_kept_is_still_read()
    {
        _since[SlackFeed.ChannelOf(General)] = new Watermark(
            """{"Start":"1797580800.000000","Seen":"1797580800.000000","ReadAt":"2026-12-18T08:00:00+00:00"}""");
        _slack.Post(General, Later(1), Bar, "Bar Example", "After the update.");
        Due();

        Assert.Contains("(new): After the update.", Assert.Single(Excerpts(await PollAsync(Feed()))).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_later_reply_to_a_thread_already_read_is_new_with_the_first_message_as_context()
    {
        await BaselineAsync(Feed());
        var root = _slack.Post(General, Later(1), Bar, "Bar Example", "Who sends the notes?");
        Due();
        await PollAsync(Feed());
        _slack.Reply(General, root, Later(1), Baz, "Baz Example", "I will.");
        Due();

        var text = Assert.Single(Excerpts(await PollAsync(Feed()))).Text;

        Assert.Contains("Bar Example: Who sends the notes?", text, StringComparison.Ordinal);
        Assert.Contains("Baz Example (new): I will.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Messages_outside_threads_are_one_text_per_day_and_joins_are_left_out()
    {
        await BaselineAsync(Feed());
        _slack.Post(General, Later(1), Bar, "Bar Example", $"<@{Bar}|Bar Example> joined the channel");
        _slack.Post(General, Later(1), Bar, "Bar Example", "Morning.");
        _slack.Post(General, Later(60 * 16), Baz, "Baz Example", "Next day.");
        Due();

        var excerpts = Excerpts(await PollAsync(Feed()));

        Assert.Equal(2, excerpts.Count);
        Assert.DoesNotContain(excerpts, e => e.Text.Contains("joined", StringComparison.Ordinal));
        Assert.StartsWith("Channel: #foo-team\nPosting as: Foo Example\nMessages of 2026-12-18 outside threads", excerpts[0].Text, StringComparison.Ordinal);
        Assert.Contains("Messages of 2026-12-19 outside threads", excerpts[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_channel_is_read_again_only_once_its_interval_has_passed()
    {
        await BaselineAsync(Feed());
        _slack.Post(General, Later(1), Bar, "Bar Example", "First.");
        Due();
        await PollAsync(Feed());
        var reads = _slack.Reads.Count;
        _slack.Post(General, Later(1), Bar, "Bar Example", "Second.");

        var early = await PollAsync(Feed());
        Due();
        var late = await PollAsync(Feed());

        Assert.Empty(early.Sources);
        Assert.Empty(early.Calls);
        Assert.Contains("Second.", Assert.Single(Excerpts(late)).Text, StringComparison.Ordinal);
        Assert.True(_slack.Reads.Count > reads);
    }

    [Fact]
    public async Task A_listing_starts_at_the_newest_message_listed_and_follows_its_pages()
    {
        _slack.PageSize = 2;
        await BaselineAsync(Feed());
        for (var i = 0; i < 5; i++)
        {
            _slack.Post(General, Later(1), Bar, "Bar Example", $"Message {i}.");
        }

        Due();
        var text = Assert.Single(Excerpts(await PollAsync(Feed()))).Text;

        Assert.Contains("Message 0.", text, StringComparison.Ordinal);
        Assert.Contains("Message 4.", text, StringComparison.Ordinal);
        Assert.Equal(3, _slack.Reads.Count(r => r.Thread is null));
        Assert.All(_slack.Reads, r => Assert.NotNull(r.Oldest));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_listing_longer_than_one_read_goes_on_at_the_next_reads_and_gives_every_message_once(bool oldestFirst)
    {
        _slack.PageSize = 1;
        _slack.ListsOldestFirst = oldestFirst;
        await BaselineAsync(Feed());
        var count = (SlackFeed.MostPages * 2) + 3;
        for (var i = 0; i < count; i++)
        {
            _slack.Post(General, Later(1), Bar, "Bar Example", $"Message {i:D2}.");
        }

        List<string> texts = [];
        for (var i = 0; i < 5; i++)
        {
            Due();
            var before = _slack.Reads.Count;
            var poll = await PollAsync(Feed());
            Assert.True(_slack.Reads.Count - before <= SlackFeed.MostPages);
            Assert.All(poll.Sources, s => Assert.Null(s.Failure));
            texts.AddRange(Excerpts(poll).Select(e => e.Text));
        }

        var all = string.Join('\n', texts);
        Assert.All(Enumerable.Range(0, count), i => Assert.Equal(2, all.Split($"(new): Message {i:D2}.").Length));
        Assert.Equal(3, texts.Count);
    }

    [Fact]
    public async Task What_is_written_while_a_long_listing_goes_on_is_read_once_it_ends()
    {
        _slack.PageSize = 1;
        await BaselineAsync(Feed());
        for (var i = 0; i < SlackFeed.MostPages + 1; i++)
        {
            _slack.Post(General, Later(1), Bar, "Bar Example", $"Message {i:D2}.");
        }

        List<string> texts = [];
        for (var i = 0; i < 4; i++)
        {
            Due();
            texts.AddRange(Excerpts(await PollAsync(Feed())).Select(e => e.Text));
            if (i == 0)
            {
                _slack.Post(General, _time.GetUtcNow(), Bar, "Bar Example", "Meanwhile.");
            }
        }

        var all = string.Join('\n', texts);
        Assert.Equal(2, all.Split("(new): Message 00.").Length);
        Assert.Equal(2, all.Split("(new): Meanwhile.").Length);
    }

    [Fact]
    public async Task The_rest_of_a_listing_refused_is_a_failure_that_ends_when_it_is_read()
    {
        _slack.PageSize = 1;
        await BaselineAsync(Feed());
        for (var i = 0; i < SlackFeed.MostPages + 1; i++)
        {
            _slack.Post(General, Later(1), Bar, "Bar Example", $"Message {i:D2}.");
        }

        Due();
        await PollAsync(Feed());
        _slack.RefusesCursors = true;
        Due();
        var refused = await PollAsync(Feed());
        _slack.RefusesCursors = false;
        Due();
        var read = await PollAsync(Feed());

        var failure = Assert.Single(refused.Sources, s => s.Failure is not null);
        Assert.Equal(SlackFeed.RestOf(General), failure.Source);
        Assert.Contains("since 2026-12-18 09:00", failure.Failure!.Detail, StringComparison.Ordinal);
        Assert.Contains("(new): Message 00.", Assert.Single(Excerpts(read)).Text, StringComparison.Ordinal);
        Assert.Null(Assert.Single(read.Sources, s => s.Source == SlackFeed.RestOf(General)).Failure);
    }

    [Fact]
    public async Task The_rest_of_a_listing_refused_for_good_is_left_after_the_most_refusals_and_the_channel_goes_on()
    {
        _slack.PageSize = 1;
        await BaselineAsync(Feed());
        for (var i = 0; i < SlackFeed.MostPages + 1; i++)
        {
            _slack.Post(General, Later(1), Bar, "Bar Example", $"Message {i:D2}.");
        }

        Due();
        await PollAsync(Feed());
        _slack.RefusesCursors = true;
        List<SourcePoll> rest = [];
        for (var i = 0; i < SlackFeed.MostRefusals; i++)
        {
            Due();
            rest.Add(Assert.Single((await PollAsync(Feed())).Sources, s => s.Source == SlackFeed.RestOf(General)));
        }

        _slack.PageSize = 100;
        _slack.Post(General, Later(1), Bar, "Bar Example", "Afterwards.");
        Due();
        var next = await PollAsync(Feed());
        var after = Assert.Single(Excerpts(next)).Text;
        _time.Advance(SlackFeed.ReplyWindow);
        var later = await PollAsync(Feed());

        // What was left out stays among the failing sources for a while: it was never read.
        Assert.DoesNotContain(next.Sources, s => s.Source == SlackFeed.RestOf(General));
        Assert.Null(Assert.Single(later.Sources, s => s.Source == SlackFeed.RestOf(General)).Failure);
        Assert.All(rest, r => Assert.NotNull(r.Failure));
        Assert.Contains("between 2026-12-18 09:00 and 2026-12-18 09:11 was left out", rest[^1].Failure!.Detail, StringComparison.Ordinal);
        Assert.EndsWith("Bar Example (new): Afterwards.", after, StringComparison.Ordinal);
        Assert.DoesNotContain("Message", after.Split("outside threads")[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_listing_refused_half_way_gives_what_was_read_and_goes_on_from_there()
    {
        _slack.PageSize = 1;
        await BaselineAsync(Feed());
        for (var i = 0; i < 5; i++)
        {
            _slack.Post(General, Later(1), Bar, "Bar Example", $"Message {i:D2}.");
        }

        List<string> texts = [];
        foreach (var pages in new int?[] { 3, 1, null })
        {
            _slack.PagesLeft = pages;
            Due();
            var poll = await PollAsync(Feed());
            Assert.All(poll.Sources, s => Assert.Null(s.Failure));
            texts.AddRange(Excerpts(poll).Select(e => e.Text));
        }

        var all = string.Join('\n', texts);
        Assert.All(Enumerable.Range(0, 5), i => Assert.Equal(2, all.Split($"(new): Message {i:D2}.").Length));
        Assert.Equal(3, texts.Count);
    }

    [Fact]
    public async Task A_new_thread_refused_right_after_its_first_message_still_gives_its_replies()
    {
        await BaselineAsync(Feed());
        var root = _slack.Post(General, Later(1), Bar, "Bar Example", "Who takes the release?");
        _slack.Reply(General, root, Later(1), Baz, "Baz Example", "I do.");
        _slack.PageSize = 1;

        // The channel's page and the thread's first one.
        _slack.PagesLeft = 2;
        Due();
        var first = await PollAsync(Feed());
        _slack.PagesLeft = null;
        Due();
        var second = await PollAsync(Feed());
        Due();
        var quiet = await PollAsync(Feed());

        Assert.Contains("(new): Who takes the release?", Assert.Single(Excerpts(first)).Text, StringComparison.Ordinal);
        Assert.Contains("Baz Example (new): I do.", Assert.Single(Excerpts(second)).Text, StringComparison.Ordinal);
        Assert.DoesNotContain("(new): Who", Assert.Single(Excerpts(second)).Text, StringComparison.Ordinal);
        Assert.Empty(Excerpts(quiet));
    }

    [Fact]
    public async Task Pages_with_no_message_do_not_end_a_listing_that_names_a_next_one()
    {
        _slack.PageSize = 1;
        await BaselineAsync(Feed());
        _slack.Post(General, Later(1), Bar, "Bar Example", "First.");
        _slack.Post(General, Later(1), Bar, "Bar Example", "Last.");
        _slack.EmptyPages = true;
        Due();
        var first = await PollAsync(Feed());
        Due();
        var empty = await PollAsync(Feed());
        _slack.EmptyPages = false;
        Due();
        var read = await PollAsync(Feed());

        Assert.Contains("(new): Last.", Assert.Single(Excerpts(first)).Text, StringComparison.Ordinal);
        Assert.Empty(Excerpts(empty));
        Assert.Contains("(new): First.", Assert.Single(Excerpts(read)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_thread_waiting_to_be_read_is_asked_for_while_the_rest_of_the_listing_is_refused()
    {
        _slack.PageSize = 1;
        await BaselineAsync(Feed());
        for (var i = 0; i < SlackFeed.MostPages; i++)
        {
            _slack.Post(General, Later(1), Bar, "Bar Example", $"Message {i:D2}.");
        }

        var root = _slack.Post(General, Later(1), Bar, "Bar Example", "Who takes the release?");
        _slack.RefusesThread = _ => true;
        _slack.Reply(General, root, Later(1), Baz, "Baz Example", "I do.");
        Due();
        await PollAsync(Feed());
        _slack.PageSize = 100;
        _slack.RefusesThread = null;
        _slack.RefusesCursors = true;
        Due();
        var poll = await PollAsync(Feed());

        var excerpt = Assert.Single(Excerpts(poll));
        Assert.StartsWith("Slack #foo-team, thread of", excerpt.Context, StringComparison.Ordinal);
        Assert.Contains("Baz Example (new): I do.", excerpt.Text, StringComparison.Ordinal);
        Assert.Equal(SlackFeed.RestOf(General), Assert.Single(poll.Sources, s => s.Failure is not null).Source);
    }

    [Fact]
    public async Task A_clock_set_back_does_not_stop_the_reads_until_it_catches_up()
    {
        await BaselineAsync(Feed());
        Due();
        await PollAsync(Feed());
        var before = _slack.Reads.Count;
        var back = _time.GetUtcNow().AddHours(-1);

        await Feed().PollAsync(back, new Dictionary<SourceKey, Watermark>(_since), [], Ct);

        Assert.Equal(1, _slack.Reads.Count - before);
    }

    [Fact]
    public async Task A_thread_longer_than_one_read_goes_on_at_the_next_reads_with_its_first_message_new_once()
    {
        await BaselineAsync(Feed());
        var root = _slack.Post(General, Later(1), Bar, "Bar Example", "Who takes the release?");
        var count = SlackFeed.MostPages + 5;
        for (var i = 0; i < count; i++)
        {
            _slack.Reply(General, root, Later(1), Baz, "Baz Example", $"Reply {i:D2}.");
        }

        _slack.PageSize = 1;
        List<string> texts = [];
        for (var i = 0; i < 5; i++)
        {
            Due();
            texts.AddRange(Excerpts(await PollAsync(Feed())).Select(e => e.Text));
        }

        var all = string.Join('\n', texts);
        Assert.Equal(2, all.Split("(new): Who takes the release?").Length);
        Assert.All(Enumerable.Range(0, count), i => Assert.Equal(2, all.Split($"(new): Reply {i:D2}.").Length));
        Assert.Equal(2, texts.Count);
    }

    [Fact]
    public async Task A_thread_whose_next_pages_never_give_a_reply_is_left_after_the_most_refusals()
    {
        await BaselineAsync(Feed());
        var root = _slack.Post(General, Later(1), Bar, "Bar Example", "Who takes the release?");
        _slack.Reply(General, root, Later(1), Baz, "Baz Example", "I do.");
        _slack.PageSize = 1;
        _slack.EmptyPages = true;
        List<int> perPoll = [];
        for (var i = 0; i < SlackFeed.MostRefusals + 1; i++)
        {
            var before = ThreadReads();
            Due();
            await PollAsync(Feed());
            perPoll.Add(ThreadReads() - before);
        }

        _slack.EmptyPages = false;
        _slack.Reply(General, root, Later(1), Bar, "Bar Example", "Thanks.");
        Due();
        var afterReply = Assert.Single(Excerpts(await PollAsync(Feed()))).Text;

        Assert.Equal([.. Enumerable.Repeat(SlackFeed.MostPages, SlackFeed.MostRefusals), 0], perPoll);
        Assert.Contains("Baz Example (new): I do.", afterReply, StringComparison.Ordinal);
        Assert.Contains("Bar Example (new): Thanks.", afterReply, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_both_intervals_the_same_a_channel_is_read_at_every_poll_however_long_the_feeds_before_it_take()
    {
        await BaselineAsync(Feed());
        List<int> perPoll = [];
        foreach (var feedsBefore in new[] { 1, 200, 40, 3, 0 })
        {
            // The next poll starts an interval after the last one, less a moment; the feeds before this one then take their time.
            var started = _pollStarted + Every - TimeSpan.FromMilliseconds(5);
            _time.SetUtcNow(started.AddSeconds(feedsBefore));
            _pollStarted = started;
            var before = _slack.Reads.Count;
            Keep(await Feed().PollAsync(started, new Dictionary<SourceKey, Watermark>(_since), [], Ct));
            perPoll.Add(_slack.Reads.Count - before);
        }

        Assert.Equal([1, 1, 1, 1, 1], perPoll);
    }

    [Fact]
    public async Task After_downtime_everything_written_meanwhile_is_read_once()
    {
        await BaselineAsync(Feed());
        _slack.Post(General, Later(30), Bar, "Bar Example", "During the downtime.");
        _time.Advance(TimeSpan.FromHours(6));

        var poll = await PollAsync(Feed());
        Due();
        var again = await PollAsync(Feed());

        Assert.Contains("During the downtime.", Assert.Single(Excerpts(poll)).Text, StringComparison.Ordinal);
        Assert.Empty(Excerpts(again));
    }

    [Fact]
    public async Task A_mention_of_the_user_by_someone_else_is_reported_and_the_user_s_own_is_not()
    {
        await BaselineAsync(Feed());
        var asked = _slack.Post(General, Later(1), Bar, "Bar Example", $"<@{Me}|Foo Example> can you check?");
        _slack.Post(General, Later(1), Me, "Foo Example", $"Note to <@{Me}|Foo Example>.");
        Due();

        var excerpt = Assert.Single(Excerpts(await PollAsync(Feed())));

        var mention = Assert.Single(excerpt.Mentions!);
        Assert.Equal($"message/{General}/{asked}", mention.CommentId);
        Assert.Equal("Bar Example", mention.Author);
        Assert.Equal("@Foo Example can you check?", mention.Text);
    }

    [Fact]
    public async Task An_author_is_named_by_the_user_s_person_when_the_address_matches()
    {
        await BaselineAsync(Feed());
        _slack.Post(General, Later(1), Bar, "Bar Example", "Hello.", email: "bar@example.com");
        _slack.Post(General, Later(1), Baz, "Baz Example", "Hi.", email: "baz@example.com");
        Due();
        var people = new List<Person> { new(PersonId.New(), "bar", "Bar Person", "BAR@example.com") };

        var text = Assert.Single(Excerpts(await PollAsync(Feed(people)))).Text;

        Assert.Contains("Bar Person (new): Hello.", text, StringComparison.Ordinal);
        Assert.Contains("Baz Example (new): Hi.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_channel_named_is_resolved_once_and_a_name_that_is_no_channel_fails_on_its_own()
    {
        var feed = Feed(channels: ["#foo-team", "#nothing"]);
        var baseline = await BaselineAsync(feed);
        _slack.Post(General, Later(1), Bar, "Bar Example", "By name.");
        Due();

        var poll = await PollAsync(feed);

        Assert.Contains(baseline.Sources, s => s.Source == SlackFeed.ChannelOf(General) && s.Failure is null);
        Assert.Contains(baseline.Sources, s => s.Failure?.Kind == SourceFailureKind.NotFound);
        Assert.Contains("By name.", Assert.Single(Excerpts(poll)).Text, StringComparison.Ordinal);
        Assert.Equal(2, _slack.ChannelListCalls);
    }

    [Fact]
    public async Task A_channel_added_later_is_placed_then_read_from_then()
    {
        await BaselineAsync(Feed());
        _slack.Post(Other, Later(1), Bar, "Bar Example", "Before it was added.");
        Due();

        var placed = await PollAsync(Feed(channels: [General, Other]));
        _slack.Post(Other, Later(1), Bar, "Bar Example", "After.");
        Due();
        var read = await PollAsync(Feed(channels: [General, Other]));

        Assert.Empty(Excerpts(placed));
        Assert.Equal("[2026-12-18 09:17] Bar Example (new): After.", Assert.Single(Excerpts(read)).Text.Split('\n')[^1]);
    }

    [Fact]
    public async Task A_channel_slack_refuses_fails_on_its_own_and_the_others_are_read()
    {
        await BaselineAsync(Feed(channels: [General, Other]));
        _slack.Refuse(Other, "not a member");
        _slack.Post(General, Later(1), Bar, "Bar Example", "Still read.");
        Due();

        var poll = await PollAsync(Feed(channels: [General, Other]));

        Assert.Contains(poll.Sources, s => s.Source == SlackFeed.ChannelOf(Other) && s.Failure?.Kind == SourceFailureKind.NotFound);
        Assert.Contains("Still read.", Assert.Single(Excerpts(poll)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_connector_gone_fails_the_feed_with_its_calls_and_moves_nothing()
    {
        await BaselineAsync(Feed());
        var before = new Dictionary<SourceKey, Watermark>(_since);
        _slack.Down = new SourceFailure(SourceFailureKind.NotAvailable, "The Slack connector is not among Claude Code's servers.");
        Due();

        var poll = await PollAsync(Feed());

        Assert.Equal(SourceFailureKind.NotAvailable, poll.Failure?.Kind);
        Assert.NotEmpty(poll.Calls);
        Assert.Equal(LlmOperation.ReadSlack, poll.Operation);
        Assert.Equal(before, _since);
    }

    [Fact]
    public async Task A_read_position_loom_did_not_write_fails_its_channel()
    {
        _since[SlackFeed.ChannelOf(General)] = new Watermark("not a position");

        var failed = Assert.Single((await PollAsync(Feed())).Sources);

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, failed.Failure?.Kind);
    }

    [Fact]
    public void A_thread_or_a_day_is_grouped_under_its_channel()
    {
        var feed = Feed();
        var thread = SlackFeed.ThreadOf(General, new SlackTs(1, 1));

        Assert.Equal("#foo-team", feed.Folder(thread, "Slack #foo-team, thread of 2026-12-18"));
        Assert.Null(feed.Folder(SlackFeed.ChannelOf(General), "Slack #foo-team"));
        Assert.Null(feed.WebUrl(thread));
    }
}
