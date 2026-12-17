using System.Text.Json;
using System.Text.Json.Nodes;
using Loom.Core.Extraction;
using Loom.Testing;

namespace Loom.Scenarios.Tests;

/// <summary>
/// Codex sessions read by the daemon's own poll, from session files written in the daemon's
/// Codex sessions folder (<see cref="DaemonFactory.CodexSessionsDir"/>) on the daemon's fake clock. A file's write time stays
/// at its session's start, as Codex keeps it. The daemon's first read of a Codex folder reads the user's sessions already
/// there from their start.
/// </summary>
public sealed class CodexSessionScenarios : IDisposable
{
    private const string SessionId = "3f2a9c1e-5b7d-4e8a-9c0f-1a2b3c4d5e6f";
    private const string OtherSessionId = "9b8a7c6d-1e2f-4a3b-8c4d-5e6f7a8b9c0d";
    private const string ThirdSessionId = "5c4d3e2f-7a8b-4c9d-8e0f-2b3c4d5e6f7a";

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    private static ExtractedStep Cleanup() => Extracted.When(ExtractedTrigger.PrCompleted, "Drop LEDGER_OLD", "PR 1301");

    /// <summary>Waits until the poll that started at <paramref name="at"/> has ended.</summary>
    private static Task PollEndedAsync(LoomMcp mcp, DateTimeOffset at) =>
        Eventually.HoldsAsync(
            async () => (await mcp.CallAsync("get_status")).GetProperty("lastPollAt") is { ValueKind: JsonValueKind.String } ended
                && ended.GetDateTimeOffset() == at,
            $"the poll of {at:O} ended");

    /// <summary>Starts the daemon on its empty folders and waits for its first poll: from then on every session written is new to it.</summary>
    private static async Task<LoomMcp> StartedAsync(DaemonFactory daemon)
    {
        var mcp = await daemon.ConnectAsync();
        await PollEndedAsync(mcp, daemon.Time.GetUtcNow());
        return mcp;
    }

    private static async Task<JsonElement[]> CandidatesAsync(LoomMcp mcp) =>
        [.. (await mcp.CallAsync("list_candidates")).EnumerateArray()];

    private static async Task<JsonElement[]> FailingAsync(LoomMcp mcp) =>
        [.. (await mcp.CallAsync("get_status")).GetProperty("failingSources").EnumerateArray()];

    private static CodexSessionFile Session(
        string folder, string id, DateTimeOffset started, string cwd = "/work/billing-service", string? source = null, string originator = "codex_vscode") =>
        new(folder, id, started, cwd, source: source is null ? null : JsonNode.Parse(source), originator: originator);

    // A second sessions folder, as a WSL distribution's would be.
    private string MoreSessionsDir => Path.Combine(_root.Path, "wsl-codex", "sessions");

    // The daemon's own Codex folder (DaemonFactory.CodexSessionsDir), known before the daemon is made.
    private string MainSessionsDir => Path.Combine(_root.Path, "codex", "sessions");

    private static Dictionary<string, string?> WithFolders(params string[] folders) =>
        folders.Select((folder, i) => (folder, i)).ToDictionary(p => $"Sources:Codex:SessionsFolders:{p.i}", p => (string?)p.folder);

    [Fact]
    public async Task A_commitment_in_a_vs_code_session_becomes_a_candidate_on_the_first_poll_after_its_last_record_is_two_minutes_old_and_not_before()
    {
        using var daemon = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["PollIntervalMinutes"] = "1" });
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        daemon.Time.Advance(TimeSpan.FromSeconds(30));
        // The file's write time stays at the session's start, long before its turns.
        var session = Session(daemon.CodexSessionsDir, SessionId, t0.AddHours(-1))
            .User(t0.AddSeconds(10), "Once PR 1301 is merged I will open a work item to drop LEDGER_OLD.")
            .Codex(t0.AddSeconds(20), "Noted.")
            .Write();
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
        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.Equal(SourceKind.CodexSession, request.SourceKind);
        Assert.Contains("CODEX: Noted.", request.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task At_the_daemons_first_poll_the_users_codex_sessions_already_there_are_analysed_from_their_start_never_an_exec_one_nor_an_old_claude_code_session()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var t0 = daemon.Time.GetUtcNow();
        Session(daemon.CodexSessionsDir, SessionId, t0.AddDays(-3))
            .User(t0.AddDays(-3), "OLD-CODEX I will rewrite the legacy views by Friday.")
            .Codex(t0.AddDays(-3).AddMinutes(1), "OLD-CODEX Noted.")
            .Write();
        Session(daemon.CodexSessionsDir, OtherSessionId, t0.AddDays(-2), source: "\"exec\"", originator: "codex_exec")
            .User(t0.AddDays(-2), "EXEC-TEXT Once PR 1301 is merged I will open a work item to drop LEDGER_OLD.")
            .Write();
        var claude = new ClaudeSessionFile(daemon.ProjectsDir, ThirdSessionId)
            .User(t0.AddDays(-3), "OLD-CLAUDE I will close the epic.")
            .Write(t0.AddDays(-3));
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        await using var mcp = await daemon.ConnectAsync();
        await PollEndedAsync(mcp, t0);

        var request = Assert.Single(daemon.Extraction.Requests);
        Assert.Equal(SourceKind.CodexSession, request.SourceKind);
        Assert.Contains("OLD-CODEX I will rewrite the legacy views by Friday.", request.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(daemon.Extraction.Requests, r => r.Text.Contains("EXEC-TEXT", StringComparison.Ordinal));
        Assert.DoesNotContain(daemon.Extraction.Requests, r => r.Text.Contains("OLD-CLAUDE", StringComparison.Ordinal));
        Assert.Empty(await FailingAsync(mcp));

        // The Claude Code session keeps the read position its baseline gave it.
        claude.User(t0, "NEW-CLAUDE I will open the payments ADR.").Write(t0);
        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));

        Assert.Equal(2, daemon.Extraction.Requests.Count);
        Assert.EndsWith("NEW-CLAUDE I will open the payments ADR.", daemon.Extraction.Requests[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_session_of_a_kind_loom_does_not_know_is_in_the_status_with_its_kind_and_the_other_sessions_become_candidates()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        var unknown = Session(daemon.CodexSessionsDir, SessionId, t0.AddMinutes(-5), source: "\"appServer\"", originator: "codex_app_server")
            .User(t0, "UNKNOWN-KIND I will write the ADR.")
            .Write();
        var known = Session(daemon.CodexSessionsDir, OtherSessionId, t0.AddMinutes(-5))
            .User(t0, "Once PR 1301 is merged I will open a work item to drop LEDGER_OLD.")
            .Write();
        daemon.Extraction.AlwaysYields(Extracted.Plan(Cleanup()));

        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));

        Assert.Equal(known.SourceKey, Assert.Single(await CandidatesAsync(mcp)).GetProperty("source").GetString());
        Assert.DoesNotContain(daemon.Extraction.Requests, r => r.Text.Contains("UNKNOWN-KIND", StringComparison.Ordinal));
        var failing = Assert.Single(await FailingAsync(mcp));
        Assert.Equal(unknown.SourceKey, failing.GetProperty("source").GetString());
        Assert.Contains("appServer", failing.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_listed_folder_that_cannot_be_read_fails_alone_under_its_own_name_and_the_other_folder_is_read()
    {
        // The WSL distribution is not running: its folder is not there.
        using var daemon = new DaemonFactory(_root.Path, settings: WithFolders(MainSessionsDir, MoreSessionsDir));
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        Session(daemon.CodexSessionsDir, SessionId, t0.AddMinutes(-5)).User(t0, "I will write the ADR.").Write();
        daemon.Extraction.AlwaysYields(Extracted.Nothing());

        daemon.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(mcp, t0.AddMinutes(15));

        Assert.Single(daemon.Extraction.Requests);
        var failing = Assert.Single(await FailingAsync(mcp));
        Assert.Equal("codex-sessions:" + MoreSessionsDir, failing.GetProperty("source").GetString());
        Assert.Contains(MoreSessionsDir, failing.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    // Switched on again, what the sessions got meanwhile is
    // not read; Codex is switched apart from Claude Code.
    [Fact]
    public async Task Switched_off_no_codex_session_is_read_while_claude_codes_are_and_switched_on_again_only_what_comes_after_is_read()
    {
        DateTimeOffset t0;
        using (var first = new DaemonFactory(_root.Path))
        {
            t0 = first.Time.GetUtcNow();
            await using var mcp = await StartedAsync(first);
        }

        var offAt = t0.AddHours(1);
        CodexSessionFile codex;
        using (var off = new DaemonFactory(_root.Path, settings: new Dictionary<string, string?> { ["Sources:Codex:Enabled"] = "false" }))
        {
            off.Time.SetUtcNow(offAt);
            off.Extraction.AlwaysYields(Extracted.Nothing());
            await using var mcp = await off.ConnectAsync();
            await PollEndedAsync(mcp, offAt);
            codex = Session(off.CodexSessionsDir, SessionId, offAt).User(offAt, "OFF-CODEX I will rewrite the legacy views by Friday.").Write();
            new ClaudeSessionFile(off.ProjectsDir, OtherSessionId).User(offAt, "ON-CLAUDE I will open the payments ADR.").Write(offAt);

            off.Time.Advance(TimeSpan.FromMinutes(15));
            await PollEndedAsync(mcp, offAt.AddMinutes(15));

            var request = Assert.Single(off.Extraction.Requests);
            Assert.Contains("ON-CLAUDE", request.Text, StringComparison.Ordinal);
            Assert.Empty(await FailingAsync(mcp));
        }

        var onAt = t0.AddHours(2);
        using var on = new DaemonFactory(_root.Path);
        on.Time.SetUtcNow(onAt);
        on.Extraction.AlwaysYields(Extracted.Nothing());
        await using var after = await on.ConnectAsync();
        await PollEndedAsync(after, onAt);
        Assert.Empty(on.Extraction.Requests);

        codex.User(onAt, "NEW-CODEX I will close the epic.").Write();
        on.Time.Advance(TimeSpan.FromMinutes(15));
        await PollEndedAsync(after, onAt.AddMinutes(15));

        var read = Assert.Single(on.Extraction.Requests);
        Assert.EndsWith("NEW-CODEX I will close the epic.", read.Text, StringComparison.Ordinal);
    }

    // A folder's first read is its own.
    [Fact]
    public async Task A_folder_listed_after_the_first_poll_is_read_from_its_start()
    {
        DateTimeOffset t0;
        using (var first = new DaemonFactory(_root.Path))
        {
            t0 = first.Time.GetUtcNow();
            await using var mcp = await StartedAsync(first);
        }

        // Months of Codex history in WSL, already there when the folder is listed.
        Session(MoreSessionsDir, SessionId, t0.AddDays(-30), cwd: "/home/dario/payments")
            .User(t0.AddDays(-30), "OLD-WSL I will rewrite the legacy views by Friday.")
            .Write();

        var againAt = t0.AddHours(1);
        using var again = new DaemonFactory(_root.Path, settings: WithFolders(MainSessionsDir, MoreSessionsDir));
        again.Time.SetUtcNow(againAt);
        again.Extraction.AlwaysYields(Extracted.Nothing());
        await using var after = await again.ConnectAsync();
        await PollEndedAsync(after, againAt);

        var request = Assert.Single(again.Extraction.Requests);
        Assert.Contains("OLD-WSL I will rewrite the legacy views by Friday.", request.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task On_the_panel_a_candidate_from_a_codex_session_is_in_the_folder_the_session_ran_in()
    {
        using var daemon = new DaemonFactory(_root.Path);
        var t0 = daemon.Time.GetUtcNow();
        await using var mcp = await StartedAsync(daemon);
        Session(daemon.CodexSessionsDir, SessionId, t0.AddMinutes(-30), cwd: "/home/dario/dev/foo")
            .User(t0.AddMinutes(-20), "Once PR 1301 is merged I will open a work item to drop LEDGER_OLD.")
            .Write();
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
}
