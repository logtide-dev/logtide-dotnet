using System.Reflection;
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
            response = await call.Cover(() => base.GetResponseAsync(messages, chatOptions, cancellationToken),
                RequestText(messages), ToolExecution).ConfigureAwait(false);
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
        var text = RequestText(messages);
        var updates = new List<ChatResponseUpdate>();
        IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;

        // with what was received so far, also when the SDK closes before the stream does
        var recorded = false;
        void Collect()
        {
            lock (updates)
            {
                if (recorded || updates.Count == 0) return;
                recorded = true;
                try { Record(call, updates.ToChatResponse()); }
                catch { /* telemetry never breaks the caller */ }
            }
        }
        call.OnShutdown(Collect);

        try
        {
            while (true)
            {
                try
                {
                    enumerator ??= call.Cover(() =>
                        base.GetStreamingResponseAsync(messages, chatOptions, token).GetAsyncEnumerator(token),
                        text, ToolExecution);
                    if (!await call.Cover(() => enumerator.MoveNextAsync(), text, ToolExecution).ConfigureAwait(false))
                        break;
                }
                catch (Exception e)
                {
                    // a stream the caller gave up on is abandoned, not failed
                    if (!token.IsCancellationRequested) call.RecordError(e);
                    throw;
                }
                if (call.IsRecording)
                {
                    lock (updates) updates.Add(enumerator.Current);
                    call.MarkReceived();
                }
                yield return enumerator.Current;
            }
        }
        finally
        {
            Collect();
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
            // for a second recorder further up
            CarriesText = text => messages.Any(m => m.Contents.OfType<TextContent>().Any(t => t.Text == text)),
        });
        if (!call.CaptureContent) return call;
        try
        {
            call.RecordInput(
                string.IsNullOrEmpty(chatOptions?.Instructions) ? null : [AiPart.Text(chatOptions.Instructions)],
                messages.Select(SafeMessage).OfType<AiMessage>().ToList());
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

    // the tool that FunctionInvokingChatClient is running now, read by name: it is not in the abstractions
    private static readonly PropertyInfo? Invocation = System.Type
        .GetType("Microsoft.Extensions.AI.FunctionInvokingChatClient, Microsoft.Extensions.AI")?
        .GetProperty("CurrentContext", BindingFlags.Public | BindingFlags.Static);

    private static object? ToolExecution() => Invocation?.GetValue(null);

    // what a request further down must carry to be this one
    private static string? RequestText(IEnumerable<ChatMessage> messages)
    {
        try
        {
            return messages.SelectMany(m => m.Contents).OfType<TextContent>()
                .LastOrDefault(t => !string.IsNullOrEmpty(t.Text))?.Text;
        }
        catch
        {
            return null;
        }
    }

    private static AiMessage? SafeMessage(ChatMessage message)
    {
        try { return Message(message); }
        catch { return null; }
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
