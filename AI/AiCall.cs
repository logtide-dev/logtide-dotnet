using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using LogTide.SDK.Core;
using LogTide.SDK.Tracing;

namespace LogTide.SDK.AI;

/// <summary>
/// One recorded call. Every method is safe to use at any time and never throws; a call made without a
/// client does nothing.
/// </summary>
public sealed class AiCall : IDisposable
{
    private const int MaxOpen = 1000;
    private static readonly LinkedList<AiCall> Open = new();
    private static readonly ConditionalWeakTable<ILogTideClient, object> Clients = new();

    static AiCall() => AppDomain.CurrentDomain.ProcessExit += (_, _) => AtExit();

    private readonly object _gate = new();
    private readonly ILogTideClient? _client;
    private readonly Span? _span;
    private LinkedListNode<AiCall>? _node;
    private bool _failed;
    private bool _ended;
    private readonly string _operation = "";
    private AiClaim? _claim;
    private AiClaim? _covers;
    private (Ambient Before, Ambient Within)? _suspended;
    private Action? _collect;
    private long? _lastByte;

    /// <summary>Whether content is recorded on this call.</summary>
    public bool CaptureContent { get; }

    /// <summary>False for a call that records nothing.</summary>
    public bool IsRecording => _span != null;

    internal static readonly AiCall None = new();

    private AiCall() => _ended = true;

    private AiCall(ILogTideClient client, Span span, bool captureContent, string operation)
    {
        _operation = operation;
        _client = client;
        _span = span;
        CaptureContent = captureContent;
    }

    internal static AiCall Start(ILogTideClient? client, AiCallInfo info)
    {
        if (client == null || info == null) return None;
        try
        {
            var operation = string.IsNullOrEmpty(info.Operation) ? "chat" : info.Operation;
            var tool = operation == "execute_tool";
            var subject = tool ? info.ToolName : info.Model;
            var ambient = AiContext.Ambient;
            var parent = AiContext.ParentFor(info.Scope);

            var span = client.StartSpan(string.IsNullOrEmpty(subject) ? operation : $"{operation} {subject}",
                new SpanOptions
                {
                    Activate = false,
                    Kind = tool ? SpanKind.Internal : SpanKind.Client,
                    TraceId = parent?.TraceId,
                    ParentSpanId = parent?.SpanId,
                    Sampled = parent?.Sampled,
                    TraceState = parent?.TraceState,
                });
            if (span == null) return None;
            var call = new AiCall(client, span, info.CaptureContent, operation);
            if (ambient?.Claim is { } claim)
            {
                if (tool)
                {
                    // what a tool asks a model is a request of its own
                    call._suspended = (ambient, ambient with { Claim = null });
                    AiContext.Set(call._suspended.Value.Within);
                }
                else if (claim.IsSameRequest(operation, info))
                {
                    // an outer recorder of the same request steps aside for this one
                    claim.Taken = true;
                    claim.Failed = false;
                    call._covers = claim;
                }
            }
            call.Set("gen_ai.operation.name", operation);
            call.Set("gen_ai.provider.name", info.Provider);
            call.Set("gen_ai.request.model", info.Model);
            call.Set("gen_ai.tool.name", info.ToolName);
            call.Set("gen_ai.conversation.id",
                string.IsNullOrEmpty(info.ConversationId) ? ambient?.ConversationId : info.ConversationId);
            call.RecordInput(info.SystemInstructions, info.InputMessages);
            if (info.CaptureContent && info.ToolArguments != null)
                Safe(() => call.Set("gen_ai.tool.call.arguments", AiContent.Text(info.ToolArguments)));
            call.Register();
            return call;
        }
        catch
        {
            // telemetry never breaks the caller, and a message here could quote content
            return None;
        }
    }

    /// <summary>
    /// Run <paramref name="action"/> as part of this call, for integrations that wrap another client. If
    /// the same request is recorded inside (same operation, carrying <paramref name="requestText"/>, not
    /// made by a tool), that record is kept and this one is dropped at <see cref="End"/>, unless only this
    /// one failed. <paramref name="toolExecution"/> returns what identifies the tool being run now.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public T Cover<T>(Func<T> action, string? requestText = null, Func<object?>? toolExecution = null)
    {
        if (_span == null) return action();
        lock (_gate) _claim ??= new AiClaim(_operation, requestText, toolExecution);
        var current = AiContext.Ambient;
        return AiContext.In(current == null
            ? new Ambient(null, null, _claim, null)
            : current with { Claim = _claim }, action);
    }

    /// <summary>Set the request model when it is only known after the start.</summary>
    public void RecordRequestModel(string? model)
    {
        if (string.IsNullOrEmpty(model)) return;
        Do(span =>
        {
            span.Name = $"{span.Attributes.GetValueOrDefault("gen_ai.operation.name")} {model}";
            span.SetAttribute("gen_ai.request.model", model);
        });
    }

    /// <summary>For hooks: part of the answer has arrived. A call that does not fail ends there.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public void MarkReceived()
    {
        lock (_gate) _lastByte = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// For hooks that collect an answer: <paramref name="collect"/> records what has arrived when the SDK
    /// is closed, or the process ends, with the call still open.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public void OnShutdown(Action collect)
    {
        lock (_gate) _collect = collect;
    }

    /// <summary>For hooks that see each attempt: how many times the request was sent before.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public void RecordResendCount(int count) => Do(span => span.SetAttribute("http.request.resend_count", (long)count));

    /// <summary>Messages sent; only recorded with content capture on, and never for embeddings.</summary>
    public void RecordInput(IReadOnlyList<AiPart>? systemInstructions, IReadOnlyList<AiMessage>? messages)
    {
        if (!CaptureContent) return;
        Do(span =>
        {
            if (Equals(span.Attributes.GetValueOrDefault("gen_ai.operation.name"), "embeddings")) return;
            if (systemInstructions is { Count: > 0 })
                span.SetAttribute("gen_ai.system_instructions", AiContent.Parts(systemInstructions));
            if (messages is { Count: > 0 })
                span.SetAttribute("gen_ai.input.messages", AiContent.Messages(messages));
        });
    }

    public void RecordUsage(AiUsage usage) => Do(span =>
    {
        void Count(string key, long? n)
        {
            if (n >= 0) span.SetAttribute(key, n.Value);
        }

        Count("gen_ai.usage.input_tokens", usage.InputTokens);
        Count("gen_ai.usage.output_tokens", usage.OutputTokens);
        Count("gen_ai.usage.cache_read.input_tokens", usage.CacheReadInputTokens);
        Count("gen_ai.usage.cache_write.input_tokens", usage.CacheWriteInputTokens);
    });

    public void RecordResponse(AiResponse response) => Do(span =>
    {
        Set("gen_ai.response.model", response.Model);
        Set("gen_ai.response.id", response.Id);
        var reasons = response.FinishReasons?.Where(r => !string.IsNullOrEmpty(r)).Select(r => r!).ToArray();
        if (reasons is { Length: > 0 }) span.SetAttribute("gen_ai.response.finish_reasons", reasons);
        if (!CaptureContent) return;
        if (response.OutputMessages is { Count: > 0 })
            span.SetAttribute("gen_ai.output.messages", AiContent.Messages(response.OutputMessages));
        if (response.ToolResult != null)
            Set("gen_ai.tool.call.result", AiContent.Text(response.ToolResult));
    });

    /// <summary>
    /// Mark the call failed with what was thrown. Without content capture only the type and the HTTP
    /// status are kept: providers quote prompts in their messages.
    /// </summary>
    public void RecordError(Exception error)
    {
        if (error == null) return;
        Do(_ =>
        {
            var type = error.GetType().Name;
            string? message = null, stack = null;
            if (Quotes)
            {
                Safe(() => message = error.Message);
                Safe(() => stack = error.ToString());
            }
            Fail(type, message, Status(error), stack);
        });
    }

    /// <summary>Mark the call failed. <paramref name="message"/> is dropped without content capture.</summary>
    public void RecordError(string errorType, string? message = null, int? httpStatus = null) =>
        Do(_ => Fail(errorType, Quotes ? message : null, httpStatus, null));

    /// <summary>Finish the span. Later calls on the handle do nothing.</summary>
    public void End()
    {
        Resume();
        if (_claim is { Taken: true } claim && (!_failed || claim.Failed))
        {
            Discard();
            return;
        }
        lock (_gate)
        {
            if (_ended) return;
            _ended = true;
        }
        Unregister();
        Safe(() =>
        {
            // an abandoned answer ends when its last byte came, not when somebody gave up on it
            if (!_failed) _span!.LastByteTimestamp = _lastByte;
            _client!.FinishSpan(_span!, _failed ? SpanStatus.Error : SpanStatus.Ok);
        });
    }

    public void Dispose() => End();

    /// <summary>Give up on the call: its span is never exported.</summary>
    internal void Discard()
    {
        lock (_gate)
        {
            if (_ended) return;
            _ended = true;
        }
        Unregister();
        Safe(() =>
        {
            _span!.Sampled = false;
            _client!.FinishSpan(_span);
        });
    }

    private void Fail(string type, string? message, int? status, string? stack)
    {
        if (status != null) _span!.SetAttribute("http.response.status_code", (long)status.Value);
        if (_failed) return;
        _failed = true;
        if (_covers != null) _covers.Failed = true;
        _span!.SetAttribute("error.type", type);
        var attributes = new Dictionary<string, object?> { ["exception.type"] = type };
        if (!string.IsNullOrEmpty(message)) attributes["exception.message"] = message = AiContent.Clamp(message);
        if (!string.IsNullOrEmpty(stack)) attributes["exception.stacktrace"] = AiContent.Clamp(stack);
        _span.AddEvent("exception", attributes);
        _span.SetStatus(SpanStatus.Error, string.IsNullOrEmpty(message) ? type : message);
    }

    // embedding input is never recorded, not even through a message that quotes it
    private bool Quotes => CaptureContent && _operation != "embeddings";

    private void Resume()
    {
        if (_suspended is { } s && ReferenceEquals(AiContext.Ambient, s.Within)) AiContext.Set(s.Before);
    }

    /// <summary>End what is still open with what it has, the newest first so that outer records see it.</summary>
    internal static void CloseOpen(Func<Span, bool> mine)
    {
        AiCall[] open;
        lock (Open) open = Open.Reverse().ToArray();
        foreach (var call in open)
        {
            if (!mine(call._span!)) continue;
            Action? collect;
            lock (call._gate) collect = call._collect;
            if (collect != null) Safe(collect);
            call.End();
        }
    }

    // an application that ends without closing the SDK still sends what its calls had received
    private static void AtExit()
    {
        Safe(() => CloseOpen(_ => true));
        // a LogTideClient sends its own; this is for clients that wrap one
        foreach (var (client, _) in Clients.Where(c => c.Key is not LogTideClient))
            Safe(() => client.FlushAsync().Wait(TimeSpan.FromSeconds(2)));
    }

    private static int? Status(Exception error)
    {
        if (error is HttpRequestException { StatusCode: { } code }) return (int)code;
        try
        {
            // the clients name it Status or StatusCode
            var type = error.GetType();
            var value = (type.GetProperty("StatusCode") ?? type.GetProperty("Status"))?.GetValue(error);
            var status = value == null ? 0 : Convert.ToInt32(value);
            return status >= 100 ? status : null;
        }
        catch
        {
            return null;
        }
    }

    private void Set(string key, string? value)
    {
        if (!string.IsNullOrEmpty(value)) _span!.SetAttribute(key, value);
    }

    private void Do(Action<Span> record)
    {
        lock (_gate)
        {
            if (_ended) return;
            Safe(() => record(_span!));
        }
    }

    // A call nobody ends (a stream never read, a response never looked at) must not stay for ever.
    private void Register()
    {
        Clients.AddOrUpdate(_client!, "");
        AiCall? oldest = null;
        lock (Open)
        {
            _node = Open.AddLast(this);
            if (Open.Count > MaxOpen)
            {
                oldest = Open.First!.Value;
                Open.RemoveFirst();
                oldest._node = null;
            }
        }
        oldest?.Discard();
    }

    private void Unregister()
    {
        lock (Open)
        {
            if (_node?.List != null) Open.Remove(_node);
            _node = null;
        }
    }

    private static void Safe(Action action)
    {
        try { action(); }
        catch { /* telemetry never breaks the caller */ }
    }
}
