using System.Runtime.CompilerServices;
using Anthropic;
using LogTide.SDK.AI;
using LogTide.SDK.Core;

namespace LogTide.SDK.Anthropic;

public static class LogTideAnthropicExtensions
{
    /// <summary>
    /// A client that behaves like <paramref name="client"/> and records its messages calls, tool
    /// runners and message threads included. <paramref name="client"/> is not changed. With a null
    /// <paramref name="logtide"/> it is returned as it is.
    /// </summary>
    /// <param name="client">The client to record.</param>
    /// <param name="logtide">Where the spans go.</param>
    /// <param name="ai">Content capture, conversation, provider name and parent scope.</param>
    /// <param name="keepClientTelemetry">
    /// The Anthropic client has spans of its own, for listeners of <c>com.anthropic.sdk.csharp</c>. They
    /// are turned off on the returned client so that a call is not counted twice.
    /// </param>
    /// <exception cref="NotSupportedException">
    /// The client has <c>Handlers</c>: add a <see cref="LogTideAnthropicHandler"/> to them instead.
    /// </exception>
    public static IAnthropicClient WithLogTide(this IAnthropicClient client, ILogTideClient? logtide,
        AiOptions? ai = null, bool keepClientTelemetry = false)
    {
        if (logtide == null) return client;
        // a handler belongs to one chain: the client's own cannot be moved into a second one
        if (client.Handlers.Count > 0)
            throw new NotSupportedException(
                "This client has handlers of its own: add new LogTideAnthropicHandler(...) to its Handlers instead.");

        var recorded = client.WithOptions(o =>
        {
            o.Handlers = [new LogTideAnthropicHandler(logtide, ai, client.StreamIdleTimeout)];
            if (!keepClientTelemetry) o.OpenTelemetry = false;
            return o;
        });
        // clients for other clouds are told apart by their type, so theirs is kept
        if (recorded.GetType() != typeof(AnthropicClient)) return recorded;
        try
        {
            return KeepContext(recorded);
        }
        catch (TypeLoadException)
        {
            // a later client added a member to IAnthropicClient: calls are still recorded, and take the
            // conversation and parent span of the moment they are sent
            return recorded;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IAnthropicClient KeepContext(IAnthropicClient client) => new ContextClient(client);
}
