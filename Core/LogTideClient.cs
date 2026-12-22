using System.Diagnostics;
using System.Text.Json;
using LogTide.SDK.Breadcrumbs;
using LogTide.SDK.Enums;
using LogTide.SDK.Exceptions;
using LogTide.SDK.Internal;
using LogTide.SDK.Models;
using LogTide.SDK.Tracing;
using LogTide.SDK.Transport;

namespace LogTide.SDK.Core;

public sealed class LogTideClient : ILogTideClient
{
    private readonly ClientOptions _options;
    private readonly BatchTransport _transport;
    private string? _hostnameValue;
    private string HostName => _hostnameValue ??= _options.HostnameOrDefault;
    private readonly SpanManager _spanManager = new();
    private readonly HttpClient _queryHttpClient;
    private readonly bool _ownsHttpClient;
    private int _disposed; // 0 = not disposed, 1 = disposed; accessed via Interlocked

    /// <summary>
    /// Creates a new LogTide client from a DSN string.
    /// </summary>
    public static LogTideClient FromDsn(string dsn, ClientOptions? baseOptions = null)
    {
        var opts = baseOptions ?? new ClientOptions();
        opts.Dsn = dsn;
        opts.Resolve();
        var httpClient = new HttpClient
        {
            BaseAddress = new Uri(opts.ApiUrl.TrimEnd('/')),
            Timeout = TimeSpan.FromSeconds(opts.HttpTimeoutSeconds)
        };
        httpClient.DefaultRequestHeaders.TryAddWithoutValidation("X-API-Key", opts.ApiKey);
        return new LogTideClient(opts,
            new LogTideHttpTransport(httpClient),
            new OtlpHttpTransport(httpClient, opts),
            httpClient,
            ownsHttpClient: true);
    }

    /// <summary>
    /// Creates a new LogTide client with an IHttpClientFactory (for DI scenarios).
    /// </summary>
    public LogTideClient(ClientOptions options, IHttpClientFactory httpClientFactory)
    {
        var httpClient = httpClientFactory.CreateClient("LogTide");
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Resolve();
        _transport = new BatchTransport(
            new LogTideHttpTransport(httpClient),
            new OtlpHttpTransport(httpClient, options),
            options);
        TrackForExit();
        _queryHttpClient = httpClient;
        _ownsHttpClient = false; // factory manages lifetime
        foreach (var integration in options.Integrations)
            integration.Setup(this);
    }

    /// <summary>
    /// Creates a new LogTide client for testing or direct construction.
    /// </summary>
    internal LogTideClient(ClientOptions options, ILogTransport logTransport, ISpanTransport? spanTransport,
        HttpClient? queryHttpClient = null, bool ownsHttpClient = false, TimeProvider? time = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Resolve();
        _transport = new BatchTransport(logTransport, spanTransport, options, time);
        TrackForExit();
        _ownsHttpClient = ownsHttpClient || queryHttpClient == null;
        _queryHttpClient = queryHttpClient ?? new HttpClient { BaseAddress = new Uri(options.ApiUrl.TrimEnd('/')) };
        if (!_queryHttpClient.DefaultRequestHeaders.Contains("X-API-Key") && !string.IsNullOrEmpty(options.ApiKey))
            _queryHttpClient.DefaultRequestHeaders.TryAddWithoutValidation("X-API-Key", options.ApiKey);
        foreach (var integration in options.Integrations)
            integration.Setup(this);
    }

    public void Log(LogEntry entry)
    {
        if (entry == null) return;
        try { Capture(entry); }
        catch (Exception e)
        {
            // capture never breaks the host
            if (_options.Debug) Console.WriteLine($"[LogTide] Log failed: {e.Message}");
        }
    }

    private void Capture(LogEntry entry)
    {
        // after close the transport only counts what it is given
        if (Volatile.Read(ref _disposed) == 1)
        {
            _transport.Enqueue(entry);
            return;
        }
        entry.Metadata ??= new();
        var scope = LogTideScope.Current;
        var (activeTraceId, activeSpanId) = ActiveContext(scope);
        if (string.IsNullOrEmpty(entry.TraceId))
            entry.TraceId = activeTraceId ?? scope?.TraceId ?? (_options.AutoTraceId ? W3CTraceContext.GenerateTraceId() : null);
        if (string.IsNullOrEmpty(entry.SpanId))
            entry.SpanId = activeSpanId ?? scope?.SpanId;
        if (string.IsNullOrEmpty(entry.SessionId))
            entry.SessionId = scope?.SessionId;

        // a copy: the caller's dictionary may be used again, in another request
        entry.Metadata = new Dictionary<string, object?>(entry.Metadata);
        if (scope != null) AddScopeData(entry.Metadata, scope);

        entry.Hostname ??= HostName;
        if (!string.IsNullOrEmpty(entry.Hostname)) entry.Metadata.TryAdd("hostname", entry.Hostname);

        if (scope != null)
        {
            var crumbs = scope.GetBreadcrumbs();
            if (crumbs.Count > 0) entry.Metadata.TryAdd("breadcrumbs", crumbs);
        }
        foreach (var kvp in _options.GlobalMetadata)
            entry.Metadata.TryAdd(kvp.Key, kvp.Value);

        // Stamp SDK identity; caller-provided value wins
        entry.Metadata.TryAdd("sdk", SdkIdentity);

        // BeforeSend hook: may mutate or drop the entry. A buggy hook must
        // never lose the entry or throw to the caller.
        if (_options.BeforeSend != null)
        {
            LogEntry? result;
            try { result = _options.BeforeSend(entry); }
            catch (Exception hookError)
            {
                if (_options.Debug)
                    Console.WriteLine($"[LogTide] BeforeSend threw, keeping entry: {hookError.Message}");
                result = entry;
            }
            if (result == null) return;
            entry = result;
        }

        // Sampling (applied after BeforeSend)
        if (_options.SampleRate < 1.0 && Random.Shared.NextDouble() > _options.SampleRate)
            return;

        _transport.Enqueue(entry);
    }

    // With no SDK span active, an OpenTelemetry Activity is the active span.
    private static (string? TraceId, string? SpanId) ActiveContext(LogTideScope? scope)
    {
        try
        {
            if (scope?.ActiveSpan != null) return (scope.ActiveSpan.TraceId, scope.ActiveSpan.SpanId);
            var activity = Activity.Current;
            if (activity != null && activity.IdFormat == ActivityIdFormat.W3C && activity.TraceId != default)
                return (activity.TraceId.ToHexString(), activity.SpanId.ToHexString());
        }
        catch
        {
            // correlation is best effort
        }
        return (null, null);
    }

    // 003 §6 and 004 §4: the entry's own user wins, the scope's tags win over the entry's
    private static void AddScopeData(Dictionary<string, object?> metadata, LogTideScope scope)
    {
        if (scope.User is { } user) metadata.TryAdd("user", user);

        var tags = scope.Tags;
        if (tags.Count == 0) return;
        var merged = new Dictionary<string, object?>();
        if (metadata.TryGetValue("tags", out var own) && own != null)
        {
            if (own is IEnumerable<KeyValuePair<string, string>> strings)
                foreach (var pair in strings) merged[pair.Key] = pair.Value;
            else if (own is IEnumerable<KeyValuePair<string, object?>> objects)
                foreach (var pair in objects) merged[pair.Key] = pair.Value;
            else
                // not labels: the caller's value is kept under another name
                metadata["user_data_tags"] = own;
        }
        foreach (var pair in tags) merged[pair.Key] = pair.Value;
        metadata["tags"] = merged;
    }

    public void Debug(string service, string message, Dictionary<string, object?>? metadata = null)
        => Log(new LogEntry { Service = service, Level = LogLevel.Debug, Message = message, Metadata = metadata ?? new() });
    public void Info(string service, string message, Dictionary<string, object?>? metadata = null)
        => Log(new LogEntry { Service = service, Level = LogLevel.Info, Message = message, Metadata = metadata ?? new() });
    public void Warn(string service, string message, Dictionary<string, object?>? metadata = null)
        => Log(new LogEntry { Service = service, Level = LogLevel.Warn, Message = message, Metadata = metadata ?? new() });
    public void Error(string service, string message, Dictionary<string, object?>? metadata = null)
        => Log(new LogEntry { Service = service, Level = LogLevel.Error, Message = message, Metadata = metadata ?? new() });
    public void Error(string service, string message, Exception exception)
        => Log(new LogEntry { Service = service, Level = LogLevel.Error, Message = message, Metadata = new() { ["exception"] = SerializeException(exception) } });
    public void Critical(string service, string message, Dictionary<string, object?>? metadata = null)
        => Log(new LogEntry { Service = service, Level = LogLevel.Critical, Message = message, Metadata = metadata ?? new() });
    public void Critical(string service, string message, Exception exception)
        => Log(new LogEntry { Service = service, Level = LogLevel.Critical, Message = message, Metadata = new() { ["exception"] = SerializeException(exception) } });

    public Task FlushAsync(CancellationToken cancellationToken = default) => _transport.FlushAsync(cancellationToken);

    internal Task Settled() => _transport.Settled();

    // Clients not disposed yet, to send what they hold when the process ends. Held weakly: this list
    // keeps none of them alive.
    private static readonly List<WeakReference<LogTideClient>> Live = new();

    static LogTideClient() => AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushAllAtExit();

    private void TrackForExit()
    {
        lock (Live)
        {
            Live.RemoveAll(r => !r.TryGetTarget(out var c) || Volatile.Read(ref c._disposed) == 1);
            Live.Add(new WeakReference<LogTideClient>(this));
        }
    }

    internal static void FlushAllAtExit()
    {
        LogTideClient[] clients;
        lock (Live)
            clients = Live.Select(r => r.TryGetTarget(out var c) ? c : null).OfType<LogTideClient>().ToArray();
        // one client that cannot reach its server does not use up the others' time
        Parallel.ForEach(clients, client =>
        {
            try
            {
                if (Volatile.Read(ref client._disposed) == 1) return;
                client.CloseAiCalls();
                client._transport.FlushAtExit();
            }
            catch
            {
                // the process is ending
            }
        });
    }

    public Span StartSpan(string name, string? parentSpanId = null)
        => StartSpan(name, new SpanOptions { ParentSpanId = parentSpanId });

    public Span StartSpan(string name, SpanOptions options)
    {
        try { return StartSpanCore(name, options ?? new SpanOptions()); }
        catch (Exception ex)
        {
            // telemetry never breaks the host: hand back a detached span that is never exported
            if (_options.Debug) Console.WriteLine($"[LogTide] StartSpan failed: {ex.Message}");
            return new Span(W3CTraceContext.GenerateSpanId(), W3CTraceContext.GenerateTraceId(), null, name)
            {
                Sampled = false
            };
        }
    }

    private Span StartSpanCore(string name, SpanOptions options)
    {
        if (!options.Activate) return StartDetachedSpan(name, options);

        var scope = LogTideScope.Current;
        var ownsScope = false;
        if (scope == null || (options.TraceId != null && options.TraceId != scope.TraceId))
        {
            // a unit of work with no ambient context (queue job, command) gets its own trace
            scope = LogTideScope.Create(options.TraceId);
            ownsScope = true;
        }

        var traceId = scope.TraceId;
        var previous = scope.ActiveSpan;
        var parentSpanId = options.ParentSpanId ?? scope.SpanId;

        bool sampled;
        string? traceState;
        if (options.Sampled.HasValue)
        {
            sampled = options.Sampled.Value;
            traceState = options.TraceState;
        }
        else if (previous != null)
        {
            sampled = previous.Sampled;
            traceState = options.TraceState ?? previous.TraceState;
        }
        else if (options.ParentSpanId != null || scope.SpanId != null)
        {
            sampled = true;
            traceState = options.TraceState;
        }
        else
        {
            sampled = TraceSampling.ShouldSample(traceId, _options.TracesSampleRate, out var th);
            traceState = options.TraceState ?? th;
        }

        var span = _spanManager.StartSpan(name, traceId, parentSpanId);
        span.Kind = options.Kind;
        span.Sampled = sampled;
        span.TraceState = traceState;
        span.Scope = scope;
        span.OwnsScope = ownsScope;
        span.Previous = previous;
        span.PreviousSpanId = previous == null ? scope.SpanId : null;
        Decorate(span, options);

        scope.SetActive(span);
        return span;
    }

    private Span StartDetachedSpan(string name, SpanOptions options)
    {
        var traceId = options.TraceId ?? W3CTraceContext.GenerateTraceId();
        var traceState = options.TraceState;
        var sampled = options.Sampled ?? true;
        if (options.Sampled == null && options.ParentSpanId == null)
        {
            sampled = TraceSampling.ShouldSample(traceId, _options.TracesSampleRate, out var th);
            traceState ??= th;
        }

        var span = _spanManager.StartSpan(name, traceId, options.ParentSpanId);
        span.Kind = options.Kind;
        span.Sampled = sampled;
        span.TraceState = traceState;
        Decorate(span, options);
        return span;
    }

    private static void Decorate(Span span, SpanOptions options)
    {
        if (options.Attributes != null)
            foreach (var kv in options.Attributes) span.SetAttribute(kv.Key, kv.Value);
        if (options.Links != null)
            foreach (var link in options.Links)
                if (link != null) span.AddLink(link.TraceId, link.SpanId, link.Attributes);
    }

    public void FinishSpan(Span span, SpanStatus status = SpanStatus.Ok)
    {
        if (span == null) return;
        try
        {
            if (!_spanManager.TryFinishSpan(span.SpanId, status, out var finished) || finished == null) return;
            Deactivate(finished);
            if (finished.Sampled) _transport.EnqueueSpan(finished);
        }
        catch (Exception ex)
        {
            if (_options.Debug) Console.WriteLine($"[LogTide] FinishSpan failed: {ex.Message}");
        }
    }

    // Finishing a span makes the previous unfinished span active again.
    private static void Deactivate(Span span)
    {
        var scope = span.Scope;
        if (scope == null) return;
        try
        {
            if (ReferenceEquals(scope.ActiveSpan, span))
            {
                var p = span.Previous;
                var fallback = span.PreviousSpanId;
                while (p != null && p.IsFinished) { fallback = p.PreviousSpanId; p = p.Previous; }
                scope.SetActive(p, p == null ? fallback : null);
            }
        }
        finally
        {
            if (span.OwnsScope) scope.Dispose();
        }
    }

    public void AddBreadcrumb(Breadcrumb breadcrumb)
        => LogTideScope.Current?.AddBreadcrumb(breadcrumb);

    public ClientMetrics GetMetrics() => _transport.GetMetrics();
    public void ResetMetrics() => _transport.ResetMetrics();
    public CircuitState GetCircuitBreakerState() => _transport.CircuitBreakerState;

    #region Query Methods

    public async Task<LogsResponse> QueryAsync(QueryOptions options, CancellationToken cancellationToken = default)
    {
        var queryParams = new List<string>();

        if (!string.IsNullOrEmpty(options.Service))
            queryParams.Add($"service={Uri.EscapeDataString(options.Service)}");
        if (options.Level.HasValue)
            queryParams.Add($"level={options.Level.Value.ToApiString()}");
        if (options.From.HasValue)
            queryParams.Add($"from={Uri.EscapeDataString(options.From.Value.ToString("O"))}");
        if (options.To.HasValue)
            queryParams.Add($"to={Uri.EscapeDataString(options.To.Value.ToString("O"))}");
        if (!string.IsNullOrEmpty(options.Query))
            queryParams.Add($"q={Uri.EscapeDataString(options.Query)}");
        queryParams.Add($"limit={options.Limit}");
        queryParams.Add($"offset={options.Offset}");

        var url = HttpSender.Endpoint(_queryHttpClient, "/api/v1/logs") + $"?{string.Join("&", queryParams)}";
        using var response = await _queryHttpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new ApiException((int)response.StatusCode, errorBody);
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize<LogsResponse>(json, JsonConfig.Options);
        return result ?? new LogsResponse();
    }

    public async Task<List<LogEntry>> GetByTraceIdAsync(string traceId, CancellationToken cancellationToken = default)
    {
        var url = HttpSender.Endpoint(_queryHttpClient, $"/api/v1/logs/trace/{Uri.EscapeDataString(traceId)}");
        using var response = await _queryHttpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new ApiException((int)response.StatusCode, errorBody);
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize<LogsResponse>(json, JsonConfig.Options);
        return result?.Logs ?? new List<LogEntry>();
    }

    public async Task<AggregatedStatsResponse> GetAggregatedStatsAsync(
        AggregatedStatsOptions options,
        CancellationToken cancellationToken = default)
    {
        var queryParams = new List<string>
        {
            $"from={Uri.EscapeDataString(options.From.ToString("O"))}",
            $"to={Uri.EscapeDataString(options.To.ToString("O"))}",
            $"interval={Uri.EscapeDataString(options.Interval)}"
        };

        if (!string.IsNullOrEmpty(options.Service))
            queryParams.Add($"service={Uri.EscapeDataString(options.Service)}");

        var url = HttpSender.Endpoint(_queryHttpClient, "/api/v1/logs/aggregated") + $"?{string.Join("&", queryParams)}";
        using var response = await _queryHttpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new ApiException((int)response.StatusCode, errorBody);
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize<AggregatedStatsResponse>(json, JsonConfig.Options);
        return result ?? new AggregatedStatsResponse();
    }

    #endregion

    // Canonical StructuredException shape: the backend's error grouping reads
    // metadata.exception with type/message/language, stacktrace frames of
    // {file, function, line, column}, and a nested cause chain (max depth 10).
    private static readonly Dictionary<string, object?> SdkIdentity = new()
    {
        ["name"] = "logtide-dotnet",
        ["version"] = SdkInfo.Version,
    };

    private const int MaxCauseDepth = 10;
    private const int MaxStackFrames = 100;

    /// <summary>
    /// Serializes an exception (with its inner-exception chain) to the
    /// platform's canonical structured exception format, as attached to
    /// entries under the <c>exception</c> metadata key.
    /// </summary>
    public static Dictionary<string, object?> SerializeException(Exception ex)
        => SerializeException(ex, depth: 0, isRoot: true);

    private static Dictionary<string, object?> SerializeException(Exception ex, int depth, bool isRoot)
    {
        var type = ex.GetType().FullName ?? ex.GetType().Name;
        var r = new Dictionary<string, object?>
        {
            ["type"] = type,
            ["message"] = string.IsNullOrWhiteSpace(ex.Message) ? type : ex.Message,
            ["language"] = "csharp",
            ["stacktrace"] = SerializeFrames(ex),
        };
        if (isRoot) r["raw"] = ex.ToString();
        if (ex.InnerException != null && depth < MaxCauseDepth)
            r["cause"] = SerializeException(ex.InnerException, depth + 1, isRoot: false);
        return r;
    }

    private static List<Dictionary<string, object?>> SerializeFrames(Exception ex)
    {
        var frames = new List<Dictionary<string, object?>>();
        System.Diagnostics.StackFrame[]? stackFrames;
        try { stackFrames = new System.Diagnostics.StackTrace(ex, fNeedFileInfo: true).GetFrames(); }
        catch { return frames; }
        if (stackFrames == null) return frames;

        // the runtime lists the innermost first: the server wants the outermost first, and keeps those
        foreach (var frame in stackFrames.Reverse().Take(MaxStackFrames))
        {
            var method = frame.GetMethod();
            var serialized = new Dictionary<string, object?>
            {
                ["function"] = method == null
                    ? "<unknown>"
                    : method.DeclaringType == null ? method.Name : $"{method.DeclaringType.FullName}.{method.Name}",
            };
            var file = frame.GetFileName();
            if (!string.IsNullOrEmpty(file)) serialized["file"] = file;
            var line = frame.GetFileLineNumber();
            if (line > 0) serialized["line"] = line;
            var column = frame.GetFileColumnNumber();
            if (column > 0) serialized["column"] = column;
            frames.Add(serialized);
        }
        return frames;
    }

    // calls to models that are still open are sent with what they have
    private void CloseAiCalls()
    {
        try { AI.AiCall.CloseOpen(_spanManager.Owns); }
        catch { /* telemetry never breaks the host */ }
    }

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0) return;
        CloseAiCalls();
        foreach (var i in _options.Integrations) i.Teardown();
        _transport.Dispose();
        if (_ownsHttpClient) _queryHttpClient.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0) return;
        CloseAiCalls();
        foreach (var i in _options.Integrations) i.Teardown();
        await _transport.DisposeAsync().ConfigureAwait(false);
        if (_ownsHttpClient) _queryHttpClient.Dispose();
    }
}
