using System.Globalization;
using System.Text.RegularExpressions;

namespace Loom.Core.MeetingMemory;

/// <summary>
/// Reads a transcript's text into passages: WebVTT with voice tags
/// as Teams gives it, plain lines as the user pastes them, <c>Name: text</c> or <c>[mm:ss] Name: text</c>, the latter under a
/// header block it skips, Fireflies' sentence lines <c>[mm:ss - mm:ss] Family, Given: text</c>, or
/// the lines of a transcript Teams downloads as a <c>.docx</c>, a speaker line <c>Name   0:03</c> before each turn. The one in-repo reader, written in the core so
/// that pasted text, Teams transcripts and transcript files all reach it; it never reads a title or a
/// date from the text.
/// </summary>
public static partial class TranscriptPassages
{
    private const string Arrow = "-->";

    /// <summary>The passages of <paramref name="text"/>, in order, numbered from 1; empty when it holds none.</summary>
    public static IReadOnlyList<Passage> Read(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var turns = ShapeOf(lines) switch
        {
            Shape.WebVtt => Cues(lines),
            Shape.Teams => TeamsLines(lines),
            _ => PlainLines(lines),
        };
        return Merged(turns);
    }

    /// <summary>
    /// The header of a transcript in the Teams <c>.docx</c> shape: its lines before the
    /// first speaker line, blank ones left out and each trimmed; null when <paramref name="text"/> is in another shape.
    /// </summary>
    internal static IReadOnlyList<string>? TeamsHeader(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        return ShapeOf(lines) == Shape.Teams
            ? [.. lines.Select(l => l.Trim()).TakeWhile(l => !TeamsSpeakerLine().IsMatch(l)).Where(l => l.Length > 0 && !TeamsTranscription().IsMatch(l))]
            : null;
    }

    // Which shape a text is, in this order: WebVTT; else timed plain lines when any
    // line is one; else the Teams .docx shape when any line is a speaker line; else bare plain lines.
    private static Shape ShapeOf(string[] lines)
    {
        var first = lines.FirstOrDefault(l => l.Trim().Length > 0);
        if (first is not null && first.TrimStart().StartsWith("WEBVTT", StringComparison.Ordinal))
        {
            return Shape.WebVtt;
        }

        var filled = lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return filled.Any(l => TimedLine().IsMatch(l)) ? Shape.Plain
            : filled.Any(l => TeamsSpeakerLine().IsMatch(l)) ? Shape.Teams
            : Shape.Plain;
    }

    private enum Shape
    {
        WebVtt,
        Teams,
        Plain,
    }

    // ---- WebVTT ----

    // One turn per cue: the blocks between blank lines that hold a timing line. The lines before the timing (a cue id) are
    // skipped, the lines after it are the cue's text, joined by one space. A block with no timing (the WEBVTT header, a NOTE
    // or a STYLE block) is skipped.
    private static IEnumerable<Turn> Cues(string[] lines)
    {
        var block = new List<string>();
        foreach (var line in lines.Append(string.Empty))
        {
            if (line.Trim().Length > 0)
            {
                block.Add(line.Trim());
                continue;
            }

            if (Cue(block) is { } turn)
            {
                yield return turn;
            }

            block.Clear();
        }
    }

    // A cue with no voice tag has no speaker of its own: it continues the passage before it, as a plain line with no name does.
    private static Turn? Cue(List<string> block)
    {
        var timing = block.FindIndex(l => l.Contains(Arrow, StringComparison.Ordinal));
        if (timing < 0 || CueStart(block[timing][..block[timing].IndexOf(Arrow, StringComparison.Ordinal)].Trim()) is not { } offset)
        {
            return null;
        }

        var payload = string.Join(" ", block.Skip(timing + 1));
        string? speaker = null;
        if (VoiceTag().Match(payload) is { Success: true } voice)
        {
            speaker = voice.Groups["name"].Value.Trim();
            payload = payload.Remove(voice.Index, voice.Length);
        }

        var said = Spaces().Replace(payload.Replace("</v>", " ", StringComparison.Ordinal), " ").Trim();
        return said.Length == 0 ? null : new Turn(speaker is { Length: > 0 } ? SpeakerName(speaker) : null, offset, said);
    }

    // hh:mm:ss.ttt or mm:ss.ttt, as WebVTT writes a cue's start.
    private static TimeSpan? CueStart(string text)
    {
        var parts = text.Split(':');
        if (parts.Length is < 2 or > 3
            || !decimal.TryParse(parts[^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)
            || !int.TryParse(parts[^2], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
        {
            return null;
        }

        var hours = 0;
        if (parts.Length == 3 && !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hours))
        {
            return null;
        }

        return new TimeSpan(hours, minutes, 0) + TimeSpan.FromMilliseconds((double)decimal.Round(seconds * 1000m));
    }

    // ---- The Teams .docx shape ----

    // A speaker line "Name   0:03" (a tab or two spaces or more, then m:ss, mm:ss or h:mm:ss) opens a turn, whose text is the
    // lines after it up to the next speaker line. Lines before the first speaker line are the header and are skipped. A speaker
    // line with no text after it opens nothing. A transcription status line in a turn is dropped only when its name
    // matches a speaker line as written.
    private static IEnumerable<Turn> TeamsLines(string[] lines)
    {
        var filled = lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var names = filled.Select(l => TeamsSpeakerLine().Match(l))
            .Where(m => m.Success)
            .Select(m => m.Groups["name"].Value.Trim())
            .ToHashSet(StringComparer.Ordinal);
        string? speaker = null;
        TimeSpan? offset = null;
        foreach (var line in filled)
        {
            if (TeamsSpeakerLine().Match(line) is { Success: true } opened)
            {
                speaker = SpeakerName(opened.Groups["name"].Value.Trim());
                offset = SpeakerOffset(opened.Groups["time"].Value);
                continue;
            }

            if (TeamsTranscription().Match(line) is { Success: true } status && names.Contains(status.Groups["name"].Value))
            {
                continue;
            }

            yield return speaker is null ? new Turn(null, null, line) : new Turn(speaker, offset, line);
            speaker = null;
            offset = null;
        }
    }

    // m:ss, mm:ss or h:mm:ss.
    private static TimeSpan SpeakerOffset(string time)
    {
        var parts = time.Split(':').Select(p => int.Parse(p, NumberStyles.None, CultureInfo.InvariantCulture)).ToArray();
        return parts.Length == 3 ? new TimeSpan(parts[0], parts[1], parts[2]) : new TimeSpan(0, parts[0], parts[1]);
    }

    // ---- Plain lines ----

    // A line "Name: text", the first ": " ending the name, with "[mm:ss] " or "[h:mm:ss] " before it when timed, or a range
    // "[mm:ss - mm:ss] " as Fireflies writes it. When any line
    // is timed, only a timed line opens a passage. Every other line has no speaker: before the first utterance it is the
    // header and is skipped, after it it continues the passage before it, so a wrapped line is never lost.
    private static IEnumerable<Turn> PlainLines(string[] lines)
    {
        var filled = lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var timed = filled.Any(l => TimedLine().IsMatch(l));
        return filled.Select(line => Utterance(line, timed) ?? new Turn(null, null, line));
    }

    private static Turn? Utterance(string line, bool timed)
    {
        TimeSpan? offset = null;
        var rest = line;
        if (TimedLine().Match(line) is { Success: true } time)
        {
            offset = LineTime(time);
            rest = line[time.Length..];
        }
        else if (timed)
        {
            return null;
        }

        var colon = rest.IndexOf(": ", StringComparison.Ordinal);
        if (colon <= 0 || rest[..colon].Trim().Length == 0)
        {
            return null;
        }

        return new Turn(SpeakerName(rest[..colon].Trim()), offset, rest[(colon + 2)..].Trim());
    }

    // [mm:ss] or [h:mm:ss].
    private static TimeSpan LineTime(Match time)
    {
        var a = int.Parse(time.Groups["a"].Value, CultureInfo.InvariantCulture);
        var b = int.Parse(time.Groups["b"].Value, CultureInfo.InvariantCulture);
        return time.Groups["c"].Success
            ? new TimeSpan(a, b, int.Parse(time.Groups["c"].Value, CultureInfo.InvariantCulture))
            : new TimeSpan(0, a, b);
    }

    // ---- Passages ----

    // Consecutive turns of one speaker are one passage, with the offset of its first turn; a turn with no speaker continues
    // the passage before it, and is skipped when there is none (a header).
    private static List<Passage> Merged(IEnumerable<Turn> turns)
    {
        var passages = new List<Passage>();
        foreach (var turn in turns)
        {
            var last = passages.Count > 0 ? passages[^1] : null;
            if (last is not null && (turn.Speaker is null || string.Equals(turn.Speaker, last.Speaker, StringComparison.Ordinal)))
            {
                passages[^1] = last with { Text = Joined(last.Text, turn.Text) };
            }
            else if (turn.Speaker is not null)
            {
                passages.Add(new Passage(passages.Count + 1, turn.Speaker, turn.Offset, turn.Text));
            }
        }

        return passages;
    }

    private static string Joined(string before, string more) =>
        before.Length == 0 ? more : more.Length == 0 ? before : before + " " + more;

    // "Family, Given" (exactly one comma), as the calendar and Teams write a name, becomes "Given Family"; any other name is
    // kept as written.
    internal static string SpeakerName(string written)
    {
        var parts = written.Split(',');
        return parts.Length == 2 && parts[0].Trim().Length > 0 && parts[1].Trim().Length > 0
            ? $"{parts[1].Trim()} {parts[0].Trim()}"
            : written;
    }

    private sealed record Turn(string? Speaker, TimeSpan? Offset, string Text);

    // <v Name> or <v.class Name>, as WebVTT opens a voice span.
    [GeneratedRegex(@"<v(?:\.[^\s>]*)?\s+(?<name>[^>]*)>", RegexOptions.CultureInvariant)]
    private static partial Regex VoiceTag();

    // [mm:ss] or [h:mm:ss], and Fireflies' sentence ranges [mm:ss - mm:ss] or [hh:mm:ss - hh:mm:ss], whose start alone is kept.
    [GeneratedRegex(@"^\[(?<a>\d{1,2}):(?<b>\d{2})(?::(?<c>\d{2}))?(?:\s*-\s*\d{1,2}:\d{2}(?::\d{2})?)?\]\s*", RegexOptions.CultureInvariant)]
    private static partial Regex TimedLine();

    // A whole line: a name, a tab or two spaces or more, and an offset.
    [GeneratedRegex(@"^(?<name>\S.*?)(?:\t|\s{2,})(?<time>\d{1,2}:\d{2}(?::\d{2})?)$", RegexOptions.CultureInvariant)]
    private static partial Regex TeamsSpeakerLine();

    // The line Teams writes when someone starts or stops the transcription, in English as the user's download has it.
    [GeneratedRegex(@"^(?<name>\S.*) (?:started|stopped) transcription$", RegexOptions.CultureInvariant)]
    private static partial Regex TeamsTranscription();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();
}
