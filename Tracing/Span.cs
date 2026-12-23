using System.Diagnostics;
using LogTide.SDK.Core;

namespace LogTide.SDK.Tracing;

/// <summary>
/// OTLP span kinds. The numeric values match the OTLP enum.
/// </summary>
public enum SpanKind
{
    Internal = 1,
    Server = 2,
    Client = 3,
    Producer = 4,
    Consumer = 5
}

/// <summary>A link from a span to a span in the same or another trace.</summary>
public sealed class SpanLink
{
    public string TraceId { get; }
    public string SpanId { get; }
    public Dictionary<string, object?> Attributes { get; }

    public SpanLink(string traceId, string spanId, Dictionary<string, object?>? attributes = null)
    {
        TraceId = traceId;
        SpanId = spanId;
        Attributes = attributes ?? new();
    }
}

public sealed class Span
{
    private readonly long _startTimestamp = Stopwatch.GetTimestamp();

    public string SpanId { get; }
    public string TraceId { get; }
    public string? ParentSpanId { get; }
    public string Name { get; set; }
    public SpanKind Kind { get; set; } = SpanKind.Internal;
    public DateTimeOffset StartTime { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndTime { get; private set; }
    public SpanStatus Status { get; private set; } = SpanStatus.Unset;
    public string? StatusMessage { get; private set; }
    public Dictionary<string, object?> Attributes { get; } = new();
    public List<SpanEvent> Events { get; } = new();
    public List<SpanLink> Links { get; } = new();
    public bool IsFinished => EndTime.HasValue;

    /// <summary>False when the trace was not sampled: the span is tracked for propagation but never exported.</summary>
    public bool Sampled { get; internal set; } = true;

    /// <summary>W3C tracestate carried by the trace, exported as the span's traceState.</summary>
    public string? TraceState { get; internal set; }

    internal Span? Previous { get; set; }
    internal string? PreviousSpanId { get; set; }
    internal LogTideScope? Scope { get; set; }
    internal bool OwnsScope { get; set; }

    public Span(string spanId, string traceId, string? parentSpanId, string name)
    {
        SpanId = spanId;
        TraceId = traceId;
        ParentSpanId = parentSpanId;
        Name = name;
    }

    public void SetStatus(SpanStatus status) => Status = status;

    public void SetStatus(SpanStatus status, string? message)
    {
        Status = status;
        StatusMessage = message;
    }

    public void SetAttribute(string key, object? value) => Attributes[key] = value;

    public void AddEvent(string name, Dictionary<string, object?>? attrs = null)
        => Events.Add(new SpanEvent(name, DateTimeOffset.UtcNow, attrs ?? new()));

    public void AddLink(string traceId, string spanId, Dictionary<string, object?>? attributes = null)
        => Links.Add(new SpanLink(traceId, spanId, attributes));

    /// <summary>
    /// Adds an <c>exception</c> event with <c>exception.type</c>, <c>exception.message</c> and
    /// <c>exception.stacktrace</c>, and sets the status to error with the exception message.
    /// </summary>
    public void RecordException(Exception exception)
    {
        if (exception == null) return;
        try
        {
            AddEvent("exception", new Dictionary<string, object?>
            {
                ["exception.type"] = exception.GetType().FullName ?? exception.GetType().Name,
                ["exception.message"] = exception.Message,
                ["exception.stacktrace"] = exception.ToString()
            });
            SetStatus(SpanStatus.Error, exception.Message);
        }
        catch
        {
            // telemetry never breaks the host
        }
    }

    /// <summary>When set, the span ends then and not when it is finished.</summary>
    internal long? LastByteTimestamp { get; set; }

    public void Finish(SpanStatus status = SpanStatus.Ok)
    {
        // an error recorded earlier (RecordException, SetStatus) is not downgraded by the default status
        if (!(Status == SpanStatus.Error && status == SpanStatus.Ok)) Status = status;
        var elapsedTicks = (long)(((LastByteTimestamp ?? Stopwatch.GetTimestamp()) - _startTimestamp) * (10_000_000.0 / Stopwatch.Frequency));
        EndTime = StartTime.AddTicks(Math.Max(0, elapsedTicks));
    }

    internal long StartUnixNano => ToUnixNano(StartTime);
    internal long EndUnixNano => ToUnixNano(EndTime ?? DateTimeOffset.UtcNow);

    internal static long ToUnixNano(DateTimeOffset t)
        => (t.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100L;
}

public sealed class SpanEvent
{
    public string Name { get; }
    public DateTimeOffset Timestamp { get; }
    public Dictionary<string, object?> Attributes { get; }

    public SpanEvent(string name, DateTimeOffset ts, Dictionary<string, object?> attrs)
    {
        Name = name;
        Timestamp = ts;
        Attributes = attrs;
    }
}

public enum SpanStatus { Unset, Ok, Error }

/// <summary>Options for <see cref="Core.ILogTideClient.StartSpan(string, SpanOptions)"/>.</summary>
public sealed class SpanOptions
{
    /// <summary>Span kind. Default: <see cref="SpanKind.Internal"/>.</summary>
    public SpanKind Kind { get; set; } = SpanKind.Internal;

    /// <summary>
    /// Default true: the span becomes the active span of the current scope until it finishes. False makes a
    /// span that leaves the ambient context alone: its trace, parent and sampling come only from these
    /// options, and without a <see cref="TraceId"/> it starts a new trace. For work that outlives the code
    /// that started it, such as a streamed response.
    /// </summary>
    public bool Activate { get; set; } = true;

    /// <summary>Explicit parent span id (for example from an inbound traceparent). Default: the active span, if any.</summary>
    public string? ParentSpanId { get; set; }

    /// <summary>Trace to join. Without an ambient scope for this trace, a new scope is opened until the span finishes.</summary>
    public string? TraceId { get; set; }

    /// <summary>Sampling decision inherited from an inbound traceparent. Null: follow the parent, or decide at a root.</summary>
    public bool? Sampled { get; set; }

    /// <summary>Inbound W3C tracestate, exported on the span as is.</summary>
    public string? TraceState { get; set; }

    /// <summary>Links added at start.</summary>
    public List<SpanLink>? Links { get; set; }

    /// <summary>Attributes set at start.</summary>
    public Dictionary<string, object?>? Attributes { get; set; }
}
