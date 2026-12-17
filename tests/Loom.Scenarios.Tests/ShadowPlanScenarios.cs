using System.Text;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Data.Sqlite;

namespace Loom.Scenarios.Tests;

/// <summary>
/// The first start on a store written: plans
/// confirmed in shadow mode are listed for the user to confirm again, and nothing of theirs is watched until then.
/// </summary>
public sealed class ShadowPlanScenarios : IDisposable
{
    private const string ShadowPlan = "a0000000-0000-4000-8000-0000000000a1";
    private const string AlreadyDonePlan = "a0000000-0000-4000-8000-0000000000a2";
    private const string ManualStep = "b0000000-0000-4000-8000-0000000000a1";
    private const string DatedStep = "b0000000-0000-4000-8000-0000000000a2";

    private readonly TempFolder _root = new();

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task Plans_confirmed_in_shadow_mode_are_listed_once_for_re_confirmation_and_watched_only_once_confirmed_again()
    {
        using var daemon = new DaemonFactory(_root.Path);
        Directory.CreateDirectory(daemon.DataDir);
        WriteVersion7Store(Path.Combine(daemon.DataDir, "loom.db"));
        daemon.Time.SetUtcNow(new DateTimeOffset(2026, 11, 6, 10, 0, 0, TimeSpan.Zero));
        await using var mcp = await daemon.ConnectAsync();
        await Polls.StartedAsync(mcp);

        // The poll at start, past the dated step's time, made nothing due: the plan is not watched.
        var listed = Assert.Single((await mcp.CallAsync("list_candidates")).EnumerateArray());
        Assert.Equal(ShadowPlan, listed.GetProperty("id").GetString());
        Assert.Equal("confirmed", listed.GetProperty("status").GetString());
        Assert.True(listed.GetProperty("confirmedInShadowMode").GetBoolean());
        Assert.All(listed.GetProperty("steps").EnumerateArray(), s => Assert.Equal("pending", s.GetProperty("state").GetString()));
        Assert.Empty((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.False((await mcp.CallAsync("get_plan", new { planId = AlreadyDonePlan })).GetProperty("plan").GetProperty("confirmedInShadowMode").GetBoolean());

        var live = await mcp.CallAsync("confirm_candidate", new { planId = ShadowPlan });

        Assert.False(live.GetProperty("confirmedInShadowMode").GetBoolean());
        Assert.Equal(["due", "pending"], live.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("state").GetString()));
        Assert.Empty((await mcp.CallAsync("list_candidates")).EnumerateArray());
        var deferred = Assert.Single((await mcp.CallAsync("list_decisions")).EnumerateArray());
        Assert.Equal("deferred", deferred.GetProperty("disposition").GetString());

        await Polls.AtAsync(daemon, mcp, daemon.Time.GetUtcNow().AddMinutes(15));

        var plan = (await mcp.CallAsync("get_plan", new { planId = ShadowPlan })).GetProperty("plan");
        Assert.Equal(["due", "due"], plan.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("state").GetString()));
    }

    // A store as an older version left it: a plan confirmed in shadow mode with a step due at confirmation and one dated
    // 2026-11-05, and a plan confirmed as already done.
    private static void WriteVersion7Store(string path)
    {
        var script = new StringBuilder();
        foreach (var name in new[] { "0001_initial", "0002_sources", "0003_baseline_possible_duplicates", "0004_resolved_references", "0005_analyses", "0006_provider_calls", "0007_tracker_locators" })
        {
            using var stream = typeof(SqliteStore).Assembly.GetManifestResourceStream($"Loom.Store.Sqlite.Migrations.{name}.sql")
                ?? throw new InvalidOperationException($"The migration script {name} is not embedded.");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            script.Append(reader.ReadToEnd()).Append('\n');
        }

        script.Append($"""
            PRAGMA user_version = 7;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id,
                                 origin_remote, origin_branch)
            VALUES ('dario', 'e0000000-0000-4000-8000-0000000000a1', 'pasted:a1', 'pasted_text', '2026-11-04T10:30:00.0000000+00:00',
                    'Text pasted by the user', 'I write the ADR and send it on Thursday.', 'a1', 'analysed', NULL,
                    '2026-11-04T09:30:00.0000000+00:00', '{ShadowPlan}', NULL, NULL),
                   ('dario', 'e0000000-0000-4000-8000-0000000000a2', 'pasted:a2', 'pasted_text', '2026-11-04T10:30:00.0000000+00:00',
                    'Text pasted by the user', 'I book the room.', 'a2', 'analysed', NULL,
                    '2026-11-04T09:30:00.0000000+00:00', '{AlreadyDonePlan}', NULL, NULL);
            INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others,
                              prompt_version, edited, presented_at)
            VALUES ('dario', '{ShadowPlan}', 'confirmed', 'e0000000-0000-4000-8000-0000000000a1', 'pasted:a1', '2026-11-04T10:30:00.0000000+00:00',
                    '2026-11-04T09:30:00.0000000+00:00', '[]', 'p1', 0, '2026-11-04T09:31:00.0000000+00:00'),
                   ('dario', '{AlreadyDonePlan}', 'confirmed', 'e0000000-0000-4000-8000-0000000000a2', 'pasted:a2', '2026-11-04T10:30:00.0000000+00:00',
                    '2026-11-04T09:30:00.0000000+00:00', '[]', 'p1', 0, '2026-11-04T09:31:00.0000000+00:00');
            INSERT INTO step (owner_id, id, plan_id, ordinal, action, description, refs, state)
            VALUES ('dario', '{ManualStep}', '{ShadowPlan}', 0, 'write_document', 'Write the ADR', '[]', 'pending'),
                   ('dario', '{DatedStep}', '{ShadowPlan}', 1, 'send_message', 'Send it', '[]', 'pending'),
                   ('dario', 'b0000000-0000-4000-8000-0000000000a3', '{AlreadyDonePlan}', 0, 'remind', 'Book the room', '[]', 'done');
            INSERT INTO step_trigger (owner_id, step_id, ordinal, kind, after_step_id, at, text)
            VALUES ('dario', '{DatedStep}', 0, 'time', NULL, '2026-11-05T09:00:00.0000000+00:00', NULL);
            INSERT INTO event (owner_id, stream, at, at_ticks, kind, subject, reason, note)
            VALUES ('dario', 'plan', '2026-11-04T09:40:00.0000000+00:00', 638978532000000000, 'confirmed', '{ShadowPlan}', NULL, NULL),
                   ('dario', 'plan', '2026-11-04T09:40:00.0000000+00:00', 638978532000000000, 'confirmed', '{AlreadyDonePlan}', 'already_done', NULL);
            """);

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = script.ToString();
        command.ExecuteNonQuery();
    }
}
