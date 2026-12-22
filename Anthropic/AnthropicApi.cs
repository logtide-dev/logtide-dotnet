using System.Text;
using System.Text.Json.Nodes;
using LogTide.SDK.AI;
using LogTide.SDK.AI.Hooks;

namespace LogTide.SDK.Anthropic;

/// <summary>The messages API, standard and beta.</summary>
internal sealed class MessagesApi : ProviderApi
{
    public static readonly MessagesApi Instance = new();

    public override bool IsLast(string? type) => type == "message_stop";

    public override void Request(AiCall call, JsonObject body) => call.RecordInput(
        Parts(body.At("system")).ToList(),
        body.Items("messages").Each(m => new AiMessage(m.Str("role") ?? "user", Parts(m.At("content")).ToArray())).ToList());

    private static IEnumerable<AiPart> Parts(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) && s.Length > 0 => [AiPart.Text(s)],
        JsonArray a => a.OfType<JsonObject>().Each(b => Part(b).ToList()).SelectMany(p => p),
        _ => [],
    };

    private static IEnumerable<AiPart> Part(JsonObject block)
    {
        switch (block.Str("type"))
        {
            case "text":
                return block.Str("text") is { Length: > 0 } text ? [AiPart.Text(text)] : [];
            case "thinking":
                return block.Str("thinking") is { Length: > 0 } thought ? [AiPart.Reasoning(thought)] : [];
            case "tool_use" or "server_tool_use" or "mcp_tool_use":
                return [AiPart.ToolCall(block.Str("id"), block.Str("name"), block.At("input"))];
            case "tool_result" or "mcp_tool_result":
                var result = block.At("content");
                return [AiPart.ToolCallResponse(block.Str("tool_use_id"),
                    result is JsonArray ? Parts(result).ToList() : result)];
            case "image" or "document":
                return [File(block.Str("type")!, block.Obj("source"))];
            case var other:
                // redacted thinking, server tool and search results, ...: only their kind
                return [AiPart.Other(other ?? "unknown")];
        }
    }

    private static AiPart File(string modality, JsonObject? source)
    {
        var data = source.Str("data");
        var mime = source.Str("media_type");
        return source.Str("type") switch
        {
            "base64" => AiPart.Blob(modality, mime, data == null
                ? null
                : data.Length * 3L / 4 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0)),
            "text" => AiPart.Blob(modality, mime, data == null ? null : Encoding.UTF8.GetByteCount(data)),
            "url" => AiPart.Uri(modality),
            "file" => AiPart.File(modality),
            _ => AiPart.Blob(modality),
        };
    }

    public override void Response(AiCall call, JsonObject data)
    {
        if (data.Obj("usage") is { } usage) call.RecordUsage(Total(usage));
        var stop = data.Str("stop_reason");
        List<AiMessage>? output = null;
        if (call.CaptureContent)
        {
            var parts = Parts(data.At("content")).ToArray();
            if (parts.Length > 0) output = [new AiMessage("assistant", parts) { FinishReason = stop }];
        }
        call.RecordResponse(new AiResponse
        {
            Model = data.Str("model"),
            Id = data.Str("id"),
            FinishReasons = [stop],
            OutputMessages = output,
        });
    }

    /// <summary>
    /// With <c>usage.iterations</c> the top level counts cover only part of the request: the total is
    /// the sum of all entries. Cached tokens are not part of <c>input_tokens</c> and are added to it.
    /// </summary>
    private static AiUsage Total(JsonObject usage)
    {
        var entries = usage.Items("iterations").ToList();
        if (entries.Count == 0 || entries.Any(e => e.Num("input_tokens") == null || e.Num("output_tokens") == null))
            entries = [usage];
        long? Sum(string key) => entries.Any(e => e.Num(key) != null) ? entries.Sum(e => e.Num(key) ?? 0) : null;

        var input = Sum("input_tokens");
        var read = Sum("cache_read_input_tokens");
        var write = Sum("cache_creation_input_tokens");
        return new AiUsage
        {
            InputTokens = input + (read ?? 0) + (write ?? 0),
            OutputTokens = Sum("output_tokens"),
            CacheReadInputTokens = read,
            CacheWriteInputTokens = write,
        };
    }

    public override IStreamCollector Stream(bool capture) => new Collector(capture);

    private sealed class Collector(bool capture) : IStreamCollector
    {
        private readonly JsonObject _data = new();
        private readonly JsonObject _usage = new();
        private readonly SortedDictionary<long, (JsonObject Block, StringBuilder Text, StringBuilder Json)> _content = new();

        private void Merge(JsonObject? usage)
        {
            foreach (var (key, value) in usage ?? new JsonObject())
                if (value != null) _usage[key] = value.DeepClone();
        }

        public void Add(JsonObject data)
        {
            switch (data.Str("type"))
            {
                case "message_start" when data.Obj("message") is { } message:
                    _data["id"] = message.Str("id");
                    _data["model"] = message.Str("model");
                    if (message.Obj("usage") is { } first)
                    {
                        // its output count is a placeholder until a later event says otherwise
                        var known = first.DeepClone().AsObject();
                        known.Remove("output_tokens");
                        known.Remove("iterations");
                        Merge(known);
                    }
                    break;
                case "message_delta":
                    if (data.Obj("delta").Str("stop_reason") is { } stop) _data["stop_reason"] = stop;
                    Merge(data.Obj("usage"));
                    break;
                case "content_block_start" when capture && data.Obj("content_block") is { } block:
                    _content[data.Num("index") ?? 0] = (block.DeepClone().AsObject(), new StringBuilder(), new StringBuilder());
                    break;
                case "content_block_delta" when capture && _content.TryGetValue(data.Num("index") ?? 0, out var entry):
                    var delta = data.Obj("delta");
                    entry.Text.Append(delta.Str("text") ?? delta.Str("thinking"));
                    entry.Json.Append(delta.Str("partial_json"));
                    break;
            }
        }

        public JsonObject Result()
        {
            var result = _data.DeepClone().AsObject();
            if (_usage.Count > 0) result["usage"] = _usage.DeepClone();
            result["content"] = new JsonArray(_content.Values.Select(entry =>
            {
                var block = entry.Block.DeepClone().AsObject();
                if (entry.Text.Length > 0)
                {
                    var key = block.Str("type") == "thinking" ? "thinking" : "text";
                    block[key] = block.Str(key) + entry.Text;
                }
                if (entry.Json.Length > 0) block["input"] = entry.Json.ToString();
                return (JsonNode?)block;
            }).ToArray());
            return result;
        }
    }
}
