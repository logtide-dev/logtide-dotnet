using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogTide.SDK.Internal;

namespace LogTide.SDK.Transport;

/// <summary>
/// Keeps each metadata field under 10 KiB and an entry under 100 KiB, shortening values rather than
/// dropping the entry, and says so with <c>_truncated</c>.
/// </summary>
internal static class EntryTrimmer
{
    public const int MaxField = 10 * 1024;
    private const int MaxEntry = 100 * 1024;
    private const string Cut = "...[truncated]";

    public static byte[] Trim(byte[] entry)
    {
        if (entry.Length <= MaxField) return entry;
        var reader = new Utf8JsonReader(entry, new JsonReaderOptions { MaxDepth = 512 });
        if (JsonNode.Parse(ref reader) is not JsonObject json || json["metadata"] is not JsonObject metadata)
            return entry;

        var sizes = new Dictionary<string, int>();
        var cut = false;
        foreach (var key in metadata.Select(p => p.Key).ToList())
        {
            var size = Size(metadata[key]);
            if (size > MaxField)
            {
                metadata[key] = Shrink(key, metadata[key]!);
                size = Size(metadata[key]);
                cut = true;
            }
            sizes[key] = size;
        }

        // many fields under their own limit can still make too large an entry: the largest go
        var total = sizes.Values.Sum();
        foreach (var (key, size) in sizes.OrderByDescending(p => p.Value))
        {
            if (total <= MaxEntry || key == "exception") continue;
            metadata[key] = "[truncated]";
            total -= size - 13;
            cut = true;
        }

        if (!cut) return entry;
        metadata["_truncated"] = true;
        return Encoding.UTF8.GetBytes(json.ToJsonString(JsonConfig.Options));
    }

    private static int Size(JsonNode? node) =>
        node == null ? 4 : Encoding.UTF8.GetByteCount(node.ToJsonString(JsonConfig.Options));

    private static JsonNode Shrink(string key, JsonNode value)
    {
        // breadcrumbs: the oldest go first
        if (key == "breadcrumbs" && value is JsonArray trail)
        {
            while (trail.Count > 1 && Size(trail) > MaxField) trail.RemoveAt(0);
            if (Size(trail) <= MaxField) return trail.DeepClone();
        }
        // long strings first, so that the shape of the value stays
        var copy = value;
        for (var length = 8192; length >= 128; length /= 2)
        {
            copy = Shorten(value, length)!;
            // an exception keeps its type and message, and as many frames as fit: the outermost, at the end, go first
            if (key == "exception" && copy is JsonObject exception)
            {
                if (Size(exception) > MaxField) exception.Remove("raw");
                if (exception["stacktrace"] is JsonArray frames)
                    while (frames.Count > 5 && Size(exception) > MaxField) frames.RemoveAt(frames.Count - 1);
                if (Size(exception) > MaxField) exception.Remove("cause");
            }
            if (Size(copy) <= MaxField) return copy;
        }
        return JsonValue.Create("[truncated]");
    }

    private static JsonNode? Shorten(JsonNode? node, int length) => node switch
    {
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Shorten(p.Value, length)))),
        JsonArray a => new JsonArray(a.Select(n => Shorten(n, length)).ToArray()),
        JsonValue v when v.TryGetValue<string>(out var s) && s.Length > length =>
            JsonValue.Create(string.Concat(s.AsSpan(0, char.IsHighSurrogate(s[length - 1]) ? length - 1 : length), Cut)),
        _ => node?.DeepClone(),
    };
}
