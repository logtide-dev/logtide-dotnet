using LogTide.SDK.Core;

namespace LogTide.SDK.AI;

/// <summary>Records calls to language models as spans.</summary>
public static class LogTideAi
{
    /// <summary>The conversation set by <see cref="WithConversation{T}"/> around the current code.</summary>
    public static string? CurrentConversationId => AiContext.Ambient?.ConversationId;

    /// <summary>
    /// Record a model call made without a wrapped client, or a tool run by your code. With a null
    /// <paramref name="client"/> the handle does nothing.
    /// </summary>
    public static AiCall StartAiCall(this ILogTideClient? client, AiCallInfo info) => AiCall.Start(client, info);

    /// <summary>
    /// Run <paramref name="action"/> so that every AI call started inside it, however deep and however
    /// concurrent, carries <paramref name="conversationId"/>. Returns what the action returns, so an
    /// async lambda can be awaited.
    /// </summary>
    public static T WithConversation<T>(string? conversationId, Func<T> action)
    {
        var current = AiContext.Ambient;
        return AiContext.In(current == null
            ? new Ambient(conversationId, null, null, default)
            : current with { ConversationId = conversationId }, action);
    }

    /// <inheritdoc cref="WithConversation{T}"/>
    public static void WithConversation(string? conversationId, Action action) =>
        WithConversation(conversationId, () =>
        {
            action();
            return true;
        });
}
