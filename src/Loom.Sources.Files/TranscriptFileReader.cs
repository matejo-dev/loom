using System.IO.Packaging;
using System.Text;
using System.Xml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Loom.Core.MeetingMemory;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Loom.Sources.Files;

/// <summary>
/// Reads a transcript file into its text, by its extension, case
/// ignored: <c>.vtt</c> as UTF-8 text; <c>.docx</c> through <c>DocumentFormat.OpenXml</c>, its paragraphs as lines and its
/// core properties' title and creation time; <c>.pdf</c> through <c>PdfPig</c>, its text page by page as lines and its
/// information's title and creation date. At most <see cref="MaxBytes"/>; another extension, a larger file, a file that cannot
/// be opened or a PDF with no text layer is refused with the reason. Never OCR, and nothing is written anywhere: a file is read
/// whole into memory, at most 10 MB, and parsed there.
/// </summary>
public sealed class TranscriptFileReader : ITranscriptFiles
{
    /// <summary>The largest file read, 10 MB.</summary>
    public const long MaxBytes = 10L * 1024 * 1024;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    /// <summary>The reason a file larger than <see cref="MaxBytes"/> is refused, which the panel's routes give too.</summary>
    public static string TooLarge(string fileName) => $"The file {fileName} is larger than 10 MB, the most loom reads.";

    public async Task<TranscriptFileRead> OpenAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        var name = Path.GetFileName(path);
        if (Unread(name) is { } refused)
        {
            return refused;
        }

        // The daemon's working folder is not the Claude session's: a relative path would name another file.
        if (!Path.IsPathFullyQualified(path))
        {
            return CannotOpen(name, "loom needs its full path");
        }

        if (!File.Exists(path))
        {
            return CannotOpen(name, "there is no such file");
        }

        try
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                return stream.Length > MaxBytes
                    ? TranscriptFileRead.Refused(TooLarge(name))
                    : await ReadAsync(name, stream, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CannotOpen(name, ex.Message.TrimEnd('.'));
        }
    }

    public async Task<TranscriptFileRead> ReadAsync(string fileName, Stream content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(content);
        if (Unread(fileName) is { } refused)
        {
            return refused;
        }

        var bytes = await AtMostAsync(content, cancellationToken).ConfigureAwait(false);
        if (bytes is null)
        {
            return TranscriptFileRead.Refused(TooLarge(fileName));
        }

        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".vtt" => TranscriptFileRead.Of(new TranscriptFileText(fileName, Lines(Utf8.GetString(WithoutByteOrderMark(bytes))), null, null)),
            ".docx" => Docx(fileName, bytes),
            _ => Pdf(fileName, bytes),
        };
    }

    // Another extension than the three read is refused before anything is read.
    private static TranscriptFileRead? Unread(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() is ".vtt" or ".docx" or ".pdf"
            ? null
            : TranscriptFileRead.Refused($"The file {fileName} is not a transcript loom reads: loom reads .vtt, .docx or .pdf files.");

    private static TranscriptFileRead CannotOpen(string fileName, string why) =>
        TranscriptFileRead.Refused($"The file {fileName} cannot be opened: {why}.");

    // The whole content, or null when it holds more than MaxBytes: it is read one byte past the limit, never further.
    private static async Task<byte[]?> AtMostAsync(Stream content, CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            var room = (int)Math.Min(buffer.Length, MaxBytes + 1 - memory.Length);
            var read = await content.ReadAsync(buffer.AsMemory(0, room), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return memory.ToArray();
            }

            memory.Write(buffer, 0, read);
            if (memory.Length > MaxBytes)
            {
                return null;
            }
        }
    }

    // The UTF-8 byte order mark (EF BB BF) a Windows editor may write first; the encoding used to read emits none of its own.
    private static byte[] WithoutByteOrderMark(byte[] bytes) =>
        bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes[Encoding.UTF8.Preamble.Length..] : bytes;

    // Lines joined by LF, whatever line ends the file wrote.
    private static string Lines(string text) => text.ReplaceLineEndings("\n");

    // ---- .docx ----

    // One line per paragraph of the body, tables included, in document order: its text runs, a tab as a tab, a line break
    // as a new line.
    private static TranscriptFileRead Docx(string fileName, byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var document = WordprocessingDocument.Open(stream, isEditable: false);
            if (document.MainDocumentPart?.Document?.Body is not { } body)
            {
                return CannotOpen(fileName, "it holds no document body");
            }

            var lines = body.Descendants<Paragraph>().Select(ParagraphText);
            var properties = document.PackageProperties;
            var title = string.IsNullOrWhiteSpace(properties.Title) ? null : properties.Title;
            return TranscriptFileRead.Of(new TranscriptFileText(fileName, string.Join('\n', lines), title, Instant(properties.Created)));
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or FileFormatException or InvalidDataException or IOException or XmlException or InvalidOperationException)
        {
            return CannotOpen(fileName, "it is not a Word document loom can read");
        }
    }

    private static string ParagraphText(Paragraph paragraph)
    {
        var text = new StringBuilder();
        foreach (var element in paragraph.Descendants())
        {
            switch (element)
            {
                case Text run:
                    text.Append(run.Text);
                    break;
                case TabChar:
                    text.Append('\t');
                    break;
                case Break or CarriageReturn:
                    text.Append('\n');
                    break;
            }
        }

        return text.ToString();
    }

    // The core properties' creation time, which the package reads as a DateTime: the machine's local time when the library
    // converted it so, UTC otherwise (W3CDTF times are written in UTC).
    private static DateTimeOffset? Instant(DateTime? at) => at switch
    {
        null => null,
        { Kind: DateTimeKind.Local } local => new DateTimeOffset(local),
        { } other => new DateTimeOffset(DateTime.SpecifyKind(other, DateTimeKind.Utc)),
    };

    // ---- .pdf ----

    // Each page's text in reading order, one line per line, pages one after the other; a PDF with no letter on any page has no
    // text layer (a scan) and is refused, never OCR'd.
    private static TranscriptFileRead Pdf(string fileName, byte[] bytes)
    {
        try
        {
            using var document = PdfDocument.Open(bytes);
            var pages = new List<string>();
            var letters = 0;
            foreach (var page in document.GetPages())
            {
                letters += page.Letters.Count;
                pages.Add(Lines(ContentOrderTextExtractor.GetText(page)));
            }

            if (letters == 0)
            {
                return TranscriptFileRead.Refused(
                    $"The file {fileName} has no text layer (a scan?): loom does not read text from images. Save the transcript as .docx or .vtt.");
            }

            var title = string.IsNullOrWhiteSpace(document.Information.Title) ? null : document.Information.Title;
            return TranscriptFileRead.Of(new TranscriptFileText(fileName, string.Join('\n', pages), title, document.Information.GetCreatedDateTimeOffset()));
        }
        catch (Exception ex) when (ex is PdfDocumentFormatException or InvalidOperationException or ArgumentException or FormatException or IOException or IndexOutOfRangeException)
        {
            return CannotOpen(fileName, "it is not a PDF loom can read");
        }
    }
}
