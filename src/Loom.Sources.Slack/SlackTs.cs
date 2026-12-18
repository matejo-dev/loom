using System.Globalization;

namespace Loom.Sources.Slack;

/// <summary>
/// A Slack message timestamp, <c>1700000000.000100</c>: the message's id within its channel and the instant it was
/// sent, in seconds and microseconds since 1970. Compared as a number.
/// </summary>
internal readonly record struct SlackTs(long Seconds, int Micros) : IComparable<SlackTs>
{
    public static SlackTs? TryParse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var dot = text.IndexOf('.', StringComparison.Ordinal);
        var whole = dot < 0 ? text : text[..dot];
        var fraction = dot < 0 ? "" : text[(dot + 1)..];
        if (fraction.Length > 6 || !long.TryParse(whole, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return null;
        }

        if (fraction.Length == 0)
        {
            return new SlackTs(seconds, 0);
        }

        return int.TryParse(fraction.PadRight(6, '0'), NumberStyles.None, CultureInfo.InvariantCulture, out var micros)
            ? new SlackTs(seconds, micros)
            : null;
    }

    /// <summary>The timestamp of an instant, to the microsecond.</summary>
    public static SlackTs Of(DateTimeOffset at)
    {
        var micros = (at.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;
        return new SlackTs(micros / 1_000_000, (int)(micros % 1_000_000));
    }

    public DateTimeOffset Instant => DateTimeOffset.FromUnixTimeSeconds(Seconds).AddTicks(Micros * 10L);

    public int CompareTo(SlackTs other) => Seconds != other.Seconds ? Seconds.CompareTo(other.Seconds) : Micros.CompareTo(other.Micros);

    public static bool operator <(SlackTs a, SlackTs b) => a.CompareTo(b) < 0;

    public static bool operator >(SlackTs a, SlackTs b) => a.CompareTo(b) > 0;

    public static bool operator <=(SlackTs a, SlackTs b) => a.CompareTo(b) <= 0;

    public static bool operator >=(SlackTs a, SlackTs b) => a.CompareTo(b) >= 0;

    public static SlackTs Max(SlackTs a, SlackTs b) => a >= b ? a : b;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Seconds}.{Micros:D6}");
}
