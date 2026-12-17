using Loom.Sources.M365;

namespace Loom.Contracts.Tests.M365;

/// <summary>
/// The calendar's time pairs, a wall-clock time and the zone it is in, as instants: UTC as the
/// connector gives them, a zone with summer time on both sides of each change, and what is not a time or not a known zone.
/// </summary>
public class CalendarTimeTests
{
    [Fact]
    public void A_utc_pair_with_seven_decimals_is_that_instant()
    {
        Assert.Equal(
            new DateTimeOffset(2026, 11, 25, 9, 0, 0, TimeSpan.Zero),
            CalendarTime.ToInstant("2026-11-25T09:00:00.0000000", "UTC", M365Fixture.FindZone));
    }

    [Theory]
    [InlineData("2026-07-15T10:00:00.0000000", "2026-07-15T08:00:00Z")]
    [InlineData("2026-11-25T10:00:00.0000000", "2026-11-25T09:00:00Z")]
    [InlineData("2026-03-29T01:59:00.0000000", "2026-03-29T00:59:00Z")]
    [InlineData("2026-03-29T03:00:00.0000000", "2026-03-29T01:00:00Z")]
    [InlineData("2026-10-25T03:00:00.0000000", "2026-10-25T02:00:00Z")]
    public void A_pair_in_a_zone_with_summer_time_takes_the_offset_of_its_date(string wallClock, string instant)
    {
        Assert.Equal(
            DateTimeOffset.Parse(instant, System.Globalization.CultureInfo.InvariantCulture),
            CalendarTime.ToInstant(wallClock, "W. Europe Standard Time", M365Fixture.FindZone));
    }

    [Theory]
    [InlineData("2026-03-29T02:30:00.0000000", "2026-03-29T01:30:00Z")]
    [InlineData("2026-10-25T02:30:00.0000000", "2026-10-25T01:30:00Z")]
    public void A_time_skipped_or_repeated_by_a_change_takes_the_standard_offset(string wallClock, string instant)
    {
        Assert.Equal(
            DateTimeOffset.Parse(instant, System.Globalization.CultureInfo.InvariantCulture),
            CalendarTime.ToInstant(wallClock, "W. Europe Standard Time", M365Fixture.FindZone));
    }

    [Theory]
    [InlineData("tomorrow at ten", "UTC")]
    [InlineData("2026-11-25T09:00:00.0000000", "Atlantis Standard Time")]
    [InlineData("", "UTC")]
    public void What_is_not_a_time_or_not_a_known_zone_has_no_instant(string wallClock, string zone)
    {
        Assert.Null(CalendarTime.ToInstant(wallClock, zone, M365Fixture.FindZone));
    }

    [Fact]
    public void The_system_knows_utc_on_every_platform()
    {
        Assert.Equal(TimeSpan.Zero, CalendarTime.SystemZone("UTC")!.BaseUtcOffset);
        Assert.Null(CalendarTime.SystemZone("Atlantis Standard Time"));
    }
}
