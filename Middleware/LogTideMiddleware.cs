using System.Diagnostics;
using LogTide.SDK.Core;
using LogTide.SDK.Enums;
using LogTide.SDK.Models;
using LogTide.SDK.Tracing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace LogTide.SDK.Middleware;

/// <summary>
/// Options for LogTide ASP.NET Core middleware.
/// </summary>
public class LogTideMiddlewareOptions
{
    /// <summary>
    /// Service name to use in logs.
    /// </summary>
    public string ServiceName { get; set; } = "aspnet-api";

    /// <summary>
    /// Whether to log incoming requests. Default: true.
    /// </summary>
    public bool LogRequests { get; set; } = true;

    /// <summary>
    /// Whether to log outgoing responses. Default: true.
    /// </summary>
    public bool LogResponses { get; set; } = true;

    /// <summary>
    /// Whether to log errors. Default: true.
    /// </summary>
    public bool LogErrors { get; set; } = true;

    /// <summary>
    /// Whether to include request headers in logs. Default: false.
    /// </summary>
    public bool IncludeHeaders { get; set; } = false;

    /// <summary>
    /// Whether to skip health check endpoints. Default: true.
    /// </summary>
    public bool SkipHealthCheck { get; set; } = true;

    /// <summary>
    /// Paths to skip logging for.
    /// </summary>
    public HashSet<string> SkipPaths { get; set; } = new();
}

/// <summary>
/// ASP.NET Core middleware for automatic HTTP request/response logging with W3C traceparent support.
/// </summary>
public class LogTideMiddleware
{
    private static readonly HashSet<string> SensitiveHeaders =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "authorization", "cookie", "set-cookie",
            "x-api-key", "x-auth-token", "proxy-authorization"
        };

    private readonly RequestDelegate _next;
    private readonly LogTideMiddlewareOptions _options;
    private readonly ILogTideClient _client;

    public LogTideMiddleware(RequestDelegate next, LogTideMiddlewareOptions options, ILogTideClient client)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (ShouldSkip(context))
        {
            await _next(context);
            return;
        }

        // With the OpenTelemetry preset the request Activity is the server span
        var activity = OpenTelemetryBridge.Enabled ? CurrentW3CActivity() : null;
        var inbound = ParseInbound(context);

        var traceId = activity != null ? activity.TraceId.ToHexString() : inbound.TraceId ?? GetLegacyOrNewTraceId(context);
        using var scope = LogTideScope.Create(traceId);

        var span = activity == null ? StartServerSpan(context, inbound) : null;
        var spanStatus = SpanStatus.Ok;

        // Emit traceparent response header with the id of the active span and the true sampled flag
        context.Response.OnStarting(() =>
        {
            try
            {
                if (span != null)
                    context.Response.Headers[W3CTraceContext.HeaderName] =
                        W3CTraceContext.Create(span.TraceId, span.SpanId, span.Sampled);
                else if (activity != null)
                    context.Response.Headers[W3CTraceContext.HeaderName] =
                        W3CTraceContext.Create(activity.TraceId.ToHexString(), activity.SpanId.ToHexString(),
                            activity.Recorded);
            }
            catch
            {
                // telemetry never breaks the host
            }
            return Task.CompletedTask;
        });

        var stopwatch = Stopwatch.StartNew();

        try
        {
            if (_options.LogRequests)
                LogRequest(context);

            await _next(context);
            stopwatch.Stop();

            var code = context.Response.StatusCode;
            Safe(() => span?.SetAttribute("http.status_code", code));
            spanStatus = code >= 500 ? SpanStatus.Error : SpanStatus.Ok;
            if (code >= 500) Safe(() => span?.SetStatus(SpanStatus.Error, $"HTTP {code}"));

            if (_options.LogResponses)
                LogResponse(context, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            spanStatus = SpanStatus.Error;

            Safe(() =>
            {
                // A client that went away or sent a bad request is not a server error
                var aborted = ex is OperationCanceledException && context.RequestAborted.IsCancellationRequested;
                var code = aborted ? 499 : (ex as BadHttpRequestException)?.StatusCode ?? 500;
                var failed = code >= 500;

                if (span != null)
                {
                    span.RecordException(ex);
                    span.SetAttribute("http.status_code", code);
                    if (aborted) span.SetAttribute("http.request.aborted", true);
                    if (!failed)
                    {
                        span.SetStatus(SpanStatus.Ok, null);
                        spanStatus = SpanStatus.Ok;
                    }
                }
                if (activity != null) RecordActivityException(activity, ex, failed);
            });

            if (_options.LogErrors)
                LogError(context, ex, stopwatch.ElapsedMilliseconds);

            throw;
        }
        finally
        {
            if (span != null)
            {
                Safe(() => NameFromRoute(context, span));
                Safe(() => CopyScope(scope, span));
                _client.FinishSpan(span, spanStatus);
            }
        }
    }

    // 005 §3: the request's user and tags on its span, never over what the span already has
    private static void CopyScope(LogTideScope scope, Span span)
    {
        void Add(string key, object? value)
        {
            var text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(text)) span.Attributes.TryAdd(key, text);
        }

        if (scope.User is { } user)
        {
            Add("enduser.id", user.GetValueOrDefault("id"));
            Add("user.email", user.GetValueOrDefault("email"));
            Add("user.name", user.GetValueOrDefault("username"));
        }
        foreach (var tag in scope.Tags) Add(tag.Key, tag.Value);
    }

    private bool ShouldSkip(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";

        if (_options.SkipHealthCheck)
        {
            var lowerPath = path.ToLowerInvariant();
            if (lowerPath.Contains("/health") || lowerPath == "/ready" || lowerPath == "/live")
                return true;
        }

        return _options.SkipPaths.Contains(path);
    }

    private static void Safe(Action action)
    {
        try { action(); }
        catch { /* telemetry never breaks the host */ }
    }

    private static Activity? CurrentW3CActivity()
    {
        var a = Activity.Current;
        return a != null && a.IdFormat == ActivityIdFormat.W3C && a.TraceId != default ? a : null;
    }

    private readonly record struct Inbound(string? TraceId, string? ParentSpanId, bool? Sampled, string? TraceState);

    private static Inbound ParseInbound(HttpContext context)
    {
        try
        {
            if (context.Request.Headers.TryGetValue(W3CTraceContext.HeaderName, out var traceparent))
            {
                var parsed = W3CTraceContext.Parse(traceparent.ToString());
                if (parsed.HasValue)
                {
                    var sampled = W3CTraceContext.IsSampled(traceparent.ToString());
                    var tracestate = context.Request.Headers["tracestate"].ToString();
                    return new Inbound(parsed.Value.TraceId, parsed.Value.SpanId, sampled,
                        string.IsNullOrWhiteSpace(tracestate) ? null : tracestate);
                }
            }
        }
        catch
        {
            // a malformed header is treated as absent
        }
        return default;
    }

    private Span? StartServerSpan(HttpContext context, Inbound inbound)
    {
        try
        {
            var method = context.Request.Method;
            var span = _client.StartSpan(method, new SpanOptions
            {
                Kind = SpanKind.Server,
                ParentSpanId = inbound.ParentSpanId,
                Sampled = inbound.Sampled,
                TraceState = inbound.TraceState,
                Attributes = new Dictionary<string, object?>
                {
                    ["http.method"] = method,
                    ["http.target"] = context.Request.Path.Value
                }
            });
            return span;
        }
        catch
        {
            return null;
        }
    }

    // The route is only known once routing ran, so the span is named at the end.
    // Without a route the name is the bare method: the raw path has unbounded cardinality.
    private static void NameFromRoute(HttpContext context, Span span)
    {
        var method = context.Request.Method;
        var template = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        if (template == null)
        {
            span.Name = method;
            return;
        }

        var route = (context.Request.PathBase.Value ?? "").TrimEnd('/') + "/" + template.TrimStart('/');
        span.Name = $"{method} {route}";
        span.SetAttribute("http.route", route);
    }

    private static void RecordActivityException(Activity activity, Exception ex, bool failed)
    {
        if (activity.Events.Any(e => e.Name == "exception")) return;
        activity.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection
        {
            ["exception.type"] = ex.GetType().FullName ?? ex.GetType().Name,
            ["exception.message"] = ex.Message,
            ["exception.stacktrace"] = ex.ToString()
        }));
        if (failed) activity.SetStatus(ActivityStatusCode.Error, ex.Message);
    }

    // Legacy X-Trace-Id is honoured when it is (or is a dashed form of) a 128-bit hex id
    private static string GetLegacyOrNewTraceId(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue("X-Trace-Id", out var legacy) && !string.IsNullOrEmpty(legacy))
        {
            var id = legacy.ToString().Replace("-", "").ToLowerInvariant();
            if (W3CTraceContext.IsValidTraceId(id)) return id;
        }

        return W3CTraceContext.GenerateTraceId();
    }

    private void LogRequest(HttpContext context)
    {
        var request = context.Request;
        var metadata = new Dictionary<string, object?>
        {
            ["method"] = request.Method,
            ["path"] = request.Path.Value,
            ["query"] = request.QueryString.Value,
            ["user_agent"] = request.Headers["User-Agent"].ToString(),
            ["remote_ip"] = context.Connection.RemoteIpAddress?.ToString()
        };

        if (_options.IncludeHeaders)
        {
            metadata["headers"] = request.Headers
                .Where(h => !SensitiveHeaders.Contains(h.Key))
                .ToDictionary(h => h.Key, h => h.Value.ToString());
        }

        _client.Log(new LogEntry
        {
            Service = _options.ServiceName,
            Level = LogLevel.Info,
            Message = $"{request.Method} {request.Path}",
            Metadata = metadata
        });
    }

    private void LogResponse(HttpContext context, long durationMs)
    {
        var statusCode = context.Response.StatusCode;
        var level = statusCode >= 500 ? LogLevel.Error
            : statusCode >= 400 ? LogLevel.Warn
            : LogLevel.Info;

        _client.Log(new LogEntry
        {
            Service = _options.ServiceName,
            Level = level,
            Message = $"{context.Request.Method} {context.Request.Path} {statusCode} ({durationMs}ms)",
            Metadata = new Dictionary<string, object?>
            {
                ["method"] = context.Request.Method,
                ["path"] = context.Request.Path.Value,
                ["status_code"] = statusCode,
                ["duration_ms"] = durationMs
            }
        });
    }

    private void LogError(HttpContext context, Exception exception, long durationMs)
    {
        _client.Log(new LogEntry
        {
            Service = _options.ServiceName,
            Level = LogLevel.Error,
            Message = $"Request error: {exception.Message}",
            Metadata = new Dictionary<string, object?>
            {
                ["method"] = context.Request.Method,
                ["path"] = context.Request.Path.Value,
                ["duration_ms"] = durationMs,
                ["error"] = new Dictionary<string, object?>
                {
                    ["name"] = exception.GetType().Name,
                    ["message"] = exception.Message,
                    ["stack"] = exception.StackTrace
                }
            }
        });
    }
}
