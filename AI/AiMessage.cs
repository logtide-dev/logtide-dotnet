using System.Text.Json.Nodes;

namespace LogTide.SDK.AI;

/// <summary>A message in the OpenTelemetry GenAI shape.</summary>
public sealed class AiMessage
{
    public string Role { get; }
    public IReadOnlyList<AiPart> Parts { get; }
    public string? FinishReason { get; set; }

    public AiMessage(string role, params AiPart[] parts)
    {
        Role = role;
        Parts = parts;
    }
}

/// <summary>
/// One part of a message. Files are described by type and size only: there is no way to put their
/// bytes or their address into a part.
/// </summary>
public sealed class AiPart
{
    public string Type { get; }
    private readonly string? _text;
    private readonly object? _value;
    private readonly (string? Id, string? Name, string? Modality, string? MimeType, long? Size) _meta;

    private AiPart(string type, string? text = null, object? value = null,
        (string?, string?, string?, string?, long?) meta = default)
    {
        Type = type;
        _text = text;
        _value = value;
        _meta = meta;
    }

    public static AiPart Text(string content) => new("text", content);

    public static AiPart Reasoning(string content) => new("reasoning", content);

    /// <summary>Arguments given as JSON text are stored as JSON.</summary>
    public static AiPart ToolCall(string? id, string? name, object? arguments) =>
        new("tool_call", value: arguments, meta: (id, name, null, null, null));

    public static AiPart ToolCallResponse(string? id, object? response) =>
        new("tool_call_response", value: response, meta: (id, null, null, null, null));

    /// <summary>A file sent inline: <paramref name="size"/> in bytes.</summary>
    public static AiPart Blob(string modality, string? mimeType = null, long? size = null) =>
        new("blob", meta: (null, null, modality, mimeType, size));

    /// <summary>A file referred to by address. The address is not kept.</summary>
    public static AiPart Uri(string modality) => new("uri", meta: (null, null, modality, null, null));

    /// <summary>A file referred to by a provider file id.</summary>
    public static AiPart File(string modality) => new("file", meta: (null, null, modality, null, null));

    /// <summary>Anything else: only its kind.</summary>
    public static AiPart Other(string type) => new(type);

    internal bool Holds(string text) => Type == "text" && _text == text;

    internal JsonObject ToJson()
    {
        var json = new JsonObject { ["type"] = Type };
        if (_meta.Id != null) json["id"] = _meta.Id;
        if (_meta.Name != null) json["name"] = _meta.Name;
        if (_meta.Modality != null) json["modality"] = _meta.Modality;
        if (_meta.MimeType != null) json["mime_type"] = _meta.MimeType;
        if (_meta.Size != null) json["size"] = _meta.Size;
        if (_text != null) json["content"] = _text;
        if (Type == "tool_call") json["arguments"] = AiContent.Value(_value);
        else if (_value is IEnumerable<AiPart> parts)
            json["response"] = AiContent.Array(parts);
        else if (Type == "tool_call_response") json["response"] = AiContent.Value(_value);
        return json;
    }
}
