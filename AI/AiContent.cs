using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LogTide.SDK.AI;

/// <summary>
/// Content attributes: files replaced by type and size, links to them removed at any depth, and each
/// attribute kept under a length limit as valid JSON. Nothing here runs with content capture off.
/// </summary>
internal static class AiContent
{
    public const int MaxLength = 10_240;
    private const string Cut = "…[truncated]";

    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        Converters = { new BytesConverter(), new MemoryConverter(), new LinkConverter() },
    };

    public static string Messages(IReadOnlyList<AiMessage> input)
    {
        var messages = input.Select(Message).ToList();
        var json = Join(messages);
        if (json.Length <= MaxLength) return json;

        // the oldest go first, leaving room for the note that replaces them
        var sizes = messages.Select(m => m.ToJsonString(Options).Length + 1).ToList();
        var total = sizes.Sum() + 1;
        var dropped = 0;
        while (dropped < messages.Count - 1 && total + 128 > MaxLength) total -= sizes[dropped++];
        var kept = messages.Skip(dropped).ToList();
        if (dropped > 0)
            kept.Insert(0, Message(new AiMessage("system", AiPart.Text($"[{dropped} earlier messages omitted]"))));
        return Shrink(new JsonArray(kept.ToArray<JsonNode?>()), () =>
            Join([Message(new AiMessage(input[^1].Role, AiPart.Text("[truncated]")))]));
    }

    public static string Parts(IReadOnlyList<AiPart> input) =>
        Shrink(new JsonArray(input.Select(p => (JsonNode?)p.ToJson()).ToArray()),
            () => new JsonArray(AiPart.Text("[truncated]").ToJson()).ToJsonString(Options));

    /// <summary>Tool arguments or a tool result: text as it is, anything else as JSON.</summary>
    public static string? Text(object? input)
    {
        var value = Value(input);
        if (value == null) return null;
        if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text)) return Clamp(text);
        return Shrink(value, () => "\"[truncated]\"");
    }

    public static string Clamp(string text, int max = MaxLength - 16)
    {
        if (text.Length <= max) return text;
        var end = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return string.Concat(text.AsSpan(0, end), Cut);
    }

    /// <summary>Any value as scrubbed JSON; text that holds a JSON object or array is read as such.</summary>
    public static JsonNode? Value(object? input)
    {
        JsonNode? node;
        try
        {
            node = input switch
            {
                null => null,
                string s => Parse(s),
                JsonValue v when v.TryGetValue<string>(out var s) => Parse(s),
                JsonNode n => n.DeepClone(),
                _ => JsonSerializer.SerializeToNode(input, input.GetType(), Options),
            };
        }
        catch
        {
            // a value that cannot be serialised is not recorded
            node = null;
        }
        return Scrub(node);
    }

    private static JsonNode? Parse(string text)
    {
        var start = text.AsSpan().TrimStart();
        if (start.Length > 0 && (start[0] == '{' || start[0] == '['))
        {
            try { return JsonNode.Parse(text); }
            catch (JsonException) { }
        }
        return JsonValue.Create(text);
    }

    private static JsonNode? Scrub(JsonNode? node)
    {
        switch (node)
        {
            case JsonArray array:
                return new JsonArray(array.Select(Scrub).ToArray());
            case JsonObject obj:
                if (AsFile(obj) is { } file) return file;
                var copy = new JsonObject();
                foreach (var (key, value) in obj) copy[key] = Scrub(value);
                return copy;
            case JsonValue value when value.TryGetValue<string>(out var s):
                return DataUrl(s) is { } blob ? blob : JsonValue.Create(s);
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>A provider content part that carries a file or a link, reduced to type and size.</summary>
    private static JsonObject? AsFile(JsonObject obj)
    {
        var type = String(obj["type"]) ?? String(obj["$type"]);
        var modality = type switch
        {
            "image" or "image_url" or "input_image" => "image",
            "audio" or "input_audio" => "audio",
            "document" => "document",
            "file" or "input_file" or "data" => "file",
            "uri" => "file",
            "blob" => "file",
            _ => null,
        };
        if (modality == null) return null;

        // only a part that carries something: a plain object may well have type = "document"
        var source = obj["source"] as JsonObject;
        var url = String((obj["image_url"] as JsonObject)?["url"]) ?? String(obj["image_url"])
            ?? String(obj["url"]) ?? String(obj["uri"]) ?? String(obj["file_url"]) ?? String(source?["url"]);
        var data = String(source?["data"]) ?? String((obj["input_audio"] as JsonObject)?["data"])
            ?? String((obj["file"] as JsonObject)?["file_data"]) ?? String(obj["file_data"])
            ?? String(obj["data"]) ?? String(obj["content"]);
        var id = String(obj["file_id"]) ?? String((obj["file"] as JsonObject)?["file_id"]) ?? String(source?["file_id"]);
        if (url == null && data == null && id == null && source == null) return null;

        var kind = String(obj["modality"]) ?? modality;
        if (url != null)
            return DataUrl(url, kind) ?? AiPart.Uri(kind).ToJson();
        if (data != null)
            return DataUrl(data, kind)
                ?? AiPart.Blob(kind, String(obj["mime_type"]) ?? String(source?["media_type"]), Base64Size(data)).ToJson();
        return AiPart.File(kind).ToJson();
    }

    private static JsonObject? DataUrl(string value, string modality = "file")
    {
        if (!value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return null;
        var comma = value.IndexOf(',');
        if (comma < 0) return null;
        var header = value[5..comma];
        var base64 = header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
        // "data: none" and the like are ordinary text
        if (!base64 && !header.Contains('/')) return null;
        var mime = header.Split(';')[0];
        var data = value[(comma + 1)..];
        return AiPart.Blob(modality, mime.Length > 0 ? mime : null, base64 ? Base64Size(data) : data.Length).ToJson();
    }

    private static long Base64Size(string data)
    {
        var padding = data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0;
        return Math.Max(0, data.Length * 3L / 4 - padding);
    }

    private static string? String(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static JsonObject Message(AiMessage message)
    {
        var json = new JsonObject
        {
            ["role"] = message.Role,
            ["parts"] = new JsonArray(message.Parts.Select(p => (JsonNode?)p.ToJson()).ToArray()),
        };
        if (message.FinishReason != null) json["finish_reason"] = message.FinishReason;
        return json;
    }

    private static string Join(IEnumerable<JsonObject> messages) =>
        "[" + string.Join(",", messages.Select(m => m.ToJsonString(Options))) + "]";

    /// <summary>Shorten strings until the JSON fits; the result is always valid JSON.</summary>
    private static string Shrink(JsonNode value, Func<string> fallback)
    {
        var json = value.ToJsonString(Options);
        for (var max = MaxLength / 2; json.Length > MaxLength && max >= 32; max /= 2)
            json = Shorten(value, max)!.ToJsonString(Options);
        return json.Length <= MaxLength ? json : fallback();
    }

    private static JsonNode? Shorten(JsonNode? node, int max) => node switch
    {
        JsonArray array => new JsonArray(array.Select(n => Shorten(n, max)).ToArray()),
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Shorten(p.Value, max)))),
        JsonValue value when value.TryGetValue<string>(out var s) => JsonValue.Create(Clamp(s, max)),
        _ => node?.DeepClone(),
    };

    private static void WriteBlob(Utf8JsonWriter writer, long size)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "blob");
        writer.WriteString("modality", "file");
        writer.WriteNumber("size", size);
        writer.WriteEndObject();
    }

    private sealed class BytesConverter : JsonConverter<byte[]>
    {
        public override byte[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options) =>
            WriteBlob(writer, value.Length);
    }

    private sealed class MemoryConverter : JsonConverter<ReadOnlyMemory<byte>>
    {
        public override ReadOnlyMemory<byte> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, ReadOnlyMemory<byte> value, JsonSerializerOptions options) =>
            WriteBlob(writer, value.Length);
    }

    private sealed class LinkConverter : JsonConverter<Uri>
    {
        public override Uri Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, Uri value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "uri");
            writer.WriteString("modality", "file");
            writer.WriteEndObject();
        }
    }
}
