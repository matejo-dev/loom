using Loom.Core.MeetingMemory;

namespace Loom.Testing;

/// <summary>
/// Transcript files as a test scripts them: each file, by the path or the name it is given with, reads
/// as the text, title and creation time declared for it, or is refused with the reason declared; a file declared neither way
/// is refused as one that cannot be opened. The content of a file given whole is not read. It records every path or name read,
/// in order.
/// </summary>
public sealed class FakeTranscriptFiles : ITranscriptFiles
{
    private readonly Dictionary<string, TranscriptFileRead> _files = new(StringComparer.Ordinal);
    private readonly List<string> _reads = [];
    private readonly Lock _lock = new();

    /// <summary>The path or name of every file read, in order.</summary>
    public IReadOnlyList<string> Reads
    {
        get
        {
            lock (_lock)
            {
                return [.. _reads];
            }
        }
    }

    /// <summary>
    /// Declares the file at <paramref name="pathOrName"/>: it reads as <paramref name="text"/>, with the document's title and
    /// creation time when given. Its name is the last segment of <paramref name="pathOrName"/>.
    /// </summary>
    public FakeTranscriptFiles Holding(string pathOrName, string text, string? title = null, DateTimeOffset? created = null)
    {
        lock (_lock)
        {
            _files[pathOrName] = TranscriptFileRead.Of(new TranscriptFileText(NameOf(pathOrName), text, title, created));
        }

        return this;
    }

    /// <summary>Declares the file at <paramref name="pathOrName"/> refused with <paramref name="reason"/>.</summary>
    public FakeTranscriptFiles Refusing(string pathOrName, string reason)
    {
        lock (_lock)
        {
            _files[pathOrName] = TranscriptFileRead.Refused(reason);
        }

        return this;
    }

    public Task<TranscriptFileRead> OpenAsync(string path, CancellationToken cancellationToken) => Task.FromResult(Read(path));

    public Task<TranscriptFileRead> ReadAsync(string fileName, Stream content, CancellationToken cancellationToken) =>
        Task.FromResult(Read(fileName));

    private TranscriptFileRead Read(string pathOrName)
    {
        lock (_lock)
        {
            _reads.Add(pathOrName);
            return _files.TryGetValue(pathOrName, out var read)
                ? read
                : TranscriptFileRead.Refused($"The file {NameOf(pathOrName)} cannot be opened.");
        }
    }

    // The file's name: the path's last segment, as this system writes paths (the tests build theirs with Path.Combine).
    private static string NameOf(string pathOrName) => Path.GetFileName(pathOrName);
}
