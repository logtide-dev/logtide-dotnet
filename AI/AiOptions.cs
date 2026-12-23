using LogTide.SDK.Core;

namespace LogTide.SDK.AI;

/// <summary>Options of a recorded client.</summary>
public sealed class AiOptions
{
    /// <summary>Record messages, system instructions and error messages. Default false.</summary>
    public bool CaptureContent { get; set; }

    /// <summary>Conversation of every call of this client; <see cref="LogTideAi.WithConversation{T}"/> wins over it.</summary>
    public string? ConversationId { get; set; }

    /// <summary><c>gen_ai.provider.name</c>, for OpenAI or Anthropic compatible providers.</summary>
    public string? Provider { get; set; }

    /// <summary>Make the calls children of this scope's span.</summary>
    public LogTideScope? Scope { get; set; }
}
