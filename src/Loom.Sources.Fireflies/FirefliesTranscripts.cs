using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Loom.Cli.ClaudeCode;
using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;

namespace Loom.Sources.Fireflies;

/// <summary>The Fireflies transcripts' settings.</summary>
/// <param name="Model">
/// The model every call is pinned to: <c>Operations:ReadFireflies:Model</c>, by default the calendar read's.
/// </param>
/// <param name="ProjectsFolder">
/// Claude Code's projects folder, where it writes a tool result too large for the stream: loom reads such a file only
/// from the folder of its own call, and deletes it.
/// </param>
public sealed record FirefliesTranscriptsOptions(string Model, string ProjectsFolder);

/// <summary>
/// The Fireflies transcript of one meeting through Claude Code's Fireflies connector:
/// <c>claude -p</c> calls in stream mode through the read-only connector every connector read shares, the two read tools
/// alone allowed and every other tool and server denied. The first call lists the meetings of the event's day,
/// <c>fireflies_get_transcripts</c>, one page of 50 a call until a page comes back short; loom matches
/// the meeting in the raw results; the second call reads exactly the one matched, <c>fireflies_get_transcript</c>, with the
/// id loom passes. A check is the list alone. Each call is checked by code: exactly one call, of its tool, with exactly its
/// arguments.
/// </summary>
/// <remarks>
/// Nothing of the list is kept but each item's id, title, start, length and meeting link, and nothing of the transcript but
/// its sentence lines: the header lines, the summaries and the participants are read past. A failure's
/// detail never quotes a result.
/// </remarks>
public sealed partial class FirefliesTranscripts : ITranscriptSource
{
    /// <summary>The connector's name as claude.ai gives it.</summary>
    public const string Server = "Fireflies";

    /// <summary>The prefix of the Fireflies connector's tools in Claude Code.</summary>
    public const string ServerPrefix = "mcp__claude_ai_Fireflies__";

    /// <summary>The tool that lists the meetings of a day.</summary>
    public const string ListTool = ServerPrefix + "fireflies_get_transcripts";

    /// <summary>The tool that reads one meeting's transcript.</summary>
    public const string ReadTool = ServerPrefix + "fireflies_get_transcript";

    // The list's largest page (its own description).
    private const int PageSize = 50;

    // Pages one list may read before it gives up: 500 recordings in one day is beyond any real day.
    private const int MostPages = 10;

    private const string Done = " Call nothing else. Do not summarize or restate any data. When finished, reply with exactly: DONE";

    // How far from the event's start the recording loom takes may start.
    private static readonly TimeSpan StartTolerance = TimeSpan.FromMinutes(15);

    private readonly ReadOnlyConnector _connector;

    public FirefliesTranscripts(ClaudeCodeRunner runner, FirefliesTranscriptsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _connector = new ReadOnlyConnector(runner, options.Model, Server, [ListTool, ReadTool], options.ProjectsFolder);
    }

    public SourceKey Name { get; } = new("fireflies-transcripts");

    public string DisplayName => "Fireflies transcripts";

    public async Task<TranscriptRead> ReadAsync(WatchedMeeting meeting, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(meeting);
        if ((await _connector.EnsureProbedAsync(cancellationToken).ConfigureAwait(false)).ToSource() is { } probe)
        {
            return new TranscriptRead(TranscriptReadOutcome.Failed, [], probe, []);
        }

        var calls = new List<ProviderCall>();
        var (item, listFailure) = await FindAsync(meeting, calls, cancellationToken).ConfigureAwait(false);
        if (listFailure is not null)
        {
            return new TranscriptRead(TranscriptReadOutcome.Failed, [], listFailure, [.. calls]);
        }

        if (item is null)
        {
            return TranscriptRead.NotYet([.. calls]);
        }

        var (result, readFailure) = await CallOnceAsync(
            $"Call the Fireflies fireflies_get_transcript tool once, with exactly these arguments and no other: {new JsonObject { ["transcriptId"] = item.Id }.ToJsonString()}.",
            ReadTool,
            input => AsksTranscript(input, item.Id),
            "the meeting's transcript",
            calls,
            cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            return new TranscriptRead(TranscriptReadOutcome.Failed, [], readFailure, [.. calls]);
        }

        var sentences = _connector.Oversized.Read<string?>(result.Texts, texts => Sentences(string.Concat(texts)), _ => null);
        if (sentences is null)
        {
            return TranscriptRead.Failed(
                SourceFailureKind.FormatNotUnderstood, "the meeting's transcript was saved to a file loom could not read from its own call folder", [.. calls]);
        }

        return sentences.Length == 0
            ? TranscriptRead.NotYet([.. calls])
            : TranscriptRead.Found([new TeamsTranscript(item.Id, item.Start, null, sentences)], [.. calls]);
    }

    // NOTE: each try and each check lists the meeting's day again, so with Fireflies as the primary source N meetings of one
    // day cost N identical lists per poll; one list per day and poll, kept for that poll, would cost
    // one. The check also answers `has_it` from the list alone: a recording still live, or with no sentence yet, is offered
    // and the one look then finds nothing.
    public async Task<TranscriptCheck> CheckAsync(WatchedMeeting meeting, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(meeting);
        if ((await _connector.EnsureProbedAsync(cancellationToken).ConfigureAwait(false)).ToSource() is { } probe)
        {
            return new TranscriptCheck(OtherSourceAnswer.Unknown, probe, []);
        }

        var calls = new List<ProviderCall>();
        var (item, failure) = await FindAsync(meeting, calls, cancellationToken).ConfigureAwait(false);
        return failure is not null ? new TranscriptCheck(OtherSourceAnswer.Unknown, failure, [.. calls])
            : item is null ? TranscriptCheck.None([.. calls])
            : TranscriptCheck.HasIt([.. calls]);
    }

    // The meeting among the day's recordings: every page of the list of the meeting's start date
    // in UTC, then the match; null when none matches, or the failure of the first call that failed.
    private async Task<(Recording? Item, SourceFailure? Failure)> FindAsync(WatchedMeeting meeting, List<ProviderCall> calls, CancellationToken cancellationToken)
    {
        var day = meeting.Start.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var recordings = new List<Recording>();
        for (var page = 0; page < MostPages; page++)
        {
            var skip = page * PageSize;
            var (result, failure) = await CallOnceAsync(
                $"Call the Fireflies fireflies_get_transcripts tool once, with exactly these arguments and no other: {ListArguments(day, skip).ToJsonString()}.",
                ListTool,
                input => AsksList(input, day, skip),
                "the meetings of the day",
                calls,
                cancellationToken).ConfigureAwait(false);
            if (result is null)
            {
                return (null, failure);
            }

            var read = _connector.Oversized.Read(result.Texts, texts => Recordings(string.Concat(texts)), notRead => new Parsed(null, notRead));
            if (read.Items is not { } items)
            {
                return (null, new SourceFailure(SourceFailureKind.FormatNotUnderstood, read.Failure!));
            }

            recordings.AddRange(items);
            if (items.Count < PageSize)
            {
                return (Match(meeting, recordings), null);
            }
        }

        return (null, new SourceFailure(
            SourceFailureKind.FormatNotUnderstood,
            string.Create(CultureInfo.InvariantCulture, $"the meetings of the day did not end after {MostPages} pages of {PageSize}")));
    }

    // The recording of the meeting (as its tests fix it): of the recordings of its Teams chat's
    // thread (or, for a meeting with no thread, of its subject as title, ignoring case) that overlap its time, the longest,
    // taken when it started within 15 minutes of the meeting's start. The longest first, then its start: a short recording
    // made during a meeting belongs to that meeting, and never stands for another occurrence starting near it.
    private static Recording? Match(WatchedMeeting meeting, List<Recording> recordings)
    {
        var longest = recordings
            .Where(r => meeting.ChatThread is { } thread
                ? r.Link is { } link && string.Equals(ThreadOf(link), thread, StringComparison.Ordinal)
                : string.Equals(r.Title?.Trim(), meeting.Subject.Trim(), StringComparison.OrdinalIgnoreCase))
            // NOTE: an item with no `duration` reads as 0 minutes long, so a recording started a little before the event is
            // not taken. Fireflies is expected to give every item one.
            .Where(r => r.Start <= meeting.End && r.Start + r.Length >= meeting.Start)
            .OrderByDescending(r => r.Length)
            .FirstOrDefault();
        return longest is not null && (longest.Start - meeting.Start).Duration() <= StartTolerance ? longest : null;
    }

    // The chat thread a Teams join link names: its path segment 19:meeting_…@thread.v2, written plain or percent-encoded.
    private static string? ThreadOf(string link) =>
        Uri.UnescapeDataString(link).Split('/')
            .FirstOrDefault(s => s.StartsWith("19:", StringComparison.Ordinal) && s.EndsWith("@thread.v2", StringComparison.Ordinal));

    // One call that may call its tool once with what loom asked, checked by code: exactly one
    // call of that tool, its arguments as asked, with a result that is not a tool error. Every argument is loom's, never the
    // model's: the day, the page, the id matched in the list's raw result.
    private async Task<(ClaudeCodeToolResult? Result, SourceFailure? Failure)> CallOnceAsync(
        string ask, string tool, Func<string, bool> asked, string what, List<ProviderCall> calls, CancellationToken cancellationToken)
    {
        static (ClaudeCodeToolResult?, SourceFailure?) NotUnderstood(string detail) =>
            (null, new SourceFailure(SourceFailureKind.FormatNotUnderstood, detail));

        var call = await _connector.CallAsync(ask + Done, cancellationToken).ConfigureAwait(false);
        var (events, failure) = _connector.Checked(call, calls);
        if (events is null)
        {
            return (null, failure);
        }

        var used = events.ToolCalls;
        if (used.Any(c => c.Name != tool))
        {
            return NotUnderstood($"the call used another tool than the one asked, asking {what}");
        }

        if (used.Count == 0)
        {
            return NotUnderstood($"the call stopped before asking {what}");
        }

        if (used.Count > 1 || !asked(used[0].Input))
        {
            return NotUnderstood($"the call asked something other than {what}");
        }

        if (used[0].Result is not { } result)
        {
            return NotUnderstood($"{what} came with no result");
        }

        return result.IsError ? (null, _connector.ToolError(used[0]).ToSource()) : (result, null);
    }

    // The list's arguments: the day as both dates, a page of 50, JSON, and from the second page on the
    // items already read as skip; nothing else.
    private static JsonObject ListArguments(string day, int skip)
    {
        var arguments = new JsonObject { ["fromDate"] = day, ["toDate"] = day, ["limit"] = PageSize, ["format"] = "json" };
        if (skip > 0)
        {
            arguments["skip"] = skip;
        }

        return arguments;
    }

    // The list's arguments exactly as loom gave them, compared by code.
    private static bool AsksList(string input, string day, int skip) =>
        Object(input) is { } root
        && root.EnumerateObject().Count() == (skip > 0 ? 5 : 4)
        && Text(root, "fromDate") == day
        && Text(root, "toDate") == day
        && Number(root, "limit") == PageSize
        && Text(root, "format") == "json"
        && (skip == 0 || Number(root, "skip") == skip);

    // The read's one argument, the id loom matched.
    private static bool AsksTranscript(string input, string id) =>
        Object(input) is { } root && root.EnumerateObject().Count() == 1 && Text(root, "transcriptId") == id;

    private static JsonElement? Object(string input)
    {
        try
        {
            using var document = JsonDocument.Parse(input);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The day's recordings: a JSON array of objects, each with its id and its dateString; its title, duration (minutes) and
    // meetingLink when given. Nothing else of an item is read. When nothing matched yet, Fireflies
    // answers an object holding the list as `data` beside a `warning` (a recording still being processed is not listed yet),
    // so the list is read from there too and the warning left out.
    private static Parsed Recordings(string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return new Parsed(null, "the meetings of the day are not JSON");
        }

        using (document)
        {
            var root = document.RootElement;
            var list = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) ? data : root;
            if (list.ValueKind != JsonValueKind.Array)
            {
                return new Parsed(null, "the meetings of the day are not a JSON array");
            }

            var items = new List<Recording>();
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || Text(item, "id") is not { Length: > 0 } id
                    || Text(item, "dateString") is not { } date
                    || !DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start))
                {
                    return new Parsed(null, "a meeting of the day lacks its id or its dateString");
                }

                var minutes = item.TryGetProperty("duration", out var duration) && duration.ValueKind == JsonValueKind.Number ? duration.GetDouble() : 0;
                items.Add(new Recording(id, Text(item, "title"), start, TimeSpan.FromMinutes(Math.Max(0, minutes)), Text(item, "meetingLink")));
            }

            return new Parsed(items, null);
        }
    }

    // The sentence lines of a transcript: every line after
    // "Sentences:" in the shape "[mm:ss - mm:ss] Family, Given: text", the first on the marker's own line; empty when the
    // meeting is still live ("Is Live: true") or has no sentence. The header lines, and the warning that some fields are
    // missing, are left out and fail nothing.
    private static string Sentences(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        if (lines.Any(l => LiveLine().IsMatch(l)))
        {
            return string.Empty;
        }

        var marker = Array.FindIndex(lines, l => l.TrimStart().StartsWith("Sentences:", StringComparison.Ordinal));
        if (marker < 0)
        {
            return string.Empty;
        }

        var first = lines[marker].TrimStart()["Sentences:".Length..];
        return string.Join("\n", lines.Skip(marker + 1).Prepend(first).Select(l => l.Trim()).Where(l => SentenceLine().IsMatch(l)));
    }

    private static string? Text(JsonElement element, string field) =>
        element.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Number(JsonElement element, string field) =>
        element.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    [GeneratedRegex(@"^\s*Is Live:\s*true\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex LiveLine();

    [GeneratedRegex(@"^\[\d{1,2}:\d{2}(?::\d{2})?\s*-\s*\d{1,2}:\d{2}(?::\d{2})?\]\s+\S", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceLine();

    // One recording of the list: what the match reads of an item.
    private sealed record Recording(string Id, string? Title, DateTimeOffset Start, TimeSpan Length, string? Link);

    // A page of the list, or why it is not understood.
    private sealed record Parsed(List<Recording>? Items, string? Failure);
}
