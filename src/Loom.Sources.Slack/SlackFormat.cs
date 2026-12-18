using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Loom.Sources.Slack;

/// <summary>
/// The Slack connector's answers read as data. The connector answers JSON whose fields hold text written for a reader:
/// <c>slack_read_channel</c> and <c>slack_read_thread</c> a <c>messages</c> text and a <c>pagination_info</c> text,
/// <c>slack_read_user_profile</c> and <c>slack_list_user_channels</c> a <c>result</c> text. Each message gives its author's
/// name, address and member id, its time, its timestamp, its text quoted line by line, and on a thread's first message a
/// line counting the replies. Anything else is a format loom does not understand, and the read fails saying so.
/// </summary>
internal static partial class SlackFormat
{
    private const string ThreadLine = "Thread: ";

    /// <summary>A channel page or a thread page, checked against the channel asked.</summary>
    /// <exception cref="FormatException">The answer is not in the shape loom reads.</exception>
    public static SlackPage Page(SlackRead read, string json)
    {
        ArgumentNullException.ThrowIfNull(read);
        var (messages, pagination) = Fields(json, "messages", "pagination_info");
        var lines = messages.ReplaceLineEndings("\n").Split('\n');
        var channel = ChannelLine().Match(lines.Length > 0 ? lines[0] : "");
        if (!channel.Success || !string.Equals(channel.Groups["id"].Value, read.Channel, StringComparison.Ordinal))
        {
            throw new FormatException("The Slack connector's page does not start with the channel asked.");
        }

        var drafts = new List<Draft>();
        Draft? current = null;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (MessageHeader().Match(line) is { Success: true } header)
            {
                current = new Draft { Who = header.Groups["who"].Value, Id = header.Groups["id"].Value, Time = header.Groups["time"].Value, Zone = header.Groups["zone"].Value };
                drafts.Add(current);
            }
            else if (line.StartsWith("=== THREAD PARENT MESSAGE", StringComparison.Ordinal) || ReplyHeader().IsMatch(line))
            {
                current = new Draft();
                drafts.Add(current);
            }
            else if (current is null)
            {
                continue;
            }
            else if (line.StartsWith("From: ", StringComparison.Ordinal) && current.Lines.Count == 0 && FromLine().Match(line[6..]) is { Success: true } from)
            {
                (current.Who, current.Id) = (from.Groups["who"].Value, from.Groups["id"].Value);
            }
            else if (line.StartsWith("Time: ", StringComparison.Ordinal) && current.Lines.Count == 0 && TimeText().Match(line[6..]) is { Success: true } time)
            {
                (current.Time, current.Zone) = (time.Groups["time"].Value, time.Groups["zone"].Value);
            }
            else if (line.StartsWith("Message TS: ", StringComparison.Ordinal) && current.Ts is null)
            {
                current.Ts = SlackTs.TryParse(line["Message TS: ".Length..].Trim())
                    ?? throw new FormatException("The Slack connector gave a message timestamp loom does not read.");
            }
            else if (line.StartsWith("> ", StringComparison.Ordinal) || line == ">")
            {
                current.Lines.Add(line.Length > 2 ? line[2..] : "");
            }
            else if (line.StartsWith("=== THREAD REPLIES", StringComparison.Ordinal))
            {
                current = null;
            }
        }

        var offsets = Offsets(drafts);
        var posts = drafts.Select(draft => draft.Post(offsets)).ToList();
        return new SlackPage(read, channel.Groups["name"].Value, posts, Cursor(pagination), null);
    }

    /// <summary>The user, from the detailed profile.</summary>
    /// <exception cref="FormatException">The answer is not in the shape loom reads.</exception>
    public static SlackMe Me(string json)
    {
        var (result, _) = Fields(json, "result", null);
        string? Field(string name) => result.ReplaceLineEndings("\n").Split('\n')
            .FirstOrDefault(line => line.StartsWith(name + ":", StringComparison.Ordinal))?[(name.Length + 1)..].Trim();
        var id = Field("User ID");
        if (string.IsNullOrEmpty(id) || !MemberId().IsMatch(id))
        {
            throw new FormatException("The Slack connector's profile gives no member id.");
        }

        var name = new[] { Field("Real Name"), Field("Display Name"), Field("Username") }
            .Select(n => n is null ? null : SlackText.Visible(n))
            .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
        return new SlackMe(id, name ?? SlackPost.UnknownAuthor);
    }

    /// <summary>The channels of a listing, each its name and its id.</summary>
    /// <exception cref="FormatException">The answer is not in the shape loom reads.</exception>
    public static IReadOnlyList<SlackChannel> Channels(string json)
    {
        var (result, _) = Fields(json, "result", null);
        var channels = new List<SlackChannel>();
        string? name = null;
        foreach (var line in result.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith("### #", StringComparison.Ordinal))
            {
                name = line[5..].Trim();
            }
            else if (name is not null && ChannelIdLine().Match(line) is { Success: true } id)
            {
                channels.Add(new SlackChannel(id.Groups["id"].Value, name));
                name = null;
            }
        }

        return channels;
    }

    private static (string First, string Second) Fields(string json, string first, string? second)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(first, out var a) || a.ValueKind != JsonValueKind.String)
            {
                throw new FormatException($"The Slack connector's answer has no {first} text.");
            }

            var b = second is not null && root.TryGetProperty(second, out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "";
            return (a.GetString()!, b);
        }
        catch (JsonException ex)
        {
            throw new FormatException("The Slack connector's answer is not JSON.", ex);
        }
    }

    private static string? Cursor(string pagination) => CursorText().Match(pagination) is { Success: true } m ? m.Groups["cursor"].Value : null;

    // Each zone abbreviation's offset, from the messages of the page: their written time against their timestamp.
    private static Dictionary<string, TimeSpan> Offsets(List<Draft> drafts)
    {
        var offsets = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        foreach (var draft in drafts)
        {
            if (draft.Ts is { } ts && draft.Zone is { } zone && LocalTime(draft.Time) is { } local)
            {
                var minutes = Math.Round((local - ts.Instant.UtcDateTime).TotalMinutes / 15) * 15;
                offsets.TryAdd(zone, TimeSpan.FromMinutes(minutes));
            }
        }

        return offsets;
    }

    private static DateTime? LocalTime(string? text) =>
        DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

    private sealed class Draft
    {
        public string? Who { get; set; }
        public string? Id { get; set; }
        public string? Time { get; set; }
        public string? Zone { get; set; }
        public SlackTs? Ts { get; set; }
        public List<string> Lines { get; } = [];

        public SlackPost Post(Dictionary<string, TimeSpan> offsets)
        {
            var ts = Ts ?? throw new FormatException("A message of the Slack connector's page has no timestamp.");
            var lines = Lines;
            var (replies, latest) = (0, (DateTimeOffset?)null);
            if (lines.Count > 0 && ThreadInfo().Match(lines[^1]) is { Success: true } thread)
            {
                lines = lines[..^1];
                replies = int.Parse(thread.Groups["count"].Value, CultureInfo.InvariantCulture);
                if (LocalTime(thread.Groups["time"].Value) is { } local && offsets.TryGetValue(thread.Groups["zone"].Value, out var offset))
                {
                    latest = new DateTimeOffset(local, offset);
                }
            }

            var who = WhoText().Match(Who ?? "");
            var name = SlackText.Visible(who.Success ? who.Groups["name"].Value : Who ?? "").Trim();
            return new SlackPost(
                ts,
                string.IsNullOrEmpty(Id) ? null : Id,
                name.Length == 0 ? SlackPost.UnknownAuthor : name,
                who.Success && who.Groups["email"].Success ? who.Groups["email"].Value : null,
                lines,
                replies,
                latest);
        }
    }

    [GeneratedRegex(@"^Channel: #(?<name>\S+) \((?<id>[A-Z0-9]+)\)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelLine();

    [GeneratedRegex(@"^=== Message from (?<who>.*?)(?: \((?<id>[A-Z0-9]+)\))? at (?<time>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d) (?<zone>\S+) ===\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex MessageHeader();

    [GeneratedRegex(@"^--- Reply \d+ of \d+ ---\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ReplyHeader();

    [GeneratedRegex(@"^(?<who>.*?)(?: \((?<id>[A-Z0-9]+)\))?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex FromLine();

    [GeneratedRegex(@"^(?<time>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d) (?<zone>\S+)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex TimeText();

    [GeneratedRegex(@"^(?<name>.*?)(?: <(?<email>[^<>\s]+@[^<>\s]+)>)?$", RegexOptions.CultureInvariant)]
    private static partial Regex WhoText();

    [GeneratedRegex(@"^" + ThreadLine + @"(?<count>\d+) repl(?:y|ies) \(latest: (?<time>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d) (?<zone>\S+)\)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ThreadInfo();

    [GeneratedRegex(@"cursor: `(?<cursor>[^`]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex CursorText();

    [GeneratedRegex(@"^- \*\*ID:\*\* (?<id>[A-Z0-9]+)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelIdLine();

    [GeneratedRegex(@"^[UW][A-Z0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex MemberId();
}
