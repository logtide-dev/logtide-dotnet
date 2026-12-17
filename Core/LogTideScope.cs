using LogTide.SDK.Breadcrumbs;
using LogTide.SDK.Tracing;

namespace LogTide.SDK.Core;

public sealed class LogTideScope : IDisposable
{
    private static readonly AsyncLocal<LogTideScope?> _current = new();

    public static LogTideScope? Current => _current.Value;

    public string TraceId { get; }

    /// <summary>Id of the active span in this scope, if any.</summary>
    public string? SpanId { get; internal set; }
    public string? SessionId { get; set; }

    /// <summary>The active span, restored to the previous one when a span finishes.</summary>
    internal Span? ActiveSpan { get; private set; }

    /// <summary>Whether the active span's trace is sampled. True when no span is active.</summary>
    internal bool Sampled => ActiveSpan?.Sampled ?? true;

    /// <summary>The tracestate of the active span's trace.</summary>
    internal string? TraceState => ActiveSpan?.TraceState;

    private readonly BreadcrumbBuffer _breadcrumbs = new(maxSize: 50);
    private readonly LogTideScope? _previous;

    private LogTideScope(string traceId)
    {
        TraceId = traceId;
        _previous = _current.Value;
        _current.Value = this;
    }

    public static LogTideScope Create(string? traceId = null) =>
        new(traceId ?? W3CTraceContext.GenerateTraceId());

    internal void SetActive(Span? span, string? fallbackSpanId = null)
    {
        ActiveSpan = span;
        SpanId = span?.SpanId ?? fallbackSpanId;
    }

    public void AddBreadcrumb(Breadcrumb breadcrumb) => _breadcrumbs.Add(breadcrumb);
    public IReadOnlyList<Breadcrumb> GetBreadcrumbs() => _breadcrumbs.GetAll();

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _current.Value = _previous;
    }
}
