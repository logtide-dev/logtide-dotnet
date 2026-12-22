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

    /// <summary>Map each item; one that cannot be read is left out, not the others.</summary>
    public static IEnumerable<T> Each<T>(this IEnumerable<JsonObject> items, Func<JsonObject, T> map) where T : class
    {
        foreach (var item in items)
        {
            T? mapped = null;
            try { mapped = map(item); }
            catch { /* an unusual value */ }
            if (mapped != null) yield return mapped;
        }
    }

    /// <summary>Whether any string value, at any depth, is <paramref name="text"/>.</summary>
    public static bool Carries(this JsonNode? node, string text) => node switch
    {
        JsonObject o => o.Any(p => p.Value.Carries(text)),
        JsonArray a => a.Any(n => n.Carries(text)),
        JsonValue v => v.TryGetValue<string>(out var s) && s == text,
        _ => false,
    };

    public static JsonNode? At(this JsonNode? node, string key) => (node as JsonObject)?[key];

    public static JsonObject? Parse(ReadOnlySpan<byte> utf8)
    {
        try
        {
            // tool arguments can nest deeper than the default allows
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = 512 });
            return JsonNode.Parse(ref reader) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
