using System.Runtime.CompilerServices;
using LogTide.SDK.AI;
using LogTide.SDK.Core;
using Microsoft.Extensions.AI;

namespace LogTide.SDK.Extensions.AI;

public static class LogTideChatClientExtensions
{
    /// <summary>
    /// A client that behaves like <paramref name="client"/> and records its calls. When the request is
    /// also recorded further down, by a wrapped OpenAI or Anthropic client or by a second use of this
    /// method, that record is kept and this one is dropped. With a null <paramref name="logtide"/> the
    /// client is returned as it is.
    /// </summary>
    public static IChatClient WithLogTide(this IChatClient client, ILogTideClient? logtide, AiOptions? ai = null) =>
        logtide == null ? client : new RecordedChatClient(client, logtide, ai ?? new AiOptions());
}

internal sealed class RecordedChatClient(IChatClient inner, ILogTideClient logtide, AiOptions options)
    : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? chatOptions = null,
        CancellationToken cancellationToken = default)
    {
        var context = AiContext.Capture();
        return context.Run(() => Record(messages, chatOptions, cancellationToken), cancellationToken);
    }

    private async Task<ChatResponse> Record(IEnumerable<ChatMessage> messages, ChatOptions? chatOptions,
        CancellationToken cancellationToken)
    {
        // read once: the sequence may not be repeatable
        messages = messages as IReadOnlyCollection<ChatMessage> ?? messages.ToList();
        using var call = Start(messages, chatOptions);
        ChatResponse response;
        try
        {
            response = await call.Cover(() => base.GetResponseAsync(messages, chatOptions, cancellationToken))
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            call.RecordError(e);
            throw;
        }
        Record(call, response);
        return response;
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? chatOptions = null, CancellationToken cancellationToken = default)
    {
        var context = AiContext.Capture();
        return context.Restore(Follow(messages, chatOptions, cancellationToken), cancellationToken);
    }

    private async IAsyncEnumerable<ChatResponseUpdate> Follow(IEnumerable<ChatMessage> messages, ChatOptions? chatOptions,
        CancellationToken callToken, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // as the async iterators of the clients do with the two tokens
        using var linked = callToken.CanBeCanceled && cancellationToken.CanBeCanceled && callToken != cancellationToken
            ? CancellationTokenSource.CreateLinkedTokenSource(callToken, cancellationToken)
            : null;
        var token = linked?.Token ?? (cancellationToken.CanBeCanceled ? cancellationToken : callToken);
        messages = messages as IReadOnlyCollection<ChatMessage> ?? messages.ToList();
        using var call = Start(messages, chatOptions);
        var updates = new List<ChatResponseUpdate>();
        IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;
        try
        {
            while (true)
            {
                try
                {
                    enumerator ??= call.Cover(() =>
                        base.GetStreamingResponseAsync(messages, chatOptions, token).GetAsyncEnumerator(token));
                    if (!await call.Cover(() => enumerator.MoveNextAsync()).ConfigureAwait(false)) break;
                }
                catch (Exception e)
                {
                    // a stream the caller gave up on is abandoned, not failed
                    if (!token.IsCancellationRequested) call.RecordError(e);
                    throw;
                }
                if (call.IsRecording) updates.Add(enumerator.Current);
                yield return enumerator.Current;
            }
        }
        finally
        {
            // with what was received so far
            if (updates.Count > 0)
            {
                try { Record(call, updates.ToChatResponse()); }
                catch { /* telemetry never breaks the caller */ }
            }
            if (enumerator != null) await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private AiCall Start(IEnumerable<ChatMessage> messages, ChatOptions? chatOptions)
    {
        ChatClientMetadata? metadata = null;
        try { metadata = InnerClient.GetService(typeof(ChatClientMetadata)) as ChatClientMetadata; }
        catch { /* the provider name is optional */ }

        var call = logtide.StartAiCall(new AiCallInfo
        {
            Provider = options.Provider ?? metadata?.ProviderName,
            Model = chatOptions?.ModelId ?? metadata?.DefaultModelId,
            ConversationId = LogTideAi.CurrentConversationId ?? options.ConversationId ?? chatOptions?.ConversationId,
            CaptureContent = options.CaptureContent,
            Scope = options.Scope,
        });
        if (!call.CaptureContent) return call;
        try
        {
            call.RecordInput(
                string.IsNullOrEmpty(chatOptions?.Instructions) ? null : [AiPart.Text(chatOptions.Instructions)],
                messages.Select(Message).ToList());
        }
        catch { /* telemetry never breaks the caller */ }
        return call;
    }

    private static void Record(AiCall call, ChatResponse response)
    {
        try
        {
            if (response.Usage is { } usage)
                call.RecordUsage(new AiUsage
                {
                    InputTokens = usage.InputTokenCount,
                    OutputTokens = usage.OutputTokenCount,
                    CacheReadInputTokens = usage.CachedInputTokenCount,
                    CacheWriteInputTokens = usage.AdditionalCounts?.TryGetValue("CacheCreationInputTokens", out var written) == true
                        ? written
                        : null,
                });
            var finish = response.FinishReason?.Value;
            call.RecordResponse(new AiResponse
            {
                Model = response.ModelId,
                Id = response.ResponseId,
                FinishReasons = [finish],
                OutputMessages = call.CaptureContent
                    ? response.Messages.Select(m =>
                    {
                        var message = Message(m);
                        message.FinishReason = finish;
                        return message;
                    }).ToList()
                    : null,
            });
        }
        catch { /* telemetry never breaks the caller */ }
    }

    private static AiMessage Message(ChatMessage message) =>
        new(message.Role.Value, message.Contents.Select(Part).OfType<AiPart>().ToArray());

    private static AiPart? Part(AIContent content) => content switch
    {
        TextReasoningContent r => string.IsNullOrEmpty(r.Text) ? null : AiPart.Reasoning(r.Text),
        TextContent t => string.IsNullOrEmpty(t.Text) ? null : AiPart.Text(t.Text),
        FunctionCallContent f => AiPart.ToolCall(f.CallId, f.Name, f.Arguments),
        FunctionResultContent r => AiPart.ToolCallResponse(r.CallId, Result(r.Result)),
        DataContent d => AiPart.Blob(Modality(d.MediaType), d.MediaType, d.Data.Length),
        UriContent u => AiPart.Uri(Modality(u.MediaType)),
        HostedFileContent f => AiPart.File(Modality(f.MediaType)),
        UsageContent => null,
        var other => AiPart.Other(other.GetType().Name),
    };

    private static object? Result(object? result) => result switch
    {
        AIContent one => new[] { Part(one) }.OfType<AiPart>().ToList(),
        IEnumerable<AIContent> many => many.Select(Part).OfType<AiPart>().ToList(),
        _ => result,
    };

    private static string Modality(string? mediaType) => mediaType?.Split('/')[0] switch
    {
        "image" => "image",
        "audio" => "audio",
        "video" => "video",
        _ => "file",
    };
}
