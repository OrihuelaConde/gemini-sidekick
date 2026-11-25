using System.Text.Json.Nodes;

namespace GeminiSidekick;

/// <summary>Provides tolerant accessors for loosely typed JSON payloads.</summary>
internal static class JsonExtensions
{
    public static string? Str(this JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    public static string? AsStr(this JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    public static double? Num(this JsonNode? node, string key)
    {
        if (node is not JsonObject obj || obj[key] is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue(out double number))
        {
            return number;
        }

        return value.TryGetValue(out string? text) && double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out number) ? number : null;
    }

    public static bool? Bool(this JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue(out bool flag) ? flag : null;

    public static JsonObject? Obj(this JsonNode? node, string key) =>
        node is JsonObject obj ? obj[key] as JsonObject : null;

    public static JsonArray? Arr(this JsonNode? node, string key) =>
        node is JsonObject obj ? obj[key] as JsonArray : null;
}
