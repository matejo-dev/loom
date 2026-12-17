using System.Text;
using Loom.Core.MeetingMemory;
using Loom.Sources.Files;
using Loom.Testing;

namespace Loom.Contracts.Tests.Files;

/// <summary>
/// The transcript file reader on files the
/// tests build themselves at run time (<see cref="TestTranscriptFiles"/>): a Teams-shaped <c>.docx</c> written with OpenXml, a
/// <c>.pdf</c> with a text layer and one without written with PdfPig in a standard 14 font, and <c>.vtt</c> text, so that the
/// suite runs the same on Linux and on Windows with no font or file of either. Each file is read by its path, as
/// <c>add_transcript_file</c> gives it, and whole, as the panel uploads it. The text read goes through readers and
/// gives the turns, speakers and offsets they give; another extension, a file over 10 MB, one that cannot be opened or a PDF
/// with no text layer is refused with the reason. The reader writes nothing anywhere.
/// </summary>
public sealed class TranscriptFileReaderTests : IDisposable
{
    private const string Vtt = "WEBVTT\r\n\r\n00:00:03.000 --> 00:00:08.000\r\n<v Rossi, Elena>We keep the retention at ninety days.</v>\r\n\r\n"
        + "00:00:09.000 --> 00:00:12.000\r\n<v Conti, Dario>Fine. I will write the ADR tomorrow.</v>\r\n";

    private static readonly string[] PageOne =
    [
        "[00:03] Elena Rossi: We keep the retention at ninety days, that is decided.",
        "[00:09] Dario Conti: Fine. I will write the ADR tomorrow.",
    ];

    private static readonly string[] PageTwo = ["[1:02:03] Sara Galli: I will review it by Friday."];

    private static readonly DateTimeOffset Created = new(2026, 11, 3, 13, 5, 0, TimeSpan.Zero);

    private static readonly string[] Extensions = [".vtt", ".docx", ".pdf"];

    private readonly TempFolder _folder = new();
    private readonly TranscriptFileReader _reader = new();

    public void Dispose() => _folder.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The file read by its path (written first to the test's own folder) or given whole by its name and bytes.
    private async Task<TranscriptFileRead> ReadAsync(string name, byte[] bytes, bool byPath)
    {
        if (byPath)
        {
            var path = _folder.File(name);
            await File.WriteAllBytesAsync(path, bytes, Ct);
            return await _reader.OpenAsync(path, Ct);
        }

        using var content = new MemoryStream(bytes, writable: false);
        return await _reader.ReadAsync(name, content, Ct);
    }

    private static TranscriptFileText Read(TranscriptFileRead read)
    {
        Assert.True(read.Refusal is null, $"refused: {read.Refusal}");
        return Assert.IsType<TranscriptFileText>(read.File);
    }

    private static string Refused(TranscriptFileRead read)
    {
        Assert.Null(read.File);
        return Assert.IsType<string>(read.Refusal);
    }

    // ---- What is read ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_vtt_is_read_as_utf8_text_its_byte_order_mark_dropped_and_its_lines_joined_by_lf_into_turns(bool byPath)
    {
        var file = Read(await ReadAsync("export-sync.vtt", TestTranscriptFiles.Vtt(Vtt, byteOrderMark: true), byPath));

        Assert.Equal(Vtt.ReplaceLineEndings("\n").TrimEnd('\n'), file.Text.TrimEnd('\n'));
        Assert.Equal(("export-sync.vtt", (string?)null, (DateTimeOffset?)null), (file.Name, file.Title, file.Created));
        Assert.Equal(
            [
                new Passage(1, "Elena Rossi", TimeSpan.FromSeconds(3), "We keep the retention at ninety days."),
                new Passage(2, "Dario Conti", TimeSpan.FromSeconds(9), "Fine. I will write the ADR tomorrow."),
            ],
            TranscriptPassages.Read(file.Text));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_teams_docx_is_read_paragraph_by_paragraph_with_its_core_properties_into_its_speakers_turns_and_offsets(bool byPath)
    {
        var bytes = TestTranscriptFiles.Docx(TestTranscriptFiles.TeamsLines, title: "Weekly notes", created: Created);

        var file = Read(await ReadAsync("export-sync.docx", bytes, byPath));

        Assert.Equal(TestTranscriptFiles.TeamsLines, file.Text.Split('\n'));
        Assert.Equal(("export-sync.docx", "Weekly notes", (DateTimeOffset?)Created), (file.Name, file.Title, file.Created));
        Assert.Equal(
            [
                new Passage(1, "Elena Rossi", TimeSpan.FromSeconds(3), "We keep the retention at ninety days, that is decided."),
                new Passage(2, "Dario Conti", TimeSpan.FromSeconds(9), "Fine. I will write the ADR tomorrow. And I send it to Sara."),
                new Passage(3, "Sara Galli", new TimeSpan(1, 2, 3), "I will review it by Friday."),
            ],
            TranscriptPassages.Read(file.Text));
    }

    // The layout of the user's real Teams download (its words invented here): each turn is one paragraph
    // that opens with a line break and holds the speaker line, a break and the text, and the transcription's start and stop
    // are paragraphs of their own. Each break is a new line, and the start and stop are no one's words: the last turn ends with what its speaker said.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_teams_download_reads_a_turn_per_paragraph_its_line_breaks_as_lines_and_not_the_transcriptions_start_or_stop(bool byPath)
    {
        var bytes = TestTranscriptFiles.Docx(TestTranscriptFiles.TeamsDownloadParagraphs);

        var file = Read(await ReadAsync("Export sync.docx", bytes, byPath));

        Assert.Equal(string.Join('\n', TestTranscriptFiles.TeamsDownloadParagraphs), file.Text);
        Assert.Equal(
            [
                new Passage(1, "Elena Rossi", TimeSpan.FromSeconds(3), "We keep the retention at ninety days, that is decided."),
                new Passage(2, "Dario Conti", TimeSpan.FromSeconds(9), "Fine. I will write the ADR tomorrow. And I send it to Sara."),
                new Passage(3, "Sara Galli", new TimeSpan(1, 2, 3), "I will review it by Friday."),
            ],
            TranscriptPassages.Read(file.Text));
    }

    // Word writes a tab as an element of its own (w:tab), between two runs: it is read as a tab, which a speaker line takes as
    // it takes spaces.
    [Fact]
    public async Task A_tab_in_a_docx_paragraph_is_read_as_a_tab_and_a_docx_with_no_core_properties_has_no_title_and_no_date()
    {
        var bytes = TestTranscriptFiles.Docx(["Dario Conti\t0:03", "Fine."]);

        var file = Read(await ReadAsync("export-sync.docx", bytes, byPath: true));

        Assert.Equal("Dario Conti\t0:03\nFine.", file.Text.TrimEnd('\n'));
        Assert.Equal(((string?)null, (DateTimeOffset?)null), (file.Title, file.Created));
        Assert.Equal([new Passage(1, "Dario Conti", TimeSpan.FromSeconds(3), "Fine.")], TranscriptPassages.Read(file.Text));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pdf_with_a_text_layer_is_read_page_by_page_line_by_line_with_its_information_into_turns(bool byPath)
    {
        var bytes = TestTranscriptFiles.Pdf([PageOne, PageTwo], title: "Export sync", created: Created);

        var file = Read(await ReadAsync("export-sync.pdf", bytes, byPath));

        Assert.Equal([.. PageOne, .. PageTwo], file.Text.Split('\n').Where(l => l.Length > 0));
        Assert.Equal(("export-sync.pdf", "Export sync", (DateTimeOffset?)Created), (file.Name, file.Title, file.Created));
        Assert.Equal(
            [
                new Passage(1, "Elena Rossi", TimeSpan.FromSeconds(3), "We keep the retention at ninety days, that is decided."),
                new Passage(2, "Dario Conti", TimeSpan.FromSeconds(9), "Fine. I will write the ADR tomorrow."),
                new Passage(3, "Sara Galli", new TimeSpan(1, 2, 3), "I will review it by Friday."),
            ],
            TranscriptPassages.Read(file.Text));
    }

    [Theory]
    [InlineData("EXPORT-SYNC.VTT")]
    [InlineData("Export-Sync.Docx")]
    [InlineData("export-sync.PDF")]
    public async Task The_extension_is_read_ignoring_case(string name)
    {
        var bytes = Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".vtt" => TestTranscriptFiles.Vtt(Vtt),
            ".docx" => TestTranscriptFiles.Docx(TestTranscriptFiles.TeamsLines),
            _ => TestTranscriptFiles.Pdf([PageOne]),
        };

        var file = Read(await ReadAsync(name, bytes, byPath: true));

        Assert.Equal(name, file.Name);
        Assert.NotEmpty(TranscriptPassages.Read(file.Text));
    }

    // ---- What is refused, with the reason ----

    [Theory]
    [InlineData("notes.txt")]
    [InlineData("notes.doc")]
    [InlineData("notes.vtt.zip")]
    [InlineData("notes")]
    public async Task Another_extension_is_refused_naming_the_three_loom_reads(string name)
    {
        var reason = Refused(await ReadAsync(name, TestTranscriptFiles.Vtt(Vtt), byPath: true));

        Assert.Contains(name, reason, StringComparison.Ordinal);
        Assert.All(Extensions, extension => Assert.Contains(extension, reason, StringComparison.Ordinal));
    }

    // 10 MB is 10 × 1024 × 1024 bytes: a file of exactly that size is read, one byte more is refused, by its path or whole.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_of_10_MB_is_read_and_one_byte_more_is_refused_naming_the_limit(bool byPath)
    {
        var limit = (int)TranscriptFileReader.MaxBytes;
        Assert.Equal(10 * 1024 * 1024, limit);

        var atLimit = Read(await ReadAsync("long.vtt", Padded(limit), byPath));
        var over = Refused(await ReadAsync("longer.vtt", Padded(limit + 1), byPath));

        Assert.Equal([new Passage(1, "Elena Rossi", TimeSpan.FromSeconds(3), "We keep the retention at ninety days.")], TranscriptPassages.Read(atLimit.Text));
        Assert.Contains("longer.vtt", over, StringComparison.Ordinal);
        Assert.Contains("10 MB", over, StringComparison.Ordinal);
    }

    // A WebVTT of exactly `size` bytes: one cue, then a NOTE block that fills the rest.
    private static byte[] Padded(int size)
    {
        var head = Encoding.UTF8.GetBytes("WEBVTT\n\n00:00:03.000 --> 00:00:08.000\n<v Rossi, Elena>We keep the retention at ninety days.</v>\n\nNOTE ");
        var bytes = new byte[size];
        head.CopyTo(bytes, 0);
        bytes.AsSpan(head.Length).Fill((byte)'x');
        return bytes;
    }

    [Theory]
    [InlineData("broken.docx", true)]
    [InlineData("broken.docx", false)]
    [InlineData("broken.pdf", true)]
    [InlineData("broken.pdf", false)]
    public async Task A_docx_or_pdf_that_cannot_be_opened_is_refused_with_its_name(string name, bool byPath)
    {
        var reason = Refused(await ReadAsync(name, Encoding.UTF8.GetBytes("This is not what the extension says."), byPath));

        Assert.Contains(name, reason, StringComparison.Ordinal);
        Assert.Contains("cannot be opened", reason, StringComparison.Ordinal);
    }

    // add_transcript_file's path: a file that is not there, a folder, or a path not fully qualified (the daemon's working
    // folder is not the Claude session's) cannot be opened.
    [Fact]
    public async Task A_path_with_no_file_a_folder_or_a_relative_path_cannot_be_opened()
    {
        var missing = Refused(await _reader.OpenAsync(_folder.File("absent.vtt"), Ct));
        var folder = Directory.CreateDirectory(_folder.File("folder.vtt")).FullName;
        var aFolder = Refused(await _reader.OpenAsync(folder, Ct));
        var relative = Refused(await _reader.OpenAsync(Path.Combine("transcripts", "export-sync.vtt"), Ct));

        Assert.Contains("absent.vtt", missing, StringComparison.Ordinal);
        Assert.All(new[] { missing, aFolder, relative }, reason => Assert.Contains("cannot be opened", reason, StringComparison.Ordinal));
    }

    // Never OCR: a scan is reported, not guessed at.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pdf_with_no_text_layer_is_refused_as_such(bool byPath)
    {
        var reason = Refused(await ReadAsync("scan.pdf", TestTranscriptFiles.PdfWithoutText(title: "Export sync"), byPath));

        Assert.Contains("scan.pdf", reason, StringComparison.Ordinal);
        Assert.Contains("no text layer", reason, StringComparison.Ordinal);
    }

    // ---- Nothing written ----

    [Fact]
    public async Task Reading_a_file_by_its_path_leaves_it_as_it_was_and_writes_nothing_beside_it()
    {
        var bytes = TestTranscriptFiles.Docx(TestTranscriptFiles.TeamsLines, title: "Weekly notes", created: Created);

        Read(await ReadAsync("export-sync.docx", bytes, byPath: true));

        Assert.Equal([_folder.File("export-sync.docx")], Directory.GetFileSystemEntries(_folder.Path));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(_folder.File("export-sync.docx"), Ct));
    }
}
