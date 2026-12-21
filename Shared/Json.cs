using System.Text.Json;
using System.Text.Json.Nodes;

namespace LogTide.SDK.AI.Hooks;

/// <summary>Lenient readers: a field of an unexpected kind reads as missing.</summary>
internal static class Json
{
    public static string? Str(this JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static long? Num(this JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;

    public static bool Flag(this JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public static JsonObject? Obj(this JsonNode? node, string key) => (node as JsonObject)?[key] as JsonObject;

    public static IEnumerable<JsonObject> Items(this JsonNode? node, string key) =>
        (node as JsonObject)?[key] is JsonArray array ? array.OfType<JsonObject>() : [];

    public static JsonNode? At(this JsonNode? node, string key) => (node as JsonObject)?[key];

    public static JsonObject? Parse(ReadOnlySpan<byte> utf8)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8);
            return JsonNode.Parse(ref reader) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
