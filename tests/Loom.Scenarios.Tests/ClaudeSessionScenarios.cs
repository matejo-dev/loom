using System.Text;
using System.Text.Json;
using Loom.Core.Extraction;
using Loom.Testing;
using Microsoft.Extensions.Configuration;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Claude Code sessions read by the daemon's own poll, from session files written in the
/// daemon's projects folder with last write times on the daemon's fake clock. The daemon's first poll records the
/// sessions that exist then as read, so a scenario writes its sessions after that poll unless it is about it.
/// </summary>
public sealed class ClaudeSessionScenarios : IDisposable
{
    private const string SessionId = "3f2a9c1e-5b7d-4e8a-9c0f-1a2b3c4d5e6f";
    private const string OtherSessionId = "9b8a7c6d-1e2f-4a3b-8c4d-5e6f7a8b9c0d";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    // loom runs with invariant globalization, so the zone id is the one this OS knows (docs/configuration.md, TimeZone).
    private static readonly string Rome = OperatingSystem.IsWindows() ? "W. Europe Standard Time" : "Europe/Rome";

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static ExtractedStep Cleanup() => Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301");

    /// <summary>Waits until the poll that started at <paramref name="at"/> has ended.</summary>
    private static Task PollEndedAsync(LoomMcp mcp, DateTimeOffset at) =>
        Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("lastPollAt") is { ValueKind: JsonValueKind.String } ended
                && ended.GetDateTimeOffset() == at,
            $"the poll of {at:O} ended");

    /// <summary>
    /// Starts the daemon on an empty projects folder and waits for its first poll: from then on every session written
    /// is new to it.
    /// </summary>
    private static async Task<LoomMcp> StartedAsync(DaemonFactory daemon)
    {
        Directory.CreateDirectory(daemon.ProjectsDir);
        var mcp = await daemon.ConnectAsync();
        await PollEndedAsync(mcp, daemon.Time.GetUtcNow());
        return mcp;
    }

    private static async Task<JsonElement[]> CandidatesAsync(LoomMcp mcp) =>
        [.. (await mcp.CallAsync("list_candidates")).EnumerateArray()];

    [Fact]
    public async Task A_commitment_in_a_session_becomes_a_candidate_on_the_first_poll_after_two_quiet_minutes_and_not_before()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["PollIntervalMinutes"] = "1" });
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        daemon.Time.Advance(TimeSpan.FromSeconds(30));
        var session = new ClaudeSessionFile(daemon.ProjectsDir, SessionId)
            .User(t0.AddSeconds(10), "Once PR 1301 is merged I will open a work item to drop LEDGER_OLD.")
            .Claude(t0.AddSeconds(20), "Noted.")
            .Write(t0.AddSeconds(30));
        daemon.Extraction.Yields(Extracted.Plan(Cleanup()));

        daemon.Time.Advance(TimeSpan.FromSeconds(30));
        await PollEndedAsync(mcp, t0.AddMinutes(1));
        Assert.Empty(await CandidatesAsync(mcp));

        daemon.Time.Advance(TimeSpan.FromMinutes(1));
        await PollEndedAsync(mcp, t0.AddMinutes(2));
        Assert.Empty(await CandidatesAsync(mcp));

        daemon.Time.Advance(TimeSpan.FromMinutes(1));
        await PollEndedAsync(mcp, t0.AddMinutes(3));
        var candidate = Assert.Single(await CandidatesAsync(mcp));
        Assert.Equal(session.SourceKey, candidate.GetProperty("source").GetString());
        Assert.Equal(SourceKind.ClaudeSession, Assert.Single(daemon.Extraction.Requests).SourceKind);
    }

    [Fact]
    public async Task The_text_sent_to_the_extraction_carries_the_time_of_every_turn_in_the_users_zone()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["TimeZone"] = Rome });
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        new ClaudeSessionFile(daemon.ProjectsDir, SessionId)
            .User(new DateTimeOffset(2026, 11, 4, 8, 0, 0, TimeSpan.Zero), "Remind me on Friday to check the ingestion dashboard.")
            .Claude(new DateTimeOffset(2026, 11, 4, 8, 1, 0, TimeSpan.Zero), "Noted: Friday, the ingestion dashboard.")
            .User(new DateTimeOffset(2026, 11, 4, 8, 20, 0, TimeSpan.Zero), "And I will write the ADR tomorrow.")
            .Write(t0);
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));

        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.Equal(
            "[2026-11-04 09:00 +01:00] USER: Remind me on Friday to check the ingestion dashboard.\n\n"
            + "[2026-11-04 09:01 +01:00] CLAUDE: Noted: Friday, the ingestion dashboard.\n\n"
            + "[2026-11-04 09:20 +01:00] USER: And I will write the ADR tomorrow.",
            request.Text);
    }

    [Theory]
    [InlineData("confirm_candidate")]
    [InlineData("reject_candidate")]
    public async Task A_session_that_grows_does_not_propose_again_a_step_the_user_already_answered(string answer)
    {
        using var daemon = new DaemonFactory(_root.Path);
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        var session = new ClaudeSessionFile(daemon.ProjectsDir, SessionId)
            .User(t0.AddMinutes(-2), "Once PR 1301 is merged I will open a work item to drop LEDGER_OLD.")
            .Claude(t0.AddMinutes(-1), "Noted.")
            .Write(t0);
        daemon.Extraction
            .Yields(Extracted.Plan(Cleanup()))
            .Yields(Extracted.Plan(Cleanup(), Extracted.Manual("Update the runbook", ExtractedAction.WriteDocument, "runbook")));
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));
        var planId = Assert.Single(await CandidatesAsync(mcp)).GetProperty("id").GetString();
        await mcp.CallAsync(answer, answer == "reject_candidate" ? new { planId, reason = "not_a_commitment" } : (object)new { planId });

        session.User(t0.AddMinutes(15), "I will also update the runbook tomorrow.").Write(t0.AddMinutes(15));
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(30));

        Assert.Equal(2, daemon.Extraction.Requests.Count);
        var step = Assert.Single(Assert.Single(await CandidatesAsync(mcp)).GetProperty("steps").EnumerateArray());
        Assert.Equal("Update the runbook", step.GetProperty("description").GetString());
    }

    [Fact]
    public async Task Files_in_a_sessions_subagents_and_tool_results_folders_never_reach_the_extraction()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        var session = new ClaudeSessionFile(daemon.ProjectsDir, SessionId)
            .User(t0.AddMinutes(-2), "I will write the ADR.")
            .Write(t0);
        var stray = new ClaudeSessionFile(daemon.ProjectsDir, SessionId).UserLine(t0.AddMinutes(-1), "SUBAGENT-TEXT I will rewrite the legacy views.");
        foreach (var path in new[]
        {
            Path.Combine(session.SessionFolder, "subagents", "agent-a1b2c3d.jsonl"),
            Path.Combine(session.SessionFolder, "tool-results", "toolu_01A.jsonl"),
        })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, stray + "\n", Utf8);
            File.SetLastWriteTimeUtc(path, t0.UtcDateTime);
        }

        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));

        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.Contains("I will write the ADR.", request.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("SUBAGENT-TEXT", request.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sessions_written_before_the_daemons_first_poll_never_reach_the_extraction_and_one_written_after_does()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var t0 = daemon.Time.GetUtcNow();
        new ClaudeSessionFile(daemon.ProjectsDir, SessionId)
            .User(t0.AddDays(-3), "OLD-SESSION I will rewrite the legacy views by Friday.")
            .Claude(t0.AddDays(-3).AddMinutes(1), "OLD-SESSION Noted.")
            .Write(t0.AddDays(-3));
        daemon.Extraction.AlwaysYields(Extracted.Nothing());
        await using var mcp = await daemon.ConnectAsync();
        await PollEndedAsync(mcp, t0);

        new ClaudeSessionFile(daemon.ProjectsDir, OtherSessionId, cwd: "/work/payments")
            .User(t0, "I will open the payments ADR.")
            .Write(t0);
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));

        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.Contains("I will open the payments ADR.", request.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("OLD-SESSION", request.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_session_that_grows_with_another_work_item_after_the_same_pr_yields_it_marked_as_a_possible_duplicate_not_dropped()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        var tableCleanup = Extracted.When(ExtractedTrigger.PrCompleted, "Open a work item for the table cleanup", "PR 1301");
        var docs = Extracted.When(ExtractedTrigger.PrCompleted, "Open a work item for the docs", "PR 1301");
        var session = new ClaudeSessionFile(daemon.ProjectsDir, SessionId)
            .User(t0.AddMinutes(-2), "After PR 1301 open a work item for the table cleanup.")
            .Claude(t0.AddMinutes(-1), "Noted.")
            .Write(t0);
        // The second excerpt repeats the first turn as context, so the extraction finds both steps.
        daemon.Extraction
            .Yields(Extracted.Plan(tableCleanup))
            .Yields(Extracted.Plan(tableCleanup, docs));
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));
        var first = Assert.Single(await CandidatesAsync(mcp));
        var planId = first.GetProperty("id").GetString();
        var earlierStepId = Assert.Single(first.GetProperty("steps").EnumerateArray()).GetProperty("id").GetString();
        await mcp.CallAsync("confirm_candidate", new { planId });

        session.User(t0.AddMinutes(15), "After PR 1301 open a work item for the docs.").Write(t0.AddMinutes(15));
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(30));

        var step = Assert.Single(Assert.Single(await CandidatesAsync(mcp)).GetProperty("steps").EnumerateArray());
        Assert.Equal("Open a work item for the docs", step.GetProperty("description").GetString());
        var mark = step.GetProperty("possibleDuplicateOf");
        Assert.Equal(planId, mark.GetProperty("plan").GetString());
        Assert.Equal(earlierStepId, mark.GetProperty("step").GetString());
        Assert.Equal("Open a work item for the table cleanup", mark.GetProperty("description").GetString());
    }

    [Fact]
    public async Task A_session_that_grows_shows_in_its_analysis_the_step_it_did_not_propose_again_and_the_step_that_step_repeats()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        var session = new ClaudeSessionFile(daemon.ProjectsDir, SessionId)
            .User(t0.AddMinutes(-2), "Once PR 1301 is merged I will open a work item to drop LEDGER_OLD.")
            .Claude(t0.AddMinutes(-1), "Noted.")
            .Write(t0);
        daemon.Extraction
            .Yields(Extracted.Plan(Cleanup()))
            .Yields(Extracted.Plan(Cleanup(), Extracted.Manual("Update the runbook", ExtractedAction.WriteDocument, "runbook")));
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));
        var first = Assert.Single(await CandidatesAsync(mcp));
        var planId = first.GetProperty("id").GetString();
        var earlierStepId = Assert.Single(first.GetProperty("steps").EnumerateArray()).GetProperty("id").GetString();
        await mcp.CallAsync("confirm_candidate", new { planId });

        session.User(t0.AddMinutes(15), "I will also update the runbook tomorrow.").Write(t0.AddMinutes(15));
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(30));

        var excerptId = (await mcp.CallAsync("list_excerpts")).EnumerateArray().Last().GetProperty("id").GetString();
        var analysis = Assert.Single((await mcp.CallAsync("list_analyses", new { excerptId })).GetProperty("analyses").EnumerateArray());
        Assert.Equal(2, analysis.GetProperty("result").GetProperty("steps").GetArrayLength());
        var dropped = Assert.Single(analysis.GetProperty("dropped").EnumerateArray());
        Assert.Equal("Drop LEDGER_OLD", dropped.GetProperty("step").GetProperty("description").GetString());
        Assert.Equal(planId, dropped.GetProperty("plan").GetString());
        Assert.Equal(earlierStepId, dropped.GetProperty("repeats").GetString());
    }

    [Fact]
    public async Task Switched_off_the_daemon_reads_no_session()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["Sources:ClaudeCode:Enabled"] = "false" });
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        new ClaudeSessionFile(daemon.ProjectsDir, SessionId)
            .User(t0, "I will write the ADR.")
            .Write(t0);
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));

        Assert.Empty(daemon.Extraction.Requests);
        Assert.Empty((await mcp.CallAsync("list_excerpts")).EnumerateArray());
    }

    [Fact]
    public async Task Stopped_for_two_days_with_the_sessions_on_the_daemon_reads_what_they_got_meanwhile()
    {
        ClaudeSessionFile session;
        DateTimeOffset t0;
        using (var first = new DaemonFactory(_root.Path))
        {
            t0 = first.Time.GetUtcNow();
            await using var mcp = await StartedAsync(first);
            session = new ClaudeSessionFile(first.ProjectsDir, SessionId).User(t0, "BEFORE I will write the ADR.").Write(t0);
            first.Extraction.AlwaysYields(Extracted.Nothing());
            first.Time.Advance(TimeSpan.FromMinutes(15));
            await PollEndedAsync(mcp, t0.AddMinutes(15));
            Assert.Single(first.Extraction.Requests);
        }

        // The PC was off, or the daemon stopped: the session grew meanwhile, with the feed still switched on.
        session.User(t0.AddDays(1), "MEANWHILE I will rename the queue.").Write(t0.AddDays(1));
        var againAt = t0.AddDays(2);
        using var again = new DaemonFactory(_root.Path);
        again.Time.SetUtcNow(againAt);
        again.Extraction.AlwaysYields(Extracted.Nothing());
        await using var after = await again.ConnectAsync();
        await PollEndedAsync(after, againAt);

        var request = Assert.Single(again.Extraction.Requests);
        Assert.EndsWith("MEANWHILE I will rename the queue.", request.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Switched_on_again_after_two_days_the_daemon_skips_what_was_written_meanwhile_and_reads_what_comes_after()
    {
        ClaudeSessionFile session;
        DateTimeOffset t0;
        using (var on = new DaemonFactory(_root.Path))
        {
            t0 = on.Time.GetUtcNow();
            await using var mcp = await StartedAsync(on);
            session = new ClaudeSessionFile(on.ProjectsDir, SessionId).User(t0, "BEFORE I will write the ADR.").Write(t0);
            on.Extraction.AlwaysYields(Extracted.Nothing());
            on.Time.Advance(TimeSpan.FromMinutes(15));
            await PollEndedAsync(mcp, t0.AddMinutes(15));
            Assert.Contains("BEFORE", Assert.Single(on.Extraction.Requests).Text, StringComparison.Ordinal);
        }

        var offAt = t0.AddDays(2);
        using (var off = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["Sources:ClaudeCode:Enabled"] = "false" }))
        {
            off.Time.SetUtcNow(offAt);
            await using var mcp = await off.ConnectAsync();
            await PollEndedAsync(mcp, offAt);
            session.User(offAt, "WHILE-OFF I will rename the queue.").Write(offAt);
            off.Time.Advance(TimeSpan.FromMinutes(15));
            await PollEndedAsync(mcp, offAt.AddMinutes(15));
            Assert.Empty(off.Extraction.Requests);
        }

        var againAt = offAt.AddHours(1);
        using var again = new DaemonFactory(_root.Path);
        again.Time.SetUtcNow(againAt);
        again.Extraction.AlwaysYields(Extracted.Nothing());
        await using var after = await again.ConnectAsync();
        await PollEndedAsync(after, againAt);

        // The session grew while the feed was off and has been quiet for an hour: a poll from its old read position would
        // read it now. The baseline reads nothing.
        Assert.Empty(again.Extraction.Requests);
        Assert.Single((await after.CallAsync("list_excerpts")).EnumerateArray());

        session.User(againAt.AddMinutes(1), "AFTER I will close the epic.").Write(againAt.AddMinutes(1));
        again.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(after, againAt.AddMinutes(15));

        // What came after is read; the turns before it come along only as its context, as for any session that grows.
        var request = Assert.Single(again.Extraction.Requests);
        Assert.EndsWith("AFTER I will close the epic.", request.Text, StringComparison.Ordinal);
    }

    // A second projects folder, as a WSL distribution's would be.
    private string MoreProjectsDir => Path.Combine(_root.Path, "wsl-projects");

    // The daemon's own projects folder (DaemonFactory.ProjectsDir), known before the daemon is made.
    private string MainProjectsDir => Path.Combine(_root.Path, "claude", "projects");

    // Both folders in the one list, Sources:ClaudeCode:ProjectsFolders, in the order given.
    private static Dictionary<string, string?> WithFolders(params string[] folders) =>
        folders.Select((folder, i) => (folder, i)).ToDictionary(p => $"Sources:ClaudeCode:ProjectsFolders:{p.i}", p => (string?)p.folder);

    private Dictionary<string, string?> WithMoreFolder() => WithFolders(MainProjectsDir, MoreProjectsDir);

    [Fact]
    public async Task A_session_in_a_further_projects_folder_becomes_a_candidate_as_one_in_the_main_folder_does()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: WithMoreFolder());
        var t0 = daemon.Time.GetUtcNow();
        Directory.CreateDirectory(MoreProjectsDir);
        await using var mcp = await StartedAsync(daemon);
        var main = new ClaudeSessionFile(daemon.ProjectsDir, SessionId)
            .User(t0, "Once PR 1301 is merged I will open a work item to drop LEDGER_OLD.")
            .Write(t0);
        var wsl = new ClaudeSessionFile(MoreProjectsDir, OtherSessionId, cwd: "/home/dario/payments")
            .User(t0, "I will open the payments ADR.")
            .Write(t0);
        daemon.Extraction.AlwaysYields(Extracted.Plan(Cleanup()));

        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));

        Assert.Equal(
            [main.SourceKey, wsl.SourceKey],
            (await CandidatesAsync(mcp)).Select(c => c.GetProperty("source").GetString()).Order(StringComparer.Ordinal));
        Assert.Equal(2, daemon.Extraction.Requests.Count);
        Assert.Contains(daemon.Extraction.Requests, r => r.Text.Contains("I will open the payments ADR.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_folder_listed_after_the_first_poll_sends_none_of_its_older_sessions_and_reads_what_is_written_after()
    {
        DateTimeOffset t0;
        using (var first = new DaemonFactory(_root.Path))
        {
            t0 = first.Time.GetUtcNow();
            await using var mcp = await StartedAsync(first);
            first.Time.Advance(TimeSpan.FromMinutes(15));
            await PollEndedAsync(mcp, t0.AddMinutes(15));
        }

        // Months of WSL history, already there when the folder is listed.
        var wsl = new ClaudeSessionFile(MoreProjectsDir, OtherSessionId, cwd: "/home/dario/payments")
            .User(t0.AddDays(-30), "OLD-WSL I will rewrite the legacy views by Friday.")
            .Write(t0.AddDays(-30));

        var againAt = t0.AddHours(1);
        using var again = new DaemonFactory(_root.Path, settings: WithMoreFolder());
        again.Time.SetUtcNow(againAt);
        again.Extraction.AlwaysYields(Extracted.Nothing());
        await using var after = await again.ConnectAsync();
        await PollEndedAsync(after, againAt);
        Assert.Empty(again.Extraction.Requests);

        wsl.User(againAt, "NEW-WSL I will close the epic.").Write(againAt);
        again.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(after, againAt.AddMinutes(15));

        var request = Assert.Single(again.Extraction.Requests);
        Assert.EndsWith("NEW-WSL I will close the epic.", request.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_further_folder_that_cannot_be_read_fails_alone_under_its_own_name_and_the_main_folder_is_read()
    {
        // The WSL distribution is not running: its folder is not there.
        using var daemon = new DaemonFactory(_root.Path, settings: WithMoreFolder());
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        new ClaudeSessionFile(daemon.ProjectsDir, SessionId).User(t0, "I will write the ADR.").Write(t0);
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));

        Assert.Single(daemon.Extraction.Requests);
        var failing = Assert.Single((await mcp.CallAsync("get_status")).GetProperty("failingSources").EnumerateArray());
        Assert.Equal("cc-sessions:" + MoreProjectsDir, failing.GetProperty("source").GetString());
        var detail = failing.GetProperty("detail").GetString();
        Assert.Contains(MoreProjectsDir, detail, StringComparison.Ordinal);
        Assert.Contains("Sources:ClaudeCode:ProjectsFolders", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Listing_the_main_folder_after_another_keeps_its_read_positions_and_reads_only_what_comes_after()
    {
        ClaudeSessionFile session;
        DateTimeOffset t0;
        using (var first = new DaemonFactory(_root.Path))
        {
            t0 = first.Time.GetUtcNow();
            await using var mcp = await StartedAsync(first);
            session = new ClaudeSessionFile(first.ProjectsDir, SessionId).User(t0, "BEFORE I will write the ADR.").Write(t0);
            first.Extraction.AlwaysYields(Extracted.Nothing());
            first.Time.Advance(TimeSpan.FromMinutes(15));
            await PollEndedAsync(mcp, t0.AddMinutes(15));
            Assert.Single(first.Extraction.Requests);
        }

        // The list names the WSL folder first: the main folder's sessions are not new for being listed second.
        Directory.CreateDirectory(MoreProjectsDir);
        var againAt = t0.AddHours(1);
        using var again = new DaemonFactory(_root.Path, settings: WithFolders(MoreProjectsDir, MainProjectsDir));
        again.Time.SetUtcNow(againAt);
        again.Extraction.AlwaysYields(Extracted.Nothing());
        await using var after = await again.ConnectAsync();
        await PollEndedAsync(after, againAt);
        Assert.Empty(again.Extraction.Requests);

        session.User(againAt, "AFTER I will close the epic.").Write(againAt);
        again.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(after, againAt.AddMinutes(15));

        var request = Assert.Single(again.Extraction.Requests);
        Assert.EndsWith("AFTER I will close the epic.", request.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Switched_off_the_daemon_reads_no_session_in_any_folder()
    {
        var settings = WithMoreFolder();
        settings["Sources:ClaudeCode:Enabled"] = "false";
        using var daemon = new DaemonFactory(_root.Path, settings: settings);
        var t0 = daemon.Time.GetUtcNow();
        Directory.CreateDirectory(MoreProjectsDir);
        await using var mcp = await StartedAsync(daemon);
        new ClaudeSessionFile(daemon.ProjectsDir, SessionId).User(t0, "I will write the ADR.").Write(t0);
        new ClaudeSessionFile(MoreProjectsDir, OtherSessionId).User(t0, "I will open the payments ADR.").Write(t0);
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));

        Assert.Empty(daemon.Extraction.Requests);
        Assert.Empty((await mcp.CallAsync("get_status")).GetProperty("failingSources").EnumerateArray());
    }

    [Fact]
    public async Task An_install_from_before_the_list_keeps_its_read_positions_and_reads_only_what_comes_after()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var t0 = daemon.Time.GetUtcNow();
        var session = new ClaudeSessionFile(daemon.ProjectsDir, SessionId)
            .User(t0.AddDays(-1), "OLD I will rewrite the legacy views by Friday.")
            .Write(t0.AddDays(-1));
        await FormerStoreAsync(daemon, t0.AddDays(-1));
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        // The first start of this version: the session is quiet and longer than nothing, so read positions lost would send it.
        await using var mcp = await daemon.ConnectAsync();
        await PollEndedAsync(mcp, t0);
        Assert.Empty(daemon.Extraction.Requests);

        session.User(t0, "NEW I will close the epic.").Write(t0);
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));

        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.EndsWith("NEW I will close the epic.", request.Text, StringComparison.Ordinal);
    }

    // The store as an earlier loom left it: its one session feed, cc-sessions, baselined at <paramref name="at"/> with every
    // session of the daemon's folder read to its end, as that feed's own baseline places them.
    private static async Task FormerStoreAsync(DaemonFactory daemon, DateTimeOffset at)
    {
        var former = new Loom.Core.SourceKey("cc-sessions");
        var baseline = await new Loom.Sources.ClaudeCode.ClaudeCodeSessionFeed(
                new Loom.Sources.ClaudeCode.ClaudeCodeSessionOptions(daemon.ProjectsDir, [], TimeZoneInfo.Utc), daemon.Time)
            .BaselineAsync([], TestContext.Current.CancellationToken);
        Assert.NotEmpty(baseline.Sources);

        Directory.CreateDirectory(daemon.DataDir);
        var store = Loom.Store.Sqlite.SqliteStore.Open(new Loom.Host.LoomPaths(daemon.ConfigDir, daemon.DataDir).DatabaseFile);
        using var owner = store.ForOwner(new Loom.Core.OwnerId(daemon.Owner));
        using var tx = owner.Begin();
        tx.Sources.Save(new Loom.Core.Storage.SourceRecord(former, former, null, null, 0, null, BaselinedAt: at));
        foreach (var read in baseline.Sources)
        {
            tx.Sources.Save(new Loom.Core.Storage.SourceRecord(read.Source, former, read.Watermark, null, 0, null));
        }

        tx.Commit();
    }

    // ---- Repeats told apart as the folder's file system tells them apart ----

    // On Linux every path is compared exactly, since capitals tell folders apart there.
    [Fact]
    public async Task On_linux_two_folders_whose_paths_differ_only_in_case_are_both_read_each_by_its_own_feed()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Two such paths are one folder on Windows, whose file system ignores case; the Linux gate runs this.");
            return;
        }

        var lower = Path.Combine(_root.Path, "wsl-projects");
        var upper = Path.Combine(_root.Path, "WSL-projects");
        Directory.CreateDirectory(lower);
        Directory.CreateDirectory(upper);
        using var daemon = new DaemonFactory(_root.Path, settings: WithFolders(lower, upper));
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        new ClaudeSessionFile(lower, SessionId).User(t0, "LOWER I will write the ADR.").Write(t0);
        new ClaudeSessionFile(upper, OtherSessionId).User(t0, "UPPER I will open the payments ADR.").Write(t0);
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));

        Assert.Equal(2, daemon.Extraction.Requests.Count);
        Assert.Contains(daemon.Extraction.Requests, r => r.Text.Contains("LOWER I will write the ADR.", StringComparison.Ordinal));
        Assert.Contains(daemon.Extraction.Requests, r => r.Text.Contains("UPPER I will open the payments ADR.", StringComparison.Ordinal));
        Assert.Empty((await mcp.CallAsync("get_status")).GetProperty("failingSources").EnumerateArray());
    }

    // On Windows a drive path, whose file system ignores case, listed twice in two cases is one folder.
    [Fact]
    public void On_windows_a_drive_path_listed_twice_in_two_cases_is_one_folder()
    {
        if (!OperatingSystem.IsWindows())
        {
            // A drive path is not a full path on Linux; the Windows run checks this. No skip: the gate fails on any
            // test not run, so on Linux it asserts nothing, as PlatformTests does off the gate.
            return;
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(WithFolders(@"C:\Users\dario\.claude\projects", @"c:\users\DARIO\.claude\projects"))
            .Build();

        Assert.Equal([@"C:\Users\dario\.claude\projects"], Loom.Host.SessionFeedSettings.Folders(configuration));
    }

    // A WSL or network path is one folder only when written exactly the same, since WSL's file system
    // tells capitals apart; the cost accepted is a network share that ignores case, listed twice so, read twice.
    [Theory]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\dario\.claude\projects", @"\\wsl.localhost\Ubuntu\home\Dario\.claude\projects")]
    [InlineData(@"\\fileserver\claude\projects", @"\\FILESERVER\claude\projects")]
    public void On_windows_two_wsl_or_network_paths_differing_only_in_case_are_two_folders(string first, string second)
    {
        if (!OperatingSystem.IsWindows())
        {
            // A \\ path is not a full path on Linux; the Windows run checks this. No skip: the gate fails on any test
            // not run, so on Linux it asserts nothing, as PlatformTests does off the gate.
            return;
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(WithFolders(first, second, first))
            .Build();

        Assert.Equal([first, second], Loom.Host.SessionFeedSettings.Folders(configuration));
    }

    // ---- The read positions move before the single folder's key is retired ----

    // Guard: a first start of this version cut after the read positions moved and before the single folder's key was retired
    // (the store as that step leaves it, built by the test) is completed by the next start: no session read again, the key
    // retired and its folder the list. The first start of such an installation is the test above it.
    [Fact]
    public async Task A_first_start_cut_after_the_read_positions_moved_is_completed_by_the_next_reading_no_session_again()
    {
        var former = Path.Combine(_root.Path, "elsewhere", "projects");
        using var daemon = new DaemonFactory(_root.Path);
        var t0 = daemon.Time.GetUtcNow();
        var session = new ClaudeSessionFile(former, SessionId)
            .User(t0.AddDays(-1), "OLD I will rewrite the legacy views by Friday.")
            .Write(t0.AddDays(-1));
        var settings = await PositionsMovedStoreAsync(daemon, former, t0.AddDays(-1));
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        await using var mcp = await daemon.ConnectAsync();
        await PollEndedAsync(mcp, t0);

        Assert.Empty(daemon.Extraction.Requests);
        var rows = settings.Read();
        Assert.False(rows.ContainsKey("Sources:ClaudeCode:ProjectsFolder"));
        Assert.Equal([former], JsonSerializer.Deserialize<string[]>(rows["Sources:ClaudeCode:ProjectsFolders"])!);

        session.User(t0, "NEW I will close the epic.").Write(t0);
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));

        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.EndsWith("NEW I will close the epic.", request.Text, StringComparison.Ordinal);
    }

    // The store of an installation from before the list, as a start of this version leaves it once the read positions of
    // its one session feed have moved to the feed of the folder it read (SessionFeedSettings.MoveFormerReadPositions), and
    // before the settings retire the single folder's key: that key still saved in the store, with loom.json present so that
    // the store is the source of the settings. Returns the store's settings, to read after the start.
    private static async Task<Loom.Store.Sqlite.SettingTable> PositionsMovedStoreAsync(DaemonFactory daemon, string folder, DateTimeOffset at)
    {
        var former = new Loom.Core.SourceKey(Loom.Sources.ClaudeCode.ClaudeCodeSessionFeed.FormerName);
        var feed = Loom.Sources.ClaudeCode.ClaudeCodeSessionFeed.NameOf(folder);
        var baseline = await new Loom.Sources.ClaudeCode.ClaudeCodeSessionFeed(
                new Loom.Sources.ClaudeCode.ClaudeCodeSessionOptions(folder, [], TimeZoneInfo.Utc), daemon.Time)
            .BaselineAsync([], TestContext.Current.CancellationToken);
        Assert.NotEmpty(baseline.Sources);

        var paths = new Loom.Host.LoomPaths(daemon.ConfigDir, daemon.DataDir);
        Directory.CreateDirectory(daemon.ConfigDir);
        await File.WriteAllTextAsync(paths.UserSettingsFile, """{ "UserName": "Dario Conti" }""", Utf8, TestContext.Current.CancellationToken);
        Directory.CreateDirectory(daemon.DataDir);
        var store = Loom.Store.Sqlite.SqliteStore.Open(paths.DatabaseFile);
        var settings = store.Settings(new Loom.Core.OwnerId(daemon.Owner));
        settings.Save(new Dictionary<string, string?> { ["Sources:ClaudeCode:ProjectsFolder"] = JsonSerializer.Serialize(folder) }, at);
        using var owner = store.ForOwner(new Loom.Core.OwnerId(daemon.Owner));
        using var tx = owner.Begin();
        tx.Sources.Save(new Loom.Core.Storage.SourceRecord(feed, feed, null, null, 0, null, BaselinedAt: at));
        tx.Sources.Save(new Loom.Core.Storage.SourceRecord(former, feed, null, null, 0, null));
        foreach (var read in baseline.Sources)
        {
            tx.Sources.Save(new Loom.Core.Storage.SourceRecord(read.Source, feed, read.Watermark, null, 0, null));
        }

        tx.Commit();
        return settings;
    }

    [Fact]
    public async Task On_the_panel_a_candidate_from_a_session_is_in_its_project_folder_and_one_from_pasted_text_in_other()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        new ClaudeSessionFile(daemon.ProjectsDir, SessionId, cwd: "/home/dario/dev/foo")
            .User(t0.AddMinutes(-20), "Once PR 1301 is merged I will open a work item to drop LEDGER_OLD.")
            .Write(t0);
        daemon.Extraction.Yields(Extracted.Plan(Cleanup()));
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));
        daemon.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        await mcp.CallAsync("add_source_text", new { text = "I will write the ADR." });

        using var tray = daemon.CreateClient();
        tray.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", daemon.Token);
        using var panel = JsonDocument.Parse(await tray.GetStringAsync(new Uri("/tray/panel", UriKind.Relative), TestContext.Current.CancellationToken));

        Assert.Equal(
            ["Other", "foo"],
            panel.RootElement.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("folder").GetString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_session_that_moves_into_a_subfolder_keeps_on_the_panel_the_folder_it_started_in()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        var session = new ClaudeSessionFile(daemon.ProjectsDir, SessionId, cwd: "/home/dario/dev/foo")
            .User(t0.AddMinutes(-20), "I will write the ADR tomorrow.")
            .Write(t0);
        daemon.Extraction.Yields(Extracted.Plan(Extracted.Manual("Write the ADR")));
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));
        session.MovesTo("/home/dario/dev/foo/sub/bar", "feature/bar")
            .User(t0.AddMinutes(16), "And I will open a work item for the data quality checks.")
            .Write(t0.AddMinutes(16));
        daemon.Extraction.Yields(Extracted.Plan(Extracted.Manual("Open a work item for the data quality checks")));
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(30));

        using var tray = daemon.CreateClient();
        tray.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", daemon.Token);
        using var panel = JsonDocument.Parse(await tray.GetStringAsync(new Uri("/tray/panel", UriKind.Relative), TestContext.Current.CancellationToken));

        Assert.Equal(
            ["foo", "foo"],
            panel.RootElement.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("folder").GetString()));
    }

    // A JSON string holding bytes that are not UTF-8 parses, then throws when read; the Claude
    // Code feed did not foresee it, and every feed's poll stopped. The failing source is the session itself once the feed fails
    // it alone, or the folder's feed under the core's rule alone: either is a Claude Code one.
    [Fact]
    public async Task A_claude_code_session_holding_bytes_that_are_not_utf8_fails_alone_and_a_codex_session_beside_it_is_analysed_at_the_same_poll()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        var broken = new ClaudeSessionFile(daemon.ProjectsDir, SessionId);
        var line = Utf8.GetBytes(broken.UserLine(t0, "I will write the ADR by XY."));
        var at = line.AsSpan().IndexOf("XY"u8);
        line[at] = 0xC3;
        line[at + 1] = 0x28;
        Directory.CreateDirectory(broken.ProjectFolder);
        File.WriteAllBytes(broken.FilePath, [.. line, (byte)'\n']);
        File.SetLastWriteTimeUtc(broken.FilePath, t0.UtcDateTime);
        new CodexSessionFile(daemon.CodexSessionsDir, OtherSessionId, t0.AddMinutes(-5))
            .User(t0, "CODEX-TEXT Once PR 1301 is merged I will open a work item to drop LEDGER_OLD.")
            .Write();
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));

        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.Equal(SourceKind.CodexSession, request.SourceKind);
        Assert.Contains("CODEX-TEXT", request.Text, StringComparison.Ordinal);
        var failing = Assert.Single((await mcp.CallAsync("get_status")).GetProperty("failingSources").EnumerateArray());
        Assert.Equal("format_not_understood", failing.GetProperty("kind").GetString());
        Assert.StartsWith("cc-session", failing.GetProperty("source").GetString(), StringComparison.Ordinal);
    }
}
