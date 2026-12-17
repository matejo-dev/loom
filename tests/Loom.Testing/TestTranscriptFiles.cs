using System.Globalization;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Loom.Testing;

/// <summary>
/// Transcript files as a user hands them to loom, built in memory by the tests themselves,
/// so that no file is committed and nothing depends on a font or a library of one system: a <c>.docx</c> written with
/// <c>DocumentFormat.OpenXml</c>, a <c>.pdf</c> written with <c>PdfPig</c>'s builder in a standard 14 font (Helvetica, which
/// no system needs to have), and a <c>.vtt</c> as UTF-8 bytes.
/// </summary>
public static class TestTranscriptFiles
{
    /// <summary>
    /// The lines of a transcript in the Teams <c>.docx</c> shape, reduced to what every form of it has: a header with the meeting's title and its date line, then a speaker line <c>Name   0:03</c> before each turn's
    /// text. The export sync of Tuesday 3 November 2026, 14:00. <see cref="TeamsDownloadParagraphs"/> is the layout Teams
    /// actually writes.
    /// </summary>
    public static IReadOnlyList<string> TeamsLines { get; } =
    [
        "Export sync",
        "November 3, 2026, 2:00PM",
        string.Empty,
        "Rossi, Elena   0:03",
        "We keep the retention at ninety days, that is decided.",
        "Dario Conti   0:09",
        "Fine. I will write the ADR tomorrow.",
        "Dario Conti   0:15",
        "And I send it to Sara.",
        "Sara Galli   1:02:03",
        "I will review it by Friday.",
    ];

    /// <summary>
    /// The paragraphs of a transcript as Teams downloads it as a <c>.docx</c>, in the layout of a real file,
    /// its words invented: three header paragraphs (the title with the
    /// recording's suffix <c>-yyyyMMdd_HHmmss-Meeting Recording</c>, the date line, the duration), then one paragraph per turn
    /// that opens with a line break and holds the speaker line, a line break and the turn's text, itself on several lines when
    /// the speaker paused; a paragraph "<c>Name</c> started transcription" before the first turn and "stopped transcription"
    /// after the last. A <c>\n</c> in a paragraph is a line break (<c>w:br</c>), as Teams writes it. The export sync of Tuesday
    /// 3 November 2026, 14:00, one hour two minutes and thirty seconds long.
    /// </summary>
    public static IReadOnlyList<string> TeamsDownloadParagraphs { get; } =
    [
        "Export sync-20261103_150712-Meeting Recording",
        "November 3, 2026, 2:00PM",
        "1h 2m 30s",
        "\nRossi, Elena started transcription",
        "\nRossi, Elena   0:03\nWe keep the retention at ninety days, that is decided.",
        "\nConti, Dario   0:09\nFine. I will write the ADR tomorrow.\nAnd I send it to Sara.",
        "\nGalli, Sara   1:02:03\nI will review it by Friday.",
        "\nRossi, Elena stopped transcription",
    ];

    /// <summary>A <c>.vtt</c> file's bytes: <paramref name="text"/> as UTF-8, with its byte order mark when asked.</summary>
    public static byte[] Vtt(string text, bool byteOrderMark = false)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return byteOrderMark ? [.. Encoding.UTF8.Preamble, .. bytes] : bytes;
    }

    /// <summary>
    /// A <c>.docx</c> file's bytes: one paragraph per line, a tab in a line written as Word writes one (a <c>w:tab</c> between
    /// two runs) and a <c>\n</c> as a line break (a <c>w:br</c> between two runs), with the core properties' title and creation
    /// time when given.
    /// </summary>
    public static byte[] Docx(IEnumerable<string> paragraphs, string? title = null, DateTimeOffset? created = null)
    {
        ArgumentNullException.ThrowIfNull(paragraphs);
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            var body = new Body();
            foreach (var line in paragraphs)
            {
                var paragraph = new Paragraph();
                var broken = line.Split('\n');
                for (var b = 0; b < broken.Length; b++)
                {
                    if (b > 0)
                    {
                        paragraph.AppendChild(new Run(new Break()));
                    }

                    var parts = broken[b].Split('\t');
                    for (var i = 0; i < parts.Length; i++)
                    {
                        if (i > 0)
                        {
                            paragraph.AppendChild(new Run(new TabChar()));
                        }

                        paragraph.AppendChild(new Run(new Text(parts[i]) { Space = SpaceProcessingModeValues.Preserve }));
                    }
                }

                body.AppendChild(paragraph);
            }

            main.Document = new Document(body);
            if (title is not null)
            {
                document.PackageProperties.Title = title;
            }

            if (created is { } at)
            {
                document.PackageProperties.Created = at.UtcDateTime;
            }
        }

        return stream.ToArray();
    }

    /// <summary>
    /// A <c>.pdf</c> file's bytes with a text layer: one page per entry of <paramref name="pages"/>, each line of a page written
    /// below the one before in Helvetica, with the information's title and creation date when given.
    /// </summary>
    public static byte[] Pdf(IEnumerable<IEnumerable<string>> pages, string? title = null, DateTimeOffset? created = null)
    {
        ArgumentNullException.ThrowIfNull(pages);
        using var builder = new PdfDocumentBuilder();
        if (title is not null)
        {
            builder.DocumentInformation.Title = title;
        }

        if (created is { } at)
        {
            builder.DocumentInformation.CreationDate = PdfDate(at);
        }

        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var lines in pages)
        {
            var page = builder.AddPage(595, 842);
            var y = 780.0;
            foreach (var line in lines)
            {
                page.AddText(line, 11, new PdfPoint(50, y), font);
                y -= 16;
            }
        }

        return builder.Build();
    }

    /// <summary>A <c>.pdf</c> file's bytes with no text layer, as a scan gives it: a page with a drawing and no letter.</summary>
    public static byte[] PdfWithoutText(string? title = null)
    {
        using var builder = new PdfDocumentBuilder();
        if (title is not null)
        {
            builder.DocumentInformation.Title = title;
        }

        var page = builder.AddPage(595, 842);
        page.DrawRectangle(new PdfPoint(50, 400), 400, 300, 2, false);
        page.DrawLine(new PdfPoint(60, 600), new PdfPoint(420, 600), 1);
        return builder.Build();
    }

    // A PDF date, D:YYYYMMDDHHmmSS+HH'mm' (ISO 32000-1, 7.9.4).
    private static string PdfDate(DateTimeOffset at)
    {
        var offset = at.Offset;
        var sign = offset < TimeSpan.Zero ? '-' : '+';
        var whole = offset.Duration();
        return string.Create(
            CultureInfo.InvariantCulture,
            $"D:{at:yyyyMMddHHmmss}{sign}{whole.Hours:00}'{whole.Minutes:00}'");
    }
}
