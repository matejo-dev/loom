using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.Noise;
using Loom.Core.Storage;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Data.Sqlite;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// The suggestions on the real SQLite engine (schema version 24): <c>suggestion</c> gains its
/// type, its state, when it was answered and the plan made of it; <c>suggestion_type_shown</c> keeps each time the user showed a
/// hidden type again. One owner's only; a restart is opening the same file again. The noise log gives the
/// subjects of every event of a kind, which tells a suggestion already shown.
/// </summary>
public sealed class SuggestionStoreTests : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly OwnerId Anna = new("anna");
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    public void Dispose() => _folder.Dispose();

    private static Excerpt AnExcerpt(SourceKind kind = SourceKind.PastedText) => new(
        ExcerptId.New(), new SourceKey("pasted:" + Guid.NewGuid().ToString("N")), kind, T0, "Text pasted by the user", "A dashboard would help.",
        Guid.NewGuid().ToString("N"), ExcerptStatus.Analysed, null, T0, null);

    private void Write(OwnerId owner, Action<IStoreTransaction> write)
    {
        using var store = SqliteStore.Open(DbPath).ForOwner(owner);
        using var tx = store.Begin();
        write(tx);
        tx.Commit();
    }

    private T Read<T>(OwnerId owner, Func<IStoreTransaction, T> read)
    {
        using var store = SqliteStore.Open(DbPath).ForOwner(owner);
        using var tx = store.Begin();
        return read(tx);
    }

    [Fact]
    public void A_suggestion_reads_back_with_its_type_and_state_after_a_restart_and_an_update_replaces_its_state_answer_and_plan()
    {
        var excerpt = AnExcerpt(SourceKind.PrReview);
        var open = new Suggestion(SuggestionId.New(), excerpt.Id, "pr_review:note", "A retention dashboard", T0);
        var other = new Suggestion(SuggestionId.New(), excerpt.Id, "pr_review:note", "An index on the ledger", T0);
        Write(Dario, tx =>
        {
            tx.Excerpts.Insert(excerpt);
            tx.Suggestions.Insert(open);
            tx.Suggestions.Insert(other);
        });

        Assert.Equal(open, Read(Dario, tx => tx.Suggestions.Get(open.Id)));
        Assert.Equal([open, other], Read(Dario, tx => tx.Suggestions.List()));

        var acted = open with { State = SuggestionState.Acted, AnsweredAt = T0.AddMinutes(5), Plan = PlanId.New() };
        var ignored = other with { State = SuggestionState.Ignored, AnsweredAt = T0.AddMinutes(6) };
        Write(Dario, tx =>
        {
            tx.Suggestions.Update(acted);
            tx.Suggestions.Update(ignored);
        });

        Assert.Equal([acted, ignored], Read(Dario, tx => tx.Suggestions.List()));
        Assert.Equal([acted, ignored], Read(Dario, tx => tx.Suggestions.From(excerpt.Source)));
        Assert.Null(Read(Dario, tx => tx.Suggestions.Get(SuggestionId.New())));
    }

    [Fact]
    public void The_last_time_each_type_was_shown_again_reads_back_after_a_restart()
    {
        Write(Dario, tx =>
        {
            tx.Suggestions.TypeShown("pasted_text:note", T0);
            tx.Suggestions.TypeShown("pr_review:note", T0.AddMinutes(1));
            tx.Suggestions.TypeShown("pasted_text:note", T0.AddHours(2));
        });

        var shown = Read(Dario, tx => tx.Suggestions.TypesShown());

        Assert.Equal(2, shown.Count);
        Assert.Equal(T0.AddHours(2), shown["pasted_text:note"]);
        Assert.Equal(T0.AddMinutes(1), shown["pr_review:note"]);
    }

    [Fact]
    public void Another_owner_reads_none_of_the_users_suggestions_nor_types_shown_and_cannot_change_them()
    {
        var excerpt = AnExcerpt();
        var mine = new Suggestion(SuggestionId.New(), excerpt.Id, "pasted_text:note", "A retention dashboard", T0);
        Write(Dario, tx =>
        {
            tx.Excerpts.Insert(excerpt);
            tx.Suggestions.Insert(mine);
            tx.Suggestions.TypeShown("pasted_text:note", T0);
            tx.Noise.Append(new NoiseEvent(T0, NoiseEventKind.SuggestionShown, mine.Id.ToString()));
        });

        Write(Anna, tx =>
        {
            Assert.Null(tx.Suggestions.Get(mine.Id));
            Assert.Empty(tx.Suggestions.List());
            Assert.Empty(tx.Suggestions.TypesShown());
            Assert.Empty(tx.Noise.Subjects(NoiseEventKind.SuggestionShown));
            tx.Suggestions.Update(mine with { State = SuggestionState.Ignored, AnsweredAt = T0.AddMinutes(1) });
        });

        Assert.Equal(mine, Read(Dario, tx => tx.Suggestions.Get(mine.Id)));
    }

    [Fact]
    public void The_noise_log_gives_the_subject_of_every_event_of_a_kind_whenever_it_was_logged()
    {
        Write(Dario, tx =>
        {
            tx.Noise.Append(new NoiseEvent(T0.AddDays(-90), NoiseEventKind.SuggestionShown, "s1"));
            tx.Noise.Append(new NoiseEvent(T0, NoiseEventKind.SuggestionShown, "s2"));
            tx.Noise.Append(new NoiseEvent(T0, NoiseEventKind.SuggestionIgnored, "s3"));
        });

        Assert.Equal(["s1", "s2"], Read(Dario, tx => tx.Noise.Subjects(NoiseEventKind.SuggestionShown)).Order(StringComparer.Ordinal));
        Assert.Equal(["s3"], Read(Dario, tx => tx.Noise.Subjects(NoiseEventKind.SuggestionIgnored)));
        Assert.Empty(Read(Dario, tx => tx.Noise.Subjects(NoiseEventKind.SuggestionActed)));
    }

    [Fact]
    public void The_suggestion_tables_carry_the_owner_and_the_store_is_at_schema_version_24()
    {
        SqliteStore.Open(DbPath);

        Assert.True(SqliteStore.CurrentVersion >= 24, "the suggestions' type and state need a schema version after 23");
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        connection.Open();
        Assert.Contains("owner_id", Columns(connection, "suggestion"));
        Assert.Superset(new HashSet<string>(["type", "state", "answered_at", "plan_id"], StringComparer.Ordinal), Columns(connection, "suggestion"));
        Assert.Contains("owner_id", Columns(connection, "suggestion_type_shown"));
    }

    private static HashSet<string> Columns(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT name FROM pragma_table_info('{table}')";
        var columns = new HashSet<string>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }
}
