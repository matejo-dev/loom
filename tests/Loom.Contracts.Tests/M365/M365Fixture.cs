using System.Text;

namespace Loom.Contracts.Tests.M365;

/// <summary>
/// The recorded <c>stream-json</c> outputs of the Microsoft 365 calendar: in the shape of the connector's answers,
/// every name, address, subject, link and passcode invented.
/// </summary>
internal static class M365Fixture
{
    public const string CalendarTool = "mcp__claude_ai_Microsoft_365__outlook_calendar_search";

    public static string Path(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "M365", "Fixtures", name);

    public static string Read(string name) => File.ReadAllText(Path(name), Encoding.UTF8);

    /// <summary>
    /// A zone with the European summer time rules (+01:00, +02:00 from the last Sunday of March at 02:00 to the last Sunday
    /// of October at 03:00), built here so that no test depends on the system's time zone database or its ids.
    /// </summary>
    public static readonly TimeZoneInfo CentralEurope = TimeZoneInfo.CreateCustomTimeZone(
        "loom-test-central-europe",
        TimeSpan.FromHours(1),
        "loom test Central Europe",
        "loom test Central Europe",
        "loom test Central Europe summer",
        [
            TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                new DateTime(2000, 1, 1),
                new DateTime(2099, 12, 31),
                TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday)),
        ]);

    /// <summary>The zones the fixtures name: UTC, and the Windows id of central Europe as <see cref="CentralEurope"/>.</summary>
    public static TimeZoneInfo? FindZone(string id) => id switch
    {
        "UTC" => TimeZoneInfo.Utc,
        "W. Europe Standard Time" => CentralEurope,
        _ => null,
    };
}
