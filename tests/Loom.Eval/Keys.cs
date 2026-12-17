using System.Text;
using System.Text.Json;

namespace Loom.Eval;

/// <summary>
/// The providers' API keys, from an environment variable (<c>LOOM_FOUNDRY_KEY</c>, <c>LOOM_ANTHROPIC_KEY</c>,
/// <c>LOOM_CURSOR_KEY</c>) or, when unset, from the daemon's own <c>secrets.json</c> under the same names
/// (<c>FoundryApiKey</c>, <c>AnthropicApiKey</c>, <c>CursorApiKey</c>): the evaluation measures the product's pin,
/// so it calls with the product's keys, and loom keeps its keys in one place, outside this repo.
/// </summary>
internal static class Keys
{
    public static string? Foundry() => Key("LOOM_FOUNDRY_KEY", "FoundryApiKey");

    public static string? Anthropic() => Key("LOOM_ANTHROPIC_KEY", "AnthropicApiKey");

    public static string? Cursor() => Key("LOOM_CURSOR_KEY", "CursorApiKey");

    private static string? Key(string variable, string name) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } key ? key : Secret(name);

    private static string? Secret(string name)
    {
        // Same folder rule as the daemon's LoomPaths: ApplicationData/loom, overridden by LOOM_CONFIG_DIR.
        var configDir = Environment.GetEnvironmentVariable("LOOM_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(configDir))
        {
            configDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "loom");
        }

        var file = Path.Combine(configDir, "secrets.json");
        if (!File.Exists(file))
        {
            return null;
        }

        // Decoding as UTF-8 drops the BOM that tools on Windows often write.
        using var doc = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
        return doc.RootElement.TryGetProperty(name, out var k) && k.ValueKind == JsonValueKind.String && k.GetString() is { Length: > 0 } value
            ? value
            : null;
    }
}
