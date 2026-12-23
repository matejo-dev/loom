using System.Text;
using Loom.Core;
using Loom.Core.Decisions;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Plans;
using Loom.Core.Storage;
using Loom.Sources.Ado;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// The source records (watermark and failure record per source) on the real SQLite engine,
/// and the migration from every past schema version.
/// </summary>
public sealed class SourceRecordStoreTests : IDisposable
{
    private const string PlanV2 = "a0000000-0000-4000-8000-000000000002";
    private const string ExcerptV4 = "e0000000-0000-4000-8000-000000000004";
    private const string ExcerptV5 = "e0000000-0000-4000-8000-000000000005";
    private const string ExcerptV6 = "e0000000-0000-4000-8000-000000000006";
    private const string PlanV6 = "a0000000-0000-4000-8000-000000000006";
    private const string StepV6 = "b0000000-0000-4000-8000-000000000061";
    private const string PlanShadow = "a0000000-0000-4000-8000-000000000071";
    private const string PlanAlreadyDone = "a0000000-0000-4000-8000-000000000072";
    private const string PlanDoneLater = "a0000000-0000-4000-8000-000000000073";
    private const string PlanCandidate = "a0000000-0000-4000-8000-000000000074";
    private const string PlanRejected = "a0000000-0000-4000-8000-000000000075";
    private const string PlanV8 = "a0000000-0000-4000-8000-000000000081";
    private const string StepV8 = "b0000000-0000-4000-8000-000000000081";
    private const string DecisionV8 = "d0000000-0000-4000-8000-000000000081";
    private const string PlanV9 = "a0000000-0000-4000-8000-000000000091";
    private const string StepV9 = "b0000000-0000-4000-8000-000000000091";
    private const string DecisionV9 = "d0000000-0000-4000-8000-000000000091";
    private const string PlanV10 = "a0000000-0000-4000-8000-000000000101";
    private const string StepV10 = "b0000000-0000-4000-8000-000000000101";
    private const string DecisionV10 = "d0000000-0000-4000-8000-000000000101";
    private const string ExcerptV11 = "e0000000-0000-4000-8000-000000000111";
    private const string PlanV11 = "a0000000-0000-4000-8000-000000000111";
    private const string StepV11 = "b0000000-0000-4000-8000-000000000111";
    private const string DecisionV11 = "d0000000-0000-4000-8000-000000000111";
    private const string ExcerptV12 = "e0000000-0000-4000-8000-000000000121";
    private const string PlanV12 = "a0000000-0000-4000-8000-000000000121";
    private const string StepV12 = "b0000000-0000-4000-8000-000000000121";
    private const string DecisionV12 = "d0000000-0000-4000-8000-000000000121";
    private const string ExcerptV14 = "e0000000-0000-4000-8000-000000000141";
    private const string ExcerptCandidateV14 = "e0000000-0000-4000-8000-000000000142";
    private const string PlanV14 = "a0000000-0000-4000-8000-000000000141";
    private const string PlanCandidateV14 = "a0000000-0000-4000-8000-000000000142";
    private const string ReminderV14 = "b0000000-0000-4000-8000-000000000141";
    private const string WorkItemStepV14 = "b0000000-0000-4000-8000-000000000142";
    private const string DeferredV14 = "d0000000-0000-4000-8000-000000000141";
    private const string AnsweredV14 = "d0000000-0000-4000-8000-000000000142";
    private const string WithdrawnV14 = "d0000000-0000-4000-8000-000000000143";
    private const string ExcerptV15 = "e0000000-0000-4000-8000-000000000151";
    private const string PlanV15 = "a0000000-0000-4000-8000-000000000151";
    private const string StepV15 = "b0000000-0000-4000-8000-000000000151";
    private const string ExcerptV28 = "e0000000-0000-4000-8000-000000000281";
    private const string PlanV28 = "a0000000-0000-4000-8000-000000000281";
    private const string WorkItemStepV28 = "b0000000-0000-4000-8000-000000000281";
    private const string AnsweredStepV28 = "b0000000-0000-4000-8000-000000000282";
    private const string OpenV28 = "d0000000-0000-4000-8000-000000000281";
    private const string AnsweredV28 = "d0000000-0000-4000-8000-000000000282";
    private const string DeferredV28 = "d0000000-0000-4000-8000-000000000283";
    private const string AnswerV28 = "c0000000-0000-4000-8000-000000000281";

    private static readonly OwnerId Dario = new("dario");
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    public void Dispose() => _folder.Dispose();

    private static SourceRecord ARecord() => new(
        new SourceKey("cc-session:s1"),
        new SourceKey("cc-sessions"),
        new Watermark("{\"offset\":4096,\"uuid\":\"0a1b2c3d-0000-4000-8000-000000000013\"}"),
        new SourceFailure(SourceFailureKind.FormatNotUnderstood, "line 12 is not JSON"),
        2,
        T0);

    [Fact]
    public void A_source_record_reads_back_after_a_restart_and_a_save_replaces_it()
    {
        var record = ARecord();
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Sources.Save(record with { Watermark = new Watermark("older"), ConsecutiveFailures = 1 });
            tx.Sources.Save(record);
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal(record, read.Sources.Get(record.Source));
        Assert.Equal([record], read.Sources.List());
    }

    [Fact]
    public void When_a_sources_failures_began_reads_back_after_a_restart_and_a_success_clears_it()
    {
        var failing = ARecord() with { FailingSince = T0.AddMinutes(-30) };
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Sources.Save(failing);
            tx.Commit();
        }

        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            Assert.Equal(failing, tx.Sources.Get(failing.Source));
            tx.Sources.Save(failing with { Failure = null, ConsecutiveFailures = 0, LastFailedAt = null, FailingSince = null });
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Null(read.Sources.Get(failing.Source)!.FailingSince);
    }

    [Fact]
    public void A_file_of_schema_version_14_is_migrated_giving_each_reminder_still_asked_postpone_in_the_order_of_its_grid_and_merging_no_plan()
    {
        CreateVersion14WithRemindersAndACandidate(DbPath);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 15, "the plan a candidate was merged into and the postpone of reminders still asked need a schema version after 14");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v14.bak"), "a copy of the version 14 file is kept beside it");
        using var owner = store.ForOwner(Dario);
        using var tx = owner.Begin();
        var deferred = tx.Decisions.Get(DecisionId.Parse(DeferredV14))!;
        // From schema version 29 the work item step is a reminder too, its "you do it" and "loom does it" of then replaced by
        // the reminder's options.
        Assert.Equal(
            [
                (ReminderV14, DecisionOptionKind.Done),
                (ReminderV14, DecisionOptionKind.Drop),
                (ReminderV14, DecisionOptionKind.SnoozeOneHour),
                (ReminderV14, DecisionOptionKind.SnoozeUntilStartOfDay),
                (ReminderV14, DecisionOptionKind.Postpone),
                (WorkItemStepV14, DecisionOptionKind.Done),
                (WorkItemStepV14, DecisionOptionKind.Drop),
                (WorkItemStepV14, DecisionOptionKind.SnoozeOneHour),
                (WorkItemStepV14, DecisionOptionKind.SnoozeUntilStartOfDay),
                (WorkItemStepV14, DecisionOptionKind.Postpone),
            ],
            deferred.Options.Select(o => (o.Step.ToString(), o.Kind)));
        Assert.Equal(DecisionDisposition.Deferred, deferred.Disposition);
        Assert.All(
            new[] { AnsweredV14, WithdrawnV14 }.Select(id => tx.Decisions.Get(DecisionId.Parse(id))!),
            ended => Assert.Equal(
                [DecisionOptionKind.Done, DecisionOptionKind.SnoozeOneHour, DecisionOptionKind.SnoozeUntilStartOfDay, DecisionOptionKind.Drop],
                ended.Options.Select(o => o.Kind)));
        Assert.Equal(
            [new StepAnswer(StepId.Parse(ReminderV14), DecisionOptionKind.SnoozeOneHour)],
            tx.Decisions.Get(DecisionId.Parse(AnsweredV14))!.Answer);
        Assert.All(new[] { PlanV14, PlanCandidateV14 }, id => Assert.Null(tx.Plans.Get(PlanId.Parse(id))!.MergedInto));
        Assert.Empty(tx.Plans.MergedInto(PlanId.Parse(PlanCandidateV14)));
    }

    // The credentials an origin's URL carried go from the rows stored before, as GitOrigin takes them out of a new one: the
    // same forms as in GitOriginTests, read from the column itself. The credentials are invented.
    [Theory]
    [InlineData("https://dario:not-a-real-token@github.com/example/tools.git", "https://github.com/example/tools.git")]
    [InlineData("https://not-a-real-token@github.com/example/tools.git", "https://github.com/example/tools.git")]
    [InlineData("HTTPS://x-access-token:not-a-real-token@github.com/example/tools.git", "HTTPS://github.com/example/tools.git")]
    [InlineData("http://dario:not@real@git.example.com:8080/tools.git?a=b@c", "http://git.example.com:8080/tools.git?a=b@c")]
    [InlineData("https://dario:not-a-real-token@git.example.com", "https://git.example.com")]
    [InlineData("ssh://git:not-a-real-password@git.example.com/tools.git", "ssh://git@git.example.com/tools.git")]
    [InlineData("https://git.example.com/team@home/tools.git", "https://git.example.com/team@home/tools.git")]
    [InlineData("ssh://git@github.com/example/tools.git", "ssh://git@github.com/example/tools.git")]
    [InlineData("git@github.com:example/tools.git", "git@github.com:example/tools.git")]
    [InlineData(null, null)]
    public void A_file_of_schema_version_29_is_migrated_with_no_credentials_in_its_origins(string? written, string? kept)
    {
        CreateVersionWithARejectedPlan(DbPath, 29);
        Run(DbPath, "UPDATE excerpt SET origin_remote = $value, origin_branch = 'main'", written);

        SqliteStore.Open(DbPath);

        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.Equal(kept, Scalar(DbPath, "SELECT origin_remote FROM excerpt"));
        Assert.Equal("main", Scalar(DbPath, "SELECT origin_branch FROM excerpt"));
    }

    // What the extraction answered about a meeting deleted before goes; about one still held, and about any other source, it
    // stays.
    [Theory]
    [InlineData("meeting:c0000000-0000-4000-8000-000000000301", "0")]
    [InlineData("meeting:c0000000-0000-4000-8000-000000000302", "1")]
    [InlineData("pasted:r", "1")]
    public void A_file_of_schema_version_30_is_migrated_with_no_analysis_of_a_deleted_meeting(string source, string analyses)
    {
        CreateVersionWithARejectedPlan(DbPath, 30);
        Run(DbPath, "UPDATE excerpt SET source_key = $value", source);
        Run(DbPath, """
            INSERT INTO meeting (owner_id, id, subject, start_at, start_ticks, end_at, attendees, origin, event_id, added_at)
            VALUES ('dario', $value, 'Export sync', '2026-11-03T14:00:00.0000000+01:00', 0, NULL, '[]', 'pasted', NULL, '2026-11-04T09:30:00.0000000+00:00');
            INSERT INTO analysis (owner_id, excerpt_id, at, prompt_version, model, result, dropped)
            SELECT owner_id, id, '2026-11-04T09:30:00.0000000+00:00', 'p1', 'model-1', '{"steps":[],"suggestions":[],"commitments_by_others":[]}', '[]' FROM excerpt;
            """, "c0000000-0000-4000-8000-000000000302");

        SqliteStore.Open(DbPath);

        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.Equal(analyses, Scalar(DbPath, "SELECT CAST(count(*) AS TEXT) FROM analysis"));
        Assert.Equal("1", Scalar(DbPath, "SELECT CAST(count(*) AS TEXT) FROM excerpt"));
    }

    [Fact]
    public void A_file_of_schema_version_28_is_migrated_with_work_item_steps_asked_as_reminders_and_every_answer_given_kept()
    {
        // A work item step is a reminder from the start, and "loom does it" is no option.
        // One rule for every decision stored, in the decision table and in the rows an answer keeps for its undo: "loom does
        // it" goes whatever the disposition; in a decision still live, "you do it" becomes the reminder's options; a decision
        // answered keeps "you do it" as it was asked, and the answer given with it stays.
        CreateVersion28WithWorkItemOptions(DbPath);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 29, "asking work item steps as reminders in the stored decisions needs a schema version after 28");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v28.bak"), "a copy of the version 28 file is kept beside it");
        Assert.Equal("0", Scalar(DbPath, "SELECT CAST(count(*) AS TEXT) FROM pragma_table_info('step') WHERE name = 'user_does_it'"));
        using var owner = store.ForOwner(Dario);
        using var tx = owner.Begin();
        var open = tx.Decisions.Get(DecisionId.Parse(OpenV28))!;
        Assert.Equal(DecisionDisposition.Open, open.Disposition);
        Assert.Equal(ReminderOptionsOf(WorkItemStepV28), open.Options.Select(o => (o.Step.ToString(), o.Kind)));
        var answered = tx.Decisions.Get(DecisionId.Parse(AnsweredV28))!;
        Assert.Equal(DecisionDisposition.Answered, answered.Disposition);
        Assert.Equal([(AnsweredStepV28, DecisionOptionKind.YouDoIt)], answered.Options.Select(o => (o.Step.ToString(), o.Kind)));
        Assert.Equal([new StepAnswer(StepId.Parse(AnsweredStepV28), DecisionOptionKind.YouDoIt)], answered.Answer);
        var deferred = tx.Decisions.Get(DecisionId.Parse(DeferredV28))!;
        Assert.Equal(ReminderOptionsOf(AnsweredStepV28), deferred.Options.Select(o => (o.Step.ToString(), o.Kind)));
        Assert.Equal([StepState.Due, StepState.Due], tx.Plans.Get(PlanId.Parse(PlanV28))!.Steps.Select(s => s.State));

        // The rows the answer "you do it" kept: before it, its decision was live, so an undo brings back a card asking as a
        // reminder; after it, the decision answered and the reminder it opened, as in the decision table.
        var kept = tx.Answers.Get(AnswerId.Parse(AnswerV28))!;
        Assert.Equal("you_do_it", kept.Option);
        var before = Assert.Single(kept.Before.Decisions);
        Assert.Equal(DecisionDisposition.Open, before.Disposition);
        Assert.Equal(ReminderOptionsOf(AnsweredStepV28), before.Options.Select(o => (o.Step.ToString(), o.Kind)));
        Assert.Equal([AnsweredV28, DeferredV28], kept.After.Decisions.Select(d => d.Id.ToString()));
        var answeredAfter = kept.After.Decisions[0];
        Assert.Equal(DecisionDisposition.Answered, answeredAfter.Disposition);
        Assert.Equal([(AnsweredStepV28, DecisionOptionKind.YouDoIt)], answeredAfter.Options.Select(o => (o.Step.ToString(), o.Kind)));
        Assert.Equal([new StepAnswer(StepId.Parse(AnsweredStepV28), DecisionOptionKind.YouDoIt)], answeredAfter.Answer);
        Assert.Equal(ReminderOptionsOf(AnsweredStepV28), kept.After.Decisions[1].Options.Select(o => (o.Step.ToString(), o.Kind)));
    }

    private static List<(string, DecisionOptionKind)> ReminderOptionsOf(string step) =>
    [
        (step, DecisionOptionKind.Done),
        (step, DecisionOptionKind.Drop),
        (step, DecisionOptionKind.SnoozeOneHour),
        (step, DecisionOptionKind.SnoozeUntilStartOfDay),
        (step, DecisionOptionKind.Postpone),
    ];

    [Fact]
    public void When_a_feed_was_switched_off_reads_back_after_a_restart()
    {
        var feed = new SourceRecord(new SourceKey("cc-sessions"), new SourceKey("cc-sessions"), null, null, 0, null, T0, SwitchedOffAt: T0.AddHours(3));
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Sources.Save(feed with { SwitchedOffAt = T0 });
            tx.Sources.Save(feed);
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal(feed, read.Sources.Get(feed.Source));
    }

    [Fact]
    public void A_file_of_schema_version_15_is_migrated_keeping_every_step_prompted_and_every_feed_switched_on()
    {
        CreateVersion15WithAStepAndAFeed(DbPath);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 16, "a step written down with no reminder and a feed switched off need a schema version after 15");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v15.bak"), "a copy of the version 15 file is kept beside it");
        using var owner = store.ForOwner(Dario);
        using (var tx = owner.Begin())
        {
            var step = Assert.Single(tx.Plans.Get(PlanId.Parse(PlanV15))!.Steps);
            Assert.Equal((StepId.Parse(StepV15), StepState.Pending, false), (step.Id, step.State, step.NoPrompt));
            var feed = tx.Sources.Get(new SourceKey("cc-sessions"))!;
            Assert.Equal((DateTimeOffset.Parse("2026-11-04T09:30:00Z", System.Globalization.CultureInfo.InvariantCulture), (DateTimeOffset?)null), (feed.BaselinedAt!.Value, feed.SwitchedOffAt));
            tx.Sources.Save(feed with { SwitchedOffAt = T0 });
            tx.Commit();
        }

        using var read = owner.Begin();
        Assert.Equal(T0, read.Sources.Get(new SourceKey("cc-sessions"))!.SwitchedOffAt);
    }

    // Each copy holds the whole store, transcripts included, and one was kept for every version ever migrated from: a
    // migration keeps the copy it has just made and deletes the older ones. A copy of a later version is left: it is not
    // older data but another history (the file was put back from an older copy). Other files are not touched.
    [Fact]
    public void A_migration_keeps_its_own_copy_and_deletes_the_copies_of_older_versions()
    {
        CreateVersion15WithAStepAndAFeed(DbPath);
        string[] older = ["loom.db.v5.bak", "loom.db.v14.bak"];
        string[] others = ["loom.db.v23.bak", "loom.json.bak", "other.db.v3.bak", "loom.db.vX.bak"];
        foreach (var name in older.Concat(others))
        {
            File.WriteAllText(_folder.File(name), "not a store", Encoding.UTF8);
        }

        using var store = SqliteStore.Open(DbPath).ForOwner(Dario);

        Assert.True(File.Exists(DbPath + ".v15.bak"), "the copy of this migration is kept");
        Assert.All(older, name => Assert.False(File.Exists(_folder.File(name)), $"{name} is deleted"));
        Assert.All(others, name => Assert.True(File.Exists(_folder.File(name)), $"{name} is left"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    public void A_file_of_every_past_schema_version_reaches_the_current_one_keeping_its_plans_merged_into_none(int version)
    {
        CreateVersionWithARejectedPlan(DbPath, version);

        var store = SqliteStore.Open(DbPath);

        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        using var owner = store.ForOwner(Dario);
        using var tx = owner.Begin();
        var plan = tx.Plans.Get(PlanId.Parse(PlanRejected))!;
        Assert.Equal((PlanStatus.Rejected, (PlanId?)null), (plan.Status, plan.MergedInto));
    }

    // Version 17 is the calendar's: a file at 16 and a file at 17 both reach 18.
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    public void A_file_of_a_past_schema_version_reaches_the_current_one_with_no_setting_and_its_import_not_yet_made_and_can_then_hold_settings(int version)
    {
        CreateVersionWithARejectedPlan(DbPath, version);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 18, "the settings in the store need a schema version after 17");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        var settings = store.Settings(Dario);
        Assert.Empty(settings.Read());
        Assert.True(settings.ImportOnce(new Dictionary<string, string> { ["StartOfDay"] = "\"08:30\"" }, "loom.json", T0), "the import was already made");
        Assert.Equal("\"08:30\"", SqliteStore.Open(DbPath).Settings(Dario).Read()["StartOfDay"]);
    }

    // Every past version, 18 the settings', reaches 19 with no answer and can then hold one.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    public void A_file_of_every_past_schema_version_reaches_the_current_one_with_no_answer_and_can_then_hold_one(int version)
    {
        CreateVersionWithARejectedPlan(DbPath, version);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 19, "the answers given on cards need a schema version after 18");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        using var owner = store.ForOwner(Dario);
        using (var tx = owner.Begin())
        {
            Assert.Empty(tx.Answers.Since(DateTimeOffset.MinValue));
            var plan = tx.Plans.Get(PlanId.Parse(PlanRejected))!;
            tx.Answers.Insert(new Loom.Core.Answering.AnswerRecord(
                AnswerId.New(), Loom.Core.Answering.AnswerCardKind.Candidate, PlanRejected, "not_a_commitment", T0,
                new Loom.Core.Answering.AnswerRows([plan with { Status = PlanStatus.Candidate }], []),
                new Loom.Core.Answering.AnswerRows([plan], [])));
            tx.Commit();
        }

        using var read = owner.Begin();
        var answer = Assert.Single(read.Answers.Since(DateTimeOffset.MinValue));
        Assert.Equal((PlanRejected, PlanStatus.Candidate), (answer.CardId, Assert.Single(answer.Before.Plans).Status));
    }

    // Every past version, 19 the answers', reaches 20 with no image and can then hold
    // one. No foreign key on the step: step rows are rewritten at every save of their plan.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    public void A_file_of_every_past_schema_version_reaches_the_current_one_with_no_image_and_can_then_hold_one(int version)
    {
        CreateVersionWithARejectedPlan(DbPath, version);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 20, "the images kept with steps need a schema version after 19");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        var image = new Loom.Core.Images.StepImage(ImageId.New(), StepId.New(), Loom.Core.Images.ImageMediaType.Png, 70, T0);
        using var owner = store.ForOwner(Dario);
        using (var tx = owner.Begin())
        {
            Assert.Empty(tx.Images.Kept());
            tx.Images.Insert(image);
            tx.Commit();
        }

        using var read = owner.Begin();
        Assert.Equal(image, Assert.Single(read.Images.Kept()));
    }

    // Every past version, 20 the images', reaches the one of the
    // people and the meeting triggers with no person, its plans as they were, and can then hold one. Not yet: the stubs keep
    // SqliteStore.CurrentVersion at 20.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    public void A_file_of_every_past_schema_version_reaches_the_current_one_with_no_person_and_can_then_hold_one(int version)
    {
        CreateVersionWithARejectedPlan(DbPath, version);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 21, "the people and the meeting triggers need a schema version after 20");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        var person = new Loom.Core.People.Person(PersonId.New(), "Ele", "Elena Rossi", "elena.rossi@example.com");
        using var owner = store.ForOwner(Dario);
        using (var tx = owner.Begin())
        {
            Assert.Equal(PlanStatus.Rejected, tx.Plans.Get(PlanId.Parse(PlanRejected))!.Status);
            Assert.Empty(tx.People.List());
            tx.People.Insert(person);
            tx.Commit();
        }

        using var read = owner.Begin();
        Assert.Equal(person, Assert.Single(read.People.List()));
    }

    // Every past version, 21 the people's, reaches the one of meeting memory with no
    // meeting, its plans and excerpts as they were, and can then hold one with its passages and decisions. Not yet: the stubs
    // keep SqliteStore.CurrentVersion at 21.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    public void A_file_of_every_past_schema_version_reaches_the_current_one_with_no_meeting_and_can_then_hold_one(int version)
    {
        CreateVersionWithARejectedPlan(DbPath, version);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 22, "meeting memory needs a schema version after 21");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        var meeting = new Loom.Core.MeetingMemory.Meeting(
            MeetingId.New(), "Export sync", T0, T0.AddHours(1), ["Dario Conti"], Loom.Core.MeetingMemory.MeetingOrigin.Pasted, null, T0);
        var passage = new Loom.Core.MeetingMemory.Passage(1, "Dario Conti", null, "I will write the ADR.");
        var decision = new Loom.Core.MeetingMemory.MeetingDecision(MeetingDecisionId.New(), "Dario writes the ADR", "I will write the ADR", 1);
        using var owner = store.ForOwner(Dario);
        using (var tx = owner.Begin())
        {
            Assert.Equal(PlanStatus.Rejected, tx.Plans.Get(PlanId.Parse(PlanRejected))!.Status);
            Assert.Equal(SourceKind.PastedText, tx.Excerpts.Get(ExcerptId.Parse(ExcerptV14))!.Kind);
            Assert.Empty(tx.Meetings.List());
            tx.Meetings.Insert(meeting, [passage]);
            tx.Meetings.AddDecisions(meeting.Id, [decision]);
            tx.Commit();
        }

        using var read = owner.Begin();
        Assert.Equal(meeting.Id, Assert.Single(read.Meetings.List()).Id);
        Assert.Equal([passage], read.Meetings.Passages(meeting.Id));
        Assert.Equal([decision], read.Meetings.Decisions(meeting.Id));
    }

    // Every past version, 22 meeting memory's, reaches the one of the transcript
    // watches with no watch, a meeting pasted before it kept with no event and no address, and can then hold a watch and a
    // meeting from Teams. Not yet: the stubs keep SqliteStore.CurrentVersion at 22.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    public void A_file_of_every_past_schema_version_reaches_the_current_one_with_no_transcript_watch_and_can_then_hold_one(int version)
    {
        CreateVersionWithARejectedPlan(DbPath, version);
        var pasted = MeetingId.New();
        if (version >= 22)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $$"""
                INSERT INTO meeting (owner_id, id, subject, start_at, start_ticks, end_at, attendees, origin, event_id, added_at)
                VALUES ('dario', '{{pasted}}', 'Export sync', '2026-11-03T14:00:00.0000000+01:00', {{new DateTimeOffset(2026, 11, 3, 13, 0, 0, TimeSpan.Zero).UtcTicks}},
                        NULL, '["Dario Conti"]', 'pasted', NULL, '2026-11-04T09:30:00.0000000+00:00');
                """;
            command.ExecuteNonQuery();
        }

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 23, "the transcript watches need a schema version after 22");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        var watch = new Loom.Core.MeetingMemory.TranscriptWatch(
            "AAMkAGEx-evt-7", "Export sync", T0, T0.AddHours(1), [new Loom.Core.Calendar.CalendarPerson("Conti, Dario", "dario.conti@example.com")],
            Loom.Core.MeetingMemory.TranscriptWatchState.Waiting, 0, null, null, null, T0.AddHours(1), null);
        var teams = new Loom.Core.MeetingMemory.Meeting(
            MeetingId.New(), "Ledger review", T0, T0.AddHours(1), ["Dario Conti"], Loom.Core.MeetingMemory.MeetingOrigin.Teams, "AAMkAGEx-evt-8", T0)
        {
            AttendeeAddresses = ["dario.conti@example.com"],
        };
        using var owner = store.ForOwner(Dario);
        using (var tx = owner.Begin())
        {
            Assert.Equal(PlanStatus.Rejected, tx.Plans.Get(PlanId.Parse(PlanRejected))!.Status);
            Assert.Empty(tx.TranscriptWatches.List());
            if (version >= 22)
            {
                var kept = tx.Meetings.Get(pasted)!;
                Assert.Equal((Loom.Core.MeetingMemory.MeetingOrigin.Pasted, (string?)null), (kept.Origin, kept.EventId));
                Assert.Empty(kept.AttendeeAddresses);
            }

            tx.TranscriptWatches.Insert(watch);
            tx.Meetings.Insert(teams, [new Loom.Core.MeetingMemory.Passage(1, "Dario Conti", null, "I will write the ADR.")]);
            tx.Commit();
        }

        using var read = owner.Begin();
        Assert.Equal([watch.Event], read.TranscriptWatches.List().Select(w => w.Event));
        Assert.Equal(["dario.conti@example.com"], read.Meetings.Get(teams.Id)!.AttendeeAddresses);
    }

    // Every past version, 23 the transcript watches', reaches the one of the
    // suggestions' type and state; the suggestions already there take "<source kind>:note" from their excerpt and are open,
    // with no answer and no plan, and none of their types was shown again. Not yet: the stubs keep SqliteStore.CurrentVersion
    // at 23.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    public void A_file_of_every_past_schema_version_reaches_the_current_one_its_suggestions_typed_by_their_excerpts_kind_and_open(int version)
    {
        CreateVersionWithARejectedPlan(DbPath, version);
        string[] kinds = ["claude_session", "pr_review", "transcript", "work_item"];
        var suggestions = kinds.Select(kind => (Kind: kind, Excerpt: Guid.NewGuid().ToString(), Id: Guid.NewGuid().ToString())).ToList();
        var pasted = Guid.NewGuid().ToString();
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = string.Concat(suggestions.Select(s => $$"""
                INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id)
                VALUES ('dario', '{{s.Excerpt}}', 'src:{{s.Kind}}', '{{s.Kind}}', '2026-11-04T10:30:00.0000000+01:00',
                        'A source', 'A dashboard would help.', 'h-{{s.Kind}}', 'analysed', NULL, '2026-11-04T09:30:00.0000000+00:00', NULL);
                INSERT INTO suggestion (owner_id, id, excerpt_id, text, created_at)
                VALUES ('dario', '{{s.Id}}', '{{s.Excerpt}}', 'A {{s.Kind}} dashboard', '2026-11-04T09:30:00.0000000+00:00');

                """)) + $$"""
                INSERT INTO suggestion (owner_id, id, excerpt_id, text, created_at)
                VALUES ('dario', '{{pasted}}', '{{ExcerptV14}}', 'A retention dashboard', '2026-11-04T09:30:00.0000000+00:00');
                """;
            command.ExecuteNonQuery();
        }

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 24, "the suggestions' type and state need a schema version after 23");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        using var owner = store.ForOwner(Dario);
        using (var tx = owner.Begin())
        {
            Assert.Equal(PlanStatus.Rejected, tx.Plans.Get(PlanId.Parse(PlanRejected))!.Status);
            var read = tx.Suggestions.List();
            Assert.Equal(
                [.. suggestions.Select(s => (s.Id, $"{s.Kind}:note")), (pasted, "pasted_text:note")],
                read.Select(s => (s.Id.ToString(), s.Type)));
            Assert.All(read, s => Assert.Equal((SuggestionState.Open, (DateTimeOffset?)null, (PlanId?)null), (s.State, s.AnsweredAt, s.Plan)));
            Assert.Empty(tx.Suggestions.TypesShown());
            tx.Suggestions.Update(read[0] with { State = SuggestionState.Ignored, AnsweredAt = T0 });
            tx.Suggestions.TypeShown("claude_session:note", T0);
            tx.Commit();
        }

        using var again = owner.Begin();
        Assert.Equal(SuggestionState.Ignored, again.Suggestions.Get(SuggestionId.Parse(suggestions[0].Id))!.State);
        Assert.Equal(T0, again.Suggestions.TypesShown()["claude_session:note"]);
    }

    // Every past version, 24 the suggestions' states, reaches the one where a calendar
    // event keeps the thread of its Teams meeting chat; the events of the calendar's last read, stored since version 17, read
    // back with no thread, and the next read can store one.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    public void A_file_of_every_past_schema_version_reaches_the_current_one_its_calendar_events_with_no_chat_thread_and_can_then_hold_one(int version)
    {
        CreateVersionWithARejectedPlan(DbPath, version);
        if (version >= 17)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $$"""
                INSERT INTO calendar_read (owner_id, read_at, window_from, window_until)
                VALUES ('dario', '2026-11-04T09:30:00.0000000+00:00', '2026-11-03T23:00:00.0000000+00:00', '2026-11-04T23:00:00.0000000+00:00');
                INSERT INTO calendar_event (owner_id, id, subject, start_at, start_ticks, end_at, organizer, attendees, show_as,
                                            is_all_day, is_cancelled, web_link, read_at)
                VALUES ('dario', 'AAMkAGEx-evt-1', 'Export sync', '2026-11-04T10:00:00.0000000+00:00',
                        {{new DateTimeOffset(2026, 11, 4, 10, 0, 0, TimeSpan.Zero).UtcTicks}}, '2026-11-04T10:30:00.0000000+00:00',
                        '{"name":"Conti, Dario","address":"dario.conti@example.com"}', '[]', 'busy', 0, 0, NULL,
                        '2026-11-04T09:30:00.0000000+00:00');
                """;
            command.ExecuteNonQuery();
        }

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 25, "a calendar event's chat thread needs a schema version after 24");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        var sync = new Loom.Core.Calendar.CalendarEvent(
            "AAMkAGEx-evt-2", "Ledger review", T0, T0.AddHours(1), new Loom.Core.Calendar.CalendarPerson("Conti, Dario", "dario.conti@example.com"),
            [], "busy", false, false, null)
        {
            ChatThread = "19:meeting_bGVkZ2VyLXJldmlldw@thread.v2",
        };
        using var owner = store.ForOwner(Dario);
        using (var tx = owner.Begin())
        {
            Assert.Equal(PlanStatus.Rejected, tx.Plans.Get(PlanId.Parse(PlanRejected))!.Status);
            if (version >= 17)
            {
                var kept = Assert.Single(tx.Calendar.Last()!.Events);
                Assert.Equal(("Export sync", (string?)null), (kept.Subject, kept.ChatThread));
            }

            tx.Calendar.Replace(new Loom.Core.Calendar.CalendarSnapshot(T0, T0.AddHours(-1), T0.AddDays(1), [sync]));
            tx.Commit();
        }

        using var read = owner.Begin();
        Assert.Equal([sync.ChatThread], read.Calendar.Last()!.Events.Select(e => e.ChatThread));
    }

    // Every past version, 25 the chat thread's, reaches the one of
    // the vocabulary table over the passages' index; the words of the passages stored since version 22 are read through it with
    // no re-indexing, and a meeting added after reads too.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    public void A_file_of_every_past_schema_version_reaches_the_current_one_and_the_words_of_its_passages_are_read_with_no_reindexing(int version)
    {
        CreateVersionWithARejectedPlan(DbPath, version);
        var pasted = MeetingId.New();
        if (version >= 22)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $$"""
                INSERT INTO meeting (owner_id, id, subject, start_at, start_ticks, end_at, attendees, origin, event_id, added_at)
                VALUES ('dario', '{{pasted}}', 'Export sync', '2026-11-03T14:00:00.0000000+01:00', {{new DateTimeOffset(2026, 11, 3, 13, 0, 0, TimeSpan.Zero).UtcTicks}},
                        NULL, '["Dario Conti"]', 'pasted', NULL, '2026-11-04T09:30:00.0000000+00:00');
                INSERT INTO meeting_passage (owner_id, meeting_id, number, speaker, offset_ticks, text)
                VALUES ('dario', '{{pasted}}', 1, 'Dario Conti', NULL, 'Matias keeps the ledger.');
                """;
            command.ExecuteNonQuery();
        }

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 26, "the vocabulary table over the passages' index needs a schema version after 25");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        var teams = new Loom.Core.MeetingMemory.Meeting(
            MeetingId.New(), "Ledger review", T0, T0.AddHours(1), ["Dario Conti"], Loom.Core.MeetingMemory.MeetingOrigin.Pasted, null, T0);
        using var owner = store.ForOwner(Dario);
        using (var tx = owner.Begin())
        {
            Assert.Equal(PlanStatus.Rejected, tx.Plans.Get(PlanId.Parse(PlanRejected))!.Status);
            string[] before = version >= 22 ? ["keeps", "ledger", "matias", "the"] : [];
            Assert.Equal(before, tx.Meetings.Words().Order(StringComparer.Ordinal));
            tx.Meetings.Insert(teams, [new Loom.Core.MeetingMemory.Passage(1, "Dario Conti", null, "Mathias writes the ADR.")]);
            tx.Commit();
        }

        using var read = owner.Begin();
        string[] after = version >= 22 ? ["adr", "keeps", "ledger", "mathias", "matias", "the", "writes"] : ["adr", "mathias", "the", "writes"];
        Assert.Equal(after, read.Meetings.Words().Order(StringComparer.Ordinal));
    }

    // Every past version, 26 the vocabulary's, reaches the one where a transcript watch
    // keeps its meeting's chat thread, the source it is trying, when it moved to the other source and that source's answer.
    // The watches stored since version 23 read back on Teams, never moved, the other source's answer unknown and no thread;
    // a watch can then hold them all, and a meeting from Fireflies keeps its origin.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    public void A_file_of_every_past_schema_version_reaches_the_current_one_its_transcript_watches_on_teams_never_moved_and_can_then_hold_a_second_source(int version)
    {
        CreateVersionWithARejectedPlan(DbPath, version);
        if (version >= 23)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $$"""
                INSERT INTO transcript_watch (owner_id, event_id, subject, start_at, start_ticks, end_at, attendees, state, tries,
                                              last_try_at, last_outcome, meeting_id, opened_at, closed_at)
                VALUES ('dario', 'AAMkAGEx-evt-1', 'Export sync', '2026-11-04T10:00:00.0000000+00:00',
                        {{new DateTimeOffset(2026, 11, 4, 10, 0, 0, TimeSpan.Zero).UtcTicks}}, '2026-11-04T11:00:00.0000000+00:00',
                        '[{"name":"Conti, Dario","address":"dario.conti@example.com"}]', 'missing', 5,
                        '2026-11-04T12:05:00.0000000+00:00', 'not_yet', NULL, '2026-11-04T11:05:00.0000000+00:00', NULL);
                """;
            command.ExecuteNonQuery();
        }

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 27, "a transcript watch's chat thread, source and other source's answer need a schema version after 26");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        var moved = new Loom.Core.MeetingMemory.TranscriptWatch(
            "AAMkAGEx-evt-2", "Ledger review", T0, T0.AddHours(1), [], Loom.Core.MeetingMemory.TranscriptWatchState.Waiting, 5, T0.AddHours(2),
            Loom.Core.MeetingMemory.TranscriptReadOutcome.NotYet, null, T0.AddHours(1), null)
        {
            ChatThread = "19:meeting_bGVkZ2VyLXJldmlldw@thread.v2",
            Source = Loom.Core.MeetingMemory.TranscriptService.Fireflies,
            MovedAt = T0.AddHours(2).AddMinutes(10),
            OtherAnswer = Loom.Core.MeetingMemory.OtherSourceAnswer.HasIt,
        };
        var fromFireflies = new Loom.Core.MeetingMemory.Meeting(
            MeetingId.New(), "Ledger review", T0, T0.AddHours(1), ["Dario Conti"], Loom.Core.MeetingMemory.MeetingOrigin.Fireflies, "AAMkAGEx-evt-2", T0);
        using var owner = store.ForOwner(Dario);
        using (var tx = owner.Begin())
        {
            Assert.Equal(PlanStatus.Rejected, tx.Plans.Get(PlanId.Parse(PlanRejected))!.Status);
            if (version >= 23)
            {
                var kept = tx.TranscriptWatches.Get("AAMkAGEx-evt-1")!;
                Assert.Equal(
                    (Loom.Core.MeetingMemory.TranscriptWatchState.Missing, (string?)null, Loom.Core.MeetingMemory.TranscriptService.Teams, (DateTimeOffset?)null, Loom.Core.MeetingMemory.OtherSourceAnswer.Unknown),
                    (kept.State, kept.ChatThread, kept.Source, kept.MovedAt, kept.OtherAnswer));
            }

            tx.TranscriptWatches.Insert(moved);
            tx.Meetings.Insert(fromFireflies, [new Loom.Core.MeetingMemory.Passage(1, "Dario Conti", TimeSpan.FromSeconds(4), "I will write the ADR.")]);
            tx.Commit();
        }

        using var read = owner.Begin();
        var back = read.TranscriptWatches.Get(moved.Event)!;
        Assert.Equal((moved.ChatThread, moved.Source, moved.MovedAt, moved.OtherAnswer), (back.ChatThread, back.Source, back.MovedAt, back.OtherAnswer));
        Assert.Equal(Loom.Core.MeetingMemory.MeetingOrigin.Fireflies, read.Meetings.Get(fromFireflies.Id)!.Origin);
    }

    // Every past version, 27 the transcript watch
    // sources', reaches the one where a tracker's last team keys are kept, so a restart claims a bare issue key before its first
    // read. No version had keys: every tracker reads back none, and can then hold them.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(27)]
    public void A_file_of_every_past_schema_version_reaches_the_current_one_with_no_team_keys_and_can_then_hold_a_tracker_s_keys(int version)
    {
        CreateVersionWithARejectedPlan(DbPath, version);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 28, "a tracker's last team keys need a schema version after 27");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        var keys = new TrackerTeamKeys("linear:example", ["ABC", "OPS"], T0);
        using var owner = store.ForOwner(Dario);
        using (var tx = owner.Begin())
        {
            Assert.Equal(PlanStatus.Rejected, tx.Plans.Get(PlanId.Parse(PlanRejected))!.Status);
            Assert.Null(tx.TeamKeys.Get("linear:example"));
            tx.TeamKeys.Save(keys);
            tx.Commit();
        }

        using var read = owner.Begin();
        var back = read.TeamKeys.Get("linear:example")!;
        Assert.Equal((keys.Tracker, keys.ReadAt), (back.Tracker, back.ReadAt));
        Assert.Equal(keys.Keys, back.Keys);
    }

    [Fact]
    public void A_file_of_schema_version_12_is_migrated_keeping_its_conditions_not_bound_to_mentions_its_decisions_and_calls_and_can_then_hold_mentions()
    {
        CreateVersion12WithAConditionADecisionAndACall(DbPath);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 13, "the mentions kept, their checks, a condition bound to mentions, a mention match's evidence and a call serving no excerpt need a schema version after 12");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v12.bak"), "a copy of the version 12 file is kept beside it");
        using var owner = store.ForOwner(Dario);
        using var tx = owner.Begin();
        var plan = tx.Plans.Get(PlanId.Parse(PlanV12))!;
        var condition = Assert.IsType<UserAssertedTrigger>(Assert.Single(Assert.Single(plan.Steps).Triggers));
        Assert.Equal(("the ADR is approved", false), (condition.Text, condition.Mentions));
        var decision = tx.Decisions.Get(DecisionId.Parse(DecisionV12))!;
        Assert.Equal(Loom.Core.Decisions.DecisionKind.ConditionHappened, decision.Kind);
        Assert.Null(decision.Evidence);
        var excerpt = ExcerptId.Parse(ExcerptV12);
        Assert.Equal([(ExcerptId?)excerpt], tx.ProviderCalls.Of(excerpt).Select(c => c.Excerpt));
        Assert.Empty(tx.Mentions.List());
        Assert.Empty(tx.Mentions.Checks());

        var mention = new Loom.Core.Mentions.Mention(
            MentionId.New(), new SourceKey("ado-pr:example/Billing/billing-service/1301"), "130104/1", "Luca Moretti", T0,
            "@Dario Conti the ADR is approved.", "Pull request 1301", null, T0, Loom.Core.Mentions.MentionStatus.Kept, null);
        tx.Mentions.Insert(mention);
        var call = new ProviderCallRecord(null, T0, LlmOperation.MatchMentions,
            new ProviderCall("Foundry", ProviderBilling.PerToken, ExtractionStatus.Ok, "gpt-6.1-terra", 300, null, null, 20, null));
        tx.ProviderCalls.Add(call);
        Assert.Equal(mention, tx.Mentions.Get(mention.Id));
        Assert.Equal([call], tx.ProviderCalls.Of(LlmOperation.MatchMentions));
    }

    [Fact]
    public void A_file_of_schema_version_11_is_migrated_keeping_every_step_the_users_and_every_answer_without_a_person_and_can_then_hold_steps_whose_owner_is_not_stated()
    {
        CreateVersion11WithAnAnsweredDecisionAndAnAnalysis(DbPath);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 12, "the owner-not-stated mark and the person of an answer need a schema version after 11");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v11.bak"), "a copy of the version 11 file is kept beside it");
        using var owner = store.ForOwner(Dario);
        using var tx = owner.Begin();
        var plan = tx.Plans.Get(PlanId.Parse(PlanV11))!;
        Assert.False(Assert.Single(plan.Steps).OwnerNotStated);
        var decision = tx.Decisions.Get(DecisionId.Parse(DecisionV11))!;
        Assert.Equal(new Loom.Core.Decisions.StepAnswer(StepId.Parse(StepV11), Loom.Core.Decisions.DecisionOptionKind.Done), Assert.Single(decision.Answer));

        // An answer the extraction gave before the flag existed has no owner flag: every step of it reads back as the user's own.
        var analysis = Assert.Single(tx.Analyses.Of(ExcerptId.Parse(ExcerptV11)));
        Assert.True(Assert.Single(analysis.Result.Steps).OwnerStated);

        var unowned = plan with { Id = PlanId.New(), Steps = [plan.Steps[0] with { Id = StepId.New(), State = StepState.Pending, OwnerNotStated = true }] };
        tx.Plans.Insert(unowned, new PlanEvent(unowned.Id, T0, PlanEventKind.Proposed, null, null));
        Assert.Equal(unowned, tx.Plans.Get(unowned.Id));
    }

    [Fact]
    public void A_file_of_schema_version_10_is_migrated_keeping_its_plans_not_private_and_its_decisions_and_can_then_hold_private_items_and_new_values()
    {
        CreateVersion10WithAPlanAndADecision(DbPath);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 11, "private items and the new value of \"change this step?\" need a schema version after 10");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v10.bak"), "a copy of the version 10 file is kept beside it");
        using var owner = store.ForOwner(Dario);
        using var tx = owner.Begin();
        var plan = tx.Plans.Get(PlanId.Parse(PlanV10))!;
        Assert.False(plan.Private);
        Assert.Equal("Drop LEDGER_OLD", Assert.Single(plan.Steps).Description);
        var decision = tx.Decisions.Get(DecisionId.Parse(DecisionV10))!;
        Assert.Equal(Loom.Core.Decisions.DecisionKind.StepsDue, decision.Kind);
        Assert.Null(decision.NewValue);

        var change = decision with
        {
            Id = DecisionId.New(),
            Kind = Loom.Core.Decisions.DecisionKind.ChangeStep,
            Trigger = null,
            NewValue = new Loom.Core.Decisions.NewValue(DueAt: T0.AddDays(8)),
        };
        var privateItem = plan with { Id = PlanId.New(), Private = true, Steps = [plan.Steps[0] with { Id = StepId.New() }] };
        tx.Decisions.Insert(change);
        tx.Plans.Insert(privateItem, new PlanEvent(privateItem.Id, T0, PlanEventKind.PrivateItemAdded, null, null));
        Assert.Equal(change.NewValue, tx.Decisions.Get(change.Id)!.NewValue);
        Assert.Equal(privateItem, tx.Plans.Get(privateItem.Id));
    }

    [Fact]
    public void A_file_of_schema_version_9_is_migrated_keeping_its_triggers_and_decisions_and_can_then_hold_watched_triggers()
    {
        CreateVersion9WithTriggersAndADecision(DbPath);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 10, "watched PR and work item triggers need a schema version after 9");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v9.bak"), "a copy of the version 9 file is kept beside it");
        using var owner = store.ForOwner(Dario);
        using var tx = owner.Begin();
        var plan = tx.Plans.Get(PlanId.Parse(PlanV9))!;
        Assert.Equal(
            [new UserAssertedTrigger("PR 1301 \"Migrate the ledger\" is completed"), new TimeTrigger(T0.AddDays(1)) { LatchedAt = T0.AddDays(1), Condition = "after the board" }],
            plan.Steps[0].Triggers);
        var decision = tx.Decisions.Get(DecisionId.Parse(DecisionV9))!;
        Assert.Equal(new TimeTrigger(T0.AddDays(1)) { LatchedAt = T0.AddDays(1), Condition = "after the board" }, decision.Trigger);

        var watched = plan with
        {
            Steps =
            [
                plan.Steps[0] with
                {
                    Triggers = [new PullRequestTrigger(Resolved.Pr(1301, "Migrate the ledger").Resolved!) { Condition = "PR 1301 \"Migrate the ledger\" is completed" }],
                },
            ],
        };
        tx.Plans.Update(watched, []);
        Assert.Equal(watched.Steps[0].Triggers, tx.Plans.Get(watched.Id)!.Steps[0].Triggers);
    }

    [Fact]
    public void A_file_of_schema_version_8_is_migrated_keeping_its_decisions_and_dating_the_consecutive_failures_of_each_failing_source_from_its_last_failure()
    {
        CreateVersion8WithADecisionAndSourceRecords(DbPath);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 9, "notices about a source and when a source's consecutive failures began need a schema version after 8");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v8.bak"), "a copy of the version 8 file is kept beside it");
        using var owner = store.ForOwner(Dario);
        using var tx = owner.Begin();
        var decision = Assert.IsType<Loom.Core.Decisions.Decision>(tx.Decisions.Get(DecisionId.Parse(DecisionV8)));
        Assert.Equal(
            (Loom.Core.Decisions.DecisionKind.StepsDue, (PlanId?)PlanId.Parse(PlanV8), (SourceKey?)null, Loom.Core.Decisions.DecisionDisposition.Open),
            (decision.Kind, decision.Plan, decision.Source, decision.Disposition));
        Assert.Equal([StepId.Parse(StepV8)], decision.Steps);
        Assert.Equal([DecisionV8], tx.Decisions.Of(PlanId.Parse(PlanV8)).Select(d => d.Id.ToString()));
        Assert.Equal(T0.AddMinutes(30), tx.Sources.Get(new SourceKey("cc-sessions"))!.FailingSince);
        Assert.Null(tx.Sources.Get(new SourceKey("cc-session:s1"))!.FailingSince);
    }

    [Fact]
    public void A_file_of_schema_version_1_is_migrated_keeping_its_excerpts_with_a_copy_of_the_old_file_beside_it()
    {
        CreateVersion1WithOneExcerpt(DbPath, "e0000000-0000-4000-8000-000000000001");

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 2, "the source records need a schema version after 1");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v1.bak"), "a copy of the version 1 file is kept beside it");
        using var owner = store.ForOwner(Dario);
        using var tx = owner.Begin();
        Assert.NotNull(tx.Excerpts.Get(ExcerptId.Parse("e0000000-0000-4000-8000-000000000001")));
        tx.Sources.Save(ARecord());
        Assert.Equal(ARecord(), tx.Sources.Get(ARecord().Source));
    }

    [Fact]
    public void A_file_of_schema_version_2_is_migrated_keeping_its_proposed_steps_described_by_their_step_where_one_is_left()
    {
        CreateVersion2WithTwoProposedSteps(DbPath);

        var store = SqliteStore.Open(DbPath);

        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v2.bak"), "a copy of the version 2 file is kept beside it");
        using var owner = store.ForOwner(Dario);
        using var tx = owner.Begin();
        var proposed = tx.ProposedSteps.From(new SourceKey("cc-session:s1"));
        Assert.Equal(
            [("Open a work item for the table cleanup", (StepId?)null), (string.Empty, null)],
            proposed.Select(p => (p.Description, p.PossibleDuplicateOf)));
        Assert.Equal(proposed.Select(p => p.Step), tx.ProposedSteps.Of(PlanId.Parse(PlanV2)).Select(p => p.Step));
        var step = Assert.Single(tx.Plans.Get(PlanId.Parse(PlanV2))!.Steps);
        Assert.Null(step.PossibleDuplicateOf);
        var feed = new SourceRecord(new SourceKey("cc-sessions"), new SourceKey("cc-sessions"), null, null, 0, null, T0);
        tx.Sources.Save(feed);
        Assert.Equal(feed, tx.Sources.Get(feed.Source));
    }

    [Fact]
    public void A_file_of_schema_version_3_is_migrated_keeping_each_step_reference_as_unresolved_text_and_its_excerpts_without_an_origin()
    {
        CreateVersion3WithOneStep(DbPath);

        var store = SqliteStore.Open(DbPath);

        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v3.bak"), "a copy of the version 3 file is kept beside it");
        using var owner = store.ForOwner(Dario);
        using var tx = owner.Begin();
        var plan = tx.Plans.Get(PlanId.Parse(PlanV2))!;
        Assert.Equal(
            new List<StepReference>[] { [new StepReference("PR 1301"), new StepReference("Luca Moretti")], [] },
            plan.Steps.Select(s => s.References.ToList()));
        Assert.Null(tx.Excerpts.Get(plan.Excerpt)!.Origin);
        Assert.Equal(["PR 1301", "Luca Moretti"], Assert.Single(tx.ProposedSteps.From(new SourceKey("cc-session:s1"))).References);
    }

    [Fact]
    public void A_file_of_schema_version_4_is_migrated_keeping_its_excerpts_with_no_analysis()
    {
        CreateVersion4WithOneExcerpt(DbPath);

        var store = SqliteStore.Open(DbPath);

        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v4.bak"), "a copy of the version 4 file is kept beside it");
        using var owner = store.ForOwner(Dario);
        using var tx = owner.Begin();
        var excerpt = ExcerptId.Parse(ExcerptV4);
        Assert.Equal("feature/migrate-ledger", tx.Excerpts.Get(excerpt)!.Origin?.Branch);
        Assert.Empty(tx.Analyses.Of(excerpt));
    }

    [Fact]
    public void A_file_of_schema_version_5_is_migrated_keeping_its_excerpts_and_analyses_with_no_provider_call()
    {
        CreateVersion5WithOneAnalysis(DbPath);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 6, "the provider calls need a schema version after 5");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v5.bak"), "a copy of the version 5 file is kept beside it");
        using var owner = store.ForOwner(Dario);
        using var tx = owner.Begin();
        var excerpt = ExcerptId.Parse(ExcerptV5);
        Assert.Equal(ExcerptStatus.Analysed, tx.Excerpts.Get(excerpt)!.Status);
        Assert.Equal("gpt-5.4-2026-03-05", Assert.Single(tx.Analyses.Of(excerpt)).Model);
        Assert.Empty(tx.ProviderCalls.Of(excerpt));
        var call = new ProviderCallRecord(excerpt, T0, LlmOperation.Extract,
            new ProviderCall("Foundry", ProviderBilling.PerToken, ExtractionStatus.Ok, "gpt-5.4-2026-03-05", 300, 600, null, 20, null));
        tx.ProviderCalls.Add(call);
        Assert.Equal([call], tx.ProviderCalls.Of(excerpt));
    }

    [Fact]
    public void A_file_of_schema_version_6_is_migrated_rewriting_each_resolution_to_its_tracker_locator_and_display_form()
    {
        CreateVersion6WithResolvedReferences(DbPath);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 7, "the tracker id and locator need a schema version after 6");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v6.bak"), "a copy of the version 6 file is kept beside it");
        using (var owner = store.ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            Assert.Equal(
                new List<StepReference>[]
                {
                    [Resolved.Pr(1301, "Migrate the ledger", "the migration PR"), new StepReference("Luca Moretti")],
                    [new StepReference("AB#4512", new ResolvedReference(
                        "ado:example", ReferenceKind.WorkItem, """{"project":"Qualità","id":4512}""", "work item 4512", "Split the export job"))],
                    [Resolved.Pr(7001, "Anna's ADR streams", project: "Architecture Board", repository: "platform docs")],
                    [],
                },
                tx.Plans.Get(PlanId.Parse(PlanV6))!.Steps.Select(s => s.References.ToList()));
        }

        // A reference that was not resolved is left as it was written.
        Assert.Equal("""{"text":"Luca Moretti","resolved":null}""", Scalar(DbPath, $"SELECT json_extract(refs, '$[1]') FROM step WHERE id = '{StepV6}'"));
    }

    [Fact]
    public async Task A_migrated_resolution_is_equal_to_what_azure_devops_gives_the_same_pr_or_work_item_today()
    {
        CreateVersion6WithResolvedReferences(DbPath);
        using var ado = new FakeAdo("example");
        ado.PullRequest(7001, "Architecture Board", "platform docs", "Anna's ADR streams", AdoPerson.Anna, T0.AddDays(-10));
        ado.WorkItem(4512, "Qualità", "Split the export job");
        var tracker = new AdoWorkTracker(
            new AdoPullRequestOptions("example", FakeAdo.DefaultPat, TimeZoneInfo.Utc),
            () => new HttpClient(ado, disposeHandler: false),
            new FakeTimeProvider(T0));

        List<ResolvedReference?> migrated;
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            var steps = tx.Plans.Get(PlanId.Parse(PlanV6))!.Steps;
            migrated = [steps[1].References[0].Resolved, steps[2].References[0].Resolved];
        }

        List<ResolvedReference?> today = [];
        foreach (var text in new[] { "AB#4512", "PR 7001" })
        {
            var lookup = await tracker.LookUpAsync(Assert.IsType<WorkClaim>(tracker.Claim(text, null)), TestContext.Current.CancellationToken);
            today.Add(Assert.Single(lookup.Found));
        }

        Assert.Equal(today, migrated);
    }

    [Fact]
    public void A_file_of_schema_version_7_is_migrated_marking_as_confirmed_in_shadow_mode_only_the_confirmed_plans_with_a_pending_step()
    {
        CreateVersion7WithPlansOfEveryKind(DbPath);

        var store = SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 8, "the decisions and the shadow mark need a schema version after 7");
        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
        Assert.True(File.Exists(DbPath + ".v7.bak"), "a copy of the version 7 file is kept beside it");
        using var owner = store.ForOwner(Dario);
        using var tx = owner.Begin();
        Assert.Equal(
            [(PlanShadow, true), (PlanAlreadyDone, false), (PlanDoneLater, false), (PlanCandidate, false), (PlanRejected, false)],
            new[] { PlanShadow, PlanAlreadyDone, PlanDoneLater, PlanCandidate, PlanRejected }
                .Select(id => (id, tx.Plans.Get(PlanId.Parse(id))!.ConfirmedInShadowMode)));
        var shadow = tx.Plans.Get(PlanId.Parse(PlanShadow))!;
        Assert.Equal([StepState.Done, StepState.Pending], shadow.Steps.Select(s => s.State));
        Assert.All(shadow.Steps.SelectMany(s => s.Triggers), t => Assert.Null(t.LatchedAt));
        Assert.All(shadow.Steps, s => Assert.Equal((null, null, null), (s.Recurrence, s.NextPromptAt, s.Late)));
        Assert.Empty(tx.Decisions.List());
        Assert.Equal(
            [PlanEventKind.Proposed, PlanEventKind.Confirmed],
            tx.Plans.History(PlanId.Parse(PlanShadow)).Select(e => e.Kind));
        Assert.All(tx.Plans.History(PlanId.Parse(PlanShadow)), e => Assert.Null(e.Step));
    }

    // Version 14 as the binary wrote it: a confirmed plan with a reminder and a work item step due, their
    // decision deferred with the reminder's four options of then, an answered and a withdrawn decision about the reminder,
    // and a candidate.
    private static void CreateVersion14WithRemindersAndACandidate(string path)
    {
        var fourOptions = $$"""[{"step":"{{ReminderV14}}","kind":"done","available":true},{"step":"{{ReminderV14}}","kind":"snooze_one_hour","available":true},{"step":"{{ReminderV14}}","kind":"snooze_until_start_of_day","available":true},{"step":"{{ReminderV14}}","kind":"drop","available":true}]""";
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = ScriptsUpTo(14) + $$"""

            PRAGMA user_version = 14;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id)
            VALUES ('dario', '{{ExcerptV14}}', 'pasted:p14', 'pasted_text', '2026-11-04T10:30:00.0000000+01:00',
                    'Text pasted by the user', 'Text 14', 'h14', 'analysed', NULL, '2026-11-04T09:30:00.0000000+00:00', '{{PlanV14}}'),
                   ('dario', '{{ExcerptCandidateV14}}', 'pasted:c14', 'pasted_text', '2026-11-04T10:40:00.0000000+01:00',
                    'Text pasted by the user', 'Candidate 14', 'c14', 'analysed', NULL, '2026-11-04T09:40:00.0000000+00:00', '{{PlanCandidateV14}}');
            INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others,
                              prompt_version, edited, presented_at)
            VALUES ('dario', '{{PlanV14}}', 'confirmed', '{{ExcerptV14}}', 'pasted:p14', '2026-11-04T10:30:00.0000000+01:00',
                    '2026-11-04T09:30:00.0000000+00:00', '[]', 'p1', 0, '2026-11-04T09:31:00.0000000+00:00'),
                   ('dario', '{{PlanCandidateV14}}', 'candidate', '{{ExcerptCandidateV14}}', 'pasted:c14', '2026-11-04T10:40:00.0000000+01:00',
                    '2026-11-04T09:40:00.0000000+00:00', '[]', 'p1', 0, NULL);
            INSERT INTO step (owner_id, id, plan_id, ordinal, action, description, refs, state)
            VALUES ('dario', '{{ReminderV14}}', '{{PlanV14}}', 0, 'remind', 'Chase Luca for the load test', '[]', 'due'),
                   ('dario', '{{WorkItemStepV14}}', '{{PlanV14}}', 1, 'create_work_item', 'Open the cleanup item', '[]', 'due');
            INSERT INTO decision (owner_id, id, kind, plan_id, source_key, steps, on_trigger, options, disposition, opened_at, presented_at,
                                  deferred_at, answered_at, withdrawn_at, answer)
            VALUES ('dario', '{{DeferredV14}}', 'steps_due', '{{PlanV14}}', NULL, '["{{ReminderV14}}","{{WorkItemStepV14}}"]', NULL,
                    '[{"step":"{{ReminderV14}}","kind":"done","available":true},{"step":"{{ReminderV14}}","kind":"snooze_one_hour","available":true},{"step":"{{ReminderV14}}","kind":"snooze_until_start_of_day","available":true},{"step":"{{ReminderV14}}","kind":"drop","available":true},{"step":"{{WorkItemStepV14}}","kind":"you_do_it","available":true},{"step":"{{WorkItemStepV14}}","kind":"i_do_it","available":false}]',
                    'deferred', '2026-11-04T09:31:00.0000000+00:00', NULL, '2026-11-04T09:31:00.0000000+00:00', NULL, NULL, '[]'),
                   ('dario', '{{AnsweredV14}}', 'steps_due', '{{PlanV14}}', NULL, '["{{ReminderV14}}"]', NULL, '{{fourOptions}}',
                    'answered', '2026-11-04T09:20:00.0000000+00:00', NULL, NULL, '2026-11-04T09:25:00.0000000+00:00', NULL,
                    '[{"step":"{{ReminderV14}}","option":"snooze_one_hour"}]'),
                   ('dario', '{{WithdrawnV14}}', 'steps_due', '{{PlanV14}}', NULL, '["{{ReminderV14}}"]', NULL, '{{fourOptions}}',
                    'withdrawn', '2026-11-04T09:10:00.0000000+00:00', NULL, NULL, NULL, '2026-11-04T09:15:00.0000000+00:00', '[]');

            """;
        command.ExecuteNonQuery();
    }

    // Version 28 as its binary wrote it: a confirmed plan with two work item steps due. The first has an open
    // decision listing "you do it" and "loom does it" (never available). The second was answered "you do it": its decision,
    // with the same two options, is answered, the step is marked as done by the user, and the reminder that answer opened
    // is deferred; the answer keeps the decision's row before it, and both decisions' rows after it.
    private static void CreateVersion28WithWorkItemOptions(string path)
    {
        string WorkItemOptions(string step) =>
            $$"""[{"step":"{{step}}","kind":"you_do_it","available":true},{"step":"{{step}}","kind":"i_do_it","available":false}]""";
        var reminderOptions = $$"""[{"step":"{{AnsweredStepV28}}","kind":"done","available":true},{"step":"{{AnsweredStepV28}}","kind":"drop","available":true},{"step":"{{AnsweredStepV28}}","kind":"snooze_one_hour","available":true},{"step":"{{AnsweredStepV28}}","kind":"snooze_until_start_of_day","available":true},{"step":"{{AnsweredStepV28}}","kind":"postpone","available":true}]""";
        var youDoIt = $$"""[{"step":"{{AnsweredStepV28}}","option":"you_do_it"}]""";
        string Row(string id, string options, string disposition, string? deferredAt, string? answeredAt, string answer) =>
            $$"""{"id":"{{id}}","kind":"steps_due","plan":"{{PlanV28}}","steps":["{{AnsweredStepV28}}"],"trigger":null,"options":{{options}},"disposition":"{{disposition}}","opened_at":"2026-12-12T09:00:00.0000000+00:00","presented_at":"2026-12-12T09:01:00.0000000+00:00","deferred_at":{{deferredAt ?? "null"}},"answered_at":{{answeredAt ?? "null"}},"answer":{{answer}},"withdrawn_at":null,"source":null,"new_value":null,"evidence":null,"meetings":null}""";
        const string AnsweredAt = "\"2026-12-12T09:05:00.0000000+00:00\"";
        var before = $$"""{"plans":[],"decisions":[{{Row(AnsweredV28, WorkItemOptions(AnsweredStepV28), "open", null, null, "[]")}}]}""";
        var after = $$"""{"plans":[],"decisions":[{{Row(AnsweredV28, WorkItemOptions(AnsweredStepV28), "answered", null, AnsweredAt, youDoIt)}},{{Row(DeferredV28, reminderOptions, "deferred", AnsweredAt, null, "[]")}}]}""";
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = ScriptsUpTo(28) + $$"""

            PRAGMA user_version = 28;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id)
            VALUES ('dario', '{{ExcerptV28}}', 'pasted:p28', 'pasted_text', '2026-12-11T10:30:00.0000000+01:00',
                    'Text pasted by the user', 'Text 28', 'h28', 'analysed', NULL, '2026-12-11T09:30:00.0000000+00:00', '{{PlanV28}}');
            INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others,
                              prompt_version, edited, presented_at)
            VALUES ('dario', '{{PlanV28}}', 'confirmed', '{{ExcerptV28}}', 'pasted:p28', '2026-12-11T10:30:00.0000000+01:00',
                    '2026-12-11T09:30:00.0000000+00:00', '[]', 'p1', 0, '2026-12-11T09:31:00.0000000+00:00');
            INSERT INTO step (owner_id, id, plan_id, ordinal, action, description, refs, state, user_does_it)
            VALUES ('dario', '{{WorkItemStepV28}}', '{{PlanV28}}', 0, 'create_work_item', 'Open the cleanup item', '[]', 'due', 0),
                   ('dario', '{{AnsweredStepV28}}', '{{PlanV28}}', 1, 'update_work_item', 'Close the migration item', '[]', 'due', 1);
            INSERT INTO decision (owner_id, id, kind, plan_id, source_key, steps, on_trigger, options, disposition, opened_at, presented_at,
                                  deferred_at, answered_at, withdrawn_at, answer)
            VALUES ('dario', '{{OpenV28}}', 'steps_due', '{{PlanV28}}', NULL, '["{{WorkItemStepV28}}"]', NULL, '{{WorkItemOptions(WorkItemStepV28)}}',
                    'open', '2026-12-12T09:00:00.0000000+00:00', NULL, NULL, NULL, NULL, '[]'),
                   ('dario', '{{AnsweredV28}}', 'steps_due', '{{PlanV28}}', NULL, '["{{AnsweredStepV28}}"]', NULL, '{{WorkItemOptions(AnsweredStepV28)}}',
                    'answered', '2026-12-12T09:00:00.0000000+00:00', '2026-12-12T09:01:00.0000000+00:00', NULL, '2026-12-12T09:05:00.0000000+00:00', NULL,
                    '{{youDoIt}}'),
                   ('dario', '{{DeferredV28}}', 'steps_due', '{{PlanV28}}', NULL, '["{{AnsweredStepV28}}"]', NULL, '{{reminderOptions}}',
                    'deferred', '2026-12-12T09:05:00.0000000+00:00', NULL, '2026-12-12T09:05:00.0000000+00:00', NULL, NULL, '[]');
            INSERT INTO answer (owner_id, id, card, card_id, option, at, at_ticks, before, after, undone_at)
            VALUES ('dario', '{{AnswerV28}}', 'decision', '{{AnsweredV28}}', 'you_do_it', '2026-12-12T09:05:00.0000000+00:00',
                    {{new DateTimeOffset(2026, 12, 12, 9, 5, 0, TimeSpan.Zero).UtcTicks}}, '{{before}}', '{{after}}', NULL);

            """;
        command.ExecuteNonQuery();
    }

    // Version 15 as the binary wrote it: a private item's pending step and the session feed's own record,
    // baselined, before steps had the no-reminder mark and feeds the mark of being switched off.
    private static void CreateVersion15WithAStepAndAFeed(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = ScriptsUpTo(15) + $$"""

            PRAGMA user_version = 15;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id)
            VALUES ('dario', '{{ExcerptV15}}', 'private:{{PlanV15}}', 'pasted_text', '2026-11-04T10:30:00.0000000+01:00',
                    'Private item added by the user', 'Book the dentist', 'h15', 'analysed', NULL, '2026-11-04T09:30:00.0000000+00:00', NULL);
            INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others,
                              prompt_version, edited, presented_at, private)
            VALUES ('dario', '{{PlanV15}}', 'confirmed', '{{ExcerptV15}}', 'private:{{PlanV15}}', '2026-11-04T10:30:00.0000000+01:00',
                    '2026-11-04T09:30:00.0000000+00:00', '[]', '', 0, NULL, 1);
            INSERT INTO step (owner_id, id, plan_id, ordinal, action, description, refs, state)
            VALUES ('dario', '{{StepV15}}', '{{PlanV15}}', 0, 'remind', 'Book the dentist', '[]', 'pending');
            INSERT INTO source_record (owner_id, source_key, feed, watermark, failure_kind, failure_detail, consecutive_failures,
                                       last_failed_at, baselined_at)
            VALUES ('dario', 'cc-sessions', 'cc-sessions', NULL, NULL, NULL, 0, NULL, '2026-11-04T09:30:00.0000000+00:00');

            """;
        command.ExecuteNonQuery();
    }

    // A file of schema version <paramref name="version"/>, from its own migration scripts, holding one excerpt and one plan
    // rejected from it, written with the columns every version has.
    private static void CreateVersionWithARejectedPlan(string path, int version)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = ScriptsUpTo(version) + $$"""

            PRAGMA user_version = {{version}};
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id)
            VALUES ('dario', '{{ExcerptV14}}', 'pasted:r', 'pasted_text', '2026-11-04T10:30:00.0000000+01:00',
                    'Text pasted by the user', 'I will write the ADR.', 'hr', 'analysed', NULL, '2026-11-04T09:30:00.0000000+00:00', '{{PlanRejected}}');
            INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others,
                              prompt_version, edited, presented_at)
            VALUES ('dario', '{{PlanRejected}}', 'rejected', '{{ExcerptV14}}', 'pasted:r', '2026-11-04T10:30:00.0000000+01:00',
                    '2026-11-04T09:30:00.0000000+00:00', '[]', 'p1', 0, '2026-11-04T09:31:00.0000000+00:00');

            """;
        command.ExecuteNonQuery();
    }

    // The migration scripts of schema versions 1 to <paramref name="version"/>, in order.
    private static string ScriptsUpTo(int version) =>
        string.Concat(Enumerable.Range(1, version).Select(v => Script(MigrationName(v))));

    private static string MigrationName(int version)
    {
        var prefix = version.ToString("0000", System.Globalization.CultureInfo.InvariantCulture) + "_";
        return typeof(SqliteStore).Assembly.GetManifestResourceNames()
            .Single(n => n.StartsWith("Loom.Store.Sqlite.Migrations." + prefix, StringComparison.Ordinal))["Loom.Store.Sqlite.Migrations.".Length..];
    }

    // Version 11 as the binary wrote it: a confirmed plan whose step was answered done, with the analysis
    // that proposed it, written before the extraction had an owner flag.
    private static void CreateVersion11WithAnAnsweredDecisionAndAnAnalysis(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Script("0001_initial.sql") + Script("0002_sources.sql") + Script("0003_baseline_possible_duplicates.sql")
            + Script("0004_resolved_references.sql") + Script("0005_analyses.sql") + Script("0006_provider_calls.sql")
            + Script("0007_tracker_locators.sql") + Script("0008_due_steps_and_decisions.sql") + Script("0009_notices.sql")
            + Script("0010_watched_triggers.sql") + Script("0011_overlap_and_private_items.sql") + $$"""

            PRAGMA user_version = 11;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id,
                                 origin_remote, origin_branch)
            VALUES ('dario', '{{ExcerptV11}}', 'pasted:p11', 'pasted_text', '2026-11-04T10:30:00.0000000+01:00',
                    'Text pasted by the user', 'Text 11', 'h11', 'analysed', NULL, '2026-11-04T09:30:00.0000000+00:00', '{{PlanV11}}', NULL, NULL);
            INSERT INTO analysis (owner_id, excerpt_id, at, prompt_version, model, result, dropped)
            VALUES ('dario', '{{ExcerptV11}}', '2026-11-04T09:30:00.0000000+00:00', 'p1', 'model-1',
                    '{"steps":[{"action":"remind","trigger":"manual","conditions":[],"references":[],"due_date":null,"description":"Drop LEDGER_OLD"}],"suggestions":[],"commitments_by_others":[]}',
                    '[]');
            INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others,
                              prompt_version, edited, presented_at)
            VALUES ('dario', '{{PlanV11}}', 'confirmed', '{{ExcerptV11}}', 'pasted:p11', '2026-11-04T10:30:00.0000000+01:00',
                    '2026-11-04T09:30:00.0000000+00:00', '[]', 'p1', 0, '2026-11-04T09:31:00.0000000+00:00');
            INSERT INTO step (owner_id, id, plan_id, ordinal, action, description, refs, state)
            VALUES ('dario', '{{StepV11}}', '{{PlanV11}}', 0, 'remind', 'Drop LEDGER_OLD', '[]', 'done');
            INSERT INTO decision (owner_id, id, kind, plan_id, source_key, steps, on_trigger, options, disposition, opened_at, presented_at,
                                  deferred_at, answered_at, withdrawn_at, answer)
            VALUES ('dario', '{{DecisionV11}}', 'steps_due', '{{PlanV11}}', NULL, '["{{StepV11}}"]', NULL,
                    '[{"step":"{{StepV11}}","kind":"done","available":true}]', 'answered', '2026-11-04T09:31:00.0000000+00:00', NULL,
                    '2026-11-04T09:31:00.0000000+00:00', '2026-11-04T09:40:00.0000000+00:00', NULL, '[{"step":"{{StepV11}}","option":"done"}]');

            """;
        command.ExecuteNonQuery();
    }

    // Version 12 as the binary wrote it: a confirmed plan whose step waits on a condition the user will tell
    // about, its "it happened?" decision, and the extraction's call for its excerpt.
    private static void CreateVersion12WithAConditionADecisionAndACall(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Script("0001_initial.sql") + Script("0002_sources.sql") + Script("0003_baseline_possible_duplicates.sql")
            + Script("0004_resolved_references.sql") + Script("0005_analyses.sql") + Script("0006_provider_calls.sql")
            + Script("0007_tracker_locators.sql") + Script("0008_due_steps_and_decisions.sql") + Script("0009_notices.sql")
            + Script("0010_watched_triggers.sql") + Script("0011_overlap_and_private_items.sql") + Script("0012_owner_not_stated.sql") + $$"""

            PRAGMA user_version = 12;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id,
                                 origin_remote, origin_branch)
            VALUES ('dario', '{{ExcerptV12}}', 'pasted:p12', 'pasted_text', '2026-11-04T10:30:00.0000000+01:00',
                    'Text pasted by the user', 'Text 12', 'h12', 'analysed', NULL, '2026-11-04T09:30:00.0000000+00:00', '{{PlanV12}}', NULL, NULL);
            INSERT INTO provider_call (owner_id, excerpt_id, at, at_ticks, operation, provider, billing, outcome, model,
                                       input_tokens, cache_read_tokens, cache_write_tokens, output_tokens, cost_usd)
            VALUES ('dario', '{{ExcerptV12}}', '2026-11-04T09:30:00.0000000+00:00', 639000000000000000, 'extract', 'Foundry', 'per_token', 'ok',
                    'gpt-6.1-terra', 300, NULL, NULL, 20, NULL);
            INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others,
                              prompt_version, edited, presented_at)
            VALUES ('dario', '{{PlanV12}}', 'confirmed', '{{ExcerptV12}}', 'pasted:p12', '2026-11-04T10:30:00.0000000+01:00',
                    '2026-11-04T09:30:00.0000000+00:00', '[]', 'p1', 0, '2026-11-04T09:31:00.0000000+00:00');
            INSERT INTO step (owner_id, id, plan_id, ordinal, action, description, refs, state)
            VALUES ('dario', '{{StepV12}}', '{{PlanV12}}', 0, 'remind', 'Start the tenant migration', '[]', 'pending');
            INSERT INTO step_trigger (owner_id, step_id, ordinal, kind, after_step_id, at, text, latched_at, condition)
            VALUES ('dario', '{{StepV12}}', 0, 'user_asserted', NULL, NULL, 'the ADR is approved', NULL, NULL);
            INSERT INTO decision (owner_id, id, kind, plan_id, source_key, steps, on_trigger, options, disposition, opened_at, presented_at,
                                  deferred_at, answered_at, withdrawn_at, answer)
            VALUES ('dario', '{{DecisionV12}}', 'condition_happened', '{{PlanV12}}', NULL, '["{{StepV12}}"]',
                    '{"kind":"user_asserted","step":null,"at":null,"text":"the ADR is approved","latched_at":null,"condition":null}',
                    '[{"step":"{{StepV12}}","kind":"it_happened","available":true}]', 'deferred', '2026-11-04T09:31:00.0000000+00:00', NULL,
                    '2026-11-04T09:31:00.0000000+00:00', NULL, NULL, '[]');

            """;
        command.ExecuteNonQuery();
    }

    // Version 10 as the binary wrote it: a confirmed plan with a due step and its open decision.
    private static void CreateVersion10WithAPlanAndADecision(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Script("0001_initial.sql") + Script("0002_sources.sql") + Script("0003_baseline_possible_duplicates.sql")
            + Script("0004_resolved_references.sql") + Script("0005_analyses.sql") + Script("0006_provider_calls.sql")
            + Script("0007_tracker_locators.sql") + Script("0008_due_steps_and_decisions.sql") + Script("0009_notices.sql")
            + Script("0010_watched_triggers.sql") + $$"""

            PRAGMA user_version = 10;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id,
                                 origin_remote, origin_branch)
            VALUES ('dario', 'e0000000-0000-4000-8000-000000000101', 'pasted:p10', 'pasted_text', '2026-11-04T10:30:00.0000000+01:00',
                    'Text pasted by the user', 'Text 10', 'h10', 'analysed', NULL, '2026-11-04T09:30:00.0000000+00:00', '{{PlanV10}}', NULL, NULL);
            INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others,
                              prompt_version, edited, presented_at)
            VALUES ('dario', '{{PlanV10}}', 'confirmed', 'e0000000-0000-4000-8000-000000000101', 'pasted:p10', '2026-11-04T10:30:00.0000000+01:00',
                    '2026-11-04T09:30:00.0000000+00:00', '[]', 'p1', 0, '2026-11-04T09:31:00.0000000+00:00');
            INSERT INTO step (owner_id, id, plan_id, ordinal, action, description, refs, state)
            VALUES ('dario', '{{StepV10}}', '{{PlanV10}}', 0, 'remind', 'Drop LEDGER_OLD', '[]', 'due');
            INSERT INTO decision (owner_id, id, kind, plan_id, source_key, steps, on_trigger, options, disposition, opened_at, presented_at,
                                  deferred_at, answered_at, withdrawn_at, answer)
            VALUES ('dario', '{{DecisionV10}}', 'steps_due', '{{PlanV10}}', NULL, '["{{StepV10}}"]', NULL,
                    '[{"step":"{{StepV10}}","kind":"done","available":true}]', 'deferred', '2026-11-04T09:31:00.0000000+00:00', NULL,
                    '2026-11-04T09:31:00.0000000+00:00', NULL, NULL, '[]');

            """;
        command.ExecuteNonQuery();
    }

    // Version 9 as the binary wrote it: a confirmed plan whose due step waited on a user-asserted trigger and
    // a time bound from a condition, and the decision opened when the time latched.
    private static void CreateVersion9WithTriggersAndADecision(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Script("0001_initial.sql") + Script("0002_sources.sql") + Script("0003_baseline_possible_duplicates.sql")
            + Script("0004_resolved_references.sql") + Script("0005_analyses.sql") + Script("0006_provider_calls.sql")
            + Script("0007_tracker_locators.sql") + Script("0008_due_steps_and_decisions.sql") + Script("0009_notices.sql") + $$"""

            PRAGMA user_version = 9;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id,
                                 origin_remote, origin_branch)
            VALUES ('dario', 'e0000000-0000-4000-8000-000000000091', 'pasted:p9', 'pasted_text', '2026-11-04T10:30:00.0000000+01:00',
                    'Text pasted by the user', 'Text 9', 'h9', 'analysed', NULL, '2026-11-04T09:30:00.0000000+00:00', '{{PlanV9}}', NULL, NULL);
            INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others,
                              prompt_version, edited, presented_at)
            VALUES ('dario', '{{PlanV9}}', 'confirmed', 'e0000000-0000-4000-8000-000000000091', 'pasted:p9', '2026-11-04T10:30:00.0000000+01:00',
                    '2026-11-04T09:30:00.0000000+00:00', '[]', 'p1', 0, '2026-11-04T09:31:00.0000000+00:00');
            INSERT INTO step (owner_id, id, plan_id, ordinal, action, description, refs, state)
            VALUES ('dario', '{{StepV9}}', '{{PlanV9}}', 0, 'remind', 'Drop LEDGER_OLD', '[]', 'pending');
            INSERT INTO step_trigger (owner_id, step_id, ordinal, kind, after_step_id, at, text, latched_at, condition)
            VALUES ('dario', '{{StepV9}}', 0, 'user_asserted', NULL, NULL, 'PR 1301 "Migrate the ledger" is completed', NULL, NULL);
            INSERT INTO step_trigger (owner_id, step_id, ordinal, kind, after_step_id, at, text, latched_at, condition)
            VALUES ('dario', '{{StepV9}}', 1, 'time', NULL, '2026-11-05T09:30:00.0000000+00:00', NULL, '2026-11-05T09:30:00.0000000+00:00', 'after the board');
            INSERT INTO decision (owner_id, id, kind, plan_id, source_key, steps, on_trigger, options, disposition, opened_at, presented_at,
                                  deferred_at, answered_at, withdrawn_at, answer)
            VALUES ('dario', '{{DecisionV9}}', 'steps_due', '{{PlanV9}}', NULL, '["{{StepV9}}"]',
                    '{"kind":"time","step":null,"at":"2026-11-05T09:30:00.0000000+00:00","text":null,"latched_at":"2026-11-05T09:30:00.0000000+00:00","condition":"after the board"}',
                    '[{"step":"{{StepV9}}","kind":"done","available":true}]', 'open', '2026-11-05T09:30:00.0000000+00:00', NULL, NULL, NULL, NULL, '[]');

            """;
        command.ExecuteNonQuery();
    }

    // Version 8 as the binary wrote it: a confirmed plan with a due step and its open decision, a feed whose
    // last two reads failed and a source read fine.
    private static void CreateVersion8WithADecisionAndSourceRecords(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Script("0001_initial.sql") + Script("0002_sources.sql") + Script("0003_baseline_possible_duplicates.sql")
            + Script("0004_resolved_references.sql") + Script("0005_analyses.sql") + Script("0006_provider_calls.sql")
            + Script("0007_tracker_locators.sql") + Script("0008_due_steps_and_decisions.sql") + $$"""

            PRAGMA user_version = 8;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id,
                                 origin_remote, origin_branch)
            VALUES ('dario', 'e0000000-0000-4000-8000-000000000081', 'pasted:p8', 'pasted_text', '2026-11-04T10:30:00.0000000+01:00',
                    'Text pasted by the user', 'Text 8', 'h8', 'analysed', NULL, '2026-11-04T09:30:00.0000000+00:00', '{{PlanV8}}', NULL, NULL);
            INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others,
                              prompt_version, edited, presented_at)
            VALUES ('dario', '{{PlanV8}}', 'confirmed', 'e0000000-0000-4000-8000-000000000081', 'pasted:p8', '2026-11-04T10:30:00.0000000+01:00',
                    '2026-11-04T09:30:00.0000000+00:00', '[]', 'p1', 0, '2026-11-04T09:31:00.0000000+00:00');
            INSERT INTO step (owner_id, id, plan_id, ordinal, action, description, refs, state)
            VALUES ('dario', '{{StepV8}}', '{{PlanV8}}', 0, 'remind', 'Step 0', '[]', 'due');
            INSERT INTO decision (owner_id, id, kind, plan_id, steps, on_trigger, options, disposition, opened_at, presented_at, deferred_at,
                                  answered_at, withdrawn_at, answer)
            VALUES ('dario', '{{DecisionV8}}', 'steps_due', '{{PlanV8}}', '["{{StepV8}}"]', NULL,
                    '[{"step":"{{StepV8}}","kind":"done","available":true}]', 'open', '2026-11-05T08:00:00.0000000+00:00', NULL, NULL, NULL, NULL, '[]');
            INSERT INTO source_record (owner_id, source_key, feed, watermark, failure_kind, failure_detail, consecutive_failures, last_failed_at, baselined_at)
            VALUES ('dario', 'cc-sessions', 'cc-sessions', NULL, 'not_found', 'the folder is gone', 2, '2026-11-04T10:00:00.0000000+00:00',
                    '2026-11-04T09:00:00.0000000+00:00');
            INSERT INTO source_record (owner_id, source_key, feed, watermark, failure_kind, failure_detail, consecutive_failures, last_failed_at, baselined_at)
            VALUES ('dario', 'cc-session:s1', 'cc-sessions', 'w1', NULL, NULL, 0, NULL, NULL);

            """;
        command.ExecuteNonQuery();
    }

    // Version 7 as the binary wrote it, one plan of each kind: confirmed with a pending step (and a step
    // done since by editing the store, as no command could), confirmed as already done, confirmed with every step done,
    // a candidate with a pending step, a rejected plan.
    private static void CreateVersion7WithPlansOfEveryKind(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        var script = Script("0001_initial.sql") + Script("0002_sources.sql") + Script("0003_baseline_possible_duplicates.sql")
            + Script("0004_resolved_references.sql") + Script("0005_analyses.sql") + Script("0006_provider_calls.sql")
            + Script("0007_tracker_locators.sql") + """

            PRAGMA user_version = 7;

            """;
        var plans = new (string Id, string Status, string Reason, string[] States)[]
        {
            (PlanShadow, "confirmed", "NULL", ["done", "pending"]),
            (PlanAlreadyDone, "confirmed", "'already_done'", ["done", "done"]),
            (PlanDoneLater, "confirmed", "NULL", ["done"]),
            (PlanCandidate, "candidate", "NULL", ["pending"]),
            (PlanRejected, "rejected", "'not_a_commitment'", ["pending"]),
        };
        var n = 0;
        foreach (var (id, status, reason, states) in plans)
        {
            n++;
            var excerpt = $"e0000000-0000-4000-8000-00000000007{n}";
            script += $"""
                INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id,
                                     origin_remote, origin_branch)
                VALUES ('dario', '{excerpt}', 'pasted:p{n}', 'pasted_text', '2026-11-04T10:30:00.0000000+01:00',
                        'Text pasted by the user', 'Text {n}', 'h{n}', 'analysed', NULL, '2026-11-04T09:30:00.0000000+00:00', '{id}', NULL, NULL);
                INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others,
                                  prompt_version, edited, presented_at)
                VALUES ('dario', '{id}', '{status}', '{excerpt}', 'pasted:p{n}', '2026-11-04T10:30:00.0000000+01:00',
                        '2026-11-04T09:30:00.0000000+00:00', '[]', 'p1', 0, '2026-11-04T09:31:00.0000000+00:00');
                INSERT INTO event (owner_id, stream, at, at_ticks, kind, subject, reason, note)
                VALUES ('dario', 'plan', '2026-11-04T09:30:00.0000000+00:00', 638978526000000000, 'proposed', '{id}', NULL, NULL);

                """;
            if (status != "candidate")
            {
                script += $"""
                    INSERT INTO event (owner_id, stream, at, at_ticks, kind, subject, reason, note)
                    VALUES ('dario', 'plan', '2026-11-04T09:40:00.0000000+00:00', 638978532000000000, '{(status == "rejected" ? "rejected" : "confirmed")}', '{id}', {reason}, NULL);

                    """;
            }

            for (var i = 0; i < states.Length; i++)
            {
                var step = $"b0000000-0000-4000-8000-0000000007{n}{i}";
                script += $"""
                    INSERT INTO step (owner_id, id, plan_id, ordinal, action, description, refs, state)
                    VALUES ('dario', '{step}', '{id}', {i}, 'remind', 'Step {i}', '[]', '{states[i]}');
                    INSERT INTO step_trigger (owner_id, step_id, ordinal, kind, after_step_id, at, text)
                    VALUES ('dario', '{step}', 0, 'time', NULL, '2026-11-05T09:00:00.0000000+01:00', NULL);

                    """;
            }
        }

        command.CommandText = script;
        command.ExecuteNonQuery();
    }

    // Version 6 as its binary wrote it: a confirmed plan whose steps hold references resolved
    // in the Azure DevOps shape (organisation, project, repository, id), written by System.Text.Json's default encoder
    // (non-ASCII and the apostrophe escaped), beside one unresolved reference and a step with none.
    private static void CreateVersion6WithResolvedReferences(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Script("0001_initial.sql") + Script("0002_sources.sql") + Script("0003_baseline_possible_duplicates.sql")
            + Script("0004_resolved_references.sql") + Script("0005_analyses.sql") + Script("0006_provider_calls.sql") + """

            PRAGMA user_version = 6;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id,
                                 origin_remote, origin_branch)
            VALUES ('dario', $excerpt, 'cc-session:s1', 'claude_session', '2026-11-04T10:30:00.0000000+01:00',
                    'Claude Code session s1', 'USER: After the migration PR open the cleanup item.', 'pqr', 'analysed', NULL,
                    '2026-11-04T09:30:00.0000000+00:00', $plan, 'https://dev.azure.com/example/Platform/_git/orders', 'feature/migrate-ledger');
            INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others,
                              prompt_version, edited, presented_at)
            VALUES ('dario', $plan, 'confirmed', $excerpt, 'cc-session:s1', '2026-11-04T10:30:00.0000000+01:00',
                    '2026-11-04T09:30:00.0000000+00:00', '[]', 'p1', 0, '2026-11-04T09:31:00.0000000+00:00');
            INSERT INTO step (owner_id, id, plan_id, ordinal, action, description, refs, state)
            VALUES ('dario', $step, $plan, 0, 'create_work_item', 'Open the cleanup item',
                    '[{"text":"the migration PR","resolved":{"kind":"pull_request","organization":"example","project":"Platform","repository":"orders","id":1301,"title":"Migrate the ledger"}},{"text":"Luca Moretti","resolved":null}]',
                    'pending'),
                   ('dario', 'b0000000-0000-4000-8000-000000000062', $plan, 1, 'update_work_item', 'Close the export item',
                    '[{"text":"AB#4512","resolved":{"kind":"work_item","organization":"example","project":"Qualit\u00E0","repository":null,"id":4512,"title":"Split the export job"}}]',
                    'pending'),
                   ('dario', 'b0000000-0000-4000-8000-000000000063', $plan, 2, 'review_pull_request', 'Review the ADR',
                    '[{"text":"PR 7001","resolved":{"kind":"pull_request","organization":"example","project":"Architecture Board","repository":"platform docs","id":7001,"title":"Anna\u0027s ADR streams"}}]',
                    'pending'),
                   ('dario', 'b0000000-0000-4000-8000-000000000064', $plan, 3, 'remind', 'Tell Luca', '[]', 'pending');
            """;
        command.Parameters.AddWithValue("$excerpt", ExcerptV6);
        command.Parameters.AddWithValue("$plan", PlanV6);
        command.Parameters.AddWithValue("$step", StepV6);
        command.ExecuteNonQuery();
    }

    // Version 5 as its binary wrote it: one analysed excerpt with its analysis.
    private static void CreateVersion5WithOneAnalysis(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Script("0001_initial.sql") + Script("0002_sources.sql") + Script("0003_baseline_possible_duplicates.sql")
            + Script("0004_resolved_references.sql") + Script("0005_analyses.sql") + """

            PRAGMA user_version = 5;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id,
                                 origin_remote, origin_branch)
            VALUES ('dario', $excerpt, 'pasted:mno', 'pasted_text', '2026-11-04T10:30:00.0000000+01:00',
                    'Text pasted by the user', 'Luca reruns the load test.', 'mno', 'analysed', NULL,
                    '2026-11-04T09:30:00.0000000+00:00', NULL, NULL, NULL);
            INSERT INTO analysis (owner_id, excerpt_id, at, prompt_version, model, result, dropped)
            VALUES ('dario', $excerpt, '2026-11-04T09:30:00.0000000+00:00', 'p1', 'gpt-5.4-2026-03-05',
                    '{"steps":[],"suggestions":[],"commitments_by_others":[]}', '[]');
            """;
        command.Parameters.AddWithValue("$excerpt", ExcerptV5);
        command.ExecuteNonQuery();
    }

    // Version 4 as its binary wrote it: one analysed excerpt with its origin and no candidate.
    private static void CreateVersion4WithOneExcerpt(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Script("0001_initial.sql") + Script("0002_sources.sql") + Script("0003_baseline_possible_duplicates.sql")
            + Script("0004_resolved_references.sql") + """

            PRAGMA user_version = 4;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id,
                                 origin_remote, origin_branch)
            VALUES ('dario', $excerpt, 'cc-session:s1', 'claude_session', '2026-11-04T10:30:00.0000000+01:00',
                    'Claude Code session s1', 'USER: Luca reruns the load test.', 'jkl', 'analysed', NULL,
                    '2026-11-04T09:30:00.0000000+00:00', NULL, 'https://dev.azure.com/contoso/Arch/_git/loom', 'feature/migrate-ledger');
            """;
        command.Parameters.AddWithValue("$excerpt", ExcerptV4);
        command.ExecuteNonQuery();
    }

    // Version 3 as its binary wrote it: a confirmed plan of two steps, the first with two references.
    private static void CreateVersion3WithOneStep(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Script("0001_initial.sql") + Script("0002_sources.sql") + Script("0003_baseline_possible_duplicates.sql") + """

            PRAGMA user_version = 3;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id)
            VALUES ('dario', 'e0000000-0000-4000-8000-000000000003', 'cc-session:s1', 'claude_session', '2026-11-04T10:30:00.0000000+01:00',
                    'Claude Code session s1', 'USER: After PR 1301 open a work item for the table cleanup.', 'ghi', 'analysed', NULL,
                    '2026-11-04T09:30:00.0000000+00:00', $plan);
            INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others,
                              prompt_version, edited, presented_at)
            VALUES ('dario', $plan, 'confirmed', 'e0000000-0000-4000-8000-000000000003', 'cc-session:s1', '2026-11-04T10:30:00.0000000+01:00',
                    '2026-11-04T09:30:00.0000000+00:00', '[]', 'p1', 0, '2026-11-04T09:31:00.0000000+00:00');
            INSERT INTO step (owner_id, id, plan_id, ordinal, action, description, refs, state)
            VALUES ('dario', 'b0000000-0000-4000-8000-000000000003', $plan, 0, 'create_work_item', 'Open a work item for the table cleanup',
                    '["PR 1301","Luca Moretti"]', 'pending'),
                   ('dario', 'b0000000-0000-4000-8000-000000000004', $plan, 1, 'remind', 'Tell Luca', '[]', 'pending');
            INSERT INTO proposed_step (owner_id, step_id, plan_id, source_key, action, trigger_kind, due_date, refs, description)
            VALUES ('dario', 'b0000000-0000-4000-8000-000000000003', $plan, 'cc-session:s1', 'create_work_item', 'pr_completed', NULL,
                    '["PR 1301","Luca Moretti"]', 'Open a work item for the table cleanup');
            """;
        command.Parameters.AddWithValue("$plan", PlanV2);
        command.ExecuteNonQuery();
    }

    // Version 2 as its binary wrote it: a candidate whose second step the user removed before confirming, so
    // that only its first step is left in the step table.
    private static void CreateVersion2WithTwoProposedSteps(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Script("0001_initial.sql") + Script("0002_sources.sql") + """

            PRAGMA user_version = 2;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id)
            VALUES ('dario', 'e0000000-0000-4000-8000-000000000002', 'cc-session:s1', 'claude_session', '2026-11-04T10:30:00.0000000+01:00',
                    'Claude Code session s1', 'USER: After PR 1301 open a work item for the table cleanup.', 'def', 'analysed', NULL,
                    '2026-11-04T09:30:00.0000000+00:00', $plan);
            INSERT INTO plan (owner_id, id, status, excerpt_id, source_key, source_timestamp, created_at, commitments_by_others,
                              prompt_version, edited, presented_at)
            VALUES ('dario', $plan, 'confirmed', 'e0000000-0000-4000-8000-000000000002', 'cc-session:s1', '2026-11-04T10:30:00.0000000+01:00',
                    '2026-11-04T09:30:00.0000000+00:00', '[]', 'p1', 1, '2026-11-04T09:31:00.0000000+00:00');
            INSERT INTO step (owner_id, id, plan_id, ordinal, action, description, refs, state)
            VALUES ('dario', 'b0000000-0000-4000-8000-000000000001', $plan, 0, 'create_work_item', 'Open a work item for the table cleanup',
                    '["PR 1301"]', 'pending');
            INSERT INTO proposed_step (owner_id, step_id, plan_id, source_key, action, trigger_kind, due_date, refs)
            VALUES ('dario', 'b0000000-0000-4000-8000-000000000001', $plan, 'cc-session:s1', 'create_work_item', 'pr_completed', NULL, '["PR 1301"]'),
                   ('dario', 'b0000000-0000-4000-8000-000000000002', $plan, 'cc-session:s1', 'write_document', 'manual', NULL, '[]');
            """;
        command.Parameters.AddWithValue("$plan", PlanV2);
        command.ExecuteNonQuery();
    }

    private static string Script(string name)
    {
        using var stream = typeof(SqliteStore).Assembly.GetManifestResourceStream("Loom.Store.Sqlite.Migrations." + name)
            ?? throw new InvalidOperationException($"The migration script {name} is not embedded.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd() + "\n";
    }

    // Version 1 exactly as its binary wrote it: its own migration script.
    private static void CreateVersion1WithOneExcerpt(string path, string excerptId)
    {
        var assembly = typeof(SqliteStore).Assembly;
        using var stream = assembly.GetManifestResourceStream("Loom.Store.Sqlite.Migrations.0001_initial.sql")
            ?? throw new InvalidOperationException("The version 1 migration script is not embedded.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var script = reader.ReadToEnd();

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = script + """

            PRAGMA user_version = 1;
            INSERT INTO excerpt (owner_id, id, source_key, kind, timestamp, context, text, content_hash, status, detail, added_at, candidate_id)
            VALUES ('dario', $id, 'pasted:abc', 'pasted_text', '2026-11-04T10:30:00.0000000+01:00', 'Text pasted by the user',
                    'I will write the ADR.', 'abc', 'pending', NULL, '2026-11-04T09:30:00.0000000+00:00', NULL);
            """;
        command.Parameters.AddWithValue("$id", excerptId);
        command.ExecuteNonQuery();
    }

    private static long UserVersion(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return (long)command.ExecuteScalar()!;
    }

    private static void Run(string path, string sql, string? value)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$value", (object?)value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static string? Scalar(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() as string;
    }
}
