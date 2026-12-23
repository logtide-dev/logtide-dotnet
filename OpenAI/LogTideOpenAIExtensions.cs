using System.ClientModel.Primitives;
using System.Reflection;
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
    /// <returns>
    /// The options themselves, with the recorder added. Options that have built a client cannot change:
    /// a copy is returned, so use the returned value.
    /// </returns>
    /// <remarks>
    /// A chat stream is sent when it is first read, so with this method alone it takes the conversation
    /// and parent span of that moment. <see cref="LogTideOpenAIClient"/> and
    /// <see cref="LogTideChatClient"/> keep those of the call that made it.
    /// </remarks>
    public static TOptions AddLogTide<TOptions>(this TOptions options, ILogTideClient? logtide, AiOptions? ai = null)
        where TOptions : ClientPipelineOptions
    {
        if (logtide == null) return options;
        var policy = new LogTidePipelinePolicy(logtide, ai ?? new AiOptions());
        try
        {
            options.AddPolicy(policy, PipelinePosition.PerCall);
            return options;
        }
        catch (InvalidOperationException)
        {
            return Recorded(options, policy);
        }
    }

    /// <summary>A copy of the options with the recorder: the caller's object is never changed.</summary>
    internal static TOptions Recorded<TOptions>(TOptions options, ILogTideClient? logtide, AiOptions? ai)
        where TOptions : ClientPipelineOptions =>
        logtide == null ? options : Recorded(options, new LogTidePipelinePolicy(logtide, ai ?? new AiOptions()));

    private static TOptions Recorded<TOptions>(TOptions options, PipelinePolicy policy)
        where TOptions : ClientPipelineOptions
    {
        try
        {
            var copy = Thawed(options);
            // building a pipeline freezes the logging options too
            if (copy.ClientLoggingOptions is { } logging) copy.ClientLoggingOptions = Thawed(logging);
            copy.AddPolicy(policy, PipelinePosition.PerCall);
            return copy;
        }
        catch
        {
            // a later System.ClientModel that cannot be copied this way: the client works, unrecorded
            return options;
        }
    }

    // A shallow copy that keeps the type and every setting. Adding a policy replaces the array that
    // holds them, so the original's stay as they are.
    private static T Thawed<T>(T source) where T : class
    {
        var copy = (T)typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(source, null)!;
        var type = typeof(T) == typeof(ClientLoggingOptions) ? typeof(ClientLoggingOptions) : typeof(ClientPipelineOptions);
        type.GetField("_frozen", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(copy, false);
        return copy;
    }
}
