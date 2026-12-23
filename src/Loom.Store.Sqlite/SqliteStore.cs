using System.Globalization;
using System.Text;
using Loom.Core;
using Loom.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Loom.Store.Sqlite;

/// <summary>
/// The store on one SQLite file: WAL, hand-written SQL, numbered migrations applied on
/// <c>PRAGMA user_version</c>, a copy of the file before each migration, <c>owner_id</c> on every table.
/// </summary>
/// <remarks>
/// The store holds no connection itself: each <see cref="ForOwner"/> session opens one and closes it on dispose,
/// without pooling, so that nothing keeps the file open once every session is gone.
/// </remarks>
public sealed class SqliteStore : IStore
{
    /// <summary>The schema version this binary writes.</summary>
    public const int CurrentVersion = 31;

    private const string DailyCopyNameFormat = "'loom-'yyyy-MM-dd'.db'";
    private const int DailyCopiesKept = 7;
    private const string TemporarySuffix = ".tmp";
    private const string ImagesFolderName = "images";

    private SqliteStore(string path)
    {
        Path = path;
    }

    /// <summary>The path of the database file.</summary>
    public string Path { get; }

    /// <summary>
    /// Opens the store at <paramref name="path"/>, creating the file if needed and migrating it forward.
    /// Before each migration the file is copied next to itself; once migrated, the copies of older versions
    /// are deleted.
    /// </summary>
    /// <exception cref="StoreOpenException">
    /// The file was written by a newer loom, or fails <c>PRAGMA quick_check</c>. The file is left untouched.
    /// </exception>
    public static SqliteStore Open(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var version = File.Exists(full) && new FileInfo(full).Length > 0 ? Inspect(full) : 0;
        if (version > CurrentVersion)
        {
            throw new StoreOpenException(
                StoreOpenFailure.NewerVersion,
                $"The database {full} was written by a newer loom (schema version {version}; this loom knows up to {CurrentVersion}). Update loom; the file was not changed.");
        }

        CloseToOthers(full);
        if (version < CurrentVersion)
        {
            Migrate(full, version);
        }

        var store = new SqliteStore(full);
        store.PruneOrphanedImages();
        return store;
    }

    public IOwnerStore ForOwner(OwnerId owner) => new OwnerStore(Connect(Path, SqliteOpenMode.ReadWrite), owner, ImagesFolder);

    /// <summary>
    /// Copies the database to <c>daily-copies/loom-yyyy-MM-dd.db</c> beside it, checks the copy, and only then deletes the
    /// copies older than the newest 7. Returns the copy's path, or null when the day already has one.
    /// </summary>
    /// <exception cref="StoreOpenException">The database is damaged. No copy was made and none was deleted.</exception>
    public string? CopyDaily(DateOnly day)
    {
        var folder = DailyCopiesFolder(Path);
        var path = System.IO.Path.Combine(folder, day.ToString(DailyCopyNameFormat, CultureInfo.InvariantCulture));
        if (File.Exists(path))
        {
            return null;
        }

        OwnerOnly.Folder(folder);
        DeleteInterruptedDailyCopies(folder);
        var temporary = path + TemporarySuffix;
        try
        {
            OwnerOnly.File(temporary);
            using (var source = Connect(Path, SqliteOpenMode.ReadOnly))
            using (var copy = Connect(temporary, SqliteOpenMode.ReadWriteCreate))
            {
                // The backup does not wait for a lock by itself, as a command does: at start another connection may be
                // reading the log back, and the copy would be put off to the next check.
                Execute(source, "PRAGMA busy_timeout = 5000");
                source.BackupDatabase(copy);
                Check(copy, Path);
            }

            File.Move(temporary, path);
        }
        catch (SqliteException ex) when (IsCorruption(ex))
        {
            throw Corrupt(Path, ex.Message, ex);
        }
        finally
        {
            DeleteInterruptedDailyCopies(folder);
        }

        // The dates sort in name order.
        foreach (var older in DailyCopies(folder).OrderDescending(StringComparer.Ordinal).Skip(DailyCopiesKept))
        {
            TryDeleteCopy(older);
        }

        return path;
    }

    /// <summary>
    /// The folder of the images kept with steps, <c>images</c> beside the database file. The
    /// copy taken before a migration does not include it.
    /// </summary>
    public string ImagesFolder => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, ImagesFolderName);

    /// <summary>
    /// The settings of <paramref name="owner"/>: the daemon's, not the core's, so they are not a
    /// repository of <see cref="IOwnerStore"/>; bound to the owner all the same.
    /// </summary>
    public SettingTable Settings(OwnerId owner) => new(Path, owner);

    // The database, created here when new, and what an earlier loom left beside it open to others. SQLite gives the files of
    // its log the mode of the database; the daily copies are closed with their folder, at the next one.
    private static void CloseToOthers(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        OwnerOnly.File(path);
        foreach (var beside in (string[])[path + "-wal", path + "-shm", .. MigrationCopies(path).Select(copy => copy.File)])
        {
            if (File.Exists(beside))
            {
                OwnerOnly.File(beside);
            }
        }

        var images = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, ImagesFolderName);
        if (Directory.Exists(images))
        {
            OwnerOnly.Folder(images);
        }
    }

    // At open no capture is in progress. Keep images named by a row of any owner, including rows marked deleted.
    private void PruneOrphanedImages()
    {
        var folder = ImagesFolder;
        if (!Directory.Exists(folder))
        {
            return;
        }

        using var connection = Connect(Path, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT id FROM step_image";
        using var rows = command.ExecuteReader();
        var kept = new HashSet<Guid>();
        while (rows.Read())
        {
            kept.Add(ImageId.Parse(rows.GetString(0)).Value);
        }

        new ImageFolder(folder).PruneOrphans(kept);
    }

    internal static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
            ForeignKeys = true,
        }.ToString());
        connection.Open();
        return connection;
    }

    // Read-only, so that a file loom refuses is left exactly as it was.
    private static long Inspect(string path)
    {
        try
        {
            using var connection = Connect(path, SqliteOpenMode.ReadOnly);
            var version = (long)Scalar(connection, "PRAGMA user_version")!;
            if (version > CurrentVersion)
            {
                return version;
            }

            Check(connection, path);
            return version;
        }
        catch (SqliteException ex)
        {
            throw Corrupt(path, ex.Message, ex);
        }
    }

    private static void Check(SqliteConnection connection, string path)
    {
        var check = Scalar(connection, "PRAGMA quick_check") as string;
        if (!string.Equals(check, "ok", StringComparison.Ordinal))
        {
            throw Corrupt(path, check ?? "no answer");
        }
    }

    private static bool IsCorruption(SqliteException exception)
    {
        const int SqliteCorrupt = 11;
        const int SqliteNotADatabase = 26;
        return exception.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase;
    }

    private static void Migrate(string path, long from)
    {
        using var connection = Connect(path, SqliteOpenMode.ReadWriteCreate);
        Execute(connection, "PRAGMA journal_mode = WAL");

        // Version 0 is a new file: there is nothing to keep a copy of.
        if (from >= 1)
        {
            var copyPath = $"{path}.v{from.ToString(CultureInfo.InvariantCulture)}.bak";
            OwnerOnly.File(copyPath);
            using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = copyPath,
                Pooling = false,
            }.ToString());
            copy.Open();
            connection.BackupDatabase(copy);
        }

        for (var version = from + 1; version <= CurrentVersion; version++)
        {
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = MigrationScript(version)
                + $"\nPRAGMA user_version = {version.ToString(CultureInfo.InvariantCulture)};";
            command.ExecuteNonQuery();
            transaction.Commit();
        }

        if (from >= 1)
        {
            DeleteOlderCopies(path, from);
        }
    }

    // Once a migration has succeeded, its own copy is the one to restore: the copies of versions before it are deleted, since
    // each holds the whole store and they piled up one per version. A copy of a later version is left (the file was put back
    // from an older copy, so that one holds another history), and a copy that cannot be deleted now is left for the next.
    private static void DeleteOlderCopies(string path, long from)
    {
        foreach (var (file, version) in MigrationCopies(path))
        {
            if (version < from)
            {
                TryDeleteCopy(file);
            }
        }
    }

    private static IEnumerable<(string File, long Version)> MigrationCopies(string path)
    {
        var prefix = System.IO.Path.GetFileName(path) + ".v";
        foreach (var file in Directory.EnumerateFiles(System.IO.Path.GetDirectoryName(path)!, prefix + "*.bak"))
        {
            // The pattern is matched loosely on Windows (case, and "*.bak" also matches "*.bakup"): the name is checked here.
            var name = System.IO.Path.GetFileName(file);
            if (name.Length > prefix.Length + ".bak".Length
                && name.StartsWith(prefix, StringComparison.Ordinal)
                && name.EndsWith(".bak", StringComparison.Ordinal)
                && long.TryParse(name.AsSpan(prefix.Length, name.Length - prefix.Length - ".bak".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var version))
            {
                yield return (file, version);
            }
        }
    }

    private static string DailyCopiesFolder(string path) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, "daily-copies");

    private static IEnumerable<string> DailyCopies(string folder)
    {
        if (!Directory.Exists(folder))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "loom-*.db"))
        {
            if (IsDailyCopyName(System.IO.Path.GetFileName(file.AsSpan())))
            {
                yield return file;
            }
        }
    }

    private static bool IsDailyCopyName(ReadOnlySpan<char> name) =>
        name.StartsWith("loom-", StringComparison.Ordinal)
        && name.EndsWith(".db", StringComparison.Ordinal)
        && DateOnly.TryParseExact(name, DailyCopyNameFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    // The temporary file of a copy that did not end, with the files SQLite keeps beside it while it is open.
    private static void DeleteInterruptedDailyCopies(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "loom-*.db.tmp*"))
        {
            var name = System.IO.Path.GetFileName(file.AsSpan());
            var suffix = name.IndexOf(TemporarySuffix, StringComparison.Ordinal);
            if (suffix >= 0 && IsDailyCopyName(name[..suffix])
                && name[(suffix + TemporarySuffix.Length)..] is "" or "-wal" or "-shm" or "-journal")
            {
                TryDeleteCopy(file);
            }
        }
    }

    private static void TryDeleteCopy(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next copy.
        }
    }

    private static string MigrationScript(long version)
    {
        var prefix = version.ToString("0000", CultureInfo.InvariantCulture) + "_";
        var assembly = typeof(SqliteStore).Assembly;
        var name = assembly.GetManifestResourceNames()
            .SingleOrDefault(n => n.StartsWith("Loom.Store.Sqlite.Migrations." + prefix, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"No migration script for schema version {version}.");
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static StoreOpenException Corrupt(string path, string detail, Exception? inner = null)
    {
        var daily = NewestCopy(DailyCopies(DailyCopiesFolder(path)));
        var migration = NewestCopy(MigrationCopies(path).Select(copy => copy.File));
        var latest = migration.LastWriteTime > daily.LastWriteTime ? migration.File : daily.File ?? migration.File;
        var message = $"The database {path} is damaged or is not a loom database ({detail}). The file was not changed. "
            + (latest is null
                ? "No copy was found. To start empty, move the file away."
                : $"Move the file away, with its -wal and -shm files if they are there; then copy {latest} in its place, or start empty.");
        return inner is null
            ? new StoreOpenException(StoreOpenFailure.Corrupt, message)
            : new StoreOpenException(StoreOpenFailure.Corrupt, message, inner);
    }

    private static (string? File, DateTime LastWriteTime) NewestCopy(IEnumerable<string> copies)
    {
        (string? File, DateTime LastWriteTime) newest = (null, DateTime.MinValue);
        try
        {
            foreach (var file in copies)
            {
                var info = new FileInfo(file);
                if (info.Exists && (newest.File is null || info.LastWriteTimeUtc > newest.LastWriteTime))
                {
                    newest = (file, info.LastWriteTimeUtc);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The copies found so far can still be offered.
        }

        return newest;
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}

/// <summary>Why the store refused to open.</summary>
public enum StoreOpenFailure
{
    /// <summary>The file's schema version is newer than <see cref="SqliteStore.CurrentVersion"/>.</summary>
    NewerVersion,

    /// <summary>The file fails <c>PRAGMA quick_check</c> or is not a database.</summary>
    Corrupt,
}

/// <summary>The store refused to open its file; the message tells the user what to do.</summary>
public sealed class StoreOpenException : Exception
{
    public StoreOpenException()
    {
    }

    public StoreOpenException(string message)
        : base(message)
    {
    }

    public StoreOpenException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public StoreOpenException(StoreOpenFailure failure, string message)
        : base(message)
    {
        Failure = failure;
    }

    public StoreOpenException(StoreOpenFailure failure, string message, Exception innerException)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public StoreOpenFailure Failure { get; }
}
