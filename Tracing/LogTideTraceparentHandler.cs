using LogTide.SDK.Core;

namespace LogTide.SDK.Tracing;

/// <summary>
/// DelegatingHandler that injects the W3C traceparent header on outbound
/// requests, propagating the active span to downstream services:
/// <code>
/// var http = new HttpClient(new LogTideTraceparentHandler
/// {
///     InnerHandler = new HttpClientHandler()
/// });
/// </code>
/// The header carries the id of the active span and its sampled flag; the
/// trace's tracestate is sent along. Requests with no active span, or with a
/// traceparent header already set, pass through untouched (an id nobody
/// exports would only break the trace on the other side).
/// </summary>
public sealed class LogTideTraceparentHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            if (!request.Headers.Contains("traceparent"))
            {
                var scope = LogTideScope.Current;
                if (scope?.SpanId != null)
                {
                    request.Headers.TryAddWithoutValidation(
                        "traceparent", W3CTraceContext.Create(scope.TraceId, scope.SpanId, scope.Sampled));
                    if (!string.IsNullOrEmpty(scope.TraceState) && !request.Headers.Contains("tracestate"))
                        request.Headers.TryAddWithoutValidation("tracestate", scope.TraceState);
                }
            }
        }
        catch
        {
            // telemetry never breaks the host
        }

        return base.SendAsync(request, cancellationToken);
    }
}
