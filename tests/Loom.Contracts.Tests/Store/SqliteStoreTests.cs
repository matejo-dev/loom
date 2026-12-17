using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Images;
using Loom.Core.Intake;
using Loom.Core.Noise;
using Loom.Core.Plans;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Data.Sqlite;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// The store's contract on the real SQLite engine. A restart is opening the same file again.
/// </summary>
public sealed class SqliteStoreTests : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly OwnerId Anna = new("anna");
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void A_new_file_is_created_at_the_current_schema_version()
    {
        SqliteStore.Open(DbPath);

        Assert.Equal(SqliteStore.CurrentVersion, UserVersion(DbPath));
    }

    [Fact]
    public void A_file_written_by_a_newer_loom_is_refused_and_left_untouched()
    {
        CreateEmptyDatabase(DbPath, SqliteStore.CurrentVersion + 1);
        var before = File.ReadAllBytes(DbPath);

        var ex = Assert.Throws<StoreOpenException>(() => SqliteStore.Open(DbPath));

        Assert.Equal(StoreOpenFailure.NewerVersion, ex.Failure);
        Assert.Equal(before, File.ReadAllBytes(DbPath));
    }

    [Fact]
    public void A_file_that_is_not_a_database_is_refused_and_left_untouched()
    {
        File.WriteAllBytes(DbPath, [.. Enumerable.Range(0, 4096).Select(i => (byte)(i * 7))]);
        var before = File.ReadAllBytes(DbPath);

        var ex = Assert.Throws<StoreOpenException>(() => SqliteStore.Open(DbPath));

        Assert.Equal(StoreOpenFailure.Corrupt, ex.Failure);
        Assert.Equal(before, File.ReadAllBytes(DbPath));
    }

    private static readonly string[] FtsShadowSuffixes = ["_data", "_idx", "_docsize", "_config"];

    [Fact]
    public void Every_table_carries_the_owner()
    {
        SqliteStore.Open(DbPath);

        using var connection = Connect(DbPath);
        var tables = Query(connection, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'");
        Assert.NotEmpty(tables);

        // An FTS5 index keeps its entries in shadow tables SQLite creates and owns (<index>_data, _idx, _docsize,
        // _config), which cannot be given a column. The index itself carries the owner and is checked below like any
        // table; only its shadow tables are left out.
        var ftsIndexes = Query(connection, "SELECT name FROM sqlite_master WHERE type = 'table' AND sql LIKE 'CREATE VIRTUAL TABLE % USING fts5(%'");
        Assert.Contains("meeting_passage_fts", ftsIndexes);
        var shadows = ftsIndexes
            .SelectMany(index => FtsShadowSuffixes.Select(suffix => index + suffix))
            .ToHashSet(StringComparer.Ordinal);

        // A vocabulary table over an FTS5 index (fts5vocab) holds no row of its own: it reads the
        // index, which carries the owner, and is read only joined to the owner's passages. Its columns are fixed by SQLite
        // (term, doc, col, offset), so it is left out too, provided it is over one of the indexes checked here.
        var vocabularies = Query(connection, "SELECT sql FROM sqlite_master WHERE type = 'table' AND sql LIKE 'CREATE VIRTUAL TABLE % USING fts5vocab(%'");
        foreach (var sql in vocabularies)
        {
            var arguments = sql[(sql.IndexOf('(', StringComparison.Ordinal) + 1)..sql.LastIndexOf(')')]
                .Split(',')
                .Select(a => a.Trim().Trim('\'', '"', '`', '[', ']'));
            Assert.True(arguments.Any(ftsIndexes.Contains), $"the vocabulary table {sql} is over no FTS5 index that carries the owner");
        }

        var vocabularyNames = Query(connection, "SELECT name FROM sqlite_master WHERE type = 'table' AND sql LIKE 'CREATE VIRTUAL TABLE % USING fts5vocab(%'")
            .ToHashSet(StringComparer.Ordinal);
        foreach (var table in tables.Where(table => !shadows.Contains(table) && !vocabularyNames.Contains(table)))
        {
            var columns = Query(connection, $"SELECT name FROM pragma_table_info('{table}')");
            Assert.True(columns.Contains("owner_id"), $"table {table} has no owner_id column");
        }
    }

    [Fact]
    public void One_owner_reads_none_of_another_owners_records()
    {
        var store = SqliteStore.Open(DbPath);
        var excerpt = AnExcerpt();
        var plan = APlan(excerpt);
        using (var dario = store.ForOwner(Dario))
        using (var tx = dario.Begin())
        {
            tx.Excerpts.Insert(excerpt);
            tx.Plans.Insert(plan, Proposed(plan));
            tx.Suggestions.Insert(new Suggestion(SuggestionId.New(), excerpt.Id, "pasted_text:note", "A dashboard", T0));
            tx.Noise.Append(new NoiseEvent(T0, NoiseEventKind.CandidatePresented, plan.Id.ToString()));
            tx.Analyses.Add(new Analysis(excerpt.Id, T0, "prompt-v1", "gpt-5.4", new ExtractionResult([], [], []), []));
            tx.ProviderCalls.Add(new ProviderCallRecord(excerpt.Id, T0, LlmOperation.Extract, FoundryCall(ExtractionStatus.Ok)));
            tx.Commit();
        }

        using var anna = store.ForOwner(Anna);
        using var read = anna.Begin();
        Assert.Null(read.Plans.Get(plan.Id));
        Assert.Empty(read.Plans.List(PlanStatus.Candidate));
        Assert.Empty(read.Plans.History(plan.Id));
        Assert.Empty(read.Plans.EventsSince(T0.AddDays(-1)));
        Assert.Null(read.Excerpts.Get(excerpt.Id));
        Assert.Null(read.Excerpts.Find(excerpt.Source, excerpt.ContentHash));
        Assert.Empty(read.Excerpts.List(ExcerptStatus.Analysed));
        Assert.Empty(read.Suggestions.List());
        Assert.Empty(read.Noise.Since(T0.AddDays(-1)));
        Assert.Empty(read.Analyses.Of(excerpt.Id));
        Assert.Empty(read.ProviderCalls.Of(excerpt.Id));
        Assert.Empty(read.ProviderCalls.TotalsSince(T0.AddDays(-1)));
    }

    [Fact]
    public void Provider_calls_read_back_equal_and_in_the_order_written_after_a_restart()
    {
        var excerpt = AnExcerpt();
        ProviderCallRecord[] calls =
        [
            new(excerpt.Id, T0, LlmOperation.Extract,
                new ProviderCall("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Truncated, "claude-haiku-5-5", 6, 687, 1452, 876, 0.031348499999999994)),
            new(excerpt.Id, T0.AddMinutes(1), LlmOperation.Extract, new ProviderCall("Foundry", ProviderBilling.PerToken, ExtractionStatus.Unavailable, null, null, null, null, null, null)),
            new(excerpt.Id, T0.AddMinutes(2), LlmOperation.Extract, FoundryCall(ExtractionStatus.Ok)),
        ];
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Excerpts.Insert(excerpt);
            foreach (var call in calls)
            {
                tx.ProviderCalls.Add(call);
            }

            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal(calls, read.ProviderCalls.Of(excerpt.Id));
    }

    [Fact]
    public void Two_owners_can_hold_the_same_content_from_the_same_source()
    {
        var store = SqliteStore.Open(DbPath);
        var forDario = AnExcerpt();
        var forAnna = forDario with { Id = ExcerptId.New() };

        Insert(store, Dario, forDario);
        Insert(store, Anna, forAnna);

        using var anna = store.ForOwner(Anna);
        using var read = anna.Begin();
        Assert.Equal(forAnna.Id, read.Excerpts.Find(forAnna.Source, forAnna.ContentHash)?.Id);
    }

    [Fact]
    public void A_plan_with_every_kind_of_trigger_reads_back_equal_after_a_restart()
    {
        var excerpt = AnExcerpt();
        var first = StepId.New();
        var plan = APlan(excerpt) with
        {
            Steps =
            [
                new Step(first, StepAction.CreateWorkItem, "Open the item", [Resolved.Pr(1234, "Split the export"), new StepReference("Luca Moretti")], [], StepState.Pending),
                new Step(StepId.New(), StepAction.PrepareMeeting, "Prepare the review", [], [new AfterStepTrigger(first), new TimeTrigger(T0.AddDays(2))], StepState.Pending),
                new Step(StepId.New(), StepAction.Remind, "Review the streams", [], [new UserAssertedTrigger("the ADR PR is merged"), new UserAssertedTrigger("Anna is back")], StepState.Pending),
            ],
            CommitmentsByOthers = [new CommitmentByOther("Luca Moretti", "rerun the load test")],
            Edited = true,
            PresentedAt = T0.AddMinutes(5),
        };
        var store = SqliteStore.Open(DbPath);
        using (var owner = store.ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Excerpts.Insert(excerpt);
            tx.Plans.Insert(plan, Proposed(plan));
            tx.Commit();
        }

        var reopened = SqliteStore.Open(DbPath);

        using var again = reopened.ForOwner(Dario);
        using var read = again.Begin();
        var back = Assert.IsType<Plan>(read.Plans.Get(plan.Id));
        Assert.Equal(plan with { Steps = [], CommitmentsByOthers = [] }, back with { Steps = [], CommitmentsByOthers = [] });
        Assert.Equal(plan.Steps.Count, back.Steps.Count);
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            Assert.Equal(plan.Steps[i] with { References = [], Triggers = [] }, back.Steps[i] with { References = [], Triggers = [] });
            Assert.Equal(plan.Steps[i].References, back.Steps[i].References);
            Assert.Equal(plan.Steps[i].Triggers, back.Steps[i].Triggers);
        }

        Assert.Equal(plan.CommitmentsByOthers, back.CommitmentsByOthers);
    }

    [Fact]
    public void A_resolution_is_stored_as_its_tracker_kind_locator_display_form_and_title_and_reads_back_equal()
    {
        var excerpt = AnExcerpt();
        var step = new Step(
            StepId.New(), StepAction.UpdateWorkItem, "Close the export item",
            [Resolved.WorkItem(4512, "Split the export job", "AB#4512"), new StepReference("Luca Moretti")], [], StepState.Pending);
        var plan = APlan(excerpt) with { Steps = [step] };
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Excerpts.Insert(excerpt);
            tx.Plans.Insert(plan, Proposed(plan));
            tx.Commit();
        }

        // The column's shape, read as JSON values whatever the encoder escapes: the version 7 migration writes the same.
        using (var connection = Connect(DbPath))
        {
            Assert.Equal(
                ["text=AB#4512", "resolved="],
                Query(connection, $"SELECT key || '=' || (CASE type WHEN 'object' THEN '' ELSE value END) FROM json_each((SELECT refs FROM step WHERE id = '{step.Id}'), '$[0]')"));
            Assert.Equal(
                ["tracker=ado:example", "kind=work_item", """locator={"project":"Platform","id":4512}""", "display=work item 4512", "title=Split the export job"],
                Query(connection, $"SELECT key || '=' || value FROM json_each((SELECT refs FROM step WHERE id = '{step.Id}'), '$[0].resolved')"));
            Assert.Equal(
                ["""{"text":"Luca Moretti","resolved":null}"""],
                Query(connection, $"SELECT json_extract(refs, '$[1]') FROM step WHERE id = '{step.Id}'"));
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal(step.References, Assert.Single(read.Plans.Get(plan.Id)!.Steps).References);
    }

    [Fact]
    public void An_excerpt_its_status_and_the_noise_log_read_back_after_a_restart()
    {
        var excerpt = AnExcerpt() with { Status = ExcerptStatus.NotAnalysed, Detail = "malformed: cut off" };
        var store = SqliteStore.Open(DbPath);
        using (var owner = store.ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Excerpts.Insert(excerpt);
            tx.Noise.Append(new NoiseEvent(T0, NoiseEventKind.CandidatePresented, "p1"));
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal(excerpt, read.Excerpts.Get(excerpt.Id));
        Assert.Equal([excerpt], read.Excerpts.List(ExcerptStatus.NotAnalysed));
        Assert.Equal([new NoiseEvent(T0, NoiseEventKind.CandidatePresented, "p1")], read.Noise.Since(T0));
    }

    [Theory]
    [InlineData("feature/migrate-ledger")]
    [InlineData(null)]
    public void An_excerpts_origin_reads_back_after_a_restart_and_an_update_keeps_it(string? branch)
    {
        var excerpt = AnExcerpt() with
        {
            Status = ExcerptStatus.NotAnalysed,
            Origin = new GitOrigin("https://dev.azure.com/example/Platform/_git/orders", branch),
        };
        using (var owner = SqliteStore.Open(DbPath).ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Excerpts.Insert(excerpt);
            tx.Excerpts.Update(excerpt with { Status = ExcerptStatus.Analysed });
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal(excerpt with { Status = ExcerptStatus.Analysed }, read.Excerpts.Get(excerpt.Id));
    }

    [Fact]
    public void An_analysis_with_every_kind_of_step_and_its_dropped_steps_reads_back_equal_after_a_restart()
    {
        var excerpt = AnExcerpt();
        var plan = APlan(excerpt);
        var analysis = new Analysis(
            excerpt.Id,
            T0,
            "prompt-v1",
            null,
            new ExtractionResult(
                [
                    new ExtractedStep(ExtractedAction.ReviewPullRequest, ExtractedTrigger.PrCompleted, [], ["PR 1301"], null, "Review the split"),
                    new ExtractedStep(ExtractedAction.Remind, ExtractedTrigger.Time, [], [], new DateOnly(2026, 11, 6), "Check the dashboard"),
                    new ExtractedStep(ExtractedAction.Decide, ExtractedTrigger.Condition, ["once the spike has an outcome"], ["Nico"], null, "Decide the direction"),
                    new ExtractedStep(ExtractedAction.SendMessage, ExtractedTrigger.AfterPreviousStep, [], [], null, "Tell the team"),
                ],
                [new ExtractedSuggestion("A retention dashboard")],
                [new CommitmentByOther("Luca Moretti", "reruns the load test")]),
            [new DroppedStep(
                new ExtractedStep(ExtractedAction.ReviewPullRequest, ExtractedTrigger.PrCompleted, [], ["PR 1301"], null, "Review the split"),
                plan.Id,
                plan.Steps[0].Id)]);
        var store = SqliteStore.Open(DbPath);
        using (var owner = store.ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Excerpts.Insert(excerpt);
            tx.Plans.Insert(plan, Proposed(plan));
            tx.Analyses.Add(analysis);
            tx.Analyses.Add(analysis with { At = T0.AddMinutes(15), Model = "gpt-5.4", Dropped = [] });
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        var back = read.Analyses.Of(excerpt.Id);
        Assert.Equal(2, back.Count);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(analysis), System.Text.Json.JsonSerializer.Serialize(back[0]));
        Assert.Equal("gpt-5.4", back[1].Model);
        Assert.Empty(back[1].Dropped);
    }

    [Fact]
    public void Nothing_is_written_without_commit()
    {
        var store = SqliteStore.Open(DbPath);
        var excerpt = AnExcerpt();
        var plan = APlan(excerpt);
        using (var owner = store.ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Excerpts.Insert(excerpt);
            tx.Plans.Insert(plan, Proposed(plan));
        }

        using var again = store.ForOwner(Dario);
        using var read = again.Begin();
        Assert.Null(read.Excerpts.Get(excerpt.Id));
        Assert.Null(read.Plans.Get(plan.Id));
        Assert.Empty(read.Plans.History(plan.Id));
    }

    [Fact]
    public void An_update_replaces_the_plan_and_appends_its_event_to_the_history()
    {
        var store = SqliteStore.Open(DbPath);
        var excerpt = AnExcerpt();
        var plan = APlan(excerpt);
        var confirmed = plan with { Status = PlanStatus.Confirmed, Steps = [plan.Steps[0] with { Description = "changed" }] };
        var confirmation = new PlanEvent(plan.Id, T0.AddHours(1), PlanEventKind.Confirmed, null, null);
        using (var owner = store.ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Excerpts.Insert(excerpt);
            tx.Plans.Insert(plan, Proposed(plan));
            tx.Plans.Update(confirmed, confirmation);
            tx.Commit();
        }

        using var again = store.ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal("changed", read.Plans.Get(plan.Id)?.Steps[0].Description);
        Assert.Empty(read.Plans.List(PlanStatus.Candidate));
        Assert.Equal([plan.Id], read.Plans.List(PlanStatus.Confirmed).Select(p => p.Id));
        Assert.Equal([Proposed(plan), confirmation], read.Plans.History(plan.Id));
        Assert.Equal([confirmation], read.Plans.EventsSince(T0.AddMinutes(30)));
    }

    [Fact]
    public void A_candidate_merged_into_another_reads_back_with_the_plan_it_was_merged_into_which_lists_it()
    {
        var store = SqliteStore.Open(DbPath);
        var (first, second, third) = (AnExcerpt(), AnExcerpt() with { ContentHash = "second" }, AnExcerpt() with { ContentHash = "third" });
        var stays = APlan(first);
        var merged = APlan(second) with { Status = PlanStatus.Rejected, MergedInto = stays.Id };
        var alsoMerged = APlan(third) with { Status = PlanStatus.Rejected, MergedInto = stays.Id };
        using (var owner = store.ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            foreach (var excerpt in new[] { first, second, third })
            {
                tx.Excerpts.Insert(excerpt);
            }

            tx.Plans.Insert(stays, Proposed(stays));
            tx.Plans.Insert(merged with { Status = PlanStatus.Candidate, MergedInto = null }, Proposed(merged));
            tx.Plans.Insert(alsoMerged, Proposed(alsoMerged));
            tx.Plans.Update(merged, new PlanEvent(merged.Id, T0.AddHours(1), PlanEventKind.Rejected, RejectionReason.Merged, null));
            tx.Commit();
        }

        using var again = SqliteStore.Open(DbPath).ForOwner(Dario);
        using var read = again.Begin();
        Assert.Equal(merged, read.Plans.Get(merged.Id));
        Assert.Null(read.Plans.Get(stays.Id)!.MergedInto);
        Assert.Equal([merged.Id, alsoMerged.Id], read.Plans.MergedInto(stays.Id).Select(p => p.Id));
        Assert.Equal(merged, read.Plans.MergedInto(stays.Id)[0]);
        Assert.Empty(read.Plans.MergedInto(merged.Id));
        Assert.Equal(RejectionReason.Merged, read.Plans.History(merged.Id)[^1].Reason);
    }

    private static Excerpt AnExcerpt() => new(
        ExcerptId.New(),
        new SourceKey("pasted:0123456789abcdef"),
        SourceKind.PastedText,
        T0,
        "Text pasted by the user",
        "I will write the ADR.",
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        ExcerptStatus.Analysed,
        null,
        T0,
        null);

    private static Plan APlan(Excerpt excerpt) => new(
        PlanId.New(),
        PlanStatus.Candidate,
        excerpt.Id,
        excerpt.Source,
        excerpt.Timestamp,
        T0,
        [new Step(StepId.New(), StepAction.Remind, "Write the ADR", [], [], StepState.Pending)],
        [],
        "prompt-v1",
        false,
        null);

    private static PlanEvent Proposed(Plan plan) => new(plan.Id, plan.CreatedAt, PlanEventKind.Proposed, null, null);

    private static ProviderCall FoundryCall(ExtractionStatus outcome) =>
        new("Foundry", ProviderBilling.PerToken, outcome, "gpt-5.4-2026-03-05", 300, 600, null, 20, null);

    private static void Insert(SqliteStore store, OwnerId owner, Excerpt excerpt)
    {
        using var session = store.ForOwner(owner);
        using var tx = session.Begin();
        tx.Excerpts.Insert(excerpt);
        tx.Commit();
    }

    // An image's file is written before its plan's transaction, so a process killed between
    // the two leaves a file no row names, which retention, walking the rows, never removes. Opening the store deletes such
    // files of loom's own shapes, whoever's; a file a row names, deleted or not, is left to retention; any other is left.
    [Fact]
    public void Opening_the_store_deletes_the_image_files_no_row_names_and_keeps_those_a_row_names_and_files_of_other_names()
    {
        var store = SqliteStore.Open(DbPath);
        var kept = new StepImage(ImageId.New(), StepId.New(), ImageMediaType.Png, 70, T0);
        var marked = new StepImage(ImageId.New(), StepId.New(), ImageMediaType.Jpeg, 70, T0);
        using (var owner = store.ForOwner(Dario))
        using (var tx = owner.Begin())
        {
            tx.Images.Insert(kept);
            tx.Commit();
        }

        using (var owner = store.ForOwner(Anna))
        using (var tx = owner.Begin())
        {
            tx.Images.Insert(marked);
            Assert.True(tx.Images.MarkDeleted(marked.Id, T0.AddDays(1)));
            tx.Commit();
        }

        var images = store.ImagesFolder;
        Directory.CreateDirectory(images);
        string[] named = [$"{kept.Id}.png", $"{marked.Id}.jpg"];
        string[] orphans = [$"{ImageId.New()}.png", $"{ImageId.New()}.jpg", $"{ImageId.New()}.{Guid.NewGuid():N}.tmp"];
        string[] foreign = ["notes.txt", "holiday.png", $"{ImageId.New()}.gif"];
        foreach (var name in named.Concat(orphans).Concat(foreign))
        {
            File.WriteAllBytes(Path.Combine(images, name), [1, 2, 3]);
        }

        SqliteStore.Open(DbPath);

        Assert.Equal(
            named.Concat(foreign).Order(StringComparer.Ordinal),
            Directory.EnumerateFiles(images).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
    }

    // An orphan that cannot be deleted does not stop the store
    // from opening, so the daemon still starts; it is left for the next open, and the other orphans still go, as the
    // migration copies are left when they cannot be deleted. On Windows a read-only file cannot be deleted; on Linux the
    // attribute does not keep it, and the test then checks only that the store opens and the other orphan went.
    [Fact]
    public void An_orphan_image_that_cannot_be_deleted_does_not_stop_the_store_from_opening_and_the_others_still_go()
    {
        var images = SqliteStore.Open(DbPath).ImagesFolder;
        Directory.CreateDirectory(images);
        var stuck = Path.Combine(images, $"{ImageId.New()}.png");
        var loose = Path.Combine(images, $"{ImageId.New()}.jpg");
        File.WriteAllBytes(stuck, [1, 2, 3]);
        File.WriteAllBytes(loose, [1, 2, 3]);
        File.SetAttributes(stuck, FileAttributes.ReadOnly);
        try
        {
            SqliteStore.Open(DbPath);

            Assert.False(File.Exists(loose));
        }
        finally
        {
            if (File.Exists(stuck))
            {
                File.SetAttributes(stuck, FileAttributes.Normal);
            }
        }
    }

    private static SqliteConnection Connect(string path)
    {
        var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        return connection;
    }

    private static List<string> Query(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private static long UserVersion(string path)
    {
        using var connection = Connect(path);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return (long)command.ExecuteScalar()!;
    }

    private static void CreateEmptyDatabase(string path, int version)
    {
        using var connection = Connect(path);
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA user_version = {version}";
        command.ExecuteNonQuery();
    }
}
