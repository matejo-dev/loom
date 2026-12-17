namespace Loom.Host;

/// <summary>
/// Keeps the daemon to one instance per data folder: an exclusive lock on a file, held until disposed
/// or until the process dies (the operating system releases it, so a crash leaves no stale lock).
/// </summary>
public sealed class SingleInstanceLock : IDisposable
{
    private readonly FileStream _stream;

    private SingleInstanceLock(FileStream stream) => _stream = stream;

    /// <summary>Returns the lock, or null when another instance holds it.</summary>
    public static SingleInstanceLock? TryAcquire(string lockFile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lockFile)!);

        try
        {
            return new SingleInstanceLock(new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void Dispose() => _stream.Dispose();
}
