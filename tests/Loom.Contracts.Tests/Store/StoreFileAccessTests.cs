using System.Runtime.Versioning;
using Loom.Core;
using Loom.Core.Images;
using Loom.Store.Sqlite;
using Loom.Testing;
using Microsoft.Data.Sqlite;

namespace Loom.Contracts.Tests.Store;

/// <summary>
/// On Unix every file the store keeps is the user's alone, whatever the umask: the database, the files of its log, its copies
/// and the images. One that an earlier loom left open to others is closed when the store opens.
/// </summary>
public sealed class StoreFileAccessTests : IDisposable
{
    private const UnixFileMode Others =
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private const UnixFileMode OpenFile = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private readonly TempFolder _folder = new();

    private string DbPath => _folder.File("loom.db");

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void The_database_its_log_its_daily_copy_and_its_images_are_closed_to_other_users_on_Linux()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes do not exist on Windows; the gate runs this on Linux.");
            return;
        }

        var store = SqliteStore.Open(DbPath);
        using var owner = store.ForOwner(new OwnerId("dario"));
        using var tx = owner.Begin();
        tx.Commit();
        owner.ImageFiles.Write(ImageId.New(), ImageMediaType.Png, [1, 2, 3]);
        store.CopyDaily(new DateOnly(2026, 11, 4));

        AssertClosed(DbPath);
        foreach (var log in Directory.GetFiles(_folder.Path, "loom.db-*"))
        {
            AssertClosed(log);
        }

        AssertClosed(_folder.File("images"));
        AssertClosed(_folder.File("daily-copies"));
        AssertClosed(Assert.Single(Directory.GetFiles(_folder.File("daily-copies"))));
    }

    [Fact]
    public void A_store_left_open_to_others_is_closed_when_it_opens_and_so_is_the_copy_taken_before_a_migration_on_Linux()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes do not exist on Windows; the gate runs this on Linux.");
            return;
        }

        CreateVersion1(DbPath);
        Directory.CreateDirectory(_folder.File("images"));
        File.SetUnixFileMode(_folder.File("images"), OpenFile | UnixFileMode.UserExecute | UnixFileMode.OtherExecute);
        File.SetUnixFileMode(DbPath, OpenFile);

        SqliteStore.Open(DbPath);

        AssertClosed(DbPath);
        AssertClosed(_folder.File("images"));
        AssertClosed(DbPath + ".v1.bak");
    }

    // The oldest version, as its own script makes it: every migration after it runs once, in order, whatever it changes.
    private static void CreateVersion1(string path)
    {
        using var script = new StreamReader(
            typeof(SqliteStore).Assembly.GetManifestResourceStream("Loom.Store.Sqlite.Migrations.0001_initial.sql")!);
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = script.ReadToEnd() + "\nPRAGMA user_version = 1;";
        command.ExecuteNonQuery();
    }

    [UnsupportedOSPlatform("windows")]
    private static void AssertClosed(string path) => Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(path) & Others);
}
