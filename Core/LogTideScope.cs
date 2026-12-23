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
        // a scope inside another starts with its user and tags, and changes only its own
        if (_previous != null)
        {
            _user = _previous._user;
            _tags = _previous._tags;
        }
        _current.Value = this;
    }

    public static LogTideScope Create(string? traceId = null) =>
        new(traceId ?? W3CTraceContext.GenerateTraceId());

    internal void SetActive(Span? span, string? fallbackSpanId = null)
    {
        ActiveSpan = span;
        SpanId = span?.SpanId ?? fallbackSpanId;
    }

    // replaced, never changed, so that what a capture has taken stays as it was
    private volatile IReadOnlyDictionary<string, object?>? _user;
    private volatile IReadOnlyDictionary<string, string> _tags = new Dictionary<string, string>();
    private readonly object _tagsGate = new();

    /// <summary>The user of this scope, or null.</summary>
    public IReadOnlyDictionary<string, object?>? User => _user;

    /// <summary>The tags of this scope.</summary>
    public IReadOnlyDictionary<string, string> Tags => _tags;

    /// <summary>
    /// The user that what is captured in this scope is about. Every log carries it as <c>user</c> in its
    /// metadata, and the request span of the middleware as <c>enduser.id</c>, <c>user.email</c> and
    /// <c>user.name</c>. With no argument, or a null id alone, the user is cleared.
    /// </summary>
    /// <param name="id">A string or a number.</param>
    /// <param name="email">Sent only because you set it here.</param>
    /// <param name="username">The user name.</param>
    /// <param name="extra">Other fields, kept as they are.</param>
    public void SetUser(object? id = null, string? email = null, string? username = null,
        IReadOnlyDictionary<string, object?>? extra = null)
    {
        var user = new Dictionary<string, object?>();
        if (id != null) user["id"] = id;
        if (email != null) user["email"] = email;
        if (username != null) user["username"] = username;
        if (extra != null)
            foreach (var pair in extra) user.TryAdd(pair.Key, pair.Value);
        _user = user.Count > 0 ? user : null;
    }

    /// <summary>A label on everything captured in this scope.</summary>
    public void SetTag(string key, string value)
    {
        if (string.IsNullOrEmpty(key) || value == null) return;
        lock (_tagsGate) _tags = new Dictionary<string, string>(_tags) { [key] = value };
    }

    public void RemoveTag(string key)
    {
        if (key == null) return;
        lock (_tagsGate)
        {
            var tags = new Dictionary<string, string>(_tags);
            tags.Remove(key);
            _tags = tags;
        }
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
