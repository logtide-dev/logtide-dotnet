using System.ClientModel;
using System.ClientModel.Primitives;
using System.Reflection;
using LogTide.SDK.AI;
using LogTide.SDK.Core;
using OpenAI;
using OpenAI.Chat;

namespace LogTide.SDK.OpenAI;

/// <summary>
/// An <see cref="OpenAIClient"/> that behaves like any other and records its chat completions,
/// responses and embeddings calls. With a null LogTide client it records nothing.
/// </summary>
public class LogTideOpenAIClient : OpenAIClient
{
    private readonly Uri? _endpoint;
    private bool _recording;

    public LogTideOpenAIClient(ILogTideClient? logtide, ApiKeyCredential credential,
        OpenAIClientOptions? options = null, AiOptions? ai = null)
        : this(credential, (options ?? new OpenAIClientOptions()).AddLogTide(logtide, ai)) =>
        _recording = logtide != null;

    private LogTideOpenAIClient(ApiKeyCredential credential, OpenAIClientOptions options)
        : base(credential, options) => _endpoint = options.Endpoint;

    public override ChatClient GetChatClient(string model) =>
        _recording ? new LogTideChatClient(Pipeline, model, _endpoint) : base.GetChatClient(model);
}

/// <summary>
/// A <see cref="ChatClient"/> that records its calls. A stream keeps the conversation and parent span
/// of the call that made it, also when it is read later.
/// </summary>
public class LogTideChatClient : ChatClient
{
    private readonly bool _recording;

    public LogTideChatClient(ILogTideClient? logtide, string model, ApiKeyCredential credential,
        OpenAIClientOptions? options = null, AiOptions? ai = null)
        : base(model, credential, (options ?? new OpenAIClientOptions()).AddLogTide(logtide, ai)) =>
        _recording = logtide != null;

    internal LogTideChatClient(ClientPipeline pipeline, string model, Uri? endpoint)
        : base(pipeline, model, new OpenAIClientOptions { Endpoint = endpoint }) => _recording = true;

    public override AsyncCollectionResult<StreamingChatCompletionUpdate> CompleteChatStreamingAsync(
        IEnumerable<global::OpenAI.Chat.ChatMessage> messages, ChatCompletionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var stream = base.CompleteChatStreamingAsync(messages, options, cancellationToken);
        return _recording
            ? ContextAsyncCollection<StreamingChatCompletionUpdate>.Wrap(stream, AiContext.Capture(), cancellationToken)
            : stream;
    }

    public override CollectionResult<StreamingChatCompletionUpdate> CompleteChatStreaming(
        IEnumerable<global::OpenAI.Chat.ChatMessage> messages, ChatCompletionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var stream = base.CompleteChatStreaming(messages, options, cancellationToken);
        return _recording
            ? ContextCollection<StreamingChatCompletionUpdate>.Wrap(stream, AiContext.Capture(), cancellationToken)
            : stream;
    }
}

// The client's collections send their request when read. These hand out the same pages and values, each
// step in the context of the call. GetValuesFromPageAsync is protected on the client's type, so it is
// reached through reflection; should that ever fail, the client's own collection is used as it is.

internal sealed class ContextAsyncCollection<T>(AsyncCollectionResult<T> inner, AiContext context,
    CancellationToken caller) : AsyncCollectionResult<T>
{
    private static readonly MethodInfo Values = typeof(AsyncCollectionResult<T>)
        .GetMethod("GetValuesFromPageAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    // a later System.ClientModel without the method leaves the collection as it is: still recorded
    public static AsyncCollectionResult<T> Wrap(AsyncCollectionResult<T> inner, AiContext context, CancellationToken caller) =>
        Values == null ? inner : new ContextAsyncCollection<T>(inner, context, caller);

    public override IAsyncEnumerable<ClientResult> GetRawPagesAsync() =>
        context.Restore(inner.GetRawPagesAsync(), caller);

    protected override IAsyncEnumerable<T> GetValuesFromPageAsync(ClientResult page) => context.Restore(
        (IAsyncEnumerable<T>)Values.Invoke(inner, BindingFlags.DoNotWrapExceptions, null, [page], null)!, caller);

    public override ContinuationToken? GetContinuationToken(ClientResult page) => inner.GetContinuationToken(page);
}

internal sealed class ContextCollection<T>(CollectionResult<T> inner, AiContext context, CancellationToken caller)
    : CollectionResult<T>
{
    private static readonly MethodInfo Values = typeof(CollectionResult<T>)
        .GetMethod("GetValuesFromPage", BindingFlags.Instance | BindingFlags.NonPublic)!;

    // a later System.ClientModel without the method leaves the collection as it is: still recorded
    public static CollectionResult<T> Wrap(CollectionResult<T> inner, AiContext context, CancellationToken caller) =>
        Values == null ? inner : new ContextCollection<T>(inner, context, caller);

    public override IEnumerable<ClientResult> GetRawPages() => context.Restore(inner.GetRawPages(), caller);

    protected override IEnumerable<T> GetValuesFromPage(ClientResult page) => context.Restore(
        (IEnumerable<T>)Values.Invoke(inner, BindingFlags.DoNotWrapExceptions, null, [page], null)!, caller);

    public override ContinuationToken? GetContinuationToken(ClientResult page) => inner.GetContinuationToken(page);
}
