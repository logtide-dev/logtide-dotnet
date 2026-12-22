using System.ComponentModel;
using LogTide.SDK.Core;

namespace LogTide.SDK.AI;

/// <summary>What is known about a model call, or a tool execution, when it starts.</summary>
public sealed class AiCallInfo
{
    /// <summary>
    /// <c>chat</c> (default), <c>text_completion</c>, <c>generate_content</c>, <c>embeddings</c>, or
    /// <c>execute_tool</c> for a tool that your code runs for the model.
    /// </summary>
    public string Operation { get; set; } = "chat";

    /// <summary>For example <c>mistral</c>, <c>google</c>, <c>cohere</c>.</summary>
    public string? Provider { get; set; }

    public string? Model { get; set; }

    /// <summary>Wins over <see cref="LogTideAi.WithConversation{T}"/>.</summary>
    public string? ConversationId { get; set; }

    /// <summary>For <c>execute_tool</c>.</summary>
    public string? ToolName { get; set; }

    /// <summary>For <c>execute_tool</c>; only recorded with <see cref="CaptureContent"/>.</summary>
    public object? ToolArguments { get; set; }

    /// <summary>Record messages, system instructions, tool data and error messages. Default false.</summary>
    public bool CaptureContent { get; set; }

    /// <summary>Only recorded with <see cref="CaptureContent"/>.</summary>
    public IReadOnlyList<AiMessage>? InputMessages { get; set; }

    /// <summary>Only recorded with <see cref="CaptureContent"/>.</summary>
    public IReadOnlyList<AiPart>? SystemInstructions { get; set; }

    /// <summary>
    /// For integrations that see the request but do not record its content: whether it carries this text.
    /// It tells the request of an outer recorder from another one.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public Func<string, bool>? CarriesText { get; set; }

    /// <summary>Make the call a child of this scope's span.</summary>
    public LogTideScope? Scope { get; set; }
}

/// <summary>Token counts. A count the provider did not send stays null and is not recorded.</summary>
public sealed class AiUsage
{
    /// <summary>All input tokens, cached ones included.</summary>
    public long? InputTokens { get; set; }

    public long? OutputTokens { get; set; }
    public long? CacheReadInputTokens { get; set; }
    public long? CacheWriteInputTokens { get; set; }
}

/// <summary>What came back.</summary>
public sealed class AiResponse
{
    public string? Model { get; set; }
    public string? Id { get; set; }
    public IReadOnlyList<string?>? FinishReasons { get; set; }

    /// <summary>Only recorded with content capture on.</summary>
    public IReadOnlyList<AiMessage>? OutputMessages { get; set; }

    /// <summary>What the tool of an <c>execute_tool</c> call answered; only recorded with content capture on.</summary>
    public object? ToolResult { get; set; }
}
