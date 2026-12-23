using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Data.Sqlite;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// The daily copy of the database: one checked file per day in <c>daily-copies</c> beside it, the last 7 kept. A damaged
/// database never replaces a good copy, and the message about it names the newest copy there is.
/// </summary>
public sealed class DailyCopyTests : IDisposable
{
    private static readonly OwnerId Dario = new("dario");
    private static readonly DateOnly Day = new(2026, 11, 4);
    private static readonly DateTimeOffset T0 = new(2026, 11, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    private string Copies => _folder.File("daily-copies");

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void A_copy_holds_what_was_committed_while_the_store_is_in_use_and_opens_as_a_store()
    {
        var store = SqliteStore.Open(DbPath);
        using var inUse = store.ForOwner(Dario);
        var excerpt = Insert(inUse, "I will write the ADR.");

        var path = store.CopyDaily(Day);

        Assert.Equal(Path.Combine(Copies, "loom-2026-11-04.db"), path);
        Assert.Equal(["loom-2026-11-04.db"], Names());
        var restored = _folder.File("restored.db");
        File.Copy(path!, restored);
        using var owner = SqliteStore.Open(restored).ForOwner(Dario);
        using var tx = owner.Begin();
        Assert.Equal(excerpt, tx.Excerpts.Get(excerpt.Id));
    }

    // At start several connections open the database at once and one of them can hold it for a moment.
    [Fact]
    public async Task A_database_locked_for_a_moment_is_waited_for()
    {
        var store = SqliteStore.Open(DbPath);
        var holder = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        holder.Open();
        using (var command = holder.CreateCommand())
        {
            command.CommandText = "PRAGMA locking_mode = EXCLUSIVE; BEGIN EXCLUSIVE; CREATE TABLE held (id INTEGER); ROLLBACK;";
            command.ExecuteNonQuery();
        }

        var copy = Task.Run(() => store.CopyDaily(Day), TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, TestContext.Current.CancellationToken);
        Assert.False(copy.IsCompleted, "the copy did not find the database locked");
        await holder.DisposeAsync();

        Assert.NotNull(await copy);
    }

    [Fact]
    public void A_day_that_has_its_copy_is_not_copied_again()
    {
        var store = SqliteStore.Open(DbPath);
        var first = store.CopyDaily(Day);
        var bytes = File.ReadAllBytes(first!);
        using (var owner = store.ForOwner(Dario))
        {
            Insert(owner, "Written after the copy.");
        }

        Assert.Null(store.CopyDaily(Day));
        Assert.Equal(bytes, File.ReadAllBytes(first!));
    }

    [Fact]
    public void The_last_7_copies_are_kept_and_files_of_other_names_are_left()
    {
        var store = SqliteStore.Open(DbPath);
        Directory.CreateDirectory(Copies);
        string[] others = ["loom-2026-13-40.db", "loom-before-update.db", "notes.txt"];
        foreach (var name in others)
        {
            File.WriteAllBytes(Path.Combine(Copies, name), [1, 2, 3]);
        }

        for (var day = 0; day < 9; day++)
        {
            Assert.NotNull(store.CopyDaily(Day.AddDays(day)));
        }

        Assert.Equal(
            Enumerable.Range(6, 7).Select(d => $"loom-2026-11-{d:00}.db").Concat(others).Order(StringComparer.Ordinal),
            Names());
    }

    // The database is damaged under a running daemon: the copy fails its check, nothing of it stays, and the good copies,
    // the oldest one included, are all still there.
    [Fact]
    public void A_damaged_database_makes_no_copy_and_deletes_none()
    {
        var store = SqliteStore.Open(DbPath);
        for (var day = 0; day < 7; day++)
        {
            store.CopyDaily(Day.AddDays(day));
        }

        var before = Names();
        Damage(DbPath);

        var ex = Assert.Throws<StoreOpenException>(() => store.CopyDaily(Day.AddDays(7)));

        Assert.Equal(StoreOpenFailure.Corrupt, ex.Failure);
        Assert.Equal(before, Names());
    }

    // A copy cut short by a crash leaves its temporary file: the next copy is made all the same and takes it away.
    [Fact]
    public void A_copy_left_half_written_does_not_stop_the_next_one_and_goes()
    {
        var store = SqliteStore.Open(DbPath);
        Directory.CreateDirectory(Copies);
        File.WriteAllBytes(Path.Combine(Copies, "loom-2026-11-04.db.tmp"), [1, 2, 3]);

        Assert.NotNull(store.CopyDaily(Day));

        Assert.Equal(["loom-2026-11-04.db"], Names());
    }

    [Fact]
    public void The_message_about_a_damaged_database_names_the_newest_copy_whichever_kind_it_is()
    {
        var store = SqliteStore.Open(DbPath);
        var older = store.CopyDaily(Day)!;
        var newest = store.CopyDaily(Day.AddDays(1))!;
        var migration = DbPath + ".v28.bak";
        File.Copy(newest, migration);
        Damage(DbPath);

        File.SetLastWriteTimeUtc(older, T0.UtcDateTime);
        File.SetLastWriteTimeUtc(newest, T0.UtcDateTime.AddDays(1));
        File.SetLastWriteTimeUtc(migration, T0.UtcDateTime);
        Assert.Contains(newest, Refused().Message, StringComparison.Ordinal);
        Assert.Contains("-wal", Refused().Message, StringComparison.Ordinal);

        File.SetLastWriteTimeUtc(migration, T0.UtcDateTime.AddDays(2));
        Assert.Contains(migration, Refused().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_message_about_a_damaged_database_with_no_copy_names_none()
    {
        SqliteStore.Open(DbPath);
        Damage(DbPath);

        var message = Refused().Message;

        Assert.DoesNotContain("daily-copies", message, StringComparison.Ordinal);
        Assert.DoesNotContain(".bak", message, StringComparison.Ordinal);
        Assert.Contains("move the file away", message, StringComparison.Ordinal);
    }

    private StoreOpenException Refused()
    {
        var ex = Assert.Throws<StoreOpenException>(() => SqliteStore.Open(DbPath));
        Assert.Equal(StoreOpenFailure.Corrupt, ex.Failure);
        return ex;
    }

    private string[] Names() =>
        [.. Directory.EnumerateFiles(Copies).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    private static Excerpt Insert(Loom.Core.Storage.IOwnerStore owner, string text)
    {
        var excerpt = new Excerpt(
            ExcerptId.New(), new SourceKey("pasted:" + text), SourceKind.PastedText, T0, "Text pasted by the user", text, text,
            ExcerptStatus.Pending, null, T0, null);
        using var tx = owner.Begin();
        tx.Excerpts.Insert(excerpt);
        tx.Commit();
        return excerpt;
    }

    // Every page after the first is overwritten, so that the file still opens as a database and fails its check. The log is
    // emptied into the file before, or it would hide the damage.
    private static void Damage(string path)
    {
        long page;
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA page_size";
            page = (long)command.ExecuteScalar()!;
        }

        using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        file.Position = page;
        var garbage = new byte[file.Length - page];
        Array.Fill(garbage, (byte)0xA5);
        file.Write(garbage);
    }
}
