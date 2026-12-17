using System.Text.Json;
using Loom.Cli.ClaudeCode;
using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;

namespace Loom.Sources.M365;

/// <summary>The Teams transcripts' settings.</summary>
/// <param name="Model">The model every call is pinned to: the calendar read's (<c>Operations:ReadCalendar:Model</c>).</param>
/// <param name="ProjectsFolder">
/// Claude Code's projects folder, where it writes a tool result too large for the stream: loom reads such a file
/// only from the folder of its own call, and deletes it.
/// </param>
public sealed record M365TranscriptsOptions(string Model, string ProjectsFolder);

/// <summary>
/// The Teams transcript of one meeting through Claude Code's Microsoft 365 connector:
/// two <c>claude -p</c> calls in stream mode per try, each of which may call <c>read_resource</c> and nothing else, read-only
/// by a deny list built from what the connector offers. The first reads the event's resource; loom takes its
/// <c>meetingTranscriptUrl</c> from the raw tool result, or from the file a large result was saved to, never from the
/// model's answer, and the second reads exactly that URI. Each call is checked to have read its one URI and nothing else.
/// </summary>
/// <remarks>
/// Two calls: if one call passed the link on, a large meeting's event details could be too large for the stream, so
/// the model would never see the link and the read would fail at every poll.
/// Nothing of the event's details is kept but its <c>meetingTranscriptUrl</c>, and nothing of the transcripts' answer but
/// each transcript's id, creation, end and content: the invite's body, the attendees' answers and the transcript's own
/// <c>meeting</c> object are read past. A failure's detail never
/// quotes a result, so that no transcript reaches the source's record.
/// </remarks>
public sealed class M365Transcripts(ClaudeCodeRunner runner, M365TranscriptsOptions options) : ITranscriptSource
{
    /// <summary>The one tool a read may call.</summary>
    public const string ReadResourceTool = M365Calendar.ServerPrefix + "read_resource";

    private const string EventDetails = "the meeting's calendar event";
    private const string MeetingTranscripts = "the meeting's transcripts";

    private readonly ReadOnlyConnector _connector = ConnectorAnswers.Of(runner, options.Model, ReadResourceTool, options.ProjectsFolder);

    public SourceKey Name { get; } = new("m365-transcripts");

    public string DisplayName => "Teams transcripts";

    /// <summary>The URI of the calendar event's resource: its id escaped as RFC 3986 asks.</summary>
    public static string EventUri(string eventId) => "calendar:///events/" + Uri.EscapeDataString(eventId);

    /// <summary>
    /// Whether Teams holds the meeting's transcript, asked when Fireflies came first and had none: Teams has no call that says so without reading it, so a check is one try of
    /// <see cref="ReadAsync"/> whose transcript is not kept. A meeting that was not online, or has no transcript yet, is one
    /// Teams does not hold.
    /// </summary>
    public async Task<TranscriptCheck> CheckAsync(WatchedMeeting meeting, CancellationToken cancellationToken)
    {
        var read = await ReadAsync(meeting, cancellationToken).ConfigureAwait(false);
        return read.Outcome switch
        {
            TranscriptReadOutcome.Found => new TranscriptCheck(OtherSourceAnswer.HasIt, null, read.Calls),
            TranscriptReadOutcome.Failed => new TranscriptCheck(OtherSourceAnswer.Unknown, read.Failure, read.Calls),
            _ => new TranscriptCheck(OtherSourceAnswer.None, null, read.Calls),
        };
    }

    public async Task<TranscriptRead> ReadAsync(WatchedMeeting meeting, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(meeting);
        var eventId = meeting.EventId;
        if ((await _connector.EnsureProbedAsync(cancellationToken).ConfigureAwait(false)).ToSource() is { } probe)
        {
            return new TranscriptRead(TranscriptReadOutcome.Failed, [], probe, []);
        }

        var calls = new List<ProviderCall>();
        TranscriptRead Failed(SourceFailure failure) => new(TranscriptReadOutcome.Failed, [], failure, [.. calls]);
        TranscriptRead NotUnderstood(string detail) => TranscriptRead.Failed(SourceFailureKind.FormatNotUnderstood, detail, [.. calls]);

        var details = await ReadOneAsync(EventUri(eventId), EventDetails, calls, cancellationToken).ConfigureAwait(false);
        if (details.Failure is { } eventFailure)
        {
            return Failed(eventFailure);
        }

        var url = _connector.Oversized.Read(details.Result!.Texts, TranscriptUrl, notRead => new Parsed<string>(null, notRead));
        if (url.Failure is { } notRead)
        {
            return NotUnderstood(notRead);
        }

        if (url.Value is not { } transcriptUrl)
        {
            return TranscriptRead.NotOnline([.. calls]);
        }

        var answer = await ReadOneAsync(transcriptUrl, MeetingTranscripts, calls, cancellationToken).ConfigureAwait(false);
        if (answer.Failure is { } transcriptsFailure)
        {
            return Failed(transcriptsFailure);
        }

        var transcripts = _connector.Oversized.Read(answer.Result!.Texts, Transcripts, reason => new Parsed<List<TeamsTranscript>>(null, reason));
        return transcripts switch
        {
            { Failure: { } failure } => NotUnderstood(failure),
            { Value: { Count: > 0 } found } => TranscriptRead.Found(found, [.. calls]),
            _ => TranscriptRead.NotYet([.. calls]),
        };
    }

    // One call asked to read `uri` and nothing else, checked by code: exactly one
    // read_resource call, of exactly that string (ordinal, query included), with a result that is not a tool error. The URI
    // is always loom's, never the model's: the event's, or the link loom read from the event's raw result.
    private async Task<(ClaudeCodeToolResult? Result, SourceFailure? Failure)> ReadOneAsync(
        string uri, string what, List<ProviderCall> calls, CancellationToken cancellationToken)
    {
        static (ClaudeCodeToolResult?, SourceFailure?) NotUnderstood(string detail) =>
            (null, new SourceFailure(SourceFailureKind.FormatNotUnderstood, detail));

        var call = await _connector.CallAsync(Prompt(uri), cancellationToken).ConfigureAwait(false);
        var (events, failure) = _connector.Checked(call, calls);
        if (events is null)
        {
            return (null, failure);
        }

        var reads = events.ToolCalls;
        if (reads.Any(r => r.Name != ReadResourceTool))
        {
            return NotUnderstood("the call used a tool other than read_resource");
        }

        if (reads.Count == 0)
        {
            return NotUnderstood($"the call stopped before reading {what}");
        }

        if (reads.Count > 1 || !string.Equals(UriOf(reads[0]), uri, StringComparison.Ordinal))
        {
            return NotUnderstood($"the call read something other than {what}");
        }

        if (reads[0].Result is not { } result)
        {
            return NotUnderstood($"{what} came with no result");
        }

        return result.IsError ? (null, _connector.ToolError(reads[0]).ToSource()) : (result, null);
    }

    // The URI is loom's: the model is told to pass it verbatim, an occurrence's start and end included, and the code holds it to that.
    private static string Prompt(string uri) =>
        $"Call the Microsoft 365 read_resource tool once, with uri '{uri}', verbatim, its query string included. Read nothing else. Do not summarize or restate any data. When finished, reply with exactly: DONE";

    private static string? UriOf(ClaudeCodeToolCall read)
    {
        using var input = JsonDocument.Parse(read.Input);
        return input.RootElement.ValueKind == JsonValueKind.Object
            && input.RootElement.TryGetProperty("uri", out var uri)
            && uri.ValueKind == JsonValueKind.String
                ? uri.GetString()
                : null;
    }

    // The event's details: one JSON object, of which only meetingTranscriptUrl is read; a null value when it has none.
    private static Parsed<string> TranscriptUrl(IReadOnlyList<string> texts) =>
        Object(texts, "the calendar event's details", root =>
            root.TryGetProperty("meetingTranscriptUrl", out var url) && url.ValueKind == JsonValueKind.String
                && url.GetString() is { Length: > 0 } text
                    ? new Parsed<string>(text, null)
                    : new Parsed<string>(null, null));

    // The transcripts' answer: {meeting, transcripts: [...]}, or {note, meeting, transcripts: []} when there is none yet.
    private static Parsed<List<TeamsTranscript>> Transcripts(IReadOnlyList<string> texts) =>
        Object(texts, "the meeting's transcripts", root =>
        {
            if (!root.TryGetProperty("transcripts", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return new Parsed<List<TeamsTranscript>>(null, "the meeting's transcripts hold no transcripts list");
            }

            var list = new List<TeamsTranscript>();
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || Text(item, "id") is not { } id
                    || Instant(item, "createdDateTime") is not { } created
                    || Text(item, "content") is not { } content)
                {
                    return new Parsed<List<TeamsTranscript>>(null, "a transcript lacks its id, its createdDateTime or its content");
                }

                list.Add(new TeamsTranscript(id, created, Instant(item, "endDateTime"), content));
            }

            return new Parsed<List<TeamsTranscript>>(list, null);
        });

    // A result's texts read as one JSON object, a text block or several; none of the text goes into the failure.
    private static Parsed<T> Object<T>(IReadOnlyList<string> texts, string what, Func<JsonElement, Parsed<T>> read)
        where T : class
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(string.Concat(texts));
        }
        catch (JsonException)
        {
            return new Parsed<T>(null, what + " are not JSON");
        }

        using (document)
        {
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? read(document.RootElement)
                : new Parsed<T>(null, what + " are not a JSON object");
        }
    }

    private static string? Text(JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Instant(JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var at)
            ? at
            : null;

    // What a result held, or why it is not understood.
    private sealed record Parsed<T>(T? Value, string? Failure)
        where T : class;
}
