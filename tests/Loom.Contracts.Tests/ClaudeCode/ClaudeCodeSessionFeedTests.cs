using System.Globalization;
using System.Text;
using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Sources.ClaudeCode;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.ClaudeCode;

/// <summary>
/// The contract of the Claude Code session feed, over invented fixtures shaped like Claude Code's session
/// files and over files the session builder writes in the same shapes. Everything is written in a temporary projects
/// folder, with last write times set against a fake clock.
/// </summary>
public sealed class ClaudeCodeSessionFeedTests : IDisposable
{
    private const string SessionId = "3f2a9c1e-5b7d-4e8a-9c0f-1a2b3c4d5e6f";
    private const string OtherSessionId = "9b8a7c6d-1e2f-4a3b-8c4d-5e6f7a8b9c0d";
    private const string ThirdSessionId = "5c4d3e2f-7a8b-4c9d-8e0f-2b3c4d5e6f7a";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>A fixed +01:00 zone, so that no test depends on the OS time zone database.</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    private static readonly DateTimeOffset Now = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    /// <summary>A last write time long enough ago for the feed to read the file.</summary>
    private static readonly DateTimeOffset Quiet = Now.AddMinutes(-10);

    private readonly TempFolder _root = new();
    private readonly FakeTimeProvider _time = new(Now);

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Projects => Path.Combine(_root.Path, "claude", "projects");

    private string LoomData => Path.Combine(_root.Path, "loom-data");

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "ClaudeCode", "Fixtures", "sessions", name);

    private static SourceKey Key(string sessionId) => ClaudeCodeSessionFeed.SourceOf(sessionId);

    private static IReadOnlyList<SourceExcerpt> Excerpts(FeedPoll poll) => [.. poll.Sources.SelectMany(s => s.Excerpts)];

    private static SourcePoll Read(FeedPoll poll, string sessionId) => Assert.Single(poll.Sources, s => s.Source == Key(sessionId));

    /// <summary>The watermarks the core would hand the next poll: those before, replaced by those this poll returned.</summary>
    private static Dictionary<SourceKey, Watermark> After(FeedPoll poll, Dictionary<SourceKey, Watermark>? before = null)
    {
        var after = new Dictionary<SourceKey, Watermark>(before ?? []);
        foreach (var source in poll.Sources)
        {
            if (source.Watermark is { } watermark)
            {
                after[source.Source] = watermark;
            }
        }

        return after;
    }

    private static string Turn(int minute, string speaker, string text) =>
        ClaudeSessionFile.Turn(new DateTimeOffset(2026, 11, 4, 8, minute, 0, TimeSpan.Zero), Zone, speaker, text);

    private ClaudeSessionFile Session(string id = SessionId, string cwd = "/work/billing-service") => new(Projects, id, cwd);

    private ClaudeCodeSessionFeed Feed() => new(new ClaudeCodeSessionOptions(Projects, [LoomData], Zone), _time);

    private ClaudeCodeSessionFeed Feed(ReadCounter counter) =>
        new(new ClaudeCodeSessionOptions(Projects, [LoomData], Zone), _time, stream => new CountingStream(stream, counter));

    /// <summary>What a poll of <see cref="LargeSession"/> may read: a fraction of the session's size.</summary>
    private const long ReadLimit = 1024 * 1024;

    /// <summary>
    /// A session of about 4.5 MB: 4 MB of tool output, then six turns a minute apart from 08:00 UTC, with a 200 KB tool
    /// result between the fourth and the fifth.
    /// </summary>
    private ClaudeSessionFile LargeSession(out List<string> rendered)
    {
        var session = Session();
        var buildLog = new string('x', 512 * 1024);
        for (var i = 0; i < 8; i++)
        {
            session.ToolCall(new DateTimeOffset(2026, 11, 4, 7, i, 0, TimeSpan.Zero), "cat build.log", buildLog);
        }

        rendered = [];
        for (var i = 0; i < 6; i++)
        {
            var at = new DateTimeOffset(2026, 11, 4, 8, i, 0, TimeSpan.Zero);
            if (i == 4)
            {
                session.ToolCall(at, "cat test.log", new string('y', 200 * 1024));
            }

            var speaker = i % 2 == 0 ? "USER" : "CLAUDE";
            var text = $"Turn {i} about the ledger migration.";
            _ = speaker == "USER" ? session.User(at, text) : session.Claude(at, text);
            rendered.Add(ClaudeSessionFile.Turn(at, Zone, speaker, text));
        }

        return session;
    }

    private Task<FeedPoll> PollAsync(Dictionary<SourceKey, Watermark>? since = null) => Feed().PollAsync(since ?? [], [], Ct);

    private Task<FeedPoll> BaselineAsync() => Feed().BaselineAsync([], Ct);

    private static void Place(string fixture, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Fixture(fixture), path);
        File.SetLastWriteTimeUtc(path, Quiet.UtcDateTime);
    }

    // A session alternating the user's messages and Claude's replies, one a minute from 08:00 UTC.
    private ClaudeSessionFile Conversation(int turns, Func<int, string> text, out List<string> rendered)
    {
        var session = Session();
        rendered = [];
        for (var i = 0; i < turns; i++)
        {
            var speaker = i % 2 == 0 ? "USER" : "CLAUDE";
            var at = new DateTimeOffset(2026, 11, 4, 8, i, 0, TimeSpan.Zero);
            _ = speaker == "USER" ? session.User(at, text(i)) : session.Claude(at, text(i));
            rendered.Add(ClaudeSessionFile.Turn(at, Zone, speaker, text(i)));
        }

        return session;
    }

    [Fact]
    public async Task Only_session_files_directly_under_a_project_folder_are_read_never_those_under_subagents_or_tool_results()
    {
        var session = Session().Fixture(Fixture("conversation.jsonl")).Write(Quiet);
        // Claude Code keeps a session's subagents and oversized tool results in a folder named after the session.
        Place("subagent.jsonl", Path.Combine(session.SessionFolder, "subagents", "agent-a1b2c3d.jsonl"));
        Place("subagent.jsonl", Path.Combine(session.SessionFolder, "tool-results", "toolu_01A.jsonl"));
        Place("subagent.jsonl", Path.Combine(session.SessionFolder, "tool-results", "toolu_01B.txt"));

        var poll = await PollAsync();

        Assert.Equal(Key(SessionId), Assert.Single(poll.Sources).Source);
        Assert.Single(Excerpts(poll));
        Assert.DoesNotContain(Excerpts(poll), e => e.Text.Contains("SUBAGENT-TEXT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_session_written_less_than_two_minutes_ago_is_not_read_and_is_read_once_it_has_been_quiet_that_long()
    {
        Session().Fixture(Fixture("conversation.jsonl")).Write(Now.AddSeconds(-90));

        var early = await PollAsync();

        Assert.Empty(Excerpts(early));
        Assert.DoesNotContain(early.Sources, s => s.Failure is not null);

        _time.Advance(TimeSpan.FromSeconds(31));
        var later = await PollAsync(After(early));

        Assert.Single(Excerpts(later));
    }

    [Fact]
    public async Task A_session_that_has_not_grown_since_its_watermark_is_not_opened_again()
    {
        // Session files can reach hundreds of megabytes and every poll lists them all: one that has not grown must
        // cost no read. An exclusive lock makes any open fail, on Linux as on Windows, so a read would show as a failure.
        var session = Session().Fixture(Fixture("conversation.jsonl")).Write(Quiet);
        var first = await PollAsync();
        Assert.Single(Excerpts(first));

        using (new FileStream(session.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var again = await PollAsync(After(first));

            Assert.Empty(again.Sources);
        }
    }

    [Fact]
    public async Task Only_the_users_messages_and_claudes_text_reach_the_excerpt_each_with_its_time_in_the_users_zone()
    {
        Session().Fixture(Fixture("conversation.jsonl")).Write(Quiet);

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.Equal(
            "[2026-11-04 09:00 +01:00] USER: The migration PR 1301 is ready. Once it is merged I will open a work item to drop LEDGER_OLD, and remind me on Friday to check the ingestion dashboard.\n\n"
            + "[2026-11-04 09:00 +01:00] CLAUDE: Noted. I will check the migration script first.\n\n"
            + "[2026-11-04 09:05 +01:00] USER: Also draft the release note for version 4.2.\n\n"
            + "[2026-11-04 09:06 +01:00] CLAUDE: Here is the draft.\nYou said you will send it yourself after the review.",
            excerpt.Text);
    }

    [Fact]
    public async Task A_user_record_that_claude_code_wrote_itself_is_not_a_turn_of_the_user()
    {
        var session = Session().Fixture(Fixture("conversation.jsonl")).Write(Quiet);
        var since = After(await PollAsync());

        // Newer versions mark a user record with its origin: a background task's notification is not the user typing.
        session.Fixture(Fixture("growth-task-notification.jsonl")).Write(Quiet);
        var excerpt = Assert.Single(Excerpts(await PollAsync(since)));

        Assert.DoesNotContain("DROPPED-TASK-NOTIFICATION", excerpt.Text, StringComparison.Ordinal);
        Assert.EndsWith("[2026-11-04 09:10 +01:00] USER: I will also update the runbook tomorrow.", excerpt.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_excerpt_is_dated_by_its_last_turn_and_its_context_names_only_the_session_its_folder_and_its_branch()
    {
        Session().Fixture(Fixture("conversation.jsonl")).Write(Quiet);

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.Equal(SourceKind.ClaudeSession, excerpt.Kind);
        Assert.Equal(new DateTimeOffset(2026, 11, 4, 8, 6, 0, TimeSpan.Zero), excerpt.Timestamp);
        Assert.Equal(
            $"Claude Code session {SessionId}, project folder /work/billing-service, branch feature/migrate-ledger",
            excerpt.Context);
    }

    [Fact]
    public async Task Records_that_carry_no_turn_yield_no_excerpt_and_the_watermark_moves_past_them()
    {
        var session = Session().Fixture(Fixture("conversation.jsonl")).Write(Quiet);
        var since = After(await PollAsync());

        session.Fixture(Fixture("growth-bookkeeping.jsonl")).Write(Quiet.AddMinutes(1));
        var poll = await PollAsync(since);

        Assert.Empty(Excerpts(poll));
        var read = Read(poll, SessionId);
        Assert.Null(read.Failure);
        Assert.NotEqual(since[Key(SessionId)], Assert.NotNull(read.Watermark));
    }

    [Fact]
    public async Task A_last_line_still_being_written_is_left_for_a_later_poll()
    {
        var session = Session().User(Quiet.AddMinutes(-5), "I will write the ADR.").Write(Quiet);
        var since = After(await PollAsync());
        var line = session.UserLine(Quiet.AddMinutes(-1), "I will also update the runbook tomorrow.");

        session.Raw(line[..(line.Length / 2)]).Write(Quiet);
        var partial = await PollAsync(since);
        since = After(partial, since);

        Assert.Empty(Excerpts(partial));
        Assert.DoesNotContain(partial.Sources, s => s.Failure is not null);

        session.Raw(line[(line.Length / 2)..] + "\n").Write(Quiet);
        var complete = Assert.Single(Excerpts(await PollAsync(since)));

        Assert.EndsWith("USER: I will also update the runbook tomorrow.", complete.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_rewritten_shorter_is_read_again_and_yields_an_excerpt_only_for_turns_after_the_last_one_read()
    {
        var session = Session().Fixture(Fixture("conversation.jsonl")).Write(Quiet);
        var since = After(await PollAsync());

        // The same records without the bookkeeping: shorter than the watermark's offset, with no new turn.
        var turnsOnly = File.ReadAllLines(Fixture("conversation.jsonl"), Utf8)
            .Where(l => l.Contains("\"type\":\"user\"", StringComparison.Ordinal) || l.Contains("\"type\":\"assistant\"", StringComparison.Ordinal));
        session.Raw(string.Join('\n', turnsOnly) + "\n").Rewrite(Quiet);
        var rewritten = await PollAsync(since);
        since = After(rewritten, since);

        Assert.Empty(Excerpts(rewritten));
        Assert.DoesNotContain(rewritten.Sources, s => s.Failure is not null);

        session.User(Quiet.AddMinutes(-1), "I will also update the runbook tomorrow.").Write(Quiet);
        var grown = Assert.Single(Excerpts(await PollAsync(since)));

        Assert.EndsWith("USER: I will also update the runbook tomorrow.", grown.Text, StringComparison.Ordinal);
    }

    // ---- One session, two files: Claude Code copies a project's sessions when the project folder moves ----

    // The session before the move, read to its end, and the folder it moves to: Claude Code names project folders after the
    // working folder, so a moved project gets a new one, holding a copy of each session that then goes on there.
    private async Task<(ClaudeSessionFile Old, ClaudeSessionFile Moved, Dictionary<SourceKey, Watermark> Since)> MovedProjectAsync()
    {
        var old = Session(SessionId, "/home/dario/foo")
            .User(Quiet.AddMinutes(-9), "BEFORE I will write the ADR.")
            .Bookkeeping(Quiet.AddMinutes(-9), "summary")
            .Claude(Quiet.AddMinutes(-8), "BEFORE Noted.")
            .Write(Quiet);
        var baseline = await BaselineAsync();
        Assert.Single(baseline.Sources);
        var moved = new ClaudeSessionFile(Projects, SessionId, "/home/dario/bar/foo");
        Directory.CreateDirectory(moved.ProjectFolder);
        return (old, moved, After(baseline));
    }

    [Fact]
    public async Task A_session_copied_to_a_moved_projects_folder_is_read_from_its_live_copy_and_the_frozen_copy_is_never_read_again()
    {
        var (old, moved, since) = await MovedProjectAsync();
        File.Copy(old.FilePath, moved.FilePath);
        moved.User(Quiet.AddMinutes(-1), "AFTER I will close the epic.").Write(Quiet.AddMinutes(1));

        var poll = await PollAsync(since);
        since = After(poll, since);

        var read = Assert.Single(poll.Sources);
        Assert.Equal(Key(SessionId), read.Source);
        Assert.EndsWith("USER: AFTER I will close the epic.", Assert.Single(read.Excerpts).Text, StringComparison.Ordinal);

        // Each poll lists both files: the frozen copy, shorter than the position, must not read as a session rewritten.
        var again = await PollAsync(since);
        Assert.Empty(Excerpts(again));
        Assert.DoesNotContain(again.Sources, s => s.Failure is not null);
    }

    [Fact]
    public async Task A_live_copy_that_differs_before_the_last_record_read_is_read_from_after_that_record()
    {
        var (old, moved, since) = await MovedProjectAsync();

        // The copy leaves out the bookkeeping line, so the position's byte offset falls elsewhere in it.
        var lines = File.ReadAllLines(old.FilePath, Utf8).Where(l => !l.Contains("\"type\":\"summary\"", StringComparison.Ordinal));
        File.WriteAllText(moved.FilePath, string.Join('\n', lines) + "\n", Utf8);
        moved.User(Quiet.AddMinutes(-1), "AFTER I will close the epic.").Write(Quiet.AddMinutes(1));

        var poll = await PollAsync(since);

        Assert.DoesNotContain(poll.Sources, s => s.Failure is not null);
        Assert.EndsWith("USER: AFTER I will close the epic.", Assert.Single(Excerpts(poll)).Text, StringComparison.Ordinal);
        Assert.Empty(Excerpts(await PollAsync(After(poll, since))));
    }

    [Fact]
    public async Task A_live_copy_that_no_longer_holds_the_last_record_read_sends_nothing_old_and_reads_what_comes_after()
    {
        var (old, moved, since) = await MovedProjectAsync();

        // Claude Code kept only the first turn in the copy, then wrote bookkeeping: the last record read is not in it, and
        // the copy is longer than the position, so neither its length nor its offset tells it apart.
        var first = File.ReadAllLines(old.FilePath, Utf8).First(l => l.Contains("\"type\":\"user\"", StringComparison.Ordinal));
        File.WriteAllText(moved.FilePath, first + "\n", Utf8);
        for (var i = 0; i < 6; i++)
        {
            moved.Bookkeeping(Quiet.AddMinutes(-2), "summary");
        }

        moved.Write(Quiet.AddMinutes(1));
        Assert.True(new FileInfo(moved.FilePath).Length > new FileInfo(old.FilePath).Length);

        // Nothing it holds is sent as new: the user turn it kept was read before the move.
        var poll = await PollAsync(since);
        since = After(poll, since);
        Assert.Empty(Excerpts(poll));
        Assert.DoesNotContain(poll.Sources, s => s.Failure is not null);

        moved.User(Quiet.AddMinutes(2), "AFTER I will close the epic.").Write(Quiet.AddMinutes(3));
        var after = Assert.Single(Excerpts(await PollAsync(since)));
        Assert.EndsWith("USER: AFTER I will close the epic.", after.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_baseline_places_one_position_for_a_session_with_two_files()
    {
        var (old, moved, _) = await MovedProjectAsync();
        File.Copy(old.FilePath, moved.FilePath);
        moved.User(Quiet.AddMinutes(-1), "AFTER I will close the epic.").Write(Quiet.AddMinutes(1));

        var baseline = await BaselineAsync();
        var placed = Assert.Single(baseline.Sources);
        Assert.Empty(Excerpts(await PollAsync(After(baseline))));
        Assert.Equal(Key(SessionId), placed.Source);
    }

    // The project folder Claude Code makes for one of loom's own calls, named after
    // the runner's work folder loom-cli-<32 hex> as Claude Code encodes it on Windows and on Linux, is never read, even in the
    // moment a transcript saved there waits to be read and deleted.
    [Theory]
    [InlineData("C--Users-dario-AppData-Local-Temp-loom-cli-0f3c9a1e5b7d4c2a8e6f1b3d5a7c9e0f")]
    [InlineData("-tmp-loom-cli-0f3c9a1e5b7d4c2a8e6f1b3d5a7c9e0f")]
    public async Task A_session_file_in_the_project_folder_of_one_of_looms_own_calls_is_never_read_at_a_poll_or_a_baseline(string folder)
    {
        Place("conversation.jsonl", Path.Combine(Projects, folder, OtherSessionId + ".jsonl"));
        Session().User(Quiet.AddMinutes(-3), "I will write the ADR.").Write(Quiet);

        var baseline = await BaselineAsync();
        var poll = await PollAsync();

        Assert.DoesNotContain(baseline.Sources, s => s.Source == Key(OtherSessionId));
        Assert.Equal(Key(SessionId), Assert.Single(poll.Sources).Source);
    }

    [Fact]
    public async Task A_project_folder_that_only_resembles_looms_own_call_folders_is_read()
    {
        Place("conversation.jsonl", Path.Combine(Projects, "-home-dario-dev-loom-cli-tools", OtherSessionId + ".jsonl"));

        var poll = await PollAsync();

        Assert.Equal(Key(OtherSessionId), Assert.Single(poll.Sources).Source);
    }

    [Fact]
    public async Task Records_whose_working_folder_lies_under_a_loom_folder_are_not_read()
    {
        Session(OtherSessionId, cwd: Path.Combine(LoomData, "work"))
            .User(Quiet.AddMinutes(-3), "LOOM-OWN I will review the extraction of PR 1301.")
            .Claude(Quiet.AddMinutes(-2), "LOOM-OWN Noted.")
            .Write(Quiet);
        Session().User(Quiet.AddMinutes(-3), "I will write the ADR.").Write(Quiet);

        var poll = await PollAsync();

        var excerpt = Assert.Single(Excerpts(poll));
        Assert.DoesNotContain("LOOM-OWN", excerpt.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_turn_is_sent_with_the_turns_just_before_it_as_context()
    {
        var session = Conversation(6, i => $"Turn {i} about the ledger migration.", out var rendered).Write(Quiet);
        var since = After(await PollAsync());

        session.User(new DateTimeOffset(2026, 11, 4, 8, 6, 0, TimeSpan.Zero), "I will also update the runbook tomorrow.").Write(Quiet);
        var excerpt = Assert.Single(Excerpts(await PollAsync(since)));

        var expected = rendered.Skip(6 - ClaudeCodeSessionFeed.ContextTurns)
            .Append(Turn(6, "USER", "I will also update the runbook tomorrow."));
        Assert.Equal(string.Join("\n\n", expected), excerpt.Text);
    }

    [Fact]
    public async Task A_long_session_is_sent_as_several_excerpts_cut_between_turns_none_over_the_budget_and_no_turn_left_out()
    {
        const int turns = 40;
        var filler = string.Concat(Enumerable.Repeat("The ledger migration needs one more check. ", 45));
        Conversation(turns, i => string.Create(CultureInfo.InvariantCulture, $"Turn {i:D2}. {filler}").TrimEnd(), out var rendered).Write(Quiet);

        var excerpts = Excerpts(await PollAsync());

        Assert.True(excerpts.Count >= 2, $"{excerpts.Count} excerpt(s) for about {turns * filler.Length / ClaudeCodeSessionFeed.CharactersPerToken} tokens");
        var sent = new HashSet<string>(StringComparer.Ordinal);
        foreach (var excerpt in excerpts)
        {
            Assert.True(
                excerpt.Text.Length <= ClaudeCodeSessionFeed.ExcerptTokenBudget * ClaudeCodeSessionFeed.CharactersPerToken,
                $"an excerpt of {excerpt.Text.Length} characters");
            var parts = excerpt.Text.Split("\n\n");
            Assert.All(parts, part => Assert.Contains(part, rendered));
            sent.UnionWith(parts);
        }

        Assert.Equal(rendered, rendered.Where(sent.Contains));
        Assert.EndsWith(rendered[^1], excerpts[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_turn_longer_than_the_budget_is_sent_whole_never_cut()
    {
        var text = string.Concat(Enumerable.Repeat("I will write the migration guide for every team. ", 800)).TrimEnd();
        Session().User(new DateTimeOffset(2026, 11, 4, 8, 0, 0, TimeSpan.Zero), text).Write(Quiet);

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.Equal(Turn(0, "USER", text), excerpt.Text);
    }

    [Theory]
    [InlineData("growth-not-json.jsonl")]
    [InlineData("growth-unknown-shape.jsonl")]
    public async Task New_records_loom_cannot_read_fail_the_session_as_format_not_understood_while_other_sessions_are_read(string growth)
    {
        var broken = Session().Fixture(Fixture("conversation.jsonl")).Write(Quiet);
        var since = After(await PollAsync());

        broken.Fixture(Fixture(growth)).Write(Quiet);
        Session(OtherSessionId, cwd: "/work/payments").User(Quiet.AddMinutes(-3), "I will open the payments ADR.").Write(Quiet);
        var poll = await PollAsync(since);

        var failed = Read(poll, SessionId);
        Assert.Equal(SourceFailureKind.FormatNotUnderstood, failed.Failure?.Kind);
        Assert.Empty(failed.Excerpts);
        Assert.Null(failed.Watermark);
        Assert.Single(Read(poll, OtherSessionId).Excerpts);
    }

    // A string with bytes that are not UTF-8 parses, then throws
    // when read; it fails this session alone, as in the Codex session feed, instead of the whole folder's feed.
    [Fact]
    public async Task A_line_holding_bytes_that_are_not_utf8_fails_its_session_alone_and_the_other_sessions_are_read()
    {
        var broken = Session().Fixture(Fixture("conversation.jsonl")).Write(Quiet);
        var since = After(await PollAsync());

        var line = Utf8.GetBytes(broken.UserLine(Quiet.AddMinutes(-3), "I will write the ADR by XY."));
        var at = line.AsSpan().IndexOf("XY"u8);
        line[at] = 0xC3;
        line[at + 1] = 0x28;
        File.AppendAllBytes(broken.FilePath, [.. line, (byte)'\n']);
        File.SetLastWriteTimeUtc(broken.FilePath, Quiet.UtcDateTime);
        Session(OtherSessionId, cwd: "/work/payments").User(Quiet.AddMinutes(-3), "I will open the payments ADR.").Write(Quiet);
        var poll = await PollAsync(since);

        Assert.Null(poll.Failure);
        var failed = Read(poll, SessionId);
        Assert.Equal(SourceFailureKind.FormatNotUnderstood, failed.Failure?.Kind);
        Assert.Empty(failed.Excerpts);
        Assert.Null(failed.Watermark);
        Assert.Single(Read(poll, OtherSessionId).Excerpts);
    }

    [Fact]
    public async Task A_projects_folder_that_does_not_exist_fails_the_feed_as_not_found_naming_the_folder()
    {
        var poll = await PollAsync();

        Assert.Empty(poll.Sources);
        Assert.Equal(SourceFailureKind.NotFound, poll.Failure?.Kind);
        Assert.Contains(Projects, poll.Failure!.Detail, StringComparison.Ordinal);
    }

    // ---- The feed's name in plain words ----

    [Fact]
    public void A_notice_names_the_feed_claude_code_sessions_and_its_folder_which_also_names_the_feed()
    {
        var feed = Feed();

        // One feed per folder: the folder is in the name, so each keeps its own read positions.
        Assert.Equal(("cc-sessions:" + Projects, "Claude Code sessions in " + Projects), (feed.Name.Value, feed.DisplayName));
        Assert.Equal(feed.Name, ClaudeCodeSessionFeed.NameOf(Projects));
    }

    [Fact]
    public async Task Each_session_read_is_named_in_plain_words_by_its_project_folder()
    {
        Session().Fixture(Fixture("conversation.jsonl")).Write(Quiet);

        var poll = await PollAsync();

        Assert.Equal("A Claude Code session in /work/billing-service", Read(poll, SessionId).DisplayName);
    }

    // ---- The first poll starts from now ----

    [Fact]
    public async Task At_the_first_poll_every_existing_session_is_read_up_to_its_end_quiet_or_not_and_yields_nothing()
    {
        Session().Fixture(Fixture("conversation.jsonl")).Write(Quiet);
        // One still being written, and one ending in lines loom cannot read: neither is read for what it says.
        Session(OtherSessionId, cwd: "/work/payments").User(Now.AddSeconds(-20), "I will open the payments ADR.").Write(Now);
        Session(ThirdSessionId, cwd: "/work/reporting").Fixture(Fixture("conversation.jsonl")).Fixture(Fixture("growth-not-json.jsonl")).Write(Quiet);

        var baseline = await BaselineAsync();

        Assert.Null(baseline.Failure);
        Assert.Equal(
            new[] { Key(SessionId).Value, Key(OtherSessionId).Value, Key(ThirdSessionId).Value }.Order(StringComparer.Ordinal),
            baseline.Sources.Select(s => s.Source.Value).Order(StringComparer.Ordinal));
        Assert.All(baseline.Sources, s =>
        {
            Assert.Null(s.Failure);
            Assert.NotNull(s.Watermark);
            Assert.Empty(s.Excerpts);
        });

        _time.Advance(TimeSpan.FromMinutes(10));
        var next = await PollAsync(After(baseline));

        Assert.Empty(Excerpts(next));
        Assert.DoesNotContain(next.Sources, s => s.Failure is not null);
    }

    [Fact]
    public async Task A_session_that_grows_after_the_first_poll_yields_only_its_new_turns_with_the_turns_just_before_them_as_context()
    {
        var session = Conversation(8, i => $"Turn {i} about the ledger migration.", out var rendered).Write(Quiet);
        var since = After(await BaselineAsync());

        session.User(new DateTimeOffset(2026, 11, 4, 8, 8, 0, TimeSpan.Zero), "I will also update the runbook tomorrow.").Write(Quiet);
        var excerpt = Assert.Single(Excerpts(await PollAsync(since)));

        var expected = rendered.Skip(8 - ClaudeCodeSessionFeed.ContextTurns)
            .Append(Turn(8, "USER", "I will also update the runbook tomorrow."));
        Assert.Equal(string.Join("\n\n", expected), excerpt.Text);
    }

    [Fact]
    public async Task A_line_still_being_written_at_the_first_poll_is_read_once_it_is_complete()
    {
        var session = Session().User(Quiet.AddMinutes(-5), "I will write the ADR.").Write(Quiet);
        var line = session.UserLine(Now.AddSeconds(-10), "I will also update the runbook tomorrow.");
        session.Raw(line[..(line.Length / 2)]).Write(Now);
        var since = After(await BaselineAsync());

        session.Raw(line[(line.Length / 2)..] + "\n").Write(Now);
        _time.Advance(TimeSpan.FromMinutes(3));
        var excerpt = Assert.Single(Excerpts(await PollAsync(since)));

        Assert.EndsWith("USER: I will also update the runbook tomorrow.", excerpt.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_session_created_after_the_first_poll_is_read_from_its_start()
    {
        Session().User(Quiet.AddMinutes(-5), "I will write the ADR.").Write(Quiet);
        var since = After(await BaselineAsync());

        Session(OtherSessionId, cwd: "/work/payments")
            .User(new DateTimeOffset(2026, 11, 4, 8, 0, 0, TimeSpan.Zero), "I will open the payments ADR.")
            .Claude(new DateTimeOffset(2026, 11, 4, 8, 1, 0, TimeSpan.Zero), "Noted.")
            .Write(Quiet);
        var poll = await PollAsync(since);

        var excerpt = Assert.Single(Excerpts(poll));
        Assert.Single(Read(poll, OtherSessionId).Excerpts);
        Assert.Equal(Turn(0, "USER", "I will open the payments ADR.") + "\n\n" + Turn(1, "CLAUDE", "Noted."), excerpt.Text);
    }

    [Fact]
    public async Task A_session_that_cannot_be_opened_at_the_first_poll_is_placed_at_its_length_and_the_other_sessions_are_not_held_back()
    {
        var earlier = new DateTimeOffset(2026, 11, 4, 8, 0, 0, TimeSpan.Zero);
        var locked = Session().User(earlier, "I will write the ADR.").Write(Quiet);
        // A line half written when the first poll runs: without opening the file loom cannot tell, so it counts as
        // read before, and is sent as context only.
        var straddling = locked.UserLine(earlier.AddMinutes(1), "I will also review the ADR with the team.");
        locked.Raw(straddling[..(straddling.Length / 2)]).Write(Quiet);
        var other = Session(OtherSessionId, cwd: "/work/payments").User(earlier, "I will open the payments ADR.").Write(Quiet);

        FeedPoll baseline;
        using (new FileStream(locked.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            baseline = await BaselineAsync();
        }

        Assert.Null(baseline.Failure);
        Assert.Equal(2, baseline.Sources.Count);
        Assert.All(baseline.Sources, s =>
        {
            Assert.Null(s.Failure);
            Assert.NotNull(s.Watermark);
            Assert.Empty(s.Excerpts);
        });

        locked.Raw(straddling[(straddling.Length / 2)..] + "\n").User(earlier.AddMinutes(2), "I will send the ADR to the architects.").Write(Quiet);
        other.User(earlier.AddMinutes(2), "I will also book the payments review.").Write(Quiet);
        var poll = await PollAsync(After(baseline));

        Assert.DoesNotContain(poll.Sources, s => s.Failure is not null);
        Assert.Equal(
            Turn(0, "USER", "I will write the ADR.") + "\n\n"
            + Turn(1, "USER", "I will also review the ADR with the team.") + "\n\n"
            + Turn(2, "USER", "I will send the ADR to the architects."),
            Assert.Single(Read(poll, SessionId).Excerpts).Text);
        Assert.Equal(
            Turn(0, "USER", "I will open the payments ADR.") + "\n\n" + Turn(2, "USER", "I will also book the payments review."),
            Assert.Single(Read(poll, OtherSessionId).Excerpts).Text);
    }

    // ---- What a poll reads: sessions can reach hundreds of megabytes, mostly tool results ----

    [Fact]
    public async Task A_session_that_grew_is_read_back_only_as_far_as_the_turns_before_its_watermark_never_from_its_start()
    {
        var session = LargeSession(out var rendered).Write(Quiet);
        var since = After(await BaselineAsync());

        session.User(new DateTimeOffset(2026, 11, 4, 8, 6, 0, TimeSpan.Zero), "I will also update the runbook tomorrow.").Write(Quiet);
        var counter = new ReadCounter();
        var excerpt = Assert.Single(Excerpts(await Feed(counter).PollAsync(since, [], Ct)));

        var expected = rendered.Skip(6 - ClaudeCodeSessionFeed.ContextTurns)
            .Append(Turn(6, "USER", "I will also update the runbook tomorrow."));
        Assert.Equal(string.Join("\n\n", expected), excerpt.Text);
        Assert.True(
            counter.Bytes < ReadLimit,
            $"{counter.Bytes} bytes read of a session of {new FileInfo(session.FilePath).Length} bytes");
    }

    [Fact]
    public async Task At_the_first_poll_only_the_end_of_each_session_is_read()
    {
        var session = LargeSession(out _).Write(Quiet);
        var counter = new ReadCounter();

        var baseline = await Feed(counter).BaselineAsync([], Ct);

        Assert.NotNull(Read(baseline, SessionId).Watermark);
        Assert.True(
            counter.Bytes < ReadLimit,
            $"{counter.Bytes} bytes read of a session of {new FileInfo(session.FilePath).Length} bytes");
    }

    [Fact]
    public async Task A_first_poll_without_the_projects_folder_fails_as_not_found_so_that_the_core_asks_again()
    {
        var baseline = await BaselineAsync();

        Assert.Empty(baseline.Sources);
        Assert.Equal(SourceFailureKind.NotFound, baseline.Failure?.Kind);
        Assert.Contains(Projects, baseline.Failure!.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Without_claude_config_dir_the_projects_folder_is_under_dot_claude_in_the_home_folder(string? claudeConfigDir)
    {
        var home = Path.Combine(_root.Path, "home");

        Assert.Equal(Path.Combine(home, ".claude", "projects"), ClaudeCodeSessionOptions.DefaultProjectsFolder(claudeConfigDir, home));
    }

    [Fact]
    public void With_claude_config_dir_the_projects_folder_is_under_it()
    {
        var configDir = Path.Combine(_root.Path, "claude-config");

        Assert.Equal(Path.Combine(configDir, "projects"), ClaudeCodeSessionOptions.DefaultProjectsFolder(configDir, Path.Combine(_root.Path, "home")));
    }

    /// <summary>The bytes read through every stream a feed opened.</summary>
    private sealed class ReadCounter
    {
        public long Bytes;
    }

    /// <summary>A read-only stream that counts what is read through it.</summary>
    private sealed class CountingStream(Stream inner, ReadCounter counter) : Stream
    {
        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => Counted(inner.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer) => Counted(inner.Read(buffer));

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Counted(await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Counted(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void Flush() => inner.Flush();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }

        private int Counted(int read)
        {
            Interlocked.Add(ref counter.Bytes, read);
            return read;
        }
    }

    [Fact]
    public void A_session_has_no_web_page() =>
        Assert.Null(Feed().WebUrl(Key("3f2a9c1e-5b7d-4e8a-9c0f-1a2b3c4d5e6f")));

    [Fact]
    public async Task The_folder_of_a_session_is_its_claude_code_project_whatever_subfolder_its_text_ran_in()
    {
        var session = Session(cwd: "/home/dario/dev/foo")
            .User(Quiet.AddMinutes(-20), "I will write the ADR tomorrow.")
            .MovesTo("/home/dario/dev/foo/sub/bar", "feature/bar")
            .User(Quiet.AddMinutes(-10), "And I will open a work item for the data quality checks.");
        session.Write(Quiet);

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.Contains("project folder /home/dario/dev/foo/sub/bar", excerpt.Context, StringComparison.Ordinal);
        Assert.Equal("foo", Feed().Folder(Key(SessionId), excerpt.Context));
    }

    [Fact]
    public void Before_any_read_the_session_is_looked_up_in_the_folder_and_one_not_there_or_a_key_of_another_feed_has_no_folder()
    {
        Session(cwd: "/home/dario/dev/foo").User(Quiet.AddMinutes(-20), "I will write the ADR.").Write(Quiet);
        var feed = Feed();
        const string context = "Claude Code session s, project folder /home/dario/dev/foo/baz, branch main";

        Assert.Equal("foo", feed.Folder(Key(SessionId), context));
        Assert.Null(feed.Folder(Key(OtherSessionId), context));
        Assert.Null(feed.Folder(new SourceKey("ado-pr:example/Billing/billing-service/1301"), context));
    }

    [Theory]
    [InlineData("-home-dario-dev-foo", "Claude Code session s, project folder /home/dario/dev/foo/sub/bar, branch feature/bar", "foo")]
    [InlineData("-home-dario-dev-foo", "Claude Code session s, project folder /home/dario/dev/foo", "foo")]
    [InlineData("C--src-foo", "Claude Code session s, project folder C:\\src\\foo\\bar, branch main", "foo")]
    [InlineData("c--Users-dario-dev-foo", "Claude Code session s, project folder C:\\Users\\dario\\dev\\foo\\bar, branch main", "foo")]
    [InlineData("c--Users-dario-dev-foo", "Claude Code session s, project folder c:\\Users\\dario\\dev\\foo\\bar, branch main", "foo")]
    [InlineData("c--Users-dario-dev-foo", "Claude Code session s, project folder /c/Users/dario/dev/foo/bar, branch main", "bar")]
    [InlineData("-home-dario-dev-baz", "Claude Code session s, project folder /home/dario/dev/foo/baz, branch feature/a, b", "baz")]
    [InlineData("-home-dario-dev-baz", "Claude Code session s, branch main", null)]
    [InlineData("-home-dario-dev-baz", "Claude Code session s", null)]
    public void The_project_is_the_folder_enclosing_the_texts_folder_that_claude_code_writes_as_the_project_else_that_folder(string project, string context, string? folder) =>
        Assert.Equal(folder, ClaudeCodeSessionFeed.FolderOf(project, context));

    [Fact]
    public void A_folder_that_cannot_be_read_places_nothing_and_is_not_looked_in_again_for_a_minute()
    {
        var feed = Feed();
        const string context = "Claude Code session s, project folder /home/dario/dev/foo, branch main";

        Assert.Null(feed.Folder(Key(SessionId), context));
        Session(cwd: "/home/dario/dev/foo").User(Quiet.AddMinutes(-20), "I will write the ADR.").Write(Quiet);
        Assert.Null(feed.Folder(Key(SessionId), context));

        _time.Advance(ClaudeCodeSessionFeed.UnreadableFor);

        Assert.Equal("foo", feed.Folder(Key(SessionId), context));
    }
}
