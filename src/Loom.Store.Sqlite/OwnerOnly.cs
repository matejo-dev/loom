namespace Loom.Store.Sqlite;

/// <summary>
/// The store's files and folders, readable by the user alone on Unix, as <c>secrets.json</c> and the log are: they hold the
/// sources' text. On Windows they keep the access of the folder they are in, which is the user's own.
/// </summary>
internal static class OwnerOnly
{
    private const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode FolderMode = FileMode | UnixFileMode.UserExecute;

    /// <summary>
    /// Closes the file at <paramref name="path"/> to other users, creating it empty when there is none: SQLite takes an empty
    /// file for a new database, and so never creates one that others can read, not even briefly.
    /// </summary>
    public static void File(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // A file that is there is never opened: closing it would drop the locks SQLite holds on it in this process.
        if (System.IO.File.Exists(path))
        {
            System.IO.File.SetUnixFileMode(path, FileMode);
            return;
        }

        new FileStream(path, new FileStreamOptions
        {
            Mode = System.IO.FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = FileMode,
        }).Dispose();
    }

    /// <summary>Creates the folder at <paramref name="path"/> if needed, and closes it to other users.</summary>
    public static void Folder(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        Directory.CreateDirectory(path, FolderMode);
        System.IO.File.SetUnixFileMode(path, FolderMode);
    }
}
