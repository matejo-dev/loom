using System.Buffers;
using System.Runtime.CompilerServices;

namespace Loom.Cli;

/// <summary>Reads session files a line at a time.</summary>
public static class SessionFileLines
{
    // A session writer may append while loom reads; an incomplete line is left for a later poll.
    public static Stream Open(string file) => new FileStream(
        file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, useAsync: true);

    private const int ChunkSize = 64 * 1024;

    // The complete lines from a position on, each without its line end; the last line, if it has no line end yet, is not
    // returned.
    public static async IAsyncEnumerable<RawLine> LinesForward(
        Stream stream, long from, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        stream.Seek(from, SeekOrigin.Begin);
        var buffer = new byte[ChunkSize];
        var line = new ArrayBufferWriter<byte>();
        var start = from;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            var offset = 0;
            int newline;
            while ((newline = buffer.AsSpan(offset, read - offset).IndexOf((byte)'\n')) >= 0)
            {
                line.Write(buffer.AsSpan(offset, newline));
                var bytes = line.WrittenSpan.ToArray();
                line.ResetWrittenCount();
                offset += newline + 1;
                yield return new RawLine(start, bytes);
                start += bytes.Length + 1;
            }

            line.Write(buffer.AsSpan(offset, read - offset));
        }
    }

    // The lines before a line boundary (the start of the file, or just after a line end), last first.
    public static async IAsyncEnumerable<RawLine> LinesBackward(
        Stream stream, long boundary, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (boundary == 0)
        {
            yield break;
        }

        var buffer = new byte[ChunkSize];
        var pieces = new List<byte[]>();
        var position = boundary - 1;
        while (position > 0)
        {
            var size = (int)Math.Min(ChunkSize, position);
            position -= size;
            await ReadAtAsync(stream, position, buffer.AsMemory(0, size), cancellationToken).ConfigureAwait(false);
            var rest = size;
            int newline;
            while ((newline = buffer.AsSpan(0, rest).LastIndexOf((byte)'\n')) >= 0)
            {
                pieces.Add(buffer.AsSpan(newline + 1, rest - newline - 1).ToArray());
                yield return new RawLine(position + newline + 1, Joined(pieces));
                pieces.Clear();
                rest = newline;
            }

            pieces.Add(buffer.AsSpan(0, rest).ToArray());
        }

        yield return new RawLine(0, Joined(pieces));
    }

    // A line read backwards in pieces, its last piece first.
    private static byte[] Joined(List<byte[]> pieces)
    {
        var line = new byte[pieces.Sum(p => p.Length)];
        var at = 0;
        for (var i = pieces.Count - 1; i >= 0; i--)
        {
            pieces[i].CopyTo(line, at);
            at += pieces[i].Length;
        }

        return line;
    }

    // The position just after the file's last line end, or 0 when it has none.
    public static async Task<long> LastLineEndAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[ChunkSize];
        var position = stream.Length;
        while (position > 0)
        {
            var size = (int)Math.Min(ChunkSize, position);
            position -= size;
            await ReadAtAsync(stream, position, buffer.AsMemory(0, size), cancellationToken).ConfigureAwait(false);
            var newline = buffer.AsSpan(0, size).LastIndexOf((byte)'\n');
            if (newline >= 0)
            {
                return position + newline + 1;
            }
        }

        return 0;
    }

    public static async Task<byte> ByteAtAsync(Stream stream, long position, CancellationToken cancellationToken)
    {
        var buffer = new byte[1];
        await ReadAtAsync(stream, position, buffer, cancellationToken).ConfigureAwait(false);
        return buffer[0];
    }

    private static async Task ReadAtAsync(Stream stream, long position, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        stream.Seek(position, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A complete line as read from the file: where it starts and its bytes, without its line end.</summary>
    public readonly record struct RawLine(long Start, byte[] Bytes);
}
