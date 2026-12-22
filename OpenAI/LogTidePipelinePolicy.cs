using System.ClientModel.Primitives;
using LogTide.SDK.AI;
using LogTide.SDK.AI.Hooks;
using LogTide.SDK.Core;

namespace LogTide.SDK.OpenAI;

/// <summary>
/// Records the model calls of a <c>System.ClientModel</c> pipeline. It runs once per call, outside the
/// retry policy, and changes neither the request nor what the response says.
/// </summary>
internal sealed class LogTidePipelinePolicy(ILogTideClient client, AiOptions options) : PipelinePolicy
{
    private const int MaxRequest = 32 << 20;

    // marks a message already being recorded, when the policy was added twice
    private sealed class Seen;

    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        var exchange = Begin(message);
        if (exchange == null)
        {
            ProcessNext(message, pipeline, currentIndex);
            return;
        }
        try
        {
            ProcessNext(message, pipeline, currentIndex);
        }
        catch (Exception e)
        {
            exchange.Fail(e, message.CancellationToken.IsCancellationRequested);
            throw;
        }
        Observe(message, exchange);
    }

    public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline,
        int currentIndex)
    {
        var exchange = Begin(message);
        if (exchange == null)
        {
            await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
            return;
        }
        try
        {
            await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            exchange.Fail(e, message.CancellationToken.IsCancellationRequested);
            throw;
        }
        Observe(message, exchange);
    }

    private Exchange? Begin(PipelineMessage message)
    {
        try
        {
            var request = message.Request;
            if (request.Method != "POST" || request.Uri == null) return null;
            var path = request.Uri.AbsolutePath.TrimEnd('/');
            ProviderApi? api =
                path.EndsWith("/chat/completions", StringComparison.Ordinal) ? ChatCompletionsApi.Instance :
                path.EndsWith("/responses", StringComparison.Ordinal) ? ResponsesApi.Instance :
                path.EndsWith("/embeddings", StringComparison.Ordinal) ? EmbeddingsApi.Instance : null;
            if (api == null || message.TryGetProperty(typeof(Seen), out _)) return null;
            message.SetProperty(typeof(Seen), true);
            return Exchange.Begin(client, options, "openai", api, Body(message));
        }
        catch
        {
            return null;
        }
    }

    private static ReadOnlyMemory<byte> Body(PipelineMessage message)
    {
        // a content that cannot tell its length may be a stream that can only be read once
        var content = message.Request.Content;
        if (content == null || !content.TryComputeLength(out var length) || length > MaxRequest) return default;
        var copy = new MemoryStream((int)length);
        // not with the call's token: a call cancelled before it is sent is recorded too
        content.WriteTo(copy, CancellationToken.None);
        return copy.GetBuffer().AsMemory(0, (int)copy.Length);
    }

    private static void Observe(PipelineMessage message, Exchange exchange)
    {
        try
        {
            var response = message.Response;
            if (response == null)
            {
                exchange.Complete();
                return;
            }
            if (response.IsError)
                exchange.HttpError(response.Status, (_, _) => "ClientResultException");

            if (message.BufferResponse)
            {
                // the pipeline has the whole body already: reading it takes nothing from the caller
                exchange.Whole(response.Content.ToMemory().Span);
            }
            else if (response.ContentStream is { } stream)
            {
                if (!response.IsError && response.Headers.TryGetValue("Content-Type", out var type)
                    && type?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
                    exchange.StartStream();
                response.ContentStream = new TapStream(stream, exchange);
            }
            else
            {
                exchange.Complete();
            }
        }
        catch
        {
            exchange.Complete();
        }
    }
}
