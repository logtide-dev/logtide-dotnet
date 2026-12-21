using System.ClientModel.Primitives;
using LogTide.SDK.AI;
using LogTide.SDK.Core;

namespace LogTide.SDK.OpenAI;

public static class LogTideOpenAIExtensions
{
    /// <summary>
    /// Record the chat completions, responses and embeddings calls of the clients built with these
    /// options, for example an <c>AzureOpenAIClient</c>. With a null <paramref name="logtide"/> nothing
    /// is added.
    /// </summary>
    /// <remarks>
    /// A chat stream is sent when it is first read, so with this method alone it takes the conversation
    /// and parent span of that moment. <see cref="LogTideOpenAIClient"/> and
    /// <see cref="LogTideChatClient"/> keep those of the call that made it.
    /// </remarks>
    public static TOptions AddLogTide<TOptions>(this TOptions options, ILogTideClient? logtide, AiOptions? ai = null)
        where TOptions : ClientPipelineOptions
    {
        if (logtide != null)
            options.AddPolicy(new LogTidePipelinePolicy(logtide, ai ?? new AiOptions()), PipelinePosition.PerCall);
        return options;
    }
}
