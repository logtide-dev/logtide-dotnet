using System.Text.Json.Nodes;
using LogTide.SDK.AI;
using LogTide.SDK.AI.Hooks;

namespace LogTide.SDK.OpenAI;

/// <summary>Content parts of the chat completions and responses APIs.</summary>
internal static class OpenAiContent
{
    public static IEnumerable<AiPart> Parts(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => Text(s),
        JsonArray a => a.OfType<JsonObject>().Each(b => Part(b).ToList()).SelectMany(p => p),
        _ => [],
    };

    public static IEnumerable<AiPart> Text(string? text) => string.IsNullOrEmpty(text) ? [] : [AiPart.Text(text)];

    private static IEnumerable<AiPart> Part(JsonObject block)
    {
        switch (block.Str("type"))
        {
            case "text" or "input_text" or "output_text":
                return Text(block.Str("text"));
            case "refusal":
                return Text(block.Str("refusal"));
            case "image_url":
                return [Address("image", block.Obj("image_url").Str("url"))];
            case "input_image":
                return [block.Str("image_url") is { } url ? Address("image", url) : AiPart.File("image")];
            case "input_audio":
                var audio = block.Obj("input_audio");
                return [AiPart.Blob("audio", "audio/" + audio.Str("format"), Base64Size(audio.Str("data")))];
            case "file" or "input_file":
                var data = block.Obj("file").Str("file_data") ?? block.Str("file_data");
                if (data == null) return [block.Str("file_url") != null ? AiPart.Uri("file") : AiPart.File("file")];
                return [data.StartsWith("data:", StringComparison.Ordinal)
                    ? Address("file", data)
                    : AiPart.Blob("file", null, Base64Size(data))];
            case var other:
                return [AiPart.Other(other ?? "unknown")];
        }
    }

    /// <summary>A data: URL becomes a blob; any other URL is left out, only its kind stays.</summary>
    private static AiPart Address(string modality, string? url)
    {
        if (url == null || !url.StartsWith("data:", StringComparison.Ordinal)) return AiPart.Uri(modality);
        var comma = url.IndexOf(',');
        if (comma < 0) return AiPart.Blob(modality);
        var mime = url[5..comma].Split(';')[0];
        return AiPart.Blob(modality, mime.Length > 0 ? mime : null, Base64Size(url[(comma + 1)..]));
    }

    private static long? Base64Size(string? data) => data == null
        ? null
        : Math.Max(0, data.Length * 3L / 4 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0));

    public static AiPart ToolResult(string? id, JsonNode? output) =>
        AiPart.ToolCallResponse(id, output is JsonArray ? Parts(output).ToList() : output);
}

internal sealed class ChatCompletionsApi : ProviderApi
{
    public static readonly ChatCompletionsApi Instance = new();

    public override void Request(AiCall call, JsonObject body) =>
        call.RecordInput(null, body.Items("messages").Each(Message).ToList());

    private static AiMessage Message(JsonObject message)
    {
        var role = message.Str("role") ?? "user";
        if (role is "tool" or "function")
            return new AiMessage(role, OpenAiContent.ToolResult(message.Str("tool_call_id") ?? message.Str("name"),
                message.At("content")));

        var parts = OpenAiContent.Parts(message.At("content")).ToList();
        parts.AddRange(OpenAiContent.Text(message.Str("refusal")));
        if (message.Obj("audio") is { } audio)
        {
            if (audio.Str("data") is { } data)
            {
                parts.Add(AiPart.Blob("audio", null, data.Length * 3L / 4));
                parts.AddRange(OpenAiContent.Text(audio.Str("transcript")));
            }
            else parts.Add(AiPart.File("audio"));
        }
        foreach (var tool in message.Items("tool_calls"))
        {
            var function = tool.Obj("function") ?? tool.Obj("custom");
            parts.Add(AiPart.ToolCall(tool.Str("id"), function.Str("name"),
                function.At("arguments") ?? function.At("input")));
        }
        if (message.Obj("function_call") is { } legacy)
            parts.Add(AiPart.ToolCall(null, legacy.Str("name"), legacy.At("arguments")));
        return new AiMessage(role, parts.ToArray());
    }

    public override void Response(AiCall call, JsonObject data)
    {
        if (data.Obj("usage") is { } usage)
        {
            var details = usage.Obj("prompt_tokens_details");
            call.RecordUsage(new AiUsage
            {
                InputTokens = usage.Num("prompt_tokens"),
                OutputTokens = usage.Num("completion_tokens"),
                CacheReadInputTokens = details.Num("cached_tokens"),
                CacheWriteInputTokens = details.Num("cache_write_tokens"),
            });
        }
        var choices = data.Items("choices").ToList();
        List<AiMessage>? output = null;
        if (call.CaptureContent)
            output = choices.Where(c => c.Obj("message") != null).Select(c =>
            {
                var message = Message(c.Obj("message")!);
                message.FinishReason = c.Str("finish_reason");
                return message;
            }).Where(m => m.Parts.Count > 0).ToList();
        call.RecordResponse(new AiResponse
        {
            Model = data.Str("model"),
            Id = data.Str("id"),
            FinishReasons = choices.Select(c => c.Str("finish_reason")).ToList(),
            OutputMessages = output,
        });
    }

    public override IStreamCollector Stream(bool capture) => new Collector(capture);

    private sealed class Collector(bool capture) : IStreamCollector
    {
        private sealed class Choice
        {
            public string? FinishReason;
            public readonly System.Text.StringBuilder Content = new();
            public readonly System.Text.StringBuilder Refusal = new();
            public readonly SortedDictionary<long, (string? Id, string? Name, System.Text.StringBuilder Arguments)> Tools = new();
        }

        private readonly SortedDictionary<long, Choice> _choices = new();
        private string? _id, _model;
        private JsonNode? _usage;

        public void Add(JsonObject chunk)
        {
            _id = chunk.Str("id") ?? _id;
            _model = chunk.Str("model") ?? _model;
            if (chunk.Obj("usage") is { } usage) _usage = usage.DeepClone();
            foreach (var c in chunk.Items("choices"))
            {
                var index = c.Num("index") ?? 0;
                if (!_choices.TryGetValue(index, out var choice)) _choices[index] = choice = new Choice();
                choice.FinishReason = c.Str("finish_reason") ?? choice.FinishReason;
                if (!capture || c.Obj("delta") is not { } delta) continue;
                choice.Content.Append(delta.Str("content"));
                choice.Refusal.Append(delta.Str("refusal"));
                foreach (var t in delta.Items("tool_calls"))
                {
                    var i = t.Num("index") ?? 0;
                    if (!choice.Tools.TryGetValue(i, out var tool)) tool = (null, null, new System.Text.StringBuilder());
                    tool.Arguments.Append(t.Obj("function").Str("arguments"));
                    choice.Tools[i] = (t.Str("id") ?? tool.Id, t.Obj("function").Str("name") ?? tool.Name, tool.Arguments);
                }
            }
        }

        public JsonObject Result()
        {
            var choices = new JsonArray();
            foreach (var choice in _choices.Values)
            {
                var message = new JsonObject { ["role"] = "assistant" };
                if (choice.Content.Length > 0) message["content"] = choice.Content.ToString();
                if (choice.Refusal.Length > 0) message["refusal"] = choice.Refusal.ToString();
                message["tool_calls"] = new JsonArray(choice.Tools.Values.Select(t => (JsonNode?)new JsonObject
                {
                    ["id"] = t.Id,
                    ["function"] = new JsonObject { ["name"] = t.Name, ["arguments"] = t.Arguments.ToString() },
                }).ToArray());
                choices.Add((JsonNode)new JsonObject { ["message"] = message, ["finish_reason"] = choice.FinishReason });
            }
            return new JsonObject { ["id"] = _id, ["model"] = _model, ["usage"] = _usage, ["choices"] = choices };
        }
    }
}

internal sealed class ResponsesApi : ProviderApi
{
    public static readonly ResponsesApi Instance = new();

    public override string? Conversation(JsonObject body) =>
        body.Str("conversation") ?? body.Obj("conversation").Str("id");

    public override bool IsLast(string? type) =>
        type is "response.completed" or "response.incomplete" or "response.failed";

    public override void Request(AiCall call, JsonObject body)
    {
        var input = body.Str("input") is { } text
            ? [new AiMessage("user", OpenAiContent.Text(text).ToArray())]
            : body.Items("input").Each(Item).ToList();
        call.RecordInput(OpenAiContent.Text(body.Str("instructions")).ToList(), input);
    }

    /// <summary>An item of the input or output.</summary>
    private static AiMessage Item(JsonObject entry)
    {
        switch (entry.Str("type"))
        {
            case null or "message":
                return new AiMessage(entry.Str("role") ?? "user", OpenAiContent.Parts(entry.At("content")).ToArray());
            case "function_call" or "custom_tool_call":
                return new AiMessage("assistant",
                    AiPart.ToolCall(entry.Str("call_id"), entry.Str("name"), entry.At("arguments") ?? entry.At("input")));
            case "function_call_output" or "custom_tool_call_output":
                return new AiMessage("tool", OpenAiContent.ToolResult(entry.Str("call_id"), entry.At("output")));
            case "reasoning":
                return new AiMessage("assistant", entry.Items("summary")
                    .Where(s => !string.IsNullOrEmpty(s.Str("text")))
                    .Select(s => AiPart.Reasoning(s.Str("text")!)).ToArray());
            case var other:
                // other tools and references: only their kind
                return new AiMessage("assistant", AiPart.Other(other));
        }
    }

    public override void Response(AiCall call, JsonObject data)
    {
        if (data.Obj("usage") is { } usage)
        {
            var details = usage.Obj("input_tokens_details");
            call.RecordUsage(new AiUsage
            {
                InputTokens = usage.Num("input_tokens"),
                OutputTokens = usage.Num("output_tokens"),
                CacheReadInputTokens = details.Num("cached_tokens"),
                CacheWriteInputTokens = details.Num("cache_write_tokens"),
            });
        }
        // the API has no finish reason: an incomplete answer says why, a finished one that it is
        var status = data.Str("status");
        var reason = status switch
        {
            "incomplete" => data.Obj("incomplete_details").Str("reason") ?? status,
            "completed" => status,
            _ => null,
        };
        List<AiMessage>? output = null;
        if (call.CaptureContent)
        {
            var parts = data.Items("output").SelectMany(e => Item(e).Parts).ToArray();
            if (parts.Length > 0) output = [new AiMessage("assistant", parts) { FinishReason = reason }];
        }
        call.RecordResponse(new AiResponse
        {
            Model = data.Str("model"),
            Id = data.Str("id"),
            FinishReasons = [reason],
            OutputMessages = output,
        });
        // a failure the API reports inside a successful answer
        var error = data.Obj("error");
        if (error != null || status == "failed")
            call.RecordError(ErrorCode(error.Str("code")), error.Str("message"));
    }

    public override IStreamCollector Stream(bool capture) => new Collector(capture);

    private sealed class Collector(bool capture) : IStreamCollector
    {
        private JsonObject _response = new();
        private readonly SortedDictionary<long, JsonObject> _items = new();
        private readonly SortedDictionary<(long, long), (string Type, System.Text.StringBuilder Text)> _texts = new();

        public void Add(JsonObject data)
        {
            if (data.Obj("response") is { } response) _response = response.DeepClone().AsObject();
            if (!capture) return;
            var index = data.Num("output_index") ?? 0;
            switch (data.Str("type"))
            {
                case "response.output_item.done" when data.Obj("item") is { } item:
                    _items[index] = item.DeepClone().AsObject();
                    break;
                case "response.output_text.delta":
                    Append(index, data, "output_text");
                    break;
                case "response.refusal.delta":
                    Append(index, data, "refusal");
                    break;
            }
        }

        private void Append(long index, JsonObject data, string type)
        {
            var key = (index, data.Num("content_index") ?? 0);
            if (!_texts.TryGetValue(key, out var text)) _texts[key] = text = (type, new System.Text.StringBuilder());
            text.Text.Append(data.Str("delta"));
        }

        public JsonObject Result()
        {
            if (_response.Items("output").Any()) return _response;
            // cut before the end: what was received so far
            foreach (var group in _texts.GroupBy(t => t.Key.Item1))
            {
                if (_items.ContainsKey(group.Key)) continue;
                _items[group.Key] = new JsonObject
                {
                    ["type"] = "message",
                    ["role"] = "assistant",
                    ["content"] = new JsonArray(group.Select(t => (JsonNode?)new JsonObject
                    {
                        ["type"] = t.Value.Type,
                        [t.Value.Type == "refusal" ? "refusal" : "text"] = t.Value.Text.ToString(),
                    }).ToArray()),
                };
            }
            _response["output"] = new JsonArray(_items.Values.Select(i => (JsonNode?)i.DeepClone()).ToArray());
            return _response;
        }
    }
}

internal sealed class EmbeddingsApi : ProviderApi
{
    public static readonly EmbeddingsApi Instance = new();

    // the input of an embedding is not a conversation: it is never recorded
    public override string Operation => "embeddings";

    public override void Response(AiCall call, JsonObject data)
    {
        call.RecordUsage(new AiUsage { InputTokens = data.Obj("usage").Num("prompt_tokens") });
        call.RecordResponse(new AiResponse { Model = data.Str("model") });
    }
}
