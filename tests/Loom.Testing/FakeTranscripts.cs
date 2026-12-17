using Loom.Core;
using Loom.Core.Extraction;
using Loom.Core.Intake;
using Loom.Core.MeetingMemory;

namespace Loom.Testing;

/// <summary>
/// A transcript source as a test scripts it: the Teams transcripts by default, or
/// Fireflies' (<see cref="Fireflies"/>). Each read of an event answers the next answer queued for that event, then the
/// event's own answer when one is set, then <see cref="Default"/>, no transcript yet; each check likewise, from its own
/// queue, then <see cref="DefaultCheck"/>, the meeting not held. It records the meeting of every read and of every check, in
/// order. Every answer it builds costs one <see cref="Call"/>.
/// </summary>
public sealed class FakeTranscripts : ITranscriptSource
{
    private readonly Dictionary<string, Queue<TranscriptRead>> _queued = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TranscriptRead> _always = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<TranscriptCheck>> _queuedChecks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TranscriptCheck> _alwaysChecks = new(StringComparer.Ordinal);
    private readonly List<WatchedMeeting> _reads = [];
    private readonly List<WatchedMeeting> _checks = [];
    private readonly Lock _lock = new();

    /// <summary>The Teams transcripts, on their own record <c>m365-transcripts</c>.</summary>
    public FakeTranscripts()
        : this(new SourceKey("m365-transcripts"), "Teams transcripts")
    {
    }

    private FakeTranscripts(SourceKey name, string displayName)
    {
        Name = name;
        DisplayName = displayName;
    }

    /// <summary>The Fireflies transcripts, on their own record <c>fireflies-transcripts</c>.</summary>
    public static FakeTranscripts Fireflies() => new(new SourceKey("fireflies-transcripts"), "Fireflies transcripts");

    public SourceKey Name { get; }

    public string DisplayName { get; }

    /// <summary>One call of the transcript read as the subscription reports it, on the calendar read's model.</summary>
    public static ProviderCall Call { get; } =
        new("ClaudeSubscription", ProviderBilling.Plan, ExtractionStatus.Ok, "claude-haiku-5-5", 14, 8200, 3100, 52, 0.006);

    /// <summary>What a read answers when nothing is set for its event: no transcript yet.</summary>
    public TranscriptRead Default { get; set; } = TranscriptRead.NotYet(Call);

    /// <summary>What a check answers when nothing is set for its event: the meeting is not held.</summary>
    public TranscriptCheck DefaultCheck { get; set; } = TranscriptCheck.None(Call);

    /// <summary>The event of every read, in order.</summary>
    public IReadOnlyList<string> Reads
    {
        get
        {
            lock (_lock)
            {
                return [.. _reads.Select(m => m.EventId)];
            }
        }
    }

    /// <summary>The meeting of every read, in order, as the core asked for it.</summary>
    public IReadOnlyList<WatchedMeeting> ReadMeetings
    {
        get
        {
            lock (_lock)
            {
                return [.. _reads];
            }
        }
    }

    /// <summary>The event of every check, in order.</summary>
    public IReadOnlyList<string> Checks
    {
        get
        {
            lock (_lock)
            {
                return [.. _checks.Select(m => m.EventId)];
            }
        }
    }

    /// <summary>The connector is gone.</summary>
    public static TranscriptRead NotAvailable { get; } =
        TranscriptRead.Failed(SourceFailureKind.NotAvailable, "the connector's read tools are not offered");

    /// <summary>A try stopped at its init because Claude Code offered a tool that is not a read.</summary>
    public static TranscriptRead NotReadOnly { get; } =
        TranscriptRead.Failed(SourceFailureKind.NotReadOnly, "Claude Code offered tools that are not reads: mcp__claude_ai_Microsoft_365__teams_send_chat_message");

    /// <summary>A check that found the connector gone.</summary>
    public static TranscriptCheck CheckNotAvailable { get; } =
        TranscriptCheck.Failed(SourceFailureKind.NotAvailable, "the connector's read tools are not offered");

    /// <summary>A meeting's one transcript, created at <paramref name="createdAt"/>.</summary>
    public static TranscriptRead Transcript(string content, DateTimeOffset createdAt, DateTimeOffset? endedAt = null) =>
        TranscriptRead.Found([new TeamsTranscript("tr-" + createdAt.ToUnixTimeSeconds(), createdAt, endedAt, content)], Call);

    /// <summary>A meeting's transcripts, in the order given.</summary>
    public static TranscriptRead Transcripts(params TeamsTranscript[] transcripts) => TranscriptRead.Found(transcripts, Call);

    /// <summary>No transcript yet.</summary>
    public static TranscriptRead NotYet { get; } = TranscriptRead.NotYet(Call);

    /// <summary>The meeting was not online.</summary>
    public static TranscriptRead NotOnline { get; } = TranscriptRead.NotOnline(Call);

    /// <summary>The source holds the meeting.</summary>
    public static TranscriptCheck HasIt { get; } = TranscriptCheck.HasIt(Call);

    /// <summary>The source does not hold the meeting.</summary>
    public static TranscriptCheck HasNone { get; } = TranscriptCheck.None(Call);

    /// <summary>Queues the answers of the next reads of <paramref name="eventId"/>.</summary>
    public FakeTranscripts Then(string eventId, params TranscriptRead[] answers)
    {
        lock (_lock)
        {
            Enqueue(_queued, eventId, answers);
        }

        return this;
    }

    /// <summary>Every read of <paramref name="eventId"/> with nothing queued answers <paramref name="answer"/>.</summary>
    public FakeTranscripts Always(string eventId, TranscriptRead answer)
    {
        lock (_lock)
        {
            _always[eventId] = answer;
        }

        return this;
    }

    /// <summary>Queues the answers of the next checks of <paramref name="eventId"/>.</summary>
    public FakeTranscripts ThenCheck(string eventId, params TranscriptCheck[] answers)
    {
        lock (_lock)
        {
            Enqueue(_queuedChecks, eventId, answers);
        }

        return this;
    }

    /// <summary>Every check of <paramref name="eventId"/> with nothing queued answers <paramref name="answer"/>.</summary>
    public FakeTranscripts AlwaysCheck(string eventId, TranscriptCheck answer)
    {
        lock (_lock)
        {
            _alwaysChecks[eventId] = answer;
        }

        return this;
    }

    /// <summary>How many reads were made of <paramref name="eventId"/>.</summary>
    public int ReadsOf(string eventId) => Reads.Count(r => string.Equals(r, eventId, StringComparison.Ordinal));

    /// <summary>How many checks were made of <paramref name="eventId"/>.</summary>
    public int ChecksOf(string eventId) => Checks.Count(r => string.Equals(r, eventId, StringComparison.Ordinal));

    public Task<TranscriptRead> ReadAsync(WatchedMeeting meeting, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(meeting);
        lock (_lock)
        {
            _reads.Add(meeting);
            if (_queued.TryGetValue(meeting.EventId, out var queue) && queue.Count > 0)
            {
                return Task.FromResult(queue.Dequeue());
            }

            return Task.FromResult(_always.TryGetValue(meeting.EventId, out var always) ? always : Default);
        }
    }

    public Task<TranscriptCheck> CheckAsync(WatchedMeeting meeting, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(meeting);
        lock (_lock)
        {
            _checks.Add(meeting);
            if (_queuedChecks.TryGetValue(meeting.EventId, out var queue) && queue.Count > 0)
            {
                return Task.FromResult(queue.Dequeue());
            }

            return Task.FromResult(_alwaysChecks.TryGetValue(meeting.EventId, out var always) ? always : DefaultCheck);
        }
    }

    private static void Enqueue<T>(Dictionary<string, Queue<T>> queues, string eventId, T[] answers)
    {
        if (!queues.TryGetValue(eventId, out var queue))
        {
            queue = new Queue<T>();
            queues[eventId] = queue;
        }

        foreach (var answer in answers)
        {
            queue.Enqueue(answer);
        }
    }
}
