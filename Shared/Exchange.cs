using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using LogTide.SDK.Core;

namespace LogTide.SDK.AI.Hooks;

/// <summary>
/// Follows one request until its answer is known. It is fed with what the client reads, and never reads
/// on its own. No method throws.
/// </summary>
internal sealed class Exchange
{
    private const int MaxBody = 16 << 20;
    private const int MaxLine = 8 << 20;

    private readonly object _gate = new();
    private readonly ProviderApi _api;
    private readonly AiCall _call;
    private bool _done;

    private IStreamCollector? _collector;
    private MemoryStream? _body = new();
    private readonly MemoryStream _line = new();
    private readonly StringBuilder _event = new();
    private int? _status;
    private Func<int, byte[], string>? _errorType;

    public bool Streaming { get; private set; }

    /// <summary>The silence after which the client gives up on a stream, when the hook knows it.</summary>
    public TimeSpan? IdleTimeout { get; set; }

    private Exchange(ProviderApi api, AiCall call)
    {
        _api = api;
        _call = call;
    }

    public AiCall Call => _call;

    /// <summary>Start the span of a request, or return null when there is nothing to record.</summary>
    public static Exchange? Begin(ILogTideClient client, AiOptions options, string provider, ProviderApi api,
        ReadOnlyMemory<byte> requestBody)
    {
        var body = requestBody.IsEmpty ? null : Json.Parse(requestBody.Span);
        var call = client.StartAiCall(new AiCallInfo
        {
            Operation = api.Operation,
            Provider = options.Provider ?? provider,
            Model = body.Str("model"),
            // WithConversation is the narrower setting, so it wins over the client's option
            ConversationId = LogTideAi.CurrentConversationId ?? options.ConversationId
                ?? (body == null ? null : api.Conversation(body)),
            CaptureContent = options.CaptureContent,
            CarriesText = body == null ? null : body.Carries,
            Scope = options.Scope,
        });
        if (!call.IsRecording) return null;

        var exchange = new Exchange(api, call) { Streaming = body.Flag("stream") };
        call.OnShutdown(exchange.Complete);
        if (call.CaptureContent && body != null)
            Guard(() => api.Request(call, body));
        return exchange;
    }

    /// <summary>The answer is a stream of server-sent events.</summary>
    public void StartStream()
    {
        lock (_gate)
        {
            Streaming = true;
            _body = null;
            Guard(() => _collector = _api.Stream(_call.CaptureContent));
        }
    }

    /// <summary>The provider answered with an HTTP error: the body only holds the message.</summary>
    public void HttpError(int status, Func<int, byte[], string> errorType)
    {
        lock (_gate)
        {
            _status = status;
            _errorType = errorType;
        }
    }

    public void Data(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            if (_done) return;
            _call.MarkReceived();
            try
            {
                if (_body == null) Events(data);
                else if (_body.Length + data.Length <= MaxBody) _body.Write(data);
            }
            catch
            {
                // what cannot be read is not recorded
            }
        }
    }

    /// <summary>A body the client holds already, of any size.</summary>
    public void Whole(ReadOnlySpan<byte> body)
    {
        lock (_gate)
        {
            if (_done) return;
            _call.MarkReceived();
            // an error is read by Finish, from the body as it is
            if (_status != null) _body!.Write(body);
            else
            {
                if (Json.Parse(body) is { } data) Guard(() => _api.Response(_call, data));
                _body = null;
            }
            Finish(null);
        }
    }

    /// <summary>The answer was read to its end, or the caller is done with it.</summary>
    public void Complete()
    {
        lock (_gate) Finish(null);
    }

    /// <summary>Reading stopped with <paramref name="error"/>.</summary>
    public void Fail(Exception error, bool cancelledByCaller)
    {
        // a stream the caller gave up on is abandoned, not failed
        lock (_gate) Finish(Streaming && cancelledByCaller ? null : error);
    }

    private void Finish(Exception? error)
    {
        if (_done) return;
        _done = true;
        Guard(Collect);
        if (error != null) _call.RecordError(error);
        _body = null;
        _collector = null;
        _call.End();
    }

    private void Collect()
    {
        if (_status is { } status)
        {
            var bytes = _body?.ToArray() ?? [];
            var message = Json.Parse(bytes).Obj("error").Str("message");
            _call.RecordError(_errorType!(status, bytes), message, status);
        }
        else if (_collector != null)
        {
            _api.Response(_call, _collector.Result());
        }
        else if (_body is { Length: > 0 } && Json.Parse(_body.GetBuffer().AsSpan(0, (int)_body.Length)) is { } data)
        {
            _api.Response(_call, data);
        }
    }

    private void Events(ReadOnlySpan<byte> data)
    {
        while (!_done)
        {
            var end = data.IndexOf((byte)'\n');
            if (end < 0)
            {
                if (_line.Length + data.Length <= MaxLine) _line.Write(data);
                return;
            }
            _line.Write(data[..end]);
            data = data[(end + 1)..];
            var line = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length).TrimEnd('\r');
            _line.SetLength(0);
            if (line.Length == 0)
            {
                if (_event.Length > 0) Event(_event.ToString());
                _event.Clear();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal) && _event.Length + line.Length <= MaxLine)
            {
                _event.Append(line.AsSpan(line.Length > 5 && line[5] == ' ' ? 6 : 5)).Append('\n');
            }
        }
    }

    private void Event(string data)
    {
        if (data.StartsWith("[DONE]", StringComparison.Ordinal))
        {
            Finish(null);
            return;
        }
        if (Json.Parse(Encoding.UTF8.GetBytes(data)) is not { } json) return;
        var type = json.Str("type");
        var failure = json.Obj("error") ?? (type == "error" ? json : null);
        if (failure != null)
        {
            Reported(failure);
            Finish(null);
            return;
        }
        Guard(() => _collector?.Add(json));
        // the caller may well stop here without disposing of the stream
        if (_api.IsLast(type)) Finish(null);
    }

    /// <summary>A failure the provider put inside a successful response.</summary>
    private void Reported(JsonObject failure) =>
        _call.RecordError(ProviderApi.ErrorCode(failure.Str("code"), failure.Str("type")), failure.Str("message"));

    /// <summary>Whether a wait that began at <paramref name="started"/> lasted as long as a timer of the client.</summary>
    public static bool TimedOut(long started, TimeSpan? limit) =>
        limit is { } l && l > TimeSpan.Zero
        // timers may fire a little early
        && Stopwatch.GetElapsedTime(started) >= l - TimeSpan.FromMilliseconds(50);

    public static void Guard(Action action)
    {
        try { action(); }
        catch { /* telemetry never breaks the caller */ }
    }
}
