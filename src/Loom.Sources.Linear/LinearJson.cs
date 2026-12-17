using System.Globalization;
using System.Text.Json;

namespace Loom.Sources.Linear;

/// <summary>Reads the fields common to the two Linear answers.</summary>
internal static class LinearJson
{
    public static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    public static string? Text(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    public static string RequiredText(JsonElement value, string name) =>
        Text(value, name) is { Length: > 0 } text ? text : throw new JsonException($"Linear did not return {name} as text.");

    public static JsonElement.ArrayEnumerator Rows(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : throw new JsonException("Linear did not return a list.");

    public static DateTimeOffset? Instant(JsonElement value, string name)
    {
        var property = Property(value, name);
        if (property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (property.ValueKind == JsonValueKind.String && property.GetString() is { Length: > 10 } text
            && (text.EndsWith('Z') || text.AsSpan(10).IndexOfAny('+', '-') >= 0)
            && property.TryGetDateTimeOffset(out var instant))
        {
            return instant;
        }

        throw new JsonException($"Linear did not return {name} with a time zone offset.");
    }

    public static DateTimeOffset HistoryStart(JsonElement entry) =>
        Instant(entry, "startedAt") ?? throw new JsonException("Linear did not return a start time for a state history entry.");

    public static DateTimeOffset RequiredInstant(JsonElement value, string name) =>
        Instant(value, name) ?? throw new JsonException($"Linear did not return {name}.");

    // Both routes write the polling cutoff in UTC with milliseconds.
    public static string FeedInstant(DateTimeOffset instant) =>
        instant.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static LinearUser User(JsonElement value) =>
        new(RequiredText(value, "id"), RequiredText(value, "name"), RequiredText(value, "displayName"));

    public static LinearComment Comment(JsonElement value, JsonElement author) =>
        new(RequiredText(value, "id"), Text(value, "body") ?? throw new JsonException("Linear did not return the comment body."),
            RequiredInstant(value, "createdAt"), Text(author, "id"), Text(author, "name"),
            Text(value, "parentId"), Text(value, "quotedText"));

    public static string? NextCursor(JsonElement page, string field) =>
        Property(page, "hasNextPage").ValueKind == JsonValueKind.True ? RequiredText(page, field) : null;

    public static LinearTeam Team(JsonElement value) =>
        new(RequiredText(value, "id"), RequiredText(value, "key"), RequiredText(value, "name"));

    public static LinearState State(JsonElement value) =>
        new(RequiredText(value, "id"), RequiredText(value, "name"), RequiredText(value, "type"));

    public static void RequireLastPage(JsonElement page)
    {
        if (Property(page, "hasNextPage").ValueKind == JsonValueKind.True)
        {
            throw new JsonException("Linear returned another page of results.");
        }
    }
}
