using System.Text;
using System.Text.Json.Nodes;
using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Sources.Codex;
using Loom.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.Codex;

/// <summary>
/// The contract of the Codex session feed, over synthetic fixtures in the record shapes Codex
/// writes, each with the Codex version whose shape it follows, and over files the session writer writes in the same shapes.
/// Everything is written in a temporary sessions folder; a file's write time stays at its session's start, as Codex keeps it,
/// and the clock is fake.
/// </summary>
public sealed class CodexSessionFeedTests : IDisposable
{
    /// <summary>The session of <c>vscode-conversation.jsonl</c>.</summary>
    private const string ConversationId = "6b1d2c3e-4f50-4a61-8b72-9c83d4e5f601";

    /// <summary>The session of <c>exec-run.jsonl</c>.</summary>
    private const string ExecId = "1c2d3e4f-5a6b-4c7d-8e9f-0a1b2c3d4e5f";

    private const string SessionId = "3f2a9c1e-5b7d-4e8a-9c0f-1a2b3c4d5e6f";
    private const string OtherSessionId = "9b8a7c6d-1e2f-4a3b-8c4d-5e6f7a8b9c0d";

    private const string Remote = "https://git.example.com/example/billing-service.git";

    /// <summary>A fixed +01:00 zone, so that no test depends on the OS time zone database.</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("loom-test+01", TimeSpan.FromHours(1), "loom test +01", "loom test +01");

    private static readonly DateTimeOffset Now = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    /// <summary>When the sessions the writer makes start: long before <see cref="Now"/>.</summary>
    private static readonly DateTimeOffset Start = new(2026, 11, 4, 7, 50, 0, TimeSpan.Zero);

    private readonly TempFolder _root = new();
    private readonly FakeTimeProvider _time = new(Now);

    public void Dispose() => _root.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Sessions => Path.Combine(_root.Path, "codex", "sessions");

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Codex", "Fixtures", "sessions", name);

    private static SourceKey Key(string sessionId) => new(CodexSessionFeed.SourcePrefix + sessionId);

    private static DateTimeOffset At(int minute, int second = 0) => new(2026, 11, 4, 8, minute, second, TimeSpan.Zero);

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

    private static string Turn(DateTimeOffset at, string speaker, string text) => CodexSessionFile.Turn(at, Zone, speaker, text);

    private CodexSessionFeed Feed(string? folder = null, bool isDefaultFolder = false) =>
        new(new CodexSessionOptions(folder ?? Sessions, Zone, isDefaultFolder), _time);

    private CodexSessionFeed Feed(OpenCounter counter) =>
        new(new CodexSessionOptions(Sessions, Zone), _time, stream =>
        {
            Interlocked.Increment(ref counter.Opens);
            return stream;
        });

    private Task<FeedPoll> PollAsync(Dictionary<SourceKey, Watermark>? since = null) => Feed().PollAsync(since ?? [], [], Ct);

    private Task<FeedPoll> BaselineAsync() => Feed().BaselineAsync([], Ct);

    private CodexSessionFile Session(
        string id = SessionId,
        string cwd = "/work/billing-service",
        JsonNode? source = null,
        string originator = "codex_vscode",
        string version = CodexSessionFile.VsCodeVersion,
        string? historyMode = "paginated") =>
        new(Sessions, id, Start, cwd, source: source, originator: originator, version: version, historyMode: historyMode);

    /// <summary>The VS Code conversation of the fixture, in the sessions folder.</summary>
    private CodexSessionFile Conversation() =>
        new CodexSessionFile(Sessions, ConversationId, new DateTimeOffset(2026, 11, 4, 7, 59, 50, TimeSpan.Zero), meta: false)
            .Fixture(Fixture("vscode-conversation.jsonl"));

    /// <summary>The exec run of the fixture, in the sessions folder.</summary>
    private CodexSessionFile ExecRun() =>
        new CodexSessionFile(Sessions, ExecId, new DateTimeOffset(2026, 11, 4, 7, 40, 0, TimeSpan.Zero), meta: false)
            .Fixture(Fixture("exec-run.jsonl"));

    /// <summary>The five turns of the conversation fixture, as the feed writes them.</summary>
    private static readonly string ConversationText =
        "[2026-11-04 09:00 +01:00] USER: The migration PR 1301 is ready. Once it is merged I will open a work item to drop LEDGER_OLD, and remind me on Friday to check the ingestion dashboard.\n\n"
        + "[2026-11-04 09:01 +01:00] CODEX: I will check the migration script first.\n\n"
        + "[2026-11-04 09:02 +01:00] CODEX: The script is fine. Noted: after PR 1301 is merged, a work item to drop LEDGER_OLD.\n\n"
        + "[2026-11-04 09:05 +01:00] USER: Also draft the release note for version 4.2.\n\n"
        + "[2026-11-04 09:06 +01:00] CODEX: Here is the draft.\nYou said you will send it yourself after the review.";

    // ---- Quiet, read from where the last read stopped ----

    [Fact]
    public async Task A_session_whose_last_record_is_less_than_two_minutes_old_is_not_read_whatever_its_files_write_time_and_is_read_once_it_is()
    {
        // Codex keeps the file's write time at the session's start: an hour and a half ago.
        Session().User(Now.AddMinutes(-3), "I will write the ADR.").Codex(Now.AddSeconds(-90), "Noted.").Write();

        var early = await PollAsync();

        Assert.Empty(Excerpts(early));
        Assert.DoesNotContain(early.Sources, s => s.Failure is not null);

        _time.Advance(TimeSpan.FromSeconds(31));
        var later = await PollAsync(After(early));

        Assert.Single(Excerpts(later));
    }

    [Fact]
    public async Task A_session_whose_length_equals_its_watermarks_offset_is_not_opened()
    {
        Conversation().Write();
        var since = After(await PollAsync());
        var counter = new OpenCounter();

        var again = await Feed(counter).PollAsync(since, [], Ct);

        Assert.Empty(again.Sources);
        Assert.Equal(0, counter.Opens);
    }

    [Fact]
    public async Task A_last_line_without_its_line_end_is_left_for_a_later_poll()
    {
        var session = Session().User(At(10), "I will write the ADR.").Write();
        var since = After(await PollAsync());
        var line = session.UserLine(At(20), "I will also update the runbook tomorrow.");

        session.Raw(line[..(line.Length / 2)]).Write();
        var partial = await PollAsync(since);
        since = After(partial, since);

        Assert.Empty(Excerpts(partial));
        Assert.DoesNotContain(partial.Sources, s => s.Failure is not null);

        session.Raw(line[(line.Length / 2)..] + "\n").Write();
        var complete = Assert.Single(Excerpts(await PollAsync(since)));

        Assert.EndsWith("USER: I will also update the runbook tomorrow.", complete.Text, StringComparison.Ordinal);
    }

    // A VS Code session got a turn 21 hours after it started, in the same file.
    [Fact]
    public async Task A_session_continued_the_next_day_yields_only_its_new_turns_with_the_turns_just_before_them_as_context_each_at_its_own_time()
    {
        var session = Session();
        var rendered = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            var text = $"Turn {i} about the ledger migration.";
            _ = i % 2 == 0 ? session.User(At(i), text) : session.Codex(At(i), text);
            rendered.Add(Turn(At(i), i % 2 == 0 ? "USER" : "CODEX", text));
        }

        session.Write();
        var since = After(await PollAsync());

        var nextDay = Now.AddDays(1);
        _time.SetUtcNow(nextDay);
        session.User(nextDay.AddMinutes(-10), "Back on this: I will send the migration plan to Anna by tomorrow.").Write();
        var excerpt = Assert.Single(Excerpts(await PollAsync(since)));

        // Up to four earlier turns lead the new ones (the core's rule).
        var expected = rendered.Skip(2).Append(Turn(nextDay.AddMinutes(-10), "USER", "Back on this: I will send the migration plan to Anna by tomorrow."));
        Assert.Equal(string.Join("\n\n", expected), excerpt.Text);
        Assert.Equal(nextDay.AddMinutes(-10), excerpt.Timestamp);
    }

    // Codex re-creates its files: an offset alone is not trusted, the ordinal is.
    [Fact]
    public async Task A_file_re_created_with_the_same_records_yields_only_those_after_the_last_ordinal_read()
    {
        var session = Session().User(At(0), "BEFORE I will write the ADR.").Codex(At(1), "BEFORE Noted.").Write();
        var since = After(await PollAsync());

        // The same records, the first written longer, as a re-created file may: every offset moves.
        var lines = session.Lines.ToList();
        var meta = JsonNode.Parse(lines[0])!;
        meta["payload"]!["base_instructions"]!["text"] = "You are a coding agent working in the user's workspace, re-created.";
        lines[0] = meta.ToJsonString();
        session.Raw(string.Join('\n', lines) + "\n").Rewrite();
        var recreated = await PollAsync(since);
        since = After(recreated, since);

        Assert.Empty(Excerpts(recreated));
        Assert.DoesNotContain(recreated.Sources, s => s.Failure is not null);

        session.User(At(5), "AFTER I will close the epic.").Write();
        var grown = Assert.Single(Excerpts(await PollAsync(since)));

        Assert.EndsWith(Turn(At(5), "USER", "AFTER I will close the epic."), grown.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_re_created_without_the_last_ordinal_read_sends_nothing_old()
    {
        var session = Session()
            .User(At(0), "OLD I will write the ADR.")
            .Codex(At(1), "OLD Noted.")
            .User(At(2), "OLD And I will review it with the team.")
            .Write();
        var since = After(await PollAsync());

        // The file now ends before the record the watermark names.
        session.Raw(string.Join('\n', session.Lines.Take(3)) + "\n").Rewrite();
        var recreated = await PollAsync(since);

        Assert.Empty(Excerpts(recreated));
        Assert.DoesNotContain(recreated.Sources, s => s.Failure is not null);
    }

    [Fact]
    public async Task A_long_session_is_cut_into_several_excerpts_that_together_hold_every_turn()
    {
        var session = Session();
        var paragraph = string.Concat(Enumerable.Repeat("The ledger migration needs one more check on the export. ", 60));
        for (var i = 0; i < 20; i++)
        {
            _ = i % 2 == 0 ? session.User(At(i), $"Turn {i}. {paragraph}") : session.Codex(At(i), $"Turn {i}. {paragraph}");
        }

        session.Write();
        var excerpts = Excerpts(await PollAsync());

        Assert.True(excerpts.Count > 1, $"{excerpts.Count} excerpt(s)");
        Assert.Contains("USER: Turn 0.", excerpts[0].Text, StringComparison.Ordinal);
        Assert.Contains("CODEX: Turn 19.", excerpts[^1].Text, StringComparison.Ordinal);
        Assert.All(excerpts, e => Assert.Equal(SourceKind.CodexSession, e.Kind));
    }

    // ---- The folder the session ran in, never the date folder ----

    [Fact]
    public async Task The_excerpt_is_a_codex_session_dated_by_its_last_turn_and_its_context_names_the_session_its_folder_and_its_branch()
    {
        Conversation().Write();

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.Equal(SourceKind.CodexSession, excerpt.Kind);
        Assert.Equal(new DateTimeOffset(2026, 11, 4, 8, 6, 30, 500, TimeSpan.Zero), excerpt.Timestamp);
        Assert.Equal($"Codex session {ConversationId}, project folder /work/billing-service, branch feature/migrate-ledger", excerpt.Context);
    }

    [Fact]
    public async Task The_context_names_the_folder_of_the_last_turns_turn_context_and_the_branch_codex_recorded_at_the_start()
    {
        Session(cwd: "/work/billing-service")
            .TurnContext(At(0), "/work/billing-service")
            .User(At(0), "I will write the ADR.")
            .TurnContext(At(5), "/work/billing-service/src/Ledger")
            .User(At(5), "And I will open a work item for the data quality checks.")
            .Write();

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.Equal($"Codex session {SessionId}, project folder /work/billing-service/src/Ledger, branch feature/migrate-ledger", excerpt.Context);
    }

    [Fact]
    public async Task With_no_turn_context_the_context_names_the_folder_session_meta_records()
    {
        Session(cwd: "/work/payments").User(At(0), "I will open the payments ADR.").Write();

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.Equal($"Codex session {SessionId}, project folder /work/payments, branch feature/migrate-ledger", excerpt.Context);
    }

    [Fact]
    public async Task The_origin_is_the_repository_of_the_folder_the_turns_ran_in_read_from_disk_with_the_recorded_branch()
    {
        const string onDisk = "https://dexter@dev.azure.com/example/Platform/_git/orders";
        var repo = GitFolder.Repository(Path.Combine(_root.Path, "repos", "orders"), onDisk);
        var cwd = Path.Combine(repo, "src", "Ledger");
        Directory.CreateDirectory(cwd);
        Session(cwd: cwd).User(At(0), "After the migration PR is merged I open the cleanup item.").Write();

        var origin = Assert.Single(Excerpts(await PollAsync())).Origin;

        Assert.Equal(new GitOrigin(onDisk, "feature/migrate-ledger"), origin);
    }

    // A removed worktree is likely among the older sessions the first read reads.
    [Fact]
    public async Task When_the_folder_is_gone_the_origin_is_the_repository_url_codex_recorded()
    {
        Session(cwd: Path.Combine(_root.Path, "repos", "gone-worktree")).User(At(0), "After the migration PR is merged I open the cleanup item.").Write();

        var origin = Assert.Single(Excerpts(await PollAsync())).Origin;

        Assert.Equal(new GitOrigin(Remote, "feature/migrate-ledger"), origin);
    }

    // ---- What Codex recorded at the start describes only the folder the session started in ----

    // Guard: Codex writes a turn_context before each turn, which may repeat the folder the session started in.
    [Fact]
    public async Task A_turn_whose_turn_context_repeats_the_starting_folder_keeps_the_recorded_url_and_branch_when_that_folder_is_gone()
    {
        var start = Path.Combine(_root.Path, "repos", "gone-worktree");
        Session(cwd: start).TurnContext(At(0), start).User(At(0), "After the migration PR is merged I open the cleanup item.").Write();

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.Equal(new GitOrigin(Remote, "feature/migrate-ledger"), excerpt.Origin);
        Assert.Equal($"Codex session {SessionId}, project folder {start}, branch feature/migrate-ledger", excerpt.Context);
    }

    // Guard: a folder inside the starting one is the same worktree.
    [Fact]
    public async Task A_turn_in_a_folder_inside_the_starting_folder_keeps_the_recorded_url_and_branch_when_it_is_gone()
    {
        var start = Path.Combine(_root.Path, "repos", "gone-worktree");
        Session(cwd: start).TurnContext(At(0), Path.Combine(start, "src", "Ledger")).User(At(0), "After the migration PR is merged I open the cleanup item.").Write();

        var origin = Assert.Single(Excerpts(await PollAsync())).Origin;

        Assert.Equal(new GitOrigin(Remote, "feature/migrate-ledger"), origin);
    }

    [Fact]
    public async Task A_turn_in_another_folder_on_disk_has_that_folders_remote_and_not_the_branch_codex_recorded_for_the_starting_folder()
    {
        const string otherRemote = "https://github.com/example/payments.git";
        var other = GitFolder.Repository(Path.Combine(_root.Path, "repos", "payments"), otherRemote);
        Session(cwd: Path.Combine(_root.Path, "repos", "gone-worktree"))
            .TurnContext(At(0), other)
            .User(At(0), "After the payments PR is merged I open the cleanup item.")
            .Write();

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.Equal(new GitOrigin(otherRemote, null), excerpt.Origin);
        Assert.Equal($"Codex session {SessionId}, project folder {other}", excerpt.Context);
    }

    [Fact]
    public async Task A_turn_in_another_folder_that_is_gone_has_no_origin_not_the_repository_url_codex_recorded_for_the_starting_folder()
    {
        var other = Path.Combine(_root.Path, "repos", "gone-elsewhere");
        Session(cwd: Path.Combine(_root.Path, "repos", "gone-worktree"))
            .TurnContext(At(0), other)
            .User(At(0), "After the payments PR is merged I open the cleanup item.")
            .Write();

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.Null(excerpt.Origin);
        Assert.Equal($"Codex session {SessionId}, project folder {other}", excerpt.Context);
    }

    // The turns before a read position are read again as context, and must follow the same rule: the new turn is Codex's,
    // so the excerpt's only human turn is one read again.
    [Fact]
    public async Task A_session_continued_later_in_another_folder_on_disk_has_no_recorded_branch_for_the_turns_read_again_as_context()
    {
        const string otherRemote = "https://github.com/example/payments.git";
        var other = GitFolder.Repository(Path.Combine(_root.Path, "repos", "payments"), otherRemote);
        var session = Session(cwd: Path.Combine(_root.Path, "repos", "gone-worktree"))
            .TurnContext(At(0), other)
            .User(At(0), "I will look at the payments retry policy.")
            .Codex(At(1), "The retry policy is in PaymentsClient.")
            .Write();
        var since = After(await PollAsync());

        session.Codex(At(20), "Noted: after the payments PR is merged you open the cleanup item.").Write();
        var excerpt = Assert.Single(Excerpts(await PollAsync(since)));

        Assert.Contains("USER: I will look at the payments retry policy.", excerpt.Text, StringComparison.Ordinal);
        Assert.Equal(new GitOrigin(otherRemote, null), excerpt.Origin);
    }

    [Fact]
    public async Task The_date_folders_give_nothing_the_folder_of_a_session_is_the_last_name_of_the_folder_its_context_names()
    {
        var session = Session(cwd: "/home/dario/dev/foo").User(At(0), "I will write the ADR tomorrow.").Write();

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.DoesNotContain(Path.GetFileName(session.DateFolder), excerpt.Context, StringComparison.Ordinal);
        Assert.Equal("foo", Feed().Folder(Key(SessionId), excerpt.Context));
    }

    [Theory]
    [InlineData("Codex session s, project folder /home/dario/dev/foo/sub/bar, branch feature/bar", "bar")]
    [InlineData("Codex session s, project folder /home/dario/dev/foo, branch main", "foo")]
    [InlineData("Codex session s, project folder C:\\src\\foo\\bar, branch main", "bar")]
    [InlineData("Codex session s, branch main", null)]
    public void The_folder_is_read_from_the_context_with_no_lookup(string context, string? folder) =>
        Assert.Equal(folder, Feed().Folder(Key(SessionId), context));

    [Fact]
    public void A_key_of_another_feed_has_no_folder() =>
        Assert.Null(Feed().Folder(new SourceKey("cc-session:" + SessionId), "Codex session s, project folder /home/dario/dev/foo, branch main"));

    // ---- Only the user's own sessions ----

    [Theory]
    [InlineData("vscode", "codex_vscode")]
    [InlineData("cli", "codex_cli_rs")]
    public async Task A_session_of_the_cli_or_of_the_vs_code_extension_is_read(string source, string originator)
    {
        Session(source: source, originator: originator).User(At(0), "I will write the ADR.").Write();

        var poll = await PollAsync();

        Assert.Null(Read(poll, SessionId).Failure);
        Assert.Single(Excerpts(poll));
    }

    [Theory]
    [InlineData("\"exec\"", "codex_exec")]
    [InlineData("{\"subagent\":{\"other\":\"guardian\"}}", "codex_vscode")]
    [InlineData("{\"subagent\":\"compact\"}", "codex_vscode")]
    public async Task A_session_of_codex_exec_or_of_a_sub_agent_yields_nothing_is_placed_and_is_not_opened_again_as_it_grows(string source, string originator)
    {
        var session = Session(source: JsonNode.Parse(source), originator: originator, version: CodexSessionFile.ExecVersion)
            .User(At(0), "EXEC-TEXT Once PR 1301 is merged I will open a work item to drop LEDGER_OLD.")
            .Codex(At(1), "EXEC-TEXT Noted.")
            .Write();

        var first = await PollAsync();

        var placed = Read(first, SessionId);
        Assert.Null(placed.Failure);
        Assert.NotNull(placed.Watermark);
        Assert.Empty(placed.Excerpts);

        session.User(At(5), "EXEC-TEXT And I will tell the reporting team.").Write();
        var counter = new OpenCounter();
        var again = await Feed(counter).PollAsync(After(first), [], Ct);

        Assert.Empty(again.Sources);
        Assert.Equal(0, counter.Opens);
    }

    [Fact]
    public async Task The_exec_run_of_the_fixture_holding_a_commitment_yields_no_excerpt()
    {
        ExecRun().Write();

        var poll = await PollAsync();

        Assert.NotNull(Read(poll, ExecId).Watermark);
        Assert.Empty(Excerpts(poll));
    }

    [Theory]
    [InlineData("\"appServer\"", "appServer", "codex_app_server")]
    [InlineData("{\"custom\":\"atlas\"}", "atlas", "codex_atlas")]
    public async Task A_session_of_a_kind_loom_does_not_know_fails_naming_its_kind_originator_and_version_each_poll_and_the_others_are_read(
        string source, string kindWord, string originator)
    {
        Session(source: JsonNode.Parse(source), originator: originator, version: "0.180.0").User(At(0), "UNKNOWN-KIND I will write the ADR.").Write();
        Session(OtherSessionId, cwd: "/work/payments").User(At(0), "I will open the payments ADR.").Write();

        var first = await PollAsync();

        var failed = Read(first, SessionId);
        Assert.Equal(SourceFailureKind.FormatNotUnderstood, failed.Failure?.Kind);
        Assert.Contains(kindWord, failed.Failure!.Detail, StringComparison.Ordinal);
        Assert.Contains(originator, failed.Failure.Detail, StringComparison.Ordinal);
        Assert.Contains("0.180.0", failed.Failure.Detail, StringComparison.Ordinal);
        Assert.Null(failed.Watermark);
        Assert.Empty(failed.Excerpts);
        Assert.Single(Read(first, OtherSessionId).Excerpts);

        // No read position: the next poll reads its first line again and fails again.
        var again = await PollAsync(After(first));

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, Read(again, SessionId).Failure?.Kind);
    }

    // ---- Only the user's typed text and Codex's replies ----

    [Fact]
    public async Task Only_the_users_typed_text_and_codexs_replies_of_both_phases_reach_the_excerpt_each_with_its_time_in_the_users_zone()
    {
        Conversation().Write();

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.Equal(ConversationText, excerpt.Text);
        Assert.DoesNotContain("DROPPED", excerpt.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<environment_context>\n  <cwd>/work/billing-service</cwd>\n  <note>DROPPED-BLOCK</note>\n</environment_context>")]
    [InlineData("# AGENTS.md instructions for /work/billing-service\n\n<INSTRUCTIONS>\nDROPPED-BLOCK Run the tests first.\n</INSTRUCTIONS>")]
    [InlineData("<user_shell_command>\n<command>git status</command>\n<result>DROPPED-BLOCK clean</result>\n</user_shell_command>")]
    [InlineData("<turn_aborted>\nDROPPED-BLOCK The user interrupted the turn.\n</turn_aborted>")]
    [InlineData("<subagent_notification>\nDROPPED-BLOCK The review agent finished.\n</subagent_notification>")]
    [InlineData("\n<later_block kind=\"new\">\nDROPPED-BLOCK A block of a later Codex.\n</later_block>\n")]
    public async Task A_user_message_that_is_wholly_one_of_codexs_blocks_is_no_turn(string block)
    {
        Session()
            .User(At(0), "I will write the ADR.")
            .UserItems(At(1), block)
            .Codex(At(2), "Noted.")
            .Write();

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.Equal(Turn(At(0), "USER", "I will write the ADR.") + "\n\n" + Turn(At(2), "CODEX", "Noted."), excerpt.Text);
    }

    [Fact]
    public async Task The_editors_context_before_the_users_request_is_dropped_and_the_request_is_kept()
    {
        Session()
            .User(At(0), "# Context from my IDE setup:\n\n## Active file: src/Ledger/DROPPED-IDE-FILE.cs\n\n## Open tabs:\n- DROPPED-IDE-TAB.cs\n\n"
                + "## My request for Codex:\nOnce PR 1301 is merged I will open a work item to drop LEDGER_OLD.")
            .Write();

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.Contains("Once PR 1301 is merged I will open a work item to drop LEDGER_OLD.", excerpt.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("DROPPED", excerpt.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("My request for Codex", excerpt.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_growth_of_only_codexs_own_records_yields_no_excerpt_and_the_watermark_moves_past_it()
    {
        var session = Conversation().Write();
        var since = After(await PollAsync());

        session.Fixture(Fixture("growth-bookkeeping.jsonl")).Write();
        var poll = await PollAsync(since);

        Assert.Empty(Excerpts(poll));
        var read = Read(poll, ConversationId);
        Assert.Null(read.Failure);
        Assert.NotEqual(since[Key(ConversationId)], Assert.NotNull(read.Watermark));
    }

    [Fact]
    public async Task Tool_calls_their_output_reasoning_events_and_token_records_written_by_the_builder_never_reach_the_excerpt()
    {
        Session()
            .User(At(0), "Run the tests, then I will open the PR.")
            .Bookkeeping(At(1))
            .Codex(At(2), "All 42 tests pass.")
            .Write();

        var excerpt = Assert.Single(Excerpts(await PollAsync()));

        Assert.Equal(Turn(At(0), "USER", "Run the tests, then I will open the PR.") + "\n\n" + Turn(At(2), "CODEX", "All 42 tests pass."), excerpt.Text);
    }

    // ---- Where reading starts ----

    [Fact]
    public async Task A_session_started_after_the_baseline_is_read_from_its_start_and_an_exec_one_is_placed()
    {
        Conversation().Write();
        Session(OtherSessionId, cwd: "/work/payments").User(At(0), "I will open the payments ADR.").Write();
        ExecRun().Write();

        // Neither has a read position: the baseline did not see them.
        var poll = await PollAsync();

        Assert.Equal(ConversationText, Assert.Single(Read(poll, ConversationId).Excerpts).Text);
        Assert.Single(Read(poll, OtherSessionId).Excerpts);
        var exec = Read(poll, ExecId);
        Assert.NotNull(exec.Watermark);
        Assert.Empty(exec.Excerpts);
        Assert.DoesNotContain(poll.Sources, s => s.Failure is not null);
    }

    [Fact]
    public async Task The_baseline_places_every_session_at_its_end_and_reads_nothing()
    {
        Conversation().Write();
        ExecRun().Write();
        // One still being written: placed all the same.
        Session(OtherSessionId, cwd: "/work/payments").User(Now.AddSeconds(-20), "I will open the payments ADR.").Write();

        var baseline = await BaselineAsync();

        Assert.Null(baseline.Failure);
        Assert.Equal(
            new[] { Key(ConversationId).Value, Key(ExecId).Value, Key(OtherSessionId).Value }.Order(StringComparer.Ordinal),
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

    // What loom cannot read at the baseline is old all the same: once it can, only what follows is new.
    [Theory]
    [InlineData("\"appServer\"", "paginated")]
    [InlineData("\"vscode\"", "remote")]
    public async Task A_session_loom_cannot_read_at_the_baseline_is_placed_then_named_at_each_poll_and_its_past_is_not_new_once_it_can(
        string source, string historyMode)
    {
        Session(source: JsonNode.Parse(source), historyMode: historyMode).User(At(0), "OLD I will write the ADR.").Write();

        var baseline = await BaselineAsync();

        Assert.Null(Read(baseline, SessionId).Failure);
        Assert.NotNull(Read(baseline, SessionId).Watermark);
        var positions = After(baseline);
        Assert.Equal(SourceFailureKind.FormatNotUnderstood, Read(await PollAsync(positions), SessionId).Failure?.Kind);

        // The same session as a loom that can read it would find it: its past is not new, what follows is.
        File.Delete(Session().FilePath);
        var readable = Session().User(At(0), "OLD I will write the ADR.").Write();
        Assert.Empty(Excerpts(await PollAsync(positions)));
        readable.User(At(5), "NEW I will open the payments ADR.").Write();

        var excerpt = Assert.Single(Excerpts(await PollAsync(positions)));
        Assert.EndsWith(Turn(At(5), "USER", "NEW I will open the payments ADR."), excerpt.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_session_whose_last_line_is_not_utf8_is_placed_by_the_baseline()
    {
        var broken = Session().User(At(0), "OLD I will write the ADR.").Write();
        var line = Encoding.UTF8.GetBytes("""{"timestamp":"XY","ordinal":99,"type":"event_msg","payload":{}}""");
        var at = line.AsSpan().IndexOf("XY"u8);
        line[at] = 0xC3;
        line[at + 1] = 0x28;
        File.AppendAllBytes(broken.FilePath, [.. line, (byte)'\n']);

        var baseline = await BaselineAsync();

        Assert.Null(Read(baseline, SessionId).Failure);
        Assert.NotNull(Read(baseline, SessionId).Watermark);
        Assert.Empty(Excerpts(await PollAsync(After(baseline))));
    }

    // ---- The folders ----

    [Fact]
    public void The_feed_is_named_after_its_folder_in_its_key_and_in_plain_words()
    {
        var feed = Feed();

        Assert.Equal(("codex-sessions:" + Sessions, "Codex sessions in " + Sessions), (feed.Name.Value, feed.DisplayName));
        Assert.Equal(feed.Name, CodexSessionFeed.NameOf(Sessions));
        Assert.Equal(Key(SessionId), CodexSessionFeed.SourceOf(SessionId));
    }

    [Fact]
    public async Task Each_session_read_is_named_in_plain_words_by_its_folder()
    {
        Conversation().Write();

        var poll = await PollAsync();

        Assert.Equal("A Codex session in /work/billing-service", Read(poll, ConversationId).DisplayName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Without_codex_home_the_sessions_folder_is_under_dot_codex_in_the_home_folder(string? codexHome)
    {
        var home = Path.Combine(_root.Path, "home");

        Assert.Equal(Path.Combine(home, ".codex", "sessions"), CodexSessionOptions.DefaultSessionsFolder(codexHome, home));
    }

    [Fact]
    public void With_codex_home_the_sessions_folder_is_under_it()
    {
        var codexHome = Path.Combine(_root.Path, "codex-home");

        Assert.Equal(Path.Combine(codexHome, "sessions"), CodexSessionOptions.DefaultSessionsFolder(codexHome, Path.Combine(_root.Path, "home")));
    }

    [Fact]
    public async Task A_listed_folder_that_is_missing_fails_the_feed_as_not_found_naming_the_folder_at_every_read()
    {
        var missing = Path.Combine(_root.Path, "wsl", "sessions");

        var poll = await Feed(missing).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);
        var baseline = await Feed(missing).BaselineAsync([], Ct);

        Assert.All(new[] { poll, baseline }, read =>
        {
            Assert.Empty(read.Sources);
            Assert.Equal(SourceFailureKind.NotFound, read.Failure?.Kind);
            Assert.Contains(missing, read.Failure!.Detail, StringComparison.Ordinal);
        });
    }

    // A PC where Codex was never used: its default folder is not there.
    [Fact]
    public async Task Codexs_default_folder_missing_answers_nothing_and_is_no_failure()
    {
        var missing = Path.Combine(_root.Path, "home", ".codex", "sessions");

        var poll = await Feed(missing, isDefaultFolder: true).PollAsync(new Dictionary<SourceKey, Watermark>(), [], Ct);
        var baseline = await Feed(missing, isDefaultFolder: true).BaselineAsync([], Ct);

        Assert.All(new[] { poll, baseline }, read =>
        {
            Assert.Empty(read.Sources);
            Assert.Null(read.Failure);
        });
    }

    [Fact]
    public void A_session_has_no_web_page() => Assert.Null(Feed().WebUrl(Key(SessionId)));

    // ---- A form loom does not understand ----

    [Theory]
    [InlineData("growth-not-json.jsonl")]
    [InlineData("growth-content-not-an-array.jsonl")]
    [InlineData("growth-text-missing.jsonl")]
    [InlineData("growth-no-timestamp.jsonl")]
    public async Task New_records_loom_cannot_read_fail_the_session_naming_the_codex_version_and_the_other_sessions_are_read(string growth)
    {
        var broken = Conversation().Write();
        var since = After(await PollAsync());

        broken.Fixture(Fixture(growth)).Write();
        Session(OtherSessionId, cwd: "/work/payments").User(At(20), "I will open the payments ADR.").Write();
        var poll = await PollAsync(since);

        var failed = Read(poll, ConversationId);
        Assert.Equal(SourceFailureKind.FormatNotUnderstood, failed.Failure?.Kind);
        Assert.Contains(CodexSessionFile.VsCodeVersion, failed.Failure!.Detail, StringComparison.Ordinal);
        Assert.Empty(failed.Excerpts);
        Assert.Null(failed.Watermark);
        Assert.Single(Read(poll, OtherSessionId).Excerpts);
    }

    // A string with bytes that are not UTF-8 parses, then throws when read, which stopped every
    // source's poll instead of failing this session alone.
    [Fact]
    public async Task A_line_holding_bytes_that_are_not_utf8_fails_its_session_alone_and_the_other_sessions_are_read()
    {
        var broken = Conversation().Write();
        var since = After(await PollAsync());

        var line = Encoding.UTF8.GetBytes(broken.UserLine(At(20), "I will write the ADR by XY."));
        var at = line.AsSpan().IndexOf("XY"u8);
        line[at] = 0xC3;
        line[at + 1] = 0x28;
        File.AppendAllBytes(broken.FilePath, [.. line, (byte)'\n']);
        Session(OtherSessionId, cwd: "/work/payments").User(At(20), "I will open the payments ADR.").Write();
        var poll = await PollAsync(since);

        var failed = Read(poll, ConversationId);
        Assert.Equal(SourceFailureKind.FormatNotUnderstood, failed.Failure?.Kind);
        Assert.Empty(failed.Excerpts);
        Assert.Single(Read(poll, OtherSessionId).Excerpts);
    }

    [Fact]
    public async Task A_file_whose_first_line_is_not_session_meta_fails_and_the_other_sessions_are_read()
    {
        new CodexSessionFile(Sessions, SessionId, Start, meta: false).User(At(0), "I will write the ADR.").Write();
        Session(OtherSessionId, cwd: "/work/payments").User(At(0), "I will open the payments ADR.").Write();

        var poll = await PollAsync();

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, Read(poll, SessionId).Failure?.Kind);
        Assert.Single(Read(poll, OtherSessionId).Excerpts);
    }

    [Fact]
    public async Task A_session_meta_without_a_source_fails_naming_the_codex_version()
    {
        var session = new CodexSessionFile(Sessions, SessionId, Start, meta: false);
        var payload = CodexSessionFile.Meta(SessionId, Start, "/work/billing-service", "main", JsonValue.Create("vscode")!, "codex_vscode", "0.180.0", Remote, "paginated");
        payload.Remove("source");
        session.Record(Start, "session_meta", payload).User(At(0), "I will write the ADR.").Write();

        var failure = Read(await PollAsync(), SessionId).Failure;

        Assert.Equal(SourceFailureKind.FormatNotUnderstood, failure?.Kind);
        Assert.Contains("0.180.0", failure!.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("paginated", true)]
    [InlineData("legacy", true)]
    [InlineData(null, true)]
    [InlineData("remote", false)]
    public async Task A_history_mode_other_than_paginated_or_legacy_fails_naming_the_codex_version(string? historyMode, bool read)
    {
        Session(version: "0.180.0", historyMode: historyMode).User(At(0), "I will write the ADR.").Write();
        Session(OtherSessionId, cwd: "/work/payments").User(At(0), "I will open the payments ADR.").Write();

        var poll = await PollAsync();

        var session = Read(poll, SessionId);
        if (read)
        {
            Assert.Null(session.Failure);
            Assert.Single(session.Excerpts);
        }
        else
        {
            Assert.Equal(SourceFailureKind.FormatNotUnderstood, session.Failure?.Kind);
            Assert.Contains("0.180.0", session.Failure!.Detail, StringComparison.Ordinal);
        }

        Assert.Single(Read(poll, OtherSessionId).Excerpts);
    }

    /// <summary>The session files a feed opened.</summary>
    private sealed class OpenCounter
    {
        public int Opens;
    }
}
